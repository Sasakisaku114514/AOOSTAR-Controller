//! Read-only desktop orb and expandable strip.
mod dock;
use crate::{Frame, Stats, draw::*, send};
use dock::View;
use eframe::egui::{self, *};
use raw_window_handle::{HasWindowHandle, RawWindowHandle};
use windows_sys::Win32::{
    Foundation::RECT,
    Graphics::Gdi::{
        CreateRectRgn, CreateRoundRectRgn, DeleteObject, GetMonitorInfoW, MONITOR_DEFAULTTONEAREST,
        MONITORINFO, MonitorFromWindow, SetWindowRgn,
    },
    UI::WindowsAndMessaging::{
        GetWindowRect, IsIconic, SWP_NOACTIVATE, SWP_NOZORDER, SetWindowPos,
    },
};

// Keep the overlay off the taskbar even when Explorer rebuilds its window list.
fn configure_window(hwnd: windows_sys::Win32::Foundation::HWND) {
    use windows_sys::Win32::UI::WindowsAndMessaging::{
        GWL_EXSTYLE, GetWindowLongPtrW, SetWindowLongPtrW, WS_EX_APPWINDOW, WS_EX_TOOLWINDOW,
    };
    // SAFETY: the handle belongs to this live capsule frame. winit can
    // restore WS_EX_APPWINDOW on show or when toggling mouse passthrough.
    unsafe {
        let style = GetWindowLongPtrW(hwnd, GWL_EXSTYLE);
        let tool = (style | WS_EX_TOOLWINDOW as isize) & !(WS_EX_APPWINDOW as isize);
        if style != tool {
            SetWindowLongPtrW(hwnd, GWL_EXSTYLE, tool);
        }
    }
}

const SIZE: [f32; 2] = [476., 68.];
const BALL: [f32; 2] = [56., 56.];

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
enum Mode {
    Ball,
    GrowRight,
    GrowLeft,
}

impl Mode {
    fn initial() -> Self {
        #[cfg(feature = "preview")]
        if crate::arg("--render=").is_some() {
            match crate::arg("--page=").as_deref() {
                Some("strip-left") => return Self::GrowLeft,
                Some("strip-right") => return Self::GrowRight,
                _ => {}
            }
        }
        Self::Ball
    }

    fn size(self) -> [f32; 2] {
        if self == Self::Ball { BALL } else { SIZE }
    }

    // All coordinates are physical pixels in the current monitor's work area.
    // Leave the CPU circle under the pointer on either side of the screen.
    fn toggle(self, rect: RECT, work: RECT, scale: f32) -> (Self, RECT) {
        let fit = scale.min((work.right - work.left) as f32 / SIZE[0]);
        let [width, height] = SIZE.map(|v| (v * fit).round() as i32);
        let ball = (BALL[0] * scale).round() as i32;
        let radius = (rect.bottom - rect.top) / 2;
        let cx = if self == Self::GrowLeft {
            rect.right - radius
        } else {
            rect.left + radius
        };
        let cy = rect.top + radius;
        let (mode, x, w, h) = match self {
            Self::Ball
                if cx - height / 2 + width > work.right && cx - work.left > work.right - cx =>
            {
                (Self::GrowLeft, cx + height / 2 - width, width, height)
            }
            Self::Ball => (Self::GrowRight, cx - height / 2, width, height),
            _ => (Self::Ball, cx - ball / 2, ball, ball),
        };
        let left = x.clamp(work.left, (work.right - w).max(work.left));
        let top = (cy - h / 2).clamp(work.top, (work.bottom - h).max(work.top));
        (
            mode,
            RECT {
                left,
                top,
                right: left + w,
                bottom: top + h,
            },
        )
    }
}

#[derive(Default)]
pub(super) struct Readings {
    cpu: Option<f64>,
    temp: Option<f64>,
    power: Option<f64>,
    gpu: Option<f64>,
    ram: Option<f64>,
    rpm: [Option<f64>; 2],
    paired: bool,
}

impl Readings {
    pub(super) fn collect(frame: &Frame, live: &Stats, online: bool) -> Self {
        let sample = |key| if online { frame.read(key) } else { None };
        let usage = |v: &f64| (0.0..=100.).contains(v);
        let fans = frame.fan_metrics();
        let rpm = std::array::from_fn(|i| {
            let (_, key, _) = fans.get(i)?;
            sample(key).filter(|v| *v >= 0.)
        });
        Self {
            cpu: live.cpu.filter(usage),
            temp: sample("cpu.temperature.package"),
            power: sample("cpu.power.package").filter(|v| *v >= 0.),
            gpu: sample("gpu.igpu.load").filter(usage),
            ram: live.ram.map(|(u, t)| u * 100. / t).filter(usage),
            rpm,
            paired: fans.len() == 2,
        }
    }
}

#[derive(Default, Clone, Copy, Debug, PartialEq, Eq)]
enum Metric {
    #[default]
    Cpu,
    Temp,
    Power,
    Gpu,
    Ram,
    Fan1,
    Fan2,
}

impl Metric {
    fn value(self, d: &Readings) -> Option<f64> {
        match self {
            Self::Cpu => d.cpu,
            Self::Temp => d.temp,
            Self::Power => d.power,
            Self::Gpu => d.gpu,
            Self::Ram => d.ram,
            Self::Fan1 => d.rpm[0],
            Self::Fan2 if d.paired => d.rpm[1],
            Self::Fan2 => None,
        }
        .filter(|v| v.is_finite())
    }
}

#[derive(Default)]
struct Rotation {
    active: Metric,
    next: Option<f64>,
}

impl Rotation {
    fn tick(&mut self, d: &Readings, now: f64, small: bool) -> Metric {
        use Metric::*;
        const ORDER: [Metric; 7] = [Cpu, Temp, Power, Gpu, Ram, Fan1, Fan2];
        if !small {
            self.next = None;
            return Cpu;
        }
        // Keep the current metric stable if an unrelated sensor comes online.
        if now >= *self.next.get_or_insert(now + 3.) || self.active.value(d).is_none() {
            let from = self.active as usize;
            self.active = (1..=ORDER.len())
                .map(|i| ORDER[(from + i) % ORDER.len()])
                .find(|m| m.value(d).is_some())
                .unwrap_or(Cpu);
            self.next = Some(now + 3.);
        }
        self.active
    }
}

// The Win32 hit region has binary coverage. Leave two physical pixels for
// the compositor and calculate the actual outline at the monitor's resolution.
const HIT_PAD: i32 = 2;

#[derive(Clone, Copy, PartialEq)]
struct Shell {
    size: [usize; 2],
    border: f32,
    face: C,
    edge: C,
}

impl Shell {
    fn raster(self) -> ColorImage {
        let [w, h] = self.size;
        let radius = h as f32 * 0.5;
        let mut image = ColorImage::new(self.size, self.face);
        // Sample a signed distance to the nearest end cap at pixel centers.
        // One coverage pass for both fill and stroke avoids a double fringe.
        for y in 0..h.div_ceil(2) {
            let dy = radius - (y as f32 + 0.5);
            for x in 0..w.div_ceil(2) {
                let dx = (radius - (x as f32 + 0.5)).max(0.);
                let d = radius - dx.hypot(dy) - 0.55;
                let coverage = (0.5 + d / 1.4).clamp(0., 1.);
                let body = (0.5 + (d - self.border) / 1.2).clamp(0., 1.);
                if body >= 1. {
                    break;
                }
                let color = self
                    .edge
                    .lerp_to_gamma(self.face, body)
                    .gamma_multiply(coverage);
                for i in [x, w - 1 - x] {
                    for j in [y, h - 1 - y] {
                        image[(i, j)] = color;
                    }
                }
            }
        }
        image
    }
}

fn hit_region(w: i32, h: i32) -> windows_sys::Win32::Graphics::Gdi::HRGN {
    let diameter = h + 2 * HIT_PAD;
    // SAFETY: the caller owns the returned region until SetWindowRgn succeeds.
    unsafe {
        CreateRoundRectRgn(
            -HIT_PAD,
            -HIT_PAD,
            w + 1 + HIT_PAD,
            h + 1 + HIT_PAD,
            diameter,
            diameter,
        )
    }
}

pub(super) fn policy(value: &str) -> &str {
    match value {
        "top" | "edge" => value,
        _ => "hide",
    }
}

pub(super) struct Capsule {
    shell: Option<(Shell, TextureHandle)>,
    rotation: Rotation,
    mode: Mode,
    pinned: bool,
    dock: dock::Dock,
    region: Option<[i32; 4]>,
}

impl Capsule {
    pub(super) fn initial_size() -> [f32; 2] {
        Mode::initial().size()
    }

    pub(super) fn new() -> Self {
        Self {
            shell: None,
            rotation: Rotation::default(),
            mode: Mode::initial(),
            pinned: !crate::has("--passive"),
            dock: dock::Dock::default(),
            region: None,
        }
    }

    fn sync_window(&mut self, frame: &eframe::Frame, ctx: &Context, toggle: bool, policy: &str) {
        let Ok(handle) = frame.window_handle() else {
            return;
        };
        let RawWindowHandle::Win32(win) = handle.as_raw() else {
            return;
        };
        let hwnd = win.hwnd.get() as _;
        configure_window(hwnd);
        let mut rect = RECT::default();
        let scale = ctx.native_pixels_per_point().unwrap_or(1.) * crate::capsule_scale();
        // The HWND is owned by this frame. Windows owns the region once SetWindowRgn succeeds.
        unsafe {
            if GetWindowRect(hwnd, &mut rect) == 0 || IsIconic(hwnd) != 0 {
                return;
            }
            let (mut w, mut h) = (rect.right - rect.left, rect.bottom - rect.top);
            if h <= 0 || w < h {
                return;
            }
            let mut info = MONITORINFO {
                cbSize: size_of::<MONITORINFO>() as u32,
                ..Default::default()
            };
            if GetMonitorInfoW(MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST), &mut info) == 0 {
                return;
            }
            let work = info.rcWork;
            let before = self.dock.view;
            let was_full = self.dock.full;
            let mut mode = self.mode;
            let mut target = rect;
            if toggle {
                (mode, target) = self.mode.toggle(rect, work, scale);
            } else if self.region.is_none() {
                target.left = (work.right - w - (18. * scale).round() as i32).max(work.left);
                target.top = work.top + (work.bottom - work.top - h) / 2;
                target.right = target.left + w;
                target.bottom = target.top + h;
            }
            if !toggle && (!cfg!(feature = "preview") || crate::arg("--render=").is_none()) {
                self.dock.full = dock::fullscreen(hwnd, info.rcMonitor).unwrap_or(was_full);
                let input = ctx.input(|i| dock::Input {
                    rect: target,
                    work,
                    scale,
                    time: i.time,
                    hover: i.pointer.hover_pos().is_some(),
                    pressed: i.pointer.any_down() || i.pointer.any_pressed(),
                    policy,
                });
                if let Some([x, y]) = self.dock.update(input) {
                    target = RECT {
                        left: x,
                        top: y,
                        right: x + w,
                        bottom: y + h,
                    };
                }
            }
            let (nw, nh) = (target.right - target.left, target.bottom - target.top);
            if (target.left, target.top, nw, nh) != (rect.left, rect.top, w, h)
                && SetWindowPos(
                    hwnd,
                    std::ptr::null_mut(),
                    target.left,
                    target.top,
                    nw,
                    nh,
                    SWP_NOACTIVATE | SWP_NOZORDER,
                ) != 0
            {
                self.mode = mode;
                (w, h) = (nw, nh);
                ctx.request_repaint();
            }
            let view = self.dock.view;
            if self.region.is_none() || was_full != self.dock.full {
                ctx.send_viewport_cmd(ViewportCommand::MousePassthrough(self.dock.full));
            }
            if was_full != self.dock.full || before != view {
                self.apply_level(ctx);
                ctx.request_repaint();
            }
            let tab = match view {
                View::Tab(edge) => Some(edge.tab(w, h, scale)),
                _ => None,
            };
            let region = tab.unwrap_or([0, 0, w, h]);
            if self.region == Some(region) {
                return;
            }
            let clip = if let Some([x, y, width, height]) = tab {
                CreateRectRgn(x, y, x + width, y + height)
            } else {
                hit_region(w, h)
            };
            if !clip.is_null() {
                if SetWindowRgn(hwnd, clip, 1) == 0 {
                    DeleteObject(clip);
                } else {
                    self.region = Some(region);
                }
            }
        }
    }

    fn apply_level(&self, ctx: &Context) {
        let top = self.dock.view != View::Hidden && (self.pinned || self.dock.full);
        ctx.send_viewport_cmd(ViewportCommand::WindowLevel(if top {
            WindowLevel::AlwaysOnTop
        } else {
            WindowLevel::Normal
        }));
    }

    fn paint_tab(&self, ctx: &Context, light: bool) {
        let Some([x, y, w, h]) = self.region else {
            return;
        };
        let dpi = ctx.pixels_per_point();
        let r = Rect::from_min_size(
            pos2(x as f32 / dpi, y as f32 / dpi),
            vec2(w as f32, h as f32) / dpi,
        );
        let p = ctx.layer_painter(LayerId::background());
        let t = palette(light);
        p.rect_filled(r, 6., t.panel);
        let along = if h > w { Vec2::Y } else { Vec2::X };
        let d = along * r.size().max_elem() * 0.24;
        p.line_segment(
            [r.center() - d, r.center() + d],
            Stroke::new(3.0_f32, t.accent),
        );
        if !self.dock.full {
            ctx.set_cursor_icon(CursorIcon::PointingHand);
        }
    }

    pub(super) fn show(
        &mut self,
        ctx: &Context,
        frame: &eframe::Frame,
        light: bool,
        hosted: bool,
        data: Readings,
        policy: &str,
    ) {
        self.sync_window(frame, ctx, false, policy);
        match self.dock.view {
            View::Hidden => return,
            View::Tab(_) => return self.paint_tab(ctx, light),
            View::Open => {}
        }
        let [width, height] = self.mode.size();
        let toggle = CentralPanel::default()
            .frame(egui::Frame::NONE)
            .show(ctx, |ui| {
                let b = Board::new(ui, palette(light), width, height);
                self.paint(&b.uniform_at(width / 2., height / 2.), &data, light, hosted)
            })
            .inner;
        if toggle {
            self.sync_window(frame, ctx, true, policy);
        }
    }

    fn paint(&mut self, b: &Board, d: &Readings, light: bool, hosted: bool) -> bool {
        let t = b.t;
        let [width, height] = self.mode.size();
        let shell = b.ui.max_rect();
        let small = self.mode == Mode::Ball;
        let left = self.mode == Mode::GrowLeft;
        let (face, edge, rail, amber) = if light {
            (rgb(0xfcfdff), rgb(0xbccdda), rgb(0xe1eaf1), rgb(0xb85515))
        } else {
            (rgb(0x101823), rgb(0x344555), rgb(0x293746), rgb(0xffb46c))
        };
        let cx = if left {
            width - height / 2.
        } else {
            height / 2.
        };
        let cy = height / 2.;
        let toggle = (!self.dock.full).then(|| {
            b.ui.interact(
                b.r(cx - cy, 0., height, height),
                Id::new("orb-toggle"),
                Sense::click_and_drag(),
            )
            .on_hover_cursor(CursorIcon::PointingHand)
        });
        let ctx = b.ui.ctx();
        if toggle
            .as_ref()
            .is_some_and(|t| t.drag_started_by(PointerButton::Primary))
        {
            ctx.send_viewport_cmd(ViewportCommand::StartDrag);
        }
        let scale = b.ui.ctx().pixels_per_point();
        let key = Shell {
            size: [
                (shell.width() * scale).round() as usize,
                (shell.height() * scale).round() as usize,
            ],
            border: (b.s * scale).max(1.),
            face,
            edge: if toggle.as_ref().is_some_and(Response::hovered) {
                t.accent
            } else {
                edge
            },
        };
        if key.size.contains(&0) {
            return false;
        }
        if self.shell.as_ref().is_none_or(|(cached, _)| *cached != key) {
            self.shell = Some((
                key,
                ctx.load_texture("capsule-shell", key.raster(), TextureOptions::LINEAR),
            ));
        }
        if let Some((_, texture)) = &self.shell {
            b.p.image(
                texture.id(),
                shell,
                Rect::from_min_max(Pos2::ZERO, pos2(1., 1.)),
                C::WHITE,
            );
        }
        let radius = if small { 23. } else { 25. };
        b.dot(
            cx,
            cy,
            radius - 1.,
            if light { rgb(0xeff9f9) } else { rgb(0x13282f) },
        );
        let metric = self.rotation.tick(d, ctx.input(|i| i.time), small);
        let (label, unit, tint) = match metric {
            Metric::Cpu => ("CPU", "%", t.accent),
            Metric::Temp => ("CPU", "°C", amber),
            Metric::Power => ("CPU", "W", t.accent),
            Metric::Gpu => ("GPU", "%", t.violet),
            Metric::Ram => ("RAM", "%", t.blue),
            Metric::Fan1 if d.paired => ("RPM 1", "", t.accent),
            Metric::Fan1 => ("RPM", "", t.accent),
            Metric::Fan2 => ("RPM 2", "", t.accent),
        };
        let value = metric.value(d);
        b.arc(cx, cy, radius, 100., 3., rail);
        if unit == "%" {
            if let Some(load) = value {
                b.arc(cx, cy, radius, load, 3., tint);
            }
        } else {
            b.arc(cx, cy, radius, 100., 1.5, tint);
        }
        b.center_fit_raw(b.r(cx - 18., cy - 14., 36., 12.), label, 10.5, true, tint);
        number(b, cx, cy + 7., 38., value, unit, 16.);
        let offset = if left { 42. - 68. } else { 0. };
        let metrics = b.section(b.ui, b.pos(offset, 0.));
        let Some(toggle) = toggle else {
            if !small {
                Self::metrics(&metrics, d, rail, amber, face);
            }
            return false;
        };
        let escape = ctx.input(|i| i.key_pressed(Key::Escape));
        if small {
            if escape {
                ctx.send_viewport_cmd(ViewportCommand::Close);
            }
            return toggle.clicked();
        }

        let body =
            b.ui.interact(
                b.r(if left { 42. } else { 68. }, 0., 366., 68.),
                Id::new("capsule-drag"),
                Sense::click_and_drag(),
            )
            .on_hover_cursor(CursorIcon::Grab);
        if body.drag_started_by(PointerButton::Primary) {
            ctx.send_viewport_cmd(ViewportCommand::StartDrag);
        } else if hosted && body.double_clicked() {
            send("desktop");
        }

        Self::metrics(&metrics, d, rail, amber, face);
        let controls = if left { 6. } else { 435. };
        let close = b.hit("capsule-close", b.r(controls, 7., 35., 27.));
        let pin = b.hit("capsule-pin", b.r(controls, 34., 35., 27.));
        for (resp, glyph, color) in [
            (
                &close,
                '\u{e8bb}',
                if close.hovered() {
                    rgb(0xf05d6f)
                } else {
                    t.muted
                },
            ),
            (
                &pin,
                '\u{e718}',
                if self.pinned { t.accent } else { t.muted },
            ),
        ] {
            if resp.hovered() {
                b.p.circle_filled(resp.rect.center(), 11. * b.s, rail);
            }
            b.icon_at(resp.rect.center(), glyph, 12., color);
        }
        if pin.clicked() {
            self.pinned = !self.pinned;
            self.apply_level(ctx);
        }
        if close.clicked() {
            ctx.send_viewport_cmd(ViewportCommand::Close);
        }
        toggle.clicked() || escape
    }

    fn metrics(b: &Board, d: &Readings, rail: C, amber: C, face: C) {
        let t = b.t;
        for x in [212., 346.] {
            b.line((x, 17.), (x, 51.), 1., rail);
        }
        b.line((82., 18.), (82., 25.), 4.6, amber);
        b.dot(82., 26., 3.6, amber);
        b.line((82., 18.), (82., 25.), 1.8, face);
        b.dot(82., 26., 1.8, face);
        b.fit(b.r(90., 13., 45., 18.), "温度", 12., true, t.muted);
        number(b, 100., 44., 62., d.temp, "°C", 21.);

        b.icon(148., 22., '\u{e945}', 14., t.accent);
        b.fit(b.r(159., 13., 50., 18.), "功率", 12., true, t.muted);
        number(b, 170., 44., 76., d.power, "W", 21.);

        for (x, title, value, tint) in
            [(247., "GPU", d.gpu, t.violet), (311., "RAM", d.ram, t.blue)]
        {
            b.text(x - 24., 22., title, 11.5, true, t.muted);
            b.rect(b.r(x + 5., 20., 20., 4.), 2., rail);
            if let Some(v) = value.filter(|n| *n > 0.) {
                b.rect(b.r(x + 5., 20., (v as f32 * 0.2).max(1.), 4.), 2., tint);
            }
            number(b, x, 44., 57., value, "%", 21.);
        }

        fan_icon(b, 373., 22., t.accent);
        b.text(385., 22., "RPM", 11.5, true, t.muted);
        if d.paired {
            for (i, x) in [370., 413.].into_iter().enumerate() {
                number(b, x, 44., 38., d.rpm[i], "", 16.);
            }
            b.line((389., 51.), (394., 37.), 1., t.muted);
        } else {
            number(b, 391., 44., 78., d.rpm[0], "", 21.);
        }
    }
}

fn number(b: &Board, x: f32, y: f32, width: f32, value: Option<f64>, unit: &str, size: f32) {
    let Some(value) = value else {
        b.center(x, y, "—", size, false, b.t.muted);
        return;
    };
    let text = if unit == "W" {
        format!("{value:.1}")
    } else {
        format!("{value:.0}")
    };
    let small = (size * 0.64).round();
    let suffix = b.text_width(unit, small, true);
    let gap = if unit.is_empty() { 0. } else { 2. };
    let room = (width - suffix - gap).max(1.);
    let digits = b.text_width(&text, size, true).min(room);
    let left = x - (digits + gap + suffix) * 0.5;
    b.fit_raw(b.r(left, y - 12., room, 24.), &text, size, true, b.t.fg);
    if !unit.is_empty() {
        b.text(
            left + digits + gap,
            y + (size - small) * 0.33,
            unit,
            small,
            true,
            b.t.muted,
        );
    }
}

fn fan_icon(b: &Board, x: f32, y: f32, tint: C) {
    b.dot(x, y, 1.5, tint);
    for i in 0..4 {
        let a = std::f32::consts::FRAC_PI_2 * i as f32;
        let p = |dx, dy| {
            b.pos(
                x + dx * a.cos() - dy * a.sin(),
                y + dx * a.sin() + dy * a.cos(),
            )
        };
        b.p.add(Shape::convex_polygon(
            vec![
                p(1.6, -0.7),
                p(4., -3.7),
                p(6., -3.1),
                p(6.4, -1.1),
                p(5.2, 0.8),
                p(2.4, 0.9),
            ],
            tint,
            Stroke::NONE,
        ));
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::{SENT, fonts};

    #[test]
    fn stale_frame_clears_all_host_data_without_losing_local_load() {
        let mut live = Stats::new();
        live.cpu = Some(0.);
        live.ram = Some((12., 16.));
        let mut f = Frame {
            fan_layout: "CpuOnly".into(),
            ..Default::default()
        };
        for (key, value) in [
            ("fan.rpm.2", 0.),
            ("fan.rpm.3", 6300.),
            ("cpu.temperature.package", 62.),
            ("cpu.power.package", 45.5),
            ("gpu.igpu.load", 0.),
        ] {
            f.values.insert(key.to_string(), value);
        }
        let data = Readings::collect(&f, &live, true);
        assert_eq!(
            (data.temp, data.power, data.gpu),
            (Some(62.), Some(45.5), Some(0.))
        );
        assert!(!data.paired);
        assert_eq!(data.rpm, [Some(0.), None]);
        f.fan_layout = "Linked".into();
        let linked = Readings::collect(&f, &live, true);
        assert!(linked.paired);
        assert_eq!(linked.rpm, [Some(0.), Some(6300.)]);
        let gone = Readings::collect(&f, &live, false);
        assert_eq!(
            (gone.temp, gone.power, gone.gpu, gone.rpm),
            (None, None, None, [None, None])
        );
        assert_eq!((gone.cpu, gone.ram), (Some(0.), Some(75.)));
    }

    #[test]
    fn uses_selected_graphics_and_rejects_invalid_values() {
        let f: Frame = serde_json::from_str(
            r#"{
          "graphics":{"active":"b","cards":[{"id":"a","load":31},{"id":"b","load":97}]},
          "values":{"gpu.igpu.load":12,"fan.rpm.2":-1,"cpu.power.package":-1}
        }"#,
        )
        .unwrap();
        let mut live = Stats::new();
        live.ram = Some((2., 0.));
        let data = Readings::collect(&f, &live, true);
        assert_eq!(
            (data.gpu, data.ram, data.power, data.rpm),
            (Some(97.), None, None, [None, None])
        );
        assert!(!data.paired);
    }

    #[test]
    fn opens_into_work_area_and_returns_to_same_ball_on_either_side() {
        let work = RECT {
            left: -2560,
            top: -90,
            right: 0,
            bottom: 1350,
        };
        for scale in [1.0, 1.25, 1.5, 1.75, 2.] {
            let d = (BALL[0] * scale).round() as i32;
            for (x, mode) in [
                (work.left + 100, Mode::GrowRight),
                (work.right - 100 - d, Mode::GrowLeft),
            ] {
                let orb = RECT {
                    left: x,
                    top: 100,
                    right: x + d,
                    bottom: 100 + d,
                };
                let (open, strip) = Mode::Ball.toggle(orb, work, scale);
                assert_eq!(open, mode);
                assert!(strip.left >= work.left && strip.right <= work.right);
                assert_eq!(strip.right - strip.left, (SIZE[0] * scale).round() as i32);
                let (closed, again) = open.toggle(strip, work, scale);
                assert_eq!(closed, Mode::Ball);
                assert_eq!(
                    (again.left, again.top, again.right, again.bottom),
                    (orb.left, orb.top, orb.right, orb.bottom)
                );
            }
            let edge = RECT {
                left: -d,
                top: work.bottom - d,
                right: 0,
                bottom: work.bottom,
            };
            let (_, expanded) = Mode::Ball.toggle(edge, work, scale);
            assert_eq!((expanded.right, expanded.bottom), (work.right, work.bottom));
        }
    }

    #[test]
    fn win32_hit_region_preserves_all_coverage_at_fractional_dpi() {
        use windows_sys::Win32::Graphics::Gdi::PtInRegion;
        for scale in [1., 1.25, 1.5, 1.75, 2., 2.25, 2.5, 3., 4.] {
            for size in [BALL, SIZE] {
                let [w, h] = size.map(|n| (n * scale).round() as i32);
                let tex = Shell {
                    size: [w as usize, h as usize],
                    border: scale,
                    face: C::WHITE,
                    edge: C::BLACK,
                }
                .raster();
                // SAFETY: test-owned GDI region, released before assertions.
                let (lost, soft) = unsafe {
                    let region = hit_region(w, h);
                    assert!(!region.is_null());
                    let mut lost = 0;
                    let mut soft = 0;
                    for (i, px) in tex.pixels.iter().enumerate() {
                        if px.a() == 0 {
                            continue;
                        }
                        if px.a() < 255 {
                            soft += 1;
                        }
                        if PtInRegion(region, i as i32 % w, i as i32 / w) == 0 {
                            lost += 1;
                        }
                    }
                    DeleteObject(region);
                    (lost, soft)
                };
                assert_eq!(lost, 0, "{w}x{h}");
                assert!(soft > 2 * h);
                assert_eq!(tex[(0, 0)].a(), 0);
                assert_eq!(tex[(w as usize / 2, h as usize / 2)].a(), 255);
                assert!(tex.pixels.iter().eq(tex.pixels.iter().rev()));
            }
        }
    }

    #[test]
    fn only_clicks_on_cpu_toggle_the_strip() {
        let ctx = Context::default();
        fonts(&ctx);
        let mut panel = Capsule::new();
        assert_eq!(panel.mode, Mode::Ball);
        SENT.with_borrow_mut(Vec::clear);
        for (mode, x) in [
            (Mode::Ball, 28.),
            (Mode::GrowRight, 34.),
            (Mode::GrowLeft, 442.),
        ] {
            panel.mode = mode;
            let size = Vec2::from(mode.size());
            let pos = pos2(x, size.y / 2.);
            let button = |pos, pressed| Event::PointerButton {
                pos,
                button: PointerButton::Primary,
                pressed,
                modifiers: Modifiers::NONE,
            };
            let mut draw = |event: Event, expect_toggle| {
                let mut toggle = false;
                let output = ctx.run(
                    RawInput {
                        screen_rect: Some(Rect::from_min_size(Pos2::ZERO, size)),
                        events: vec![event],
                        ..Default::default()
                    },
                    |ctx| {
                        CentralPanel::default()
                            .frame(egui::Frame::NONE)
                            .show(ctx, |ui| {
                                let b = Board::new(ui, palette(false), size.x, size.y);
                                toggle = panel.paint(&b, &Readings::default(), false, true);
                            });
                    },
                );
                assert_eq!(toggle, expect_toggle, "{mode:?}");
                output.viewport_output[&ViewportId::ROOT]
                    .commands
                    .iter()
                    .any(|c| matches!(c, ViewportCommand::StartDrag))
            };
            draw(Event::PointerMoved(pos), false);
            draw(button(pos, true), false);
            let moved = pos + vec2(0., 14.);
            assert!(draw(Event::PointerMoved(moved), false));
            draw(button(moved, false), false);
            draw(Event::PointerMoved(pos), false);
            draw(button(pos, true), false);
            draw(button(pos, false), true);
        }
        SENT.with_borrow(|ops| assert!(ops.is_empty()));
    }

    #[test]
    fn orb_rotates_available_metrics_only_and_resumes_after_expansion() {
        use Metric::*;
        let mut r = Rotation::default();
        let mut d = Readings {
            cpu: Some(0.),
            temp: Some(52.),
            power: Some(22.5),
            gpu: None,
            ram: Some(48.),
            rpm: [Some(0.), Some(999.)],
            paired: false,
        };
        assert_eq!(r.tick(&d, 0., true), Cpu);
        assert_eq!(r.tick(&d, 2.99, true), Cpu);
        assert_eq!(r.tick(&d, 3., true), Temp);
        assert_eq!(r.tick(&d, 6., true), Power);
        assert_eq!(r.tick(&d, 9., true), Ram);
        d.gpu = Some(70.);
        assert_eq!(r.tick(&d, 10., true), Ram);
        assert_eq!(r.tick(&d, 12., true), Fan1);
        assert_eq!(r.tick(&d, 15., true), Cpu);
        d.paired = true;
        for (i, metric) in [Temp, Power, Gpu, Ram, Fan1, Fan2].into_iter().enumerate() {
            assert_eq!(r.tick(&d, 18. + 3. * i as f64, true), metric);
        }
        assert_eq!(r.tick(&d, 34., false), Cpu);
        assert_eq!(r.tick(&d, 100., true), Fan2);
        d.rpm = [None, None];
        assert_eq!(r.tick(&d, 101., true), Cpu);
        assert_eq!(r.tick(&Readings::default(), 103., true), Cpu);
        assert_eq!(
            r.tick(
                &Readings {
                    ram: Some(9.),
                    ..Default::default()
                },
                103.1,
                true
            ),
            Ram
        );
    }

    #[test]
    fn fullscreen_overlay_never_starts_drag_or_consumes_controls() {
        let ctx = Context::default();
        fonts(&ctx);
        SENT.with_borrow_mut(Vec::clear);
        let mut strip = Capsule::new();
        strip.dock.full = true;
        for mode in [Mode::GrowRight, Mode::GrowLeft, Mode::Ball] {
            strip.mode = mode;
            for pos in [
                pos2(30., 30.),
                pos2(130., 30.),
                pos2(451., 46.),
                pos2(451., 15.),
            ] {
                let press = |pressed| Event::PointerButton {
                    pos,
                    button: PointerButton::Primary,
                    pressed,
                    modifiers: Modifiers::NONE,
                };
                for e in [
                    Event::PointerMoved(pos),
                    press(true),
                    Event::PointerMoved(pos + vec2(15., 5.)),
                    press(false),
                ] {
                    let out = ctx.run(
                        RawInput {
                            events: vec![e],
                            screen_rect: Some(Rect::from_min_size(
                                Pos2::ZERO,
                                Vec2::from(mode.size()),
                            )),
                            ..Default::default()
                        },
                        |ctx| {
                            CentralPanel::default()
                                .frame(egui::Frame::NONE)
                                .show(ctx, |ui| {
                                    let [w, h] = mode.size();
                                    let b = Board::new(ui, palette(false), w, h);
                                    assert!(!strip.paint(&b, &Readings::default(), false, true));
                                });
                        },
                    );
                    assert!(out.viewport_output[&ViewportId::ROOT].commands.is_empty());
                    assert!(!ctx.is_using_pointer());
                }
            }
        }
        SENT.with_borrow(|ops| assert!(ops.is_empty()));
    }

    #[test]
    fn strip_controls_never_send_hardware_commands() {
        let ctx = Context::default();
        fonts(&ctx);
        SENT.with_borrow_mut(Vec::clear);
        let mut strip = Capsule::new();
        strip.mode = Mode::GrowRight;
        let mut draw = |events: Vec<Event>| {
            ctx.run(
                RawInput {
                    events,
                    screen_rect: Some(Rect::from_min_size(Pos2::ZERO, Vec2::from(SIZE))),
                    ..Default::default()
                },
                |ctx| {
                    CentralPanel::default()
                        .frame(egui::Frame::NONE)
                        .show(ctx, |ui| {
                            let b = Board::new(ui, palette(false), SIZE[0], SIZE[1]);
                            strip.paint(&b, &Readings::default(), false, true);
                        });
                },
            )
            .viewport_output
            .remove(&ViewportId::ROOT)
            .unwrap()
            .commands
        };
        draw(vec![]);
        let mut click = |pos| {
            draw(vec![Event::PointerMoved(pos)]);
            let button = |pressed| Event::PointerButton {
                pos,
                button: PointerButton::Primary,
                pressed,
                modifiers: Modifiers::NONE,
            };
            draw(vec![button(true)]);
            draw(vec![button(false)])
        };
        click(pos2(130., 30.));
        SENT.with_borrow(|ops| assert!(ops.is_empty()));
        click(pos2(130., 30.));
        assert!(
            click(pos2(451., 46.))
                .iter()
                .any(|cmd| matches!(cmd, ViewportCommand::WindowLevel(WindowLevel::Normal)))
        );
        assert!(
            click(pos2(451., 20.))
                .iter()
                .any(|cmd| matches!(cmd, ViewportCommand::Close))
        );
        SENT.with_borrow(|ops| assert_eq!(ops.as_slice(), ["desktop"]));
    }
}

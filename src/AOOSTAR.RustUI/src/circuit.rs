//! The compact renderer consumes confirmed controller readings and observes the
//! Windows power slider. Selecting a skin never sends a command to either one.
mod motion;
use crate::{
    draw::*,
    panel_data::{Catalog, Reading, Slots},
};
use eframe::egui::*;
use std::sync::atomic::{AtomicI32, Ordering};
use windows_sys::Win32::System::Power::*;

static SYSTEM_MODE: AtomicI32 = AtomicI32::new(-1);

unsafe extern "system" fn changed(mode: EFFECTIVE_POWER_MODE, _: *const std::ffi::c_void) {
    SYSTEM_MODE.store(mode, Ordering::Relaxed);
}

// One compact renderer per process. No pointer to a window or Rust object is
// retained by Windows, even if a notification arrives during shutdown.
struct Subscription(*mut std::ffi::c_void);
impl Subscription {
    fn start() -> Self {
        let mut handle = std::ptr::null_mut();
        unsafe {
            if PowerRegisterForEffectivePowerModeNotifications(
                EFFECTIVE_POWER_MODE_V1,
                Some(changed),
                std::ptr::null(),
                &mut handle,
            ) < 0
            {
                handle = std::ptr::null_mut();
            }
        }
        Self(handle)
    }
}
impl Drop for Subscription {
    fn drop(&mut self) {
        if !self.0.is_null() {
            unsafe {
                PowerUnregisterFromEffectivePowerModeNotifications(self.0);
            }
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Mode {
    Idle,
    Quiet,
    Balanced,
    Performance,
    Custom,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct Signal {
    mode: Mode,
}

impl Signal {
    fn resolve(tier: Option<&str>, windows: i32) -> Self {
        use Mode::*;
        let mode = match tier {
            Some("silent") => Quiet,
            Some("balanced") => Balanced,
            Some("performance") => Performance,
            Some("custom") => Custom,
            _ if [
                EffectivePowerModeBatterySaver,
                EffectivePowerModeBetterBattery,
            ]
            .contains(&windows) =>
            {
                Quiet
            }
            _ if windows == EffectivePowerModeBalanced => Balanced,
            _ if [
                EffectivePowerModeHighPerformance,
                EffectivePowerModeMaxPerformance,
                EffectivePowerModeGameMode,
            ]
            .contains(&windows) =>
            {
                Performance
            }
            _ => Idle,
        };
        Self { mode }
    }
    pub fn palette(self, ctx: &Context) -> Palette {
        let mut t = crate::touch::colors(false);
        let (accent, subtle, bg, panel, line) = match self.mode {
            Mode::Quiet => (0x43f6d5, 0x0b3840, 0x091016, 0x102633, 0x1c4149),
            Mode::Balanced => (0xb99aff, 0x352655, 0x0d0f1b, 0x201b36, 0x393250),
            Mode::Performance => (0xff5365, 0x401d28, 0x110e16, 0x2c1721, 0x4a2532),
            Mode::Custom => (0xffc35c, 0x4a321a, 0x141013, 0x2d211b, 0x493323),
            _ => return motion::tint(ctx, self.mode, t),
        };
        t.accent = rgb(accent);
        t.bg = rgb(bg);
        t.panel = rgb(panel);
        t.line = rgb(line);
        t.subtle = rgb(subtle);
        motion::tint(ctx, self.mode, t)
    }
}

#[derive(Default)]
pub struct Circuit {
    system: Option<Subscription>,
}
impl Circuit {
    pub fn signal(&mut self, tier: Option<&str>) -> Signal {
        if self.system.is_none() && !cfg!(test) {
            self.system = Some(Subscription::start());
        }
        Signal::resolve(tier, SYSTEM_MODE.load(Ordering::Relaxed))
    }
}

impl Signal {
    fn name(self) -> &'static str {
        match self.mode {
            Mode::Quiet => "QUIET",
            Mode::Balanced => "BALANCED",
            Mode::Performance => "PERFORMANCE",
            Mode::Custom => "CUSTOM",
            Mode::Idle => "STANDBY",
        }
    }

    // The center spine is a mode indicator. Its chevrons do not write a preset.
    pub fn plate(self, b: &Board, x: f32, y: f32) {
        let t = b.t;
        glow(b, x, y, 118., 71., t.accent, 0.18);
        let span = if self.mode == Mode::Performance {
            89.
        } else {
            78.
        };
        let w = span - 19.;
        let pts = [
            (-span, -29.),
            (span, -29.),
            (w, 21.),
            (w - 13., 31.),
            (13., 31.),
            (0., 34.),
            (-13., 31.),
            (13. - w, 31.),
            (-w, 21.),
        ];
        for dir in [-1., 1.] {
            for i in 0..3 {
                let dx = x + dir * (span + 4. + i as f32 * 7.);
                let lit = match self.mode {
                    Mode::Idle => false,
                    Mode::Quiet => i == 0,
                    Mode::Balanced => i < 2,
                    Mode::Performance => true,
                    Mode::Custom => i != 1,
                };
                let a = if lit {
                    t.accent
                } else {
                    t.line
                };
                let flash = motion::sweep(b.ui.ctx())
                    .map_or(0., |v| (1. - (v * 5. - i as f32 - 1.).abs()).max(0.));
                if flash > 0. {
                    glow(b, dx - dir * 8., y - 3., 12., 34., t.accent, 0.52 * flash);
                }
                b.line(
                    (dx, y - 24.),
                    (dx - dir * 16., y + 18.),
                    3.4 + 1.5 * flash,
                    a,
                );
            }
            b.line(
                (x + dir * (w - 13.), y + 31.),
                (x + dir * 13., y + 31.),
                1.2,
                t.accent,
            );
        }
        b.p.add(Shape::line(
            pts.map(|(dx, dy)| b.pos(x + dx, y + dy)).to_vec(),
            Stroke::new(b.s, t.accent.gamma_multiply(0.45)),
        ));
        // Only this dial has a fixed English legend. Preset controls remain localized.
        let mut font = FontId::new(24. * b.s, FontFamily::Name("gauge".into()));
        let label = b.p.layout_no_wrap(self.name().into(), font.clone(), t.fg);
        font.size *= ((2. * w - 3.) * b.s / label.size().x).min(1.);
        b.centered(b.pos(x, y), self.name(), font, t.fg);
    }
}

fn glow(b: &Board, x: f32, y: f32, rx: f32, ry: f32, c: C, strength: f32) {
    let mut mesh = Mesh::default();
    mesh.colored_vertex(b.pos(x, y), c.gamma_multiply(strength));
    for i in 0..=48 {
        let a = std::f32::consts::TAU * i as f32 / 48.;
        mesh.colored_vertex(
            b.pos(x + rx * a.cos(), y + ry * a.sin()),
            Color32::TRANSPARENT,
        );
        if i > 0 {
            mesh.add_triangle(0, i, i + 1);
        }
    }
    b.p.add(Shape::mesh(mesh));
}

fn centered_text(b: &Board, x: f32, y: f32, txt: &str, size: f32, width: f32, color: C) {
    b.center_fit_raw(
        b.r(x - width * 0.5, y - size, width, size * 2.),
        txt,
        size,
        true,
        color,
    );
}

fn number(b: &Board, x: f32, y: f32, r: &Reading, size: f32, width: f32) {
    let value = r.formatted();
    let suffix = if r.value.is_some() {
        r.unit.as_str()
    } else {
        ""
    };
    let layout = |v: &str, sz: f32, c| {
        b.p.layout_no_wrap(
            v.into(),
            FontId::new(
                sz * b.s,
                FontFamily::Name(if v == suffix { "strong" } else { "gauge" }.into()),
            ),
            c,
        )
    };
    let mut digits = layout(&value, size, b.t.fg);
    let small = (size * 0.48).clamp(13., 21.);
    let mut unit = layout(suffix, small, b.t.muted);
    let gap = if suffix.is_empty() { 0. } else { 3. * b.s };
    let scale = (width * b.s - gap) / (digits.size().x + unit.size().x).max(1.);
    if scale < 1. {
        digits = layout(&value, size * scale, b.t.fg);
        unit = layout(suffix, small * scale, b.t.muted);
    }
    let v = ink(&digits);
    let u = ink(&unit);
    let span = if suffix.is_empty() {
        v.width()
    } else {
        v.width() + gap + u.width()
    };
    let start = b.pos(x, y) - vec2(span / 2., 0.);
    if !suffix.is_empty() {
        b.p.galley(
            start + vec2(v.width() + gap, v.height() / 2.) - u.left_bottom().to_vec2(),
            unit,
            b.t.muted,
        );
    }
    b.p.galley(start - v.left_center().to_vec2(), digits, b.t.fg);
}

struct Dial {
    x: f32,
    y: f32,
    radius: f32,
}
impl Dial {
    fn at(&self, f: f32, d: f32) -> (f32, f32) {
        let a = (f - 0.5) * 4.36;
        (self.x + d * a.sin(), self.y - d * a.cos())
    }
    fn arc(&self, b: &Board, start: f32, end: f32, d: f32, w: f32, c: C) {
        let count = ((end - start) * d * 1.4).ceil() as i32;
        if count <= 0 {
            return;
        }
        let pts = (0..=count)
            .map(|i| {
                let (x, y) = self.at(start + (end - start) * i as f32 / count as f32, d);
                b.pos(x, y)
            })
            .collect();
        b.p.add(Shape::line(pts, Stroke::new(b.s * w, c)));
    }
    fn ring(&self, b: &Board, reading: Option<&Reading>) {
        let t = b.t;
        let r = self.radius;
        let frac = motion::needle(b.ui.ctx(), self.x as i32, reading);
        let s = r / 92.;
        let segments = if s > 0.8 { 30 } else { 20 };
        let lit = frac.unwrap_or(0.);
        // Only readings with a known range have a scale. Missing data is
        // visually different from a genuine, measured zero.
        if frac.is_some() {
            for i in 0..=segments * 2 {
                let f = i as f32 / (segments * 2) as f32;
                let major = i % 10 == 0;
                let color = if f <= lit {
                    t.accent
                } else {
                    t.muted.gamma_multiply(0.65)
                };
                b.line(
                    self.at(f, r - 10. * s),
                    self.at(f, r - if major { 17. * s } else { 13. * s }),
                    if major { 1.45 } else { 0.8 },
                    color,
                );
            }
        }
        self.arc(b, 0., 1., r + 9. * s, 0.8, t.line);
        if let Some(phase) = motion::sweep(b.ui.ctx()) {
            let head = phase * 1.35;
            for k in 0..14 {
                let end = head - k as f32 * 0.025;
                self.arc(
                    b,
                    (end - 0.025).max(0.),
                    end.min(1.),
                    r + 9. * s,
                    2. * s,
                    t.accent.gamma_multiply(1. - k as f32 / 14.),
                );
            }
        }
        if lit > 0. {
            self.arc(b, 0., lit, r, 18. * s, t.accent.gamma_multiply(0.09));
            self.arc(b, 0., lit, r, 12. * s, t.accent.gamma_multiply(0.17));
        }
        for i in 0..segments {
            let start = (i as f32 + 0.07) / segments as f32;
            let end = (i as f32 + 0.93) / segments as f32;
            self.arc(b, start, end, r, 7. * s, t.line);
            if start >= lit {
                continue;
            }
            self.arc(
                b,
                start,
                end.min(lit),
                r,
                7. * s,
                t.accent.gamma_multiply(0.47 + 0.53 * start / lit.max(0.01)),
            );
        }
        if frac.is_some() {
            let (x, y) = self.at(lit, r);
            glow(b, x, y, 22. * s, 22. * s, t.accent, 0.67);
            let arrow = [
                (0., -23.),
                (-0.014, -8.),
                (-0.005, -9.),
                (0., 13.),
                (0.005, -9.),
                (0.014, -8.),
            ];
            let p = arrow.map(|(f, d)| {
                let (x, y) = self.at(lit + f, r + d * s);
                b.pos(x, y)
            });
            for ids in [[0, 1, 5], [2, 3, 4]] {
                b.p.add(Shape::convex_polygon(
                    ids.map(|i| p[i]).to_vec(),
                    t.fg,
                    Stroke::NONE,
                ));
            }
            b.line(
                self.at(lit, r - 12. * s),
                self.at(lit, r + 10. * s),
                1.4 * s,
                t.fg,
            );
            if r > 80. && reading.is_some_and(|v| v.max == Some(100.) && v.unit == "%") {
                for (f, title) in [
                    (0., "0"),
                    (0.25, "25"),
                    (0.5, "50"),
                    (0.75, "75"),
                    (1., "100"),
                ] {
                    let (x, y) = if f == 0. || f == 1. {
                        (self.x + (f - 0.5) * 1.47 * r, self.y + r * 0.719)
                    } else {
                        self.at(f, r * 0.64)
                    };
                    b.center(x, y, title, 10.8, true, t.muted);
                }
            }
        }
    }

    fn draw(&self, b: &Board, item: Option<&Reading>, catalog: &Catalog, trends: bool) {
        let Self { x, y, radius: r } = *self;
        let b = &b.uniform_at(x, y);
        let small = r < 80.;
        let t = b.t;
        glow(b, x, y, r * 1.2, r * 1.2, t.accent, 0.08);
        self.ring(b, item);
        let title = item.map_or_else(
            || crate::i18n::tr("未接入"),
            |v| crate::i18n::metric(&v.id, &v.title),
        );
        centered_text(
            b,
            x,
            y - r * 0.31,
            title,
            if small { 15. } else { 20. },
            if small { r * 1.18 } else { r * 0.88 },
            t.accent,
        );
        if let Some(v) = item {
            number(b, x, y + r * 0.12, v, r * 0.53, r * 1.30);
            if (trends || v.max.is_none())
                && let Some(h) = catalog.history.get(&v.id)
            {
                let series = crate::panel_data::normalized(v, h);
                b.area(
                    b.r(x - r * 0.53, y + r * 0.425, r * 1.06, r * 0.22),
                    &series,
                    t.accent,
                );
            }
        } else {
            b.center(x, y + 9., "—", r * 0.45, true, t.muted);
        }
    }
}

pub fn dashboard(b: &Board, slots: &Slots, catalog: &Catalog, trends: bool) {
    let meters = slots[3..]
        .iter()
        .filter(|s| !s.is_empty())
        .collect::<Vec<_>>();
    let aux = slots[..3]
        .iter()
        .filter(|s| !s.is_empty())
        .collect::<Vec<_>>();
    let count = meters.len();
    // The middle instrument sits below the profile indicator. Collapsing a
    // hidden position never substitutes another sensor or changes saved ids.
    let n = aux.len();
    for (i, key) in meters.iter().enumerate() {
        let (x, y, radius) = match (count, i) {
            (1, _) if n == 0 => (320., 207., 103.),
            (1, _) => (172., 178., 100.),
            (2, k) => (155. + 310. * k as f32, 161., 91.),
            (_, 2) => (320., 176., 63.),
            (_, k) => (124. + 392. * k as f32, 158., 91.),
        };
        Dial { x, y, radius }.draw(b, catalog.find(key), catalog, trends);
    }
    for (i, key) in aux.iter().enumerate() {
        let col = i as f32 - (n as f32 - 1.) * 0.5;
        let (x, y) = match count {
            0 => (320. + col * 196., 182.),
            1 => (459., 184. + col * 70.),
            _ => (320. + col * if n == 2 { 310. } else { 196. }, 262.),
        };
        if let Some(v) = catalog.find(key) {
            let title = match key.as_str() {
                "cpu.temperature.package" => "CPU 温度",
                "cpu.power.package" => "CPU 功率",
                _ => &v.title,
            };
            centered_text(
                b,
                x,
                y - 17.,
                crate::i18n::metric(key, title),
                15.,
                169.,
                b.t.muted,
            );
            number(b, x, y + 11., v, 27., 173.);
        } else {
            b.center(x, y - 17., "未接入", 15., false, b.t.muted);
            b.center(x, y + 11., "—", 24., true, b.t.fg);
        }
    }
}
pub fn side(b: &Board, signal: Signal, catalog: &Catalog, slots: &Slots) {
    signal.plate(b, 120., 102.);
    let display = slots[3..]
        .iter()
        .chain(&slots[..3])
        .find(|key| !key.is_empty());
    if let Some(key) = display {
        Dial {
            x: 120.,
            y: 222.,
            radius: 70.,
        }
        .draw(b, catalog.find(key), catalog, false);
    }
    b.line((240., 64.), (240., 281.), 0.8, b.t.line);
}

pub fn nav(b: &Board, i: usize, title: &str, active: bool) -> bool {
    let t = b.t;
    let x = 80. + 160. * i as f32;
    let hit = b.hit(&format!("circuit-tab-{i}"), b.r(x - 79., 296., 158., 64.));
    let c = if active {
        t.accent
    } else if hit.hovered() {
        t.fg
    } else {
        t.muted
    };
    if active || hit.hovered() {
        let p = [(-78., 298.), (78., 298.), (61., 356.), (-61., 356.)];
        b.p.add(Shape::convex_polygon(
            p.map(|(dx, y)| b.pos(x + dx, y)).to_vec(),
            t.subtle,
            Stroke::NONE,
        ));
        b.line((x - 60., 298.), (x + 60., 298.), 2.2, c);
        glow(b, x, 304., 75., 27., c, 0.24);
    }
    if i == 1 {
        let center = b.pos(x - 36., 327.);
        let rotate = if hit.hovered() || active {
            let spin =
                b.ui.ctx()
                    .animate_bool_with_time(Id::new("fan-enter"), true, 0.55);
            spin * std::f32::consts::PI
        } else {
            b.ui.ctx()
                .animate_bool_with_time(Id::new("fan-enter"), false, 0.08);
            0.
        };
        for blade in 0..5 {
            let a = rotate + blade as f32 * std::f32::consts::TAU / 5.;
            let points = [
                (-1.6, -3.1),
                (-2.0, -6.4),
                (-1.3, -9.6),
                (1.2, -10.),
                (4.2, -9.2),
                (5.8, -8.),
                (1.2, -3.1),
            ];
            let p = points.map(|(u, v)| {
                center + vec2(u * a.cos() - v * a.sin(), u * a.sin() + v * a.cos()) * b.s
            });
            b.p.add(Shape::convex_polygon(p.to_vec(), c, Stroke::NONE));
        }
        b.dot(x - 36., 327., 2.2, c);
    } else {
        b.icon(
            x - 36.,
            327.,
            match i {
                0 => '\u{e80f}',
                2 => '\u{e945}',
                _ => '\u{e712}',
            },
            20.,
            c,
        );
    }
    b.center_fit(b.r(x - 9., 309., 74., 36.), title, 18., true, c);
    hit.clicked()
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn dial_alone_uses_one_english_legend_in_every_locale() {
        let context = Context::default();
        crate::draw::fonts(&context);
        for (tag, _) in crate::i18n::LANGUAGES {
            crate::i18n::select(tag);
            for (tier, windows, expected) in [
                (Some("silent"), -1, "QUIET"),
                (Some("balanced"), -1, "BALANCED"),
                (Some("performance"), -1, "PERFORMANCE"),
                (Some("custom"), EffectivePowerModeBalanced, "CUSTOM"),
                (None, -1, "STANDBY"),
                (None, EffectivePowerModeBatterySaver, "QUIET"),
                (None, EffectivePowerModeBalanced, "BALANCED"),
                (None, EffectivePowerModeGameMode, "PERFORMANCE"),
            ] {
                let signal = Signal::resolve(tier, windows);
                let out = context.run(
                    RawInput {
                        screen_rect: Some(Rect::from_min_size(Pos2::ZERO, vec2(1920., 1080.))),
                        ..Default::default()
                    },
                    |ctx| {
                        CentralPanel::default().frame(Frame::NONE).show(ctx, |ui| {
                            let b = Board::new(ui, signal.palette(ctx), 640., 360.);
                            signal.plate(&b, 320., 47.);
                        });
                    },
                );
                let labels = out
                    .shapes
                    .iter()
                    .filter_map(|s| match &s.shape {
                        Shape::Text(t) => Some(t),
                        _ => None,
                    })
                    .collect::<Vec<_>>();
                assert_eq!(labels.len(), 1);
                let label = labels[0];
                assert_eq!(label.galley.job.text, expected);
                let ink = crate::draw::ink(&label.galley).translate(label.pos.to_vec2());
                assert!((ink.center() - pos2(960., 141.)).length() < 1.);
                assert!(ink.width() <= 420.);
            }
            if tag == "zh-Hans" {
                assert_eq!(crate::i18n::tr("平衡"), "平衡");
            }
        }
        crate::i18n::select("zh-Hans");
    }

    #[test]
    fn real_tier_wins_and_unavailable_sources_are_not_balanced() {
        for (tier, mode) in [
            ("silent", Mode::Quiet),
            ("balanced", Mode::Balanced),
            ("performance", Mode::Performance),
            ("custom", Mode::Custom),
        ] {
            assert_eq!(
                Signal::resolve(Some(tier), EffectivePowerModeBatterySaver).mode,
                mode
            );
        }
        assert_eq!(
            Signal::resolve(None, EffectivePowerModeBetterBattery).mode,
            Mode::Quiet
        );
        assert_eq!(
            Signal::resolve(Some(""), EffectivePowerModeBalanced).mode,
            Mode::Balanced
        );
        assert_eq!(
            Signal::resolve(Some("custom"), EffectivePowerModeMaxPerformance).mode,
            Mode::Custom
        );
        assert_eq!(Signal::resolve(None, -1).mode, Mode::Idle);
    }
}

use super::*;
use windows_sys::Win32::{
    Foundation::RECT,
    Graphics::Gdi::{EnumDisplayMonitors, GetMonitorInfoW, HDC, HMONITOR, MONITORINFO},
};

#[derive(Default, PartialEq, Eq, Debug, Clone, Copy)]
struct Screen {
    x: i32,
    y: i32,
    width: i32,
    height: i32,
    primary: bool,
}
#[derive(Clone, Copy, serde::Deserialize)]
#[serde(rename_all = "PascalCase")]
pub(super) struct Layout {
    pub revision: i32,
    x: i32,
    y: i32,
    width: i32,
    height: i32,
}
impl Layout {
    fn matches(&self, s: &Screen) -> bool {
        !s.primary && (s.x, s.y, s.width, s.height) == (self.x, self.y, self.width, self.height)
    }
}

struct Grab {
    start: Pos2,
    initial: Screen,
    scale: f32,
    direction: f32,
}

#[derive(Default)]
pub(super) struct Displays {
    revision: Option<i32>,
    draft: Option<Screen>,
    grab: Option<Grab>,
    screens: Vec<Screen>,
    index: usize,
    last: Option<Instant>,
}

impl Displays {
    pub(super) fn clear_edit(&mut self) {
        self.grab = None;
        self.draft = None;
    }
    // Work in physical pixels throughout. The preview may rescale after crossing
    // an edge, so keep the press-time scale until the pointer is released.
    fn snap(&self, panel: usize, x: i32, y: i32, threshold: i32) -> Option<Screen> {
        let p = self.screens[panel];
        let others = || {
            self.screens
                .iter()
                .enumerate()
                .filter(|(i, _)| *i != panel)
                .map(|(_, s)| *s)
        };
        let aligned = |v: i32, start: i32, size: i32, len: i32| {
            let end = start + size - len;
            let nearest = [start, end, (start + end) / 2]
                .into_iter()
                .min_by_key(|a| a.abs_diff(v))
                .unwrap();
            if nearest.abs_diff(v) <= threshold as u32 {
                nearest
            } else {
                v.clamp(start - len + 1, start + size - 1)
            }
        };
        others()
            .flat_map(|s| {
                let sx = aligned(x, s.x, s.width, p.width);
                let sy = aligned(y, s.y, s.height, p.height);
                [
                    (s.x - p.width, sy),
                    (s.x + s.width, sy),
                    (sx, s.y - p.height),
                    (sx, s.y + s.height),
                ]
            })
            .filter(|&(a, b)| {
                (-32768..=32767).contains(&a)
                    && (-32768..=32767).contains(&b)
                    && !others().any(|s| {
                        a < s.x + s.width
                            && a + p.width > s.x
                            && b < s.y + s.height
                            && b + p.height > s.y
                    })
            })
            .min_by_key(|&(a, b)| {
                (i64::from(x) - i64::from(a)).pow(2) + (i64::from(y) - i64::from(b)).pow(2)
            })
            .map(|(x, y)| Screen { x, y, ..p })
    }

    fn interact(&mut self, b: &Board, area: Rect, panel: usize) {
        let rects = self.preview_rects(area, Some(panel));
        let initial = self.draft.unwrap_or(self.screens[panel]);
        for (i, r) in rects.into_iter().enumerate() {
            let movable = i == panel || self.screens.len() == 2;
            let response = b.ui.interact(
                r.shrink(2. * b.s),
                Id::new(("layout", i)),
                if movable {
                    Sense::click_and_drag()
                } else {
                    Sense::click()
                },
            );
            if response.clicked() {
                self.index = i;
            }
            if !movable {
                continue;
            }
            let hit = response.on_hover_cursor(CursorIcon::Grab);
            if hit.drag_started()
                && let Some(start) = b.ui.input(|i| i.pointer.press_origin())
            {
                self.index = panel;
                self.grab = Some(Grab {
                    start,
                    initial,
                    scale: r.width() / self.screens[i].width as f32,
                    direction: if i == panel { 1. } else { -1. },
                });
            }
            if (hit.dragged() || hit.drag_stopped())
                && let (Some(g), Some(pos)) = (&self.grab, hit.interact_pointer_pos())
            {
                let d = (pos - g.start) * g.direction / g.scale;
                let v = |x: i32, d: f32| (x as f32 + d).round().clamp(-32768., 32767.) as i32;
                self.draft = self
                    .snap(
                        panel,
                        v(g.initial.x, d.x),
                        v(g.initial.y, d.y),
                        (8. * b.s / g.scale) as i32,
                    )
                    .filter(|s| *s != self.screens[panel]);
                b.ui.ctx().set_cursor_icon(CursorIcon::Grabbing);
            }
        }
        if !b.ui.input(|i| i.pointer.any_down()) {
            self.grab = None;
        }
        if b.ui.input(|i| i.key_pressed(Key::Escape)) {
            self.clear_edit();
        }
    }
    fn refresh(&mut self) {
        if self
            .last
            .is_some_and(|at| at.elapsed() < Duration::from_secs(2))
        {
            return;
        }
        self.last = Some(Instant::now());
        let mut screens = Vec::<Screen>::new();
        unsafe extern "system" fn collect(
            handle: HMONITOR,
            _: HDC,
            _: *mut RECT,
            data: isize,
        ) -> i32 {
            let mut info = MONITORINFO {
                cbSize: std::mem::size_of::<MONITORINFO>() as u32,
                ..Default::default()
            };
            // The callback is synchronous. Only collect geometry; no monitor handles are retained.
            if unsafe { GetMonitorInfoW(handle, &mut info) } == 0 {
                return 0;
            }
            let r = info.rcMonitor;
            let width = r.right.saturating_sub(r.left);
            let height = r.bottom.saturating_sub(r.top);
            if width > 0 && height > 0 {
                let items = unsafe { &mut *(data as *mut Vec<Screen>) };
                items.push(Screen {
                    x: r.left,
                    y: r.top,
                    width,
                    height,
                    primary: info.dwFlags & 1 != 0,
                });
            }
            1
        }
        if unsafe {
            EnumDisplayMonitors(
                std::ptr::null_mut(),
                std::ptr::null(),
                Some(collect),
                (&mut screens as *mut Vec<Screen>) as isize,
            )
        } == 0
        {
            screens.clear();
        }
        screens.sort_by_key(|s| (!s.primary, s.x, s.y));
        if screens != self.screens {
            self.index = 0;
            self.screens = screens;
            self.clear_edit();
        }
    }

    #[cfg(test)]
    fn rects(&self, area: Rect) -> Vec<Rect> {
        self.preview_rects(area, None)
    }
    fn preview_rects(&self, area: Rect, panel: Option<usize>) -> Vec<Rect> {
        let bounds = self.screens.iter().enumerate().map(|(i, s)| {
            let s = if panel == Some(i) {
                self.draft.as_ref().unwrap_or(s)
            } else {
                s
            };
            Rect::from_min_size(
                pos2(s.x as f32, s.y as f32),
                vec2(s.width as f32, s.height as f32),
            )
        });
        let full = bounds.clone().fold(Rect::NOTHING, |a, r| a.union(r));
        if !full.is_positive() || !area.is_positive() {
            return Vec::new();
        }
        let scale = (area.width() / full.width()).min(area.height() / full.height());
        bounds
            .map(|r| {
                Rect::from_center_size(
                    area.center() + (r.center() - full.center()) * scale,
                    r.size() * scale,
                )
            })
            .collect()
    }
}

impl Desktop {
    fn link(&mut self, op: &str) {
        if op == "profiles" && self.hosted {
            self.picker.reset();
            self.picking = true;
        } else {
            self.route(op);
        }
    }

    pub(super) fn display_page(&mut self, b: &Board) {
        self.displays.refresh();
        let t = b.t;
        b.panel(b.r(251., 91., 996., 416.));
        let title_w = b.text_width("桌面布局", 23., true).ceil().clamp(110., 398.);
        b.fit(b.r(280., 115., title_w, 44.), "桌面布局", 23., true, t.fg);
        let n = self.displays.screens.len();
        let layout = self
            .frame
            .console
            .as_ref()
            .and_then(|c| c.layout)
            .filter(|_| self.live_pipe() && self.frame.touch_mapping());
        let panel = layout
            .and_then(|l| self.displays.screens.iter().position(|s| l.matches(s)))
            .filter(|_| n > 1);
        let revision = layout.map(|l| l.revision);
        if self.displays.revision != revision || panel.is_none() {
            self.displays.clear_edit();
            self.displays.revision = revision;
            if let Some(i) = panel {
                self.displays.index = i;
            }
        }
        if n > 0 {
            let count_x = 280. + title_w + 24.;
            b.fit_raw(
                b.r(count_x, 116., 1010. - count_x, 44.),
                &i18n::phrase("{} 个活动显示区域", &[&n.to_string()]),
                15.,
                false,
                t.muted,
            );
        }
        if b.act(
            "display-settings",
            b.r(1034., 115., 184., 46.),
            "显示设置",
            true,
        ) {
            self.route("display");
        }
        let area = b.r(279., 184., 591., 295.);
        b.rect(area, 12., t.bg);
        for i in 0..29 {
            for j in 0..14 {
                b.dot(294. + 20. * i as f32, 201. + 20. * j as f32, 1.1, t.line);
            }
        }
        if n == 0 {
            b.center(574., 332., "暂时无法读取显示器布局", 16., false, t.muted);
            b.fit(
                b.r(903., 247., 313., 34.),
                "未获取到显示信息",
                18.,
                true,
                t.fg,
            );
            b.fit(
                b.r(903., 294., 313., 34.),
                "稍后会自动重试。",
                15.,
                false,
                t.muted,
            );
        } else {
            let bounds = area.shrink(27. * b.s);
            if let Some(i) = panel {
                self.displays.interact(b, bounds, i);
            }
            for (i, r) in self
                .displays
                .preview_rects(bounds, panel)
                .into_iter()
                .enumerate()
            {
                let r = r.shrink((3. * b.s).min(r.width().min(r.height()) * 0.06));
                let hovered = if panel.is_none() {
                    let hit = b.hit(&format!("monitor-{i}"), r);
                    if hit.clicked() {
                        self.displays.index = i;
                    }
                    hit.hovered()
                } else {
                    b.ui.rect_contains_pointer(r)
                };
                let active = self.displays.index == i;
                let line = if active {
                    t.accent
                } else if hovered {
                    t.blue
                } else {
                    t.muted
                };
                b.rect(r, 9., if active { t.subtle } else { t.panel });
                b.stroke(r, 9., line);
                let size = (33. * b.s).min(0.45 * r.width().min(r.height()));
                if size > 5. {
                    b.centered(
                        r.center(),
                        format!("{}", i + 1),
                        FontId::proportional(size),
                        line,
                    );
                }
                if panel == Some(i) && r.height() > 60. * b.s && r.width() > 75. * b.s {
                    b.center_fit(
                        Rect::from_center_size(
                            r.center_bottom() - vec2(0., 14. * b.s),
                            vec2(r.width() - 8. * b.s, 22. * b.s),
                        ),
                        "内置屏",
                        13.,
                        false,
                        line,
                    );
                } else if self.displays.screens[i].primary
                    && r.width() > 107. * b.s
                    && r.height() > 105. * b.s
                {
                    b.centered(
                        r.center_bottom() - vec2(0., 21. * b.s),
                        "主显示器",
                        FontId::proportional(14. * b.s),
                        line,
                    );
                }
            }
            let s = if panel == Some(self.displays.index) {
                self.displays
                    .draft
                    .unwrap_or(self.displays.screens[self.displays.index])
            } else {
                self.displays.screens[self.displays.index]
            };
            b.text(
                902.,
                209.,
                &i18n::phrase("显示区域  {}", &[&(self.displays.index + 1).to_string()]),
                20.,
                true,
                t.fg,
            );
            b.text(
                902.,
                248.,
                if panel == Some(self.displays.index) {
                    "内置屏"
                } else if s.primary {
                    "主显示器"
                } else {
                    "扩展区域"
                },
                15.,
                true,
                t.accent,
            );
            b.line((902., 277.), (1216., 277.), 1., t.line);
            for (i, (label, value)) in [
                ("分辨率", format!("{} × {}", s.width, s.height)),
                (
                    "排列方向",
                    match s.width.cmp(&s.height) {
                        std::cmp::Ordering::Less => "纵向",
                        std::cmp::Ordering::Greater => "横向",
                        _ => "方形",
                    }
                    .to_owned(),
                ),
                ("桌面坐标", format!("{} , {}", s.x, s.y)),
            ]
            .into_iter()
            .enumerate()
            {
                let y = 313. + i as f32 * 53.;
                b.fit(b.r(902., y - 17., 108., 34.), label, 16., false, t.muted);
                b.fit(b.r(1019., y - 17., 194., 34.), &value, 17., true, t.fg);
            }
            if let (Some(d), Some(c)) = (self.displays.draft, self.frame.console.as_ref()) {
                if b.act("layout-reset", b.r(902., 442., 146., 42.), "重置", false) {
                    self.displays.clear_edit();
                }
                if b.act("layout-apply", b.r(1062., 442., 154., 42.), "应用", true) {
                    self.tools.apply_layout(c, d.x, d.y);
                    self.displays.clear_edit();
                }
            } else {
                b.fit(
                    b.r(902., 447., 314., 34.),
                    if panel.is_some() && n > 2 {
                        "拖动内置屏，确认后记住此布局"
                    } else if panel.is_some() {
                        "拖动屏幕调整位置"
                    } else if n > 1 {
                        "选择左侧屏幕查看详情"
                    } else {
                        "布局随 Windows 自动更新"
                    },
                    14.,
                    false,
                    t.muted,
                );
            }
        }
        let panel = self.frame.panel_window();
        let usb = self
            .frame
            .device
            .as_ref()
            .filter(|d| d.usb_panel && !d.panel)
            .map(|d| d.usb_status.clone());
        let links = [
            (
                if panel {
                    "G-FLIP 小窗"
                } else {
                    "紧凑小窗"
                },
                if panel {
                    "5 英寸触控面板"
                } else {
                    "轻点悬浮球展开"
                },
                '\u{e8a7}',
                "compact",
                t.accent,
            ),
            if let Some(status) = usb.as_deref() {
                ("USB 小屏", status, '\u{e7f4}', "usb-panel", t.violet)
            } else {
                (
                    "触控映射",
                    "默认绑定至内置屏",
                    '\u{e815}',
                    "touch",
                    t.violet,
                )
            },
            if let Some((label, cmd)) = self.frame.panel_action() {
                (
                    label,
                    if cmd == "panel-off" {
                        "保留外接显示器"
                    } else {
                        "恢复扩展显示"
                    },
                    '\u{e7f4}',
                    cmd,
                    t.blue,
                )
            } else if self.frame.touch_mapping() {
                (
                    "小屏与窗口",
                    "开关小屏与迁移窗口",
                    '\u{e7f4}',
                    "panel",
                    t.blue,
                )
            } else {
                ("设备档案", "查看或更改机型", '\u{e770}', "profiles", t.blue)
            },
        ];
        let mapping = self.frame.touch_mapping();
        let width = if mapping || usb.is_some() { 320. } else { 489. };
        for (i, (name, desc, glyph, key, c)) in links
            .into_iter()
            .filter(|v| v.3 != "touch" || mapping)
            .enumerate()
        {
            let x = 251. + i as f32 * (width + 18.);
            let r = b.r(x, 528., width, 240.);
            let hit = b.hit(&format!("display-card-{key}"), r);
            b.panel(r);
            if hit.hovered() {
                b.stroke(r, 16., c);
            }
            b.icon(x + 46., 579., glyph, 28., c);
            b.icon(
                x + width - 46.,
                579.,
                '\u{e72a}',
                19.,
                if hit.hovered() { c } else { t.muted },
            );
            b.fit(b.r(x + 30., 639., width - 60., 40.), name, 21., true, t.fg);
            b.fit(
                b.r(x + 30., 694., width - 60., 36.),
                desc,
                16.,
                false,
                t.muted,
            );
            if hit.clicked() {
                self.link(key);
            }
        }
    }

    fn choice(b: &Board, rect: Rect, command: &str, label: &str, active: bool) -> Response {
        let t = b.t;
        let hit = b.hit(command, rect);
        b.rect(rect, 9., if active { t.accent } else { t.bg });
        if hit.hovered() && !active {
            b.stroke(rect, 9., t.accent);
        }
        b.center_fit(
            rect.shrink(5. * b.s),
            label,
            15.,
            active,
            if active { t.bg } else { t.fg },
        );
        hit
    }

    fn window_preferences(&self, b: &Board, capsule: bool) {
        let t = b.t;
        let panel = self.frame.panel();
        b.panel(b.r(251., 379., 996., 126.));
        if panel && capsule {
            b.line((279., 440.), (1219., 440.), 1., t.line);
        }
        if panel {
            let mid = if capsule { 410. } else { 442. };
            b.fit(b.r(279., mid - 15., 282., 30.), "小窗样式", 19., true, t.fg);
            for (x, cmd, label, active) in [
                (586., "compact-panel", "小屏看板", self.frame.panel_window()),
                (
                    908.,
                    "compact-capsule",
                    "悬浮胶囊",
                    self.frame.prefer_capsule,
                ),
            ] {
                let hit = Self::choice(b, b.r(x, mid - 21., 311., 42.), cmd, label, active);
                if hit.clicked() && (!active || self.frame.style_unsaved) {
                    send(cmd);
                }
            }
        }
        if !capsule {
            return;
        }
        let mid = if panel { 472. } else { 442. };
        b.fit(
            b.r(279., mid - 25., 286., 25.),
            "应用全屏时的悬浮小窗",
            18.,
            true,
            t.fg,
        );
        b.fit(
            b.r(279., mid + 3., 286., 21.),
            "鼠标穿透，退出全屏后可操作",
            14.,
            false,
            t.muted,
        );
        for (i, (key, label, command)) in [
            ("hide", "自动隐藏", "capsule-hide"),
            ("edge", "保留边缘入口", "capsule-edge"),
            ("top", "保持置顶", "capsule-top"),
        ]
        .into_iter()
        .enumerate()
        {
            let rect = b.r(586. + 215. * i as f32, mid - 21., 203., 42.);
            let active = key == capsule::policy(&self.frame.capsule_fullscreen);
            let hit = Self::choice(b, rect, command, label, active);
            if hit.clicked() && (!active || self.frame.capsule_unsaved) {
                send(command);
            }
        }
    }

    pub(super) fn settings_page(&mut self, b: &Board) {
        let t = b.t;
        if self.language_open {
            self.languages(b);
            return;
        }
        b.panel(b.r(251., 91., 996., 110.));
        b.rect(b.r(279., 116., 60., 60.), 14., t.subtle);
        b.icon(309., 146., '\u{e770}', 29., t.accent);
        let name = self
            .frame
            .profile_name(if self.frame.selected == "auto" {
                &self.frame.detected
            } else {
                &self.frame.selected
            })
            .unwrap_or_else(|| i18n::tr("本机设备"));
        let width = b.text_width(name, 24., true).min(460.);
        b.fit_raw(b.r(359., 111., width, 36.), name, 24., true, t.fg);
        b.fit(
            b.r(375. + width, 113., 180., 32.),
            "当前设备",
            15.,
            false,
            t.accent,
        );
        b.fit_raw(
            b.r(359., 150., 645., 30.),
            &self.live.cpu_name,
            16.,
            false,
            t.muted,
        );
        if b.act(
            "settings-picker",
            b.r(1036., 122., 183., 48.),
            "选择机型",
            true,
        ) {
            self.link("profiles");
        }

        let capsule = !self.frame.panel_window() && (self.hosted || cfg!(feature = "preview"));
        let window = self.frame.panel() || capsule;
        if window {
            self.window_preferences(b, capsule);
        }
        let height = if window { 146. } else { 288. };
        let mid = 217. + height / 2.;
        b.panel(b.r(251., 217., 996., height));
        b.fit(b.r(279., mid - 32., 286., 30.), "外观", 20., true, t.fg);
        let unsaved = self.frame.theme_unsaved
            || (capsule && self.frame.capsule_unsaved)
            || (self.frame.panel() && self.frame.style_unsaved);
        let hint = if unsaved {
            "偏好未能写入，仅本次生效"
        } else if !self.hosted {
            "独立监控仅本次生效"
        } else if self.frame.panel_window() {
            "桌面与四季小窗同步"
        } else {
            "桌面与悬浮球同步"
        };
        b.fit(
            b.r(279., mid + 6., 286., 26.),
            hint,
            14.,
            false,
            if unsaved { t.accent } else { t.muted },
        );
        let theme = if self.hosted {
            self.frame.theme.as_str()
        } else if self.light {
            "Light"
        } else {
            "Dark"
        };
        for (i, (option, label, cmd)) in [
            ("System", "跟随系统", "system"),
            ("Dark", "深色", "dark"),
            ("Light", "浅色", "light"),
        ]
        .into_iter()
        .enumerate()
        {
            let x = 586. + i as f32 * 215.;
            let r = b.r(x, mid - 55., 203., 110.);
            let active = theme == option;
            let can_use = self.hosted || i != 0;
            let hit = b.hit(&format!("theme-{i}"), r);
            b.rect(r, 11., if active { t.subtle } else { t.bg });
            b.stroke(
                r,
                11.,
                if active || hit.hovered() && can_use {
                    t.accent
                } else {
                    t.line
                },
            );
            let mut preview =
                b.section(b.ui, b.pos(x + 101.5, mid - 12.) - vec2(36., 29.625) * b.s);
            preview.layout = Vec2::splat(b.s * 0.75);
            for part in 0..2 {
                let light = match i {
                    0 => part == 1,
                    1 => false,
                    _ => true,
                };
                let sample = palette(light);
                let clip = preview.r(part as f32 * 48., 0., 48., 79.);
                let paint = b.p.with_clip_rect(clip);
                paint.rect_filled(preview.r(0., 0., 96., 79.), 7. * b.s, sample.bg);
                paint.rect_filled(preview.r(7., 7., 18., 65.), 4. * b.s, sample.panel);
                paint.rect_filled(preview.r(31., 7., 58., 24.), 4. * b.s, sample.subtle);
                paint.rect_filled(preview.r(37., 16., 27., 5.), 1. * b.s, sample.accent);
                paint.rect_filled(preview.r(31., 37., 26., 35.), 4. * b.s, sample.panel);
                paint.rect_filled(preview.r(63., 37., 26., 35.), 4. * b.s, sample.panel);
            }
            b.stroke(preview.r(0., 0., 96., 79.), 7., t.line);
            b.center_fit(
                b.r(x + 9., mid + 20., 185., 26.),
                label,
                16.,
                true,
                if !can_use {
                    t.muted
                } else if active {
                    t.accent
                } else {
                    t.fg
                },
            );
            if active {
                b.icon(x + 181., mid - 34., '\u{e73e}', 16., t.accent);
            }
            if hit.clicked() && can_use && (!active || self.frame.theme_unsaved) {
                if self.hosted {
                    send(cmd);
                } else {
                    self.light = i == 2;
                }
            }
        }
        for (i, (label, sub, glyph, action)) in [
            ("显示语言", "桌面、小窗与托盘", '\u{e774}', "language"),
            (
                "启动与偏好",
                "开机启动、采样间隔与退出行为",
                '\u{e713}',
                "settings",
            ),
            (
                "账号、反馈与更新",
                "登录、提交反馈或检查更新",
                '\u{e77b}',
                "account",
            ),
            (
                "硬件与诊断",
                "查看设备档案并导出诊断报告",
                '\u{e9d9}',
                "hardware",
            ),
        ]
        .into_iter()
        .enumerate()
        {
            let x = 251. + (i % 2) as f32 * 506.;
            let y = 521. + (i / 2) as f32 * 132.;
            let rect = b.r(x, y, 490., 116.);
            let hit = b.hit(action, rect);
            b.panel(rect);
            let accent = if i % 2 == 0 { t.accent } else { t.violet };
            if hit.hovered() {
                b.stroke(rect, 16., accent);
            }
            b.rect(
                b.r(x + 28., y + 35., 46., 46.),
                12.,
                accent.gamma_multiply(0.10),
            );
            b.icon(x + 51., y + 58., glyph, 22., accent);
            let headline = if action == "language" && i18n::active().0 != "en" {
                format!("{}   /   Language", i18n::tr(label))
            } else {
                i18n::tr(label).to_owned()
            };
            b.fit(b.r(x + 92., y + 23., 339., 36.), &headline, 18., true, t.fg);
            b.fit(
                b.r(x + 92., y + 58., 339., 36.),
                if action == "language" {
                    i18n::active().1
                } else if action == "account" && !self.frame.cloud {
                    "尚未配置云服务"
                } else {
                    sub
                },
                15.,
                false,
                t.muted,
            );
            b.icon(
                x + 453.,
                y + 58.,
                '\u{e76c}',
                16.,
                if hit.hovered() { accent } else { t.muted },
            );
            if hit.clicked() {
                if action == "language" {
                    self.language_open = true;
                } else {
                    self.route(action);
                }
            }
        }
    }

    fn languages(&mut self, b: &Board) {
        let t = b.t;
        b.panel(b.r(251., 91., 996., 164.));
        b.icon(302., 147., '\u{e774}', 25., t.accent);
        b.text(339., 147., "显示语言", 26., true, t.fg);
        let (current, name) = i18n::active();
        let selected = b.r(728., 141., 281., 63.);
        b.rect(selected, 12., t.subtle);
        b.fit_raw(b.r(749., 145., 194., 55.), name, 22., true, t.accent);
        b.icon(975., 172., '\u{e73e}', 21., t.accent);
        if self.frame.language_unsaved && self.hosted && b.hit(current, selected).clicked() {
            send(&format!("locale:{current}"));
        }
        let hint = if self.frame.language_unsaved {
            "偏好未能写入，仅本次生效"
        } else if !self.hosted {
            "独立监控仅本次生效"
        } else {
            "桌面、小窗与托盘"
        };
        b.fit(
            b.r(287., 188., 420., 34.),
            hint,
            17.,
            false,
            if self.frame.language_unsaved {
                t.accent
            } else {
                t.muted
            },
        );
        if b.act("language-back", b.r(1034., 149., 183., 47.), "返回", false)
            || b.ui.input(|i| i.key_pressed(Key::Escape))
        {
            self.language_open = false;
            return;
        }
        let others = i18n::LANGUAGES
            .iter()
            .copied()
            .filter(|(tag, _)| *tag != current);
        let rows = (i18n::LANGUAGES.len() - 1).div_ceil(2) as f32;
        let stride = (768. - 276. + 18.) / rows;
        let height = stride - 18.;
        for (i, (tag, label)) in others.enumerate() {
            let x = 251. + (i % 2) as f32 * 508.;
            let y = 276. + (i / 2) as f32 * stride;
            let r = b.r(x, y, 488., height);
            let hit = b.hit(tag, r);
            b.panel(r);
            if hit.hovered() {
                b.stroke(r, 16., t.accent);
            }
            b.text(x + 34., y + height * 0.36, label, 24., true, t.fg);
            b.text(x + 35., y + height * 0.70, tag, 16., false, t.muted);
            b.icon(x + 436., y + height * 0.5, '\u{e76c}', 16., t.muted);
            if hit.clicked() {
                if self.hosted {
                    send(&format!("locale:{tag}"));
                } else {
                    i18n::select(tag);
                }
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn sidebar_and_screen_actions_dispatch_once_per_click() {
        let ctx = Context::default();
        let mut app = Desktop::new(&ctx);
        app.hosted = true;
        app.page = Page::Display;
        app.frame.device = Some(crate::metrics::DeviceInfo::default());
        app.frame.theme = "System".into();
        let draw = |a: &mut Desktop, events: Vec<egui::Event>| {
            let _ = ctx.run(
                RawInput {
                    events,
                    screen_rect: Some(Rect::from_min_size(Pos2::ZERO, vec2(1280., 800.))),
                    ..Default::default()
                },
                |ctx| {
                    CentralPanel::default()
                        .frame(egui::Frame::NONE)
                        .show(ctx, |ui| {
                            let b = Board::new(ui, palette(false), 1280., 800.);
                            a.nav(&b);
                            a.detail(&b);
                        });
                },
            );
        };
        let click = |a: &mut Desktop, x, y, expected: &[&str]| {
            SENT.with_borrow_mut(Vec::clear);
            let pos = pos2(x, y);
            draw(a, vec![egui::Event::PointerMoved(pos)]);
            for pressed in [true, false] {
                draw(
                    a,
                    vec![egui::Event::PointerButton {
                        pos,
                        button: PointerButton::Primary,
                        pressed,
                        modifiers: Modifiers::NONE,
                    }],
                );
            }
            draw(a, vec![]);
            SENT.with_borrow(|items| assert_eq!(items.as_slice(), expected, "click {x},{y}"));
        };
        draw(&mut app, vec![]);
        click(&mut app, 86., 620., &["compact"]);
        click(&mut app, 432., 618., &["compact"]);
        click(&mut app, 749., 658., &[]);
        click(&mut app, 1120., 137., &["display"]);
        click(&mut app, 1030., 647., &[]);
        assert!(app.picking);
        app.picking = false;
        let device = app.frame.device.as_mut().unwrap();
        device.usb_panel = true;
        device.usb_status = "Panel connected".into();
        click(&mut app, 749., 658., &["usb-panel"]);
        app.frame.device.as_mut().unwrap().panel = true;
        // Read-only or unconfirmed hardware must never emit a panel operation.
        click(&mut app, 1030., 647., &[]);
        assert!(app.picking);
        app.picking = false;
        app.frame.detected = "auto".into();
        app.frame.selected = "aoostaramd".into();
        click(&mut app, 749., 658., &[]);
        app.frame.detected = "gem12".into();
        click(&mut app, 749., 658., &[]);
        app.frame.detected = "aoostaramd".into();
        app.frame.device.as_mut().unwrap().touch = true;
        click(&mut app, 749., 658., &["touch"]);
        click(&mut app, 1030., 647., &["panel"]);
        app.frame.device.as_mut().unwrap().panel_on = Some(true);
        click(&mut app, 1030., 647., &["panel-off"]);
        app.frame.device.as_mut().unwrap().panel_on = Some(false);
        click(&mut app, 1030., 647., &["panel-on"]);
        app.navigate(Page::Monitor);
        app.received = Some(std::time::Instant::now());
        app.frame.online = true;
        app.frame.graphics = serde_json::from_str(
            r#"{"choice":"auto","active":"a","cards":[{"id":"a","integrated":true}]}"#,
        )
        .unwrap();
        draw(&mut app, vec![]);
        click(&mut app, 913., 601., &[]);
        assert!(!app.graphics_open);
        app.frame.graphics = serde_json::from_str(
            r#"{"choice":"auto","active":"a","cards":[{"id":"a","integrated":true},{"id":"b"}]}"#,
        )
        .unwrap();
        click(&mut app, 913., 601., &[]);
        assert!(app.graphics_open);
        click(&mut app, 1110., 224., &["gpu-source:rotate20"]);
        click(&mut app, 1120., 146., &[]);
        assert!(!app.graphics_open);
        click(&mut app, 913., 601., &[]);
        click(&mut app, 77., 219., &[]);
        assert!(!app.graphics_open);
        click(&mut app, 1102., 608., &["gpu"]);
        click(&mut app, 77., 274., &["view-close"]);
        assert!(app.page == Page::Storage);
        click(&mut app, 1102., 147., &["storage"]);
        click(&mut app, 77., 274., &["view-close"]);
        assert!(!app.tools.active());
        app.page = Page::Settings;
        draw(&mut app, vec![]);
        click(&mut app, 400., 710., &["account"]);
        click(&mut app, 901., 290., &["dark"]);
        click(&mut app, 735., 442., &[]);
        click(&mut app, 1134., 442., &["compact-capsule"]);
        app.frame.prefer_capsule = true;
        draw(&mut app, vec![]);
        assert!(!app.frame.panel_window() && app.frame.touch_mapping());
        click(&mut app, 901., 472., &["capsule-edge"]);
        click(&mut app, 735., 410., &["compact-panel"]);
        app.frame.prefer_capsule = false;
        app.frame.device.as_mut().unwrap().panel = false;
        draw(&mut app, vec![]);
        click(&mut app, 901., 442., &["capsule-edge"]);
        click(&mut app, 1123., 442., &["capsule-top"]);
        app.frame.capsule_fullscreen = "top".into();
        click(&mut app, 1123., 442., &[]);
        click(&mut app, 694., 442., &["capsule-hide"]);
        app.frame.cloud = true;
        draw(&mut app, vec![]);
        for (x, y, key) in [
            (865., 290., "dark"),
            (1060., 290., "light"),
            (400., 710., "account"),
            (928., 554., "settings"),
            (980., 712., "hardware"),
        ] {
            click(&mut app, x, y, &[key]);
        }
        click(&mut app, 410., 560., &[]);
        assert!(app.language_open);
        i18n::select("zh-Hans");
        click(&mut app, 940., 345., &["locale:en"]);
        click(&mut app, 940., 685., &["locale:es"]);
        i18n::select("es");
        click(&mut app, 410., 345., &["locale:zh-Hans"]);
        i18n::select("zh-Hans");
        click(&mut app, 1100., 172., &[]);
        assert!(!app.language_open);
        app.frame.theme = "Dark".into();
        click(&mut app, 685., 290., &["system"]);
    }

    #[test]
    fn drag_previews_locally_and_only_applies_on_click() {
        let ctx = Context::default();
        let mut app = Desktop::new(&ctx);
        app.hosted = true;
        app.page = Page::Display;
        app.received = Some(Instant::now());
        app.frame.detected = "aoostaramd".into();
        app.frame.device = Some(crate::metrics::DeviceInfo {
            panel: true,
            touch: true,
            ..Default::default()
        });
        app.frame.console = Some(
            serde_json::from_value(serde_json::json!({"layout":{
            "X":1920,"Y":0,"Width":1920,"Height":1080,"Revision":51}}))
            .unwrap(),
        );
        app.displays.last = Some(Instant::now());
        let main = Screen {
            x: 0,
            y: 0,
            width: 1920,
            height: 1080,
            primary: true,
        };
        app.displays.screens = vec![
            main,
            Screen {
                x: 1920,
                primary: false,
                ..main
            },
        ];
        let draw = |a: &mut Desktop, events| {
            let _ = ctx.run(
                RawInput {
                    events,
                    screen_rect: Some(Rect::from_min_size(Pos2::ZERO, vec2(1280., 800.))),
                    ..Default::default()
                },
                |ctx| {
                    CentralPanel::default()
                        .frame(egui::Frame::NONE)
                        .show(ctx, |ui| {
                            a.display_page(&Board::new(ui, palette(false), 1280., 800.));
                        });
                },
            );
        };
        let button = |pos, pressed| egui::Event::PointerButton {
            pos,
            pressed,
            button: PointerButton::Primary,
            modifiers: Modifiers::NONE,
        };
        let start = pos2(710., 331.);
        let target = pos2(160., 331.);
        SENT.with_borrow_mut(Vec::clear);
        draw(&mut app, vec![]);
        draw(
            &mut app,
            vec![egui::Event::PointerMoved(start), button(start, true)],
        );
        draw(&mut app, vec![egui::Event::PointerMoved(target)]);
        draw(&mut app, vec![button(target, false)]);
        assert_eq!(app.displays.draft.unwrap().x, -1920);
        SENT.with_borrow(|sent| assert!(sent.is_empty()));
        let ok = pos2(1110., 466.);
        draw(
            &mut app,
            vec![egui::Event::PointerMoved(ok), button(ok, true)],
        );
        draw(&mut app, vec![button(ok, false)]);
        SENT.with_borrow(|sent| {
            assert_eq!(sent.len(), 1);
            let cmd: serde_json::Value =
                serde_json::from_str(sent[0].strip_prefix("ui:").unwrap()).unwrap();
            assert_eq!(cmd["op"], "offset");
            assert_eq!(cmd["x"], -1920);
            assert_eq!(cmd["index"], 51);
        });
        assert!(app.displays.draft.is_none());
    }
    #[test]
    fn host_language_frames_update_open_panels_without_discarding_drafts() {
        let ctx = Context::default();
        let mut app = Desktop::new(&ctx);
        app.page = Page::Settings;
        app.language_open = true;
        app.clock.options.open(true);
        for (tag, _) in i18n::LANGUAGES {
            let frame = Frame {
                language: tag.into(),
                ..Default::default()
            };
            *app.inbox.lock().unwrap() = Some((Instant::now(), frame));
            app.refresh(&ctx);
            assert_eq!(i18n::active().0, tag);
            assert!(app.language_open && app.clock.options.editing());
        }
        i18n::select("zh-Hans");
    }
    #[test]
    fn panel_snap_uses_physical_edges_and_avoids_neighbors() {
        let main = Screen {
            x: 0,
            y: 0,
            width: 2560,
            height: 1440,
            primary: true,
        };
        let panel = Screen {
            x: 2560,
            y: 0,
            width: 1920,
            height: 1080,
            primary: false,
        };
        let mut d = Displays {
            screens: vec![main, panel],
            ..Default::default()
        };
        for (x, y, a, b) in [
            (-1900, 37, -1920, 0),
            (2450, 333, 2560, 360),
            (360, -1200, 320, -1080),
            (30, 1440, 0, 1440),
            (-1920, -1080, -1920, -1079),
        ] {
            let snap = d.snap(1, x, y, 60).unwrap();
            assert_eq!((snap.x, snap.y), (a, b));
        }
        d.screens.push(Screen {
            x: -1080,
            y: 0,
            width: 1080,
            height: 1920,
            primary: false,
        });
        assert_eq!(d.snap(1, -2300, 0, 60).unwrap().x, -3000);
    }
    #[test]
    fn monitor_map_keeps_orientation_and_negative_coordinates() {
        let main = Screen {
            x: 0,
            y: 0,
            width: 2560,
            height: 1440,
            primary: true,
        };
        let left = Screen {
            x: -1080,
            y: -150,
            width: 1080,
            height: 1920,
            primary: false,
        };
        let top = Screen {
            x: 800,
            y: -720,
            width: 1280,
            height: 720,
            primary: false,
        };
        let area = Rect::from_min_size(pos2(70., 15.), vec2(500., 280.));
        let d = Displays {
            screens: vec![main, left, top],
            ..Default::default()
        };
        let v = d.rects(area);
        assert_eq!(v.len(), 3);
        assert!(v.iter().all(|r| area.expand(0.01).contains_rect(*r)));
        assert!((v[1].right() - v[0].left()).abs() < 0.01 && v[1].height() > v[1].width());
        assert!((v[2].bottom() - v[0].top()).abs() < 0.01);
        assert!((v[2].width() * 2. - v[0].width()).abs() < 0.01);
        assert!(Displays::default().rects(area).is_empty());
    }
}

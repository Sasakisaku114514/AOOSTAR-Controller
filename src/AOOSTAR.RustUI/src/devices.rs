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
#[derive(Default)]
pub(super) struct Displays {
    screens: Vec<Screen>,
    index: usize,
    last: Option<Instant>,
}

impl Displays {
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
        }
    }

    fn rects(&self, area: Rect) -> Vec<Rect> {
        let bounds = self.screens.iter().map(|s| {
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
            for (i, r) in self
                .displays
                .rects(area.shrink(27. * b.s))
                .into_iter()
                .enumerate()
            {
                let r = r.shrink((3. * b.s).min(r.width().min(r.height()) * 0.06));
                let hit = b.hit(&format!("monitor-{i}"), r);
                if hit.clicked() {
                    self.displays.index = i;
                }
                let active = self.displays.index == i;
                let line = if active {
                    t.accent
                } else if hit.hovered() {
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
                if self.displays.screens[i].primary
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
            let s = &self.displays.screens[self.displays.index];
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
                if s.primary {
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
            b.fit(
                b.r(902., 447., 314., 34.),
                if n > 1 {
                    "选择左侧屏幕查看详情"
                } else {
                    "布局随 Windows 自动更新"
                },
                14.,
                false,
                t.muted,
            );
        }
        let panel = self.frame.panel();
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
                    "实时读数与快捷控制"
                },
                '\u{e8a7}',
                "compact",
                t.accent,
            ),
            (
                "触控映射",
                "默认绑定至 GEM12 小屏",
                '\u{e815}',
                "touch",
                t.violet,
            ),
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
        let width = if mapping { 320. } else { 489. };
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

    pub(super) fn settings_page(&mut self, b: &Board) {
        let t = b.t;
        if self.language_open {
            self.languages(b);
            return;
        }
        b.panel(b.r(251., 91., 996., 164.));
        b.icon(293., 133., '\u{e770}', 19., t.accent);
        b.text(318., 133., "当前设备", 16., false, t.muted);
        let name = self.frame.profile_name(if self.frame.selected == "auto" {
            &self.frame.detected
        } else {
            &self.frame.selected
        });
        b.fit(
            b.r(280., 153., 730., 48.),
            name.unwrap_or("本机设备"),
            27.,
            true,
            t.fg,
        );
        b.fit(
            b.r(280., 200., 693., 37.),
            &self.live.cpu_name,
            16.,
            false,
            t.muted,
        );
        if b.act(
            "settings-picker",
            b.r(1034., 149., 183., 47.),
            "选择机型",
            true,
        ) {
            self.link("profiles");
        }

        b.panel(b.r(251., 275., 996., 218.));
        b.text(280., 313., "外观", 20., true, t.fg);
        b.text(
            476.,
            313.,
            if self.frame.theme_unsaved {
                "偏好未能写入，仅本次生效"
            } else if self.hosted {
                "桌面与四季小窗同步"
            } else {
                "独立监控仅本次生效"
            },
            15.,
            false,
            t.muted,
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
            let x = 279. + i as f32 * 318.;
            let r = b.r(x, 348., 303., 117.);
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
            for part in 0..2 {
                let light = match i {
                    0 => part == 1,
                    1 => false,
                    _ => true,
                };
                let sample = palette(light);
                let clip = b.r(x + 19. + part as f32 * 48., 367., 48., 79.);
                let paint = b.p.with_clip_rect(clip);
                paint.rect_filled(b.r(x + 19., 367., 96., 79.), 7. * b.s, sample.bg);
                paint.rect_filled(b.r(x + 26., 374., 18., 65.), 4. * b.s, sample.panel);
                paint.rect_filled(b.r(x + 50., 374., 58., 24.), 4. * b.s, sample.subtle);
                paint.rect_filled(b.r(x + 56., 383., 27., 5.), 1. * b.s, sample.accent);
                paint.rect_filled(b.r(x + 50., 404., 26., 35.), 4. * b.s, sample.panel);
                paint.rect_filled(b.r(x + 82., 404., 26., 35.), 4. * b.s, sample.panel);
            }
            b.stroke(b.r(x + 19., 367., 96., 79.), 7., t.line);
            b.text(
                x + 137.,
                406.,
                label,
                17.,
                true,
                if can_use { t.fg } else { t.muted },
            );
            if active {
                b.icon(x + 271., 406., '\u{e73e}', 18., t.accent);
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
            (
                "账号、反馈与更新",
                "登录、提交反馈或检查更新",
                '\u{e77b}',
                "account",
            ),
            (
                "启动与偏好",
                "开机启动、采样间隔与退出行为",
                '\u{e713}',
                "settings",
            ),
            ("显示语言", "桌面、小窗与托盘", '\u{e774}', "language"),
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
            let x = 251. + (i % 2) as f32 * 508.;
            let y = 513. + (i / 2) as f32 * 137.;
            let rect = b.r(x, y, 488., 118.);
            let hit = b.hit(action, rect);
            b.panel(rect);
            if hit.hovered() {
                b.stroke(rect, 16., t.accent);
            }
            b.icon(
                x + 45.,
                y + 59.,
                glyph,
                24.,
                if i % 2 == 0 { t.accent } else { t.violet },
            );
            let headline = if action == "language" && i18n::active().0 != "en" {
                format!("{}   /   Language", i18n::tr(label))
            } else {
                i18n::tr(label).to_owned()
            };
            b.fit(b.r(x + 83., y + 22., 348., 36.), &headline, 18., true, t.fg);
            b.fit(
                b.r(x + 83., y + 60., 348., 36.),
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
            b.icon(x + 450., y + 59., '\u{e76c}', 16., t.muted);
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
        let hint = if self.frame.language_unsaved {
            "偏好未能写入，仅本次生效"
        } else if !self.hosted {
            "独立监控仅本次生效"
        } else {
            "桌面、小窗与托盘"
        };
        b.fit(
            b.r(287., 188., 700., 34.),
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
        for (i, (tag, label)) in i18n::LANGUAGES.iter().copied().enumerate() {
            let x = 251. + (i % 2) as f32 * 508.;
            let y = 276. + (i / 2) as f32 * 170.;
            let active = i18n::active().0 == tag;
            let r = b.r(x, y, 488., 149.);
            let hit = b.hit(tag, r);
            b.panel(r);
            if active || hit.hovered() {
                b.stroke(r, 16., t.accent);
            }
            b.text(
                x + 34.,
                y + 54.,
                label,
                24.,
                true,
                if active { t.accent } else { t.fg },
            );
            b.text(x + 35., y + 103., tag, 16., false, t.muted);
            if active {
                b.icon(x + 434., y + 74., '\u{e73e}', 24., t.accent);
            }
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
        app.page = Page::Monitor;
        draw(&mut app, vec![]);
        click(&mut app, 913., 601., &[]);
        assert!(app.graphics_open);
        click(&mut app, 1110., 224., &["gpu-source:rotate20"]);
        click(&mut app, 1120., 146., &[]);
        assert!(!app.graphics_open);
        app.page = Page::Settings;
        draw(&mut app, vec![]);
        click(&mut app, 400., 554., &["account"]);
        app.frame.cloud = true;
        draw(&mut app, vec![]);
        for (x, y, key) in [
            (710., 411., "dark"),
            (1060., 405., "light"),
            (400., 554., "account"),
            (928., 554., "settings"),
            (980., 712., "hardware"),
        ] {
            click(&mut app, x, y, &[key]);
        }
        click(&mut app, 410., 704., &[]);
        assert!(app.language_open);
        click(&mut app, 410., 507., &["locale:en"]);
        click(&mut app, 1100., 172., &[]);
        assert!(!app.language_open);
        app.frame.theme = "Dark".into();
        click(&mut app, 392., 396., &["system"]);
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

use crate::{Desktop, Page, circuit, draw::*, i18n, landscape, panel_data, personal, send};
use eframe::egui::*;
use windows_sys::Win32::{Foundation::SYSTEMTIME, System::SystemInformation::GetLocalTime};

mod power;

const TABS: [(Page, &str); 4] = [
    (Page::Home, "总览"),
    (Page::Cooling, "风扇"),
    (Page::Power, "功率"),
    (Page::Settings, "更多"),
];
const MODES: [(&str, &str); 3] = [
    ("silent", "安静"),
    ("balanced", "平衡"),
    ("performance", "性能"),
];

#[derive(Default)]
pub(super) struct ClockPanel {
    pub(super) options: personal::Options,
    pub(super) data: panel_data::Catalog,
    glass: crate::glass_clock::Clock,
    trends: bool,
    track: circuit::Circuit,
    follows_controller: bool,
    custom_watts: Option<i32>,
}

pub(super) fn colors(day: bool) -> Palette {
    let mut t = palette(day);
    let [bg, fg, muted, line, accent, panel, subtle] = if day {
        [
            0xf6f7f9, 0x162032, 0x526379, 0xd6dce3, 0x235ea1, 0xe7ecf2, 0xdde8f5,
        ]
    } else {
        [
            0x0d131f, 0xf2f5fc, 0xc4d2e4, 0x263143, 0xa4cdff, 0x192333, 0x263956,
        ]
    }
    .map(rgb);
    t.bg = bg;
    t.fg = fg;
    t.muted = muted;
    t.line = line;
    t.accent = accent;
    t.panel = panel;
    t.subtle = subtle;
    t
}

fn label(b: &Board, x: f32, y: f32, value: &str, unit: &str, width: f32) {
    let t = b.t;
    let suffix = if value == "—" { "" } else { unit };
    let font = FontId::proportional(15. * b.s);
    let small = b.p.layout_no_wrap(suffix.to_owned(), font, t.muted);
    let max = (width - 3.) * b.s - small.size().x;
    let mut size = 37. * b.s;
    let measure = |sz| {
        b.p.layout_no_wrap(
            value.to_owned(),
            FontId::new(sz, FontFamily::Name("strong".into())),
            t.fg,
        )
    };
    let mut digits = measure(size);
    if digits.size().x > max {
        size *= max / digits.size().x;
        digits = measure(size);
    }
    let center = b.pos(x, y);
    let bounds = ink(&digits);
    let origin = center - vec2(0., bounds.center().y);
    if !suffix.is_empty() {
        let unit_at = origin
            + vec2(
                digits.size().x + 3. * b.s,
                bounds.bottom() - ink(&small).bottom(),
            );
        b.p.galley(unit_at, small, t.muted);
    }
    b.p.galley(origin, digits, t.fg);
}

fn key(b: &Board, id: &str, r: Rect, txt: &str, apply: bool) -> bool {
    let hit = b.hit(id, r);
    let t = b.t;
    b.rect(
        r,
        11.,
        if apply {
            t.accent
        } else if hit.hovered() {
            t.subtle
        } else {
            t.panel
        },
    );
    b.center_fit(
        r.shrink(5. * b.s),
        txt,
        17.,
        true,
        if apply { t.bg } else { t.fg },
    );
    hit.clicked()
}

impl Desktop {
    fn edit_panel(&mut self, wallpaper: bool) {
        self.clock.options.open(wallpaper);
    }
    pub(super) fn circuit_signal(&mut self, ctx: &Context) -> Option<circuit::Signal> {
        if !self.compact {
            return None;
        }
        self.clock.options.update(ctx);
        if !self.clock.options.circuit() {
            return None;
        }
        let tier = self
            .frame
            .actions
            .as_ref()
            .filter(|_| self.online() && self.clock.options.follow_controller())
            .map(|a| a.tier.as_str());
        Some(self.clock.track.signal(tier))
    }
    pub(super) fn sync_tier_watch(&mut self) {
        let active = self.clock.options.follow_controller();
        if self.hosted && self.ready && self.clock.follows_controller != active {
            send(if active { "tier-live" } else { "tier-stop" });
            self.clock.follows_controller = active;
        }
    }
    fn clock_face(&mut self, b: &Board) -> (u8, bool) {
        let ctx = b.ui.ctx();
        let r = b.r(0., 0., 240., 360.);
        let mut time = SYSTEMTIME::default();
        unsafe { GetLocalTime(&mut time) };
        let auto = landscape::scheduled(time.wMonth, time.wHour);
        #[cfg(feature = "preview")]
        let auto = crate::arg("--scene=")
            .and_then(|s| s.parse::<u8>().ok())
            .filter(|&i| i < 12)
            .unwrap_or(auto);
        let wallpaper = self.clock.options.paint(b, auto);
        let seasonal = !wallpaper.front.personal;
        self.clock
            .glass
            .paint(b, &time, self.frame.lunar.as_ref(), wallpaper);
        let left =
            b.ui.interact(r, Id::new("clock-drag"), Sense::click_and_drag());
        if !self.docked && left.drag_started() {
            ctx.send_viewport_cmd(ViewportCommand::StartDrag);
        }
        if !self.clock.options.editing() && left.clicked() {
            self.edit_panel(true);
        }
        (auto, seasonal)
    }

    pub(super) fn touch_panel(&mut self, b: &Board, signal: Option<circuit::Signal>) {
        if b.ui.input(|i| i.key_pressed(Key::Escape)) {
            if self.clock.options.editing() {
                self.clock.options.cancel();
            } else if self.clock.custom_watts.take().is_none() {
                self.page = Page::Home;
            }
        }
        if self.page != Page::Power || self.clock.options.editing() {
            self.clock.custom_watts = None;
        }
        self.update_history();
        self.clock
            .options
            .slide(b.ui.input(|i| i.time), self.page == Page::Home);
        if self.clock.options.cropping() {
            return self.clock.options.crop_editor(b);
        }
        if self.clock.custom_watts.is_some() && self.power_editor(b, signal.is_some()) {
            return;
        }
        if let Some(mode) = signal {
            return self.circuit_panel(b, mode);
        }
        let (auto, seasonal) = self.clock_face(b);
        if self.clock.options.editing() {
            let online = self.online();
            self.clock
                .options
                .draw(b, online, &self.clock.data, auto, &self.frame.graphics);
            return;
        }
        let mut panel = b.section(b.ui, b.pos(0., 0.));
        if seasonal {
            // Keep secondary labels and inactive ticks visible over hills and snow.
            let day = b.t.bg.r() > 128;
            panel.t.muted = if day { rgb(0x33465e) } else { rgb(0xe3edf9) };
            panel.t.line = if day {
                C::from_black_alpha(45)
            } else {
                C::from_white_alpha(49)
            };
        }
        let b = &panel;
        let t = b.t;
        self.touch_heading(b);
        if self.clock.options.editing() {
            return;
        }
        b.line((263., 293.), (617., 293.), 0.7, t.line);
        for (i, (page, title)) in TABS.iter().enumerate() {
            let x = 296. + 96. * i as f32;
            let hit = b.hit(&format!("touch-nav-{i}"), b.r(x - 47., 295., 94., 64.));
            if hit.clicked() && self.page != *page {
                self.page = *page;
            }
            let active = self.page == *page;
            if active {
                b.rect(b.r(x - 17., 292., 34., 2.4), 1.2, t.accent);
            }
            b.center_fit(
                b.r(x - 43., 304., 86., 46.),
                title,
                18.,
                active,
                if active {
                    t.accent
                } else if hit.hovered() {
                    t.fg
                } else {
                    t.muted
                },
            );
        }
        match self.page {
            Page::Cooling | Page::Power => self.touch_controls(b),
            Page::Settings => self.touch_more(b),
            _ => {
                self.touch_home(b);
                self.clock.options.fade(b);
            }
        }
    }

    fn circuit_panel(&mut self, b: &Board, mode: circuit::Signal) {
        let t = b.t;
        let mut time = SYSTEMTIME::default();
        unsafe { GetLocalTime(&mut time) };
        let clock = format!("{:02}:{:02}", time.wHour, time.wMinute);
        let date = i18n::date(time.wMonth, time.wDay, None);
        let online = self.online();
        let slots = self.clock.options.current_slots(online, &self.clock.data);
        if self.clock.options.editing() {
            b.center(120., 36., &clock, 32., true, t.fg);
            circuit::side(b, mode, &self.clock.data, &slots);
            b.center(120., 322., "电竞联动", 18., true, t.accent);
            self.clock.options.draw(
                b,
                online,
                &self.clock.data,
                landscape::scheduled(time.wMonth, time.wHour),
                &self.frame.graphics,
            );
            return;
        }
        let ctx = b.ui.ctx();
        let clock_area =
            b.ui.interact(
                b.r(0., 0., 212., 57.),
                Id::new("game-clock"),
                Sense::click_and_drag(),
            )
            .on_hover_cursor(CursorIcon::PointingHand);
        if !self.docked && clock_area.drag_started() {
            ctx.send_viewport_cmd(ViewportCommand::StartDrag);
        }
        if clock_area.clicked() {
            self.edit_panel(true);
            return;
        }
        b.dot(13., 30., 3., if online { rgb(0x68e9bf) } else { t.muted });
        b.text(25., 29., &clock, 25., true, t.fg);
        b.center(132., 30., &date, 15., false, t.muted);
        b.icon(
            193.,
            30.,
            '\u{e790}',
            16.,
            if clock_area.hovered() { t.fg } else { t.accent },
        );
        self.window_buttons(b);
        if self.clock.options.editing() {
            return;
        }
        b.line((13., 298.), (627., 298.), 0.85, t.line);
        for (i, (page, title)) in TABS.iter().enumerate() {
            if circuit::nav(b, i, title, self.page == *page) && self.page != *page {
                self.page = *page;
            }
        }
        if self.page != Page::Home {
            circuit::side(b, mode, &self.clock.data, &slots);
            let title = match self.page {
                Page::Cooling | Page::Power => self.page_name(self.page),
                _ => "更多功能",
            };
            b.fit(
                b.r(262., 10., if self.docked { 194. } else { 140. }, 40.),
                title,
                19.,
                true,
                t.fg,
            );
            if self.page == Page::Settings {
                self.touch_more(b)
            } else {
                self.touch_controls(b)
            }
            return;
        }
        mode.plate(b, 320., 47.);
        if b.hit("mode-details", b.r(218., 0., 184., 93.)).clicked() {
            self.page = Page::Power;
            return;
        }
        if slots.iter().all(String::is_empty) {
            if key(b, "empty", b.r(225., 149., 190., 60.), "添加读数", false) {
                self.edit_panel(false);
            }
            return;
        }
        if b.hit("game-trends", b.r(0., 94., 640., 198.)).clicked()
            || b.hit("trends-l", b.r(0., 58., 216., 36.)).clicked()
            || b.hit("trends-r", b.r(424., 58., 216., 36.)).clicked()
        {
            self.clock.trends = !self.clock.trends;
        }
        circuit::dashboard(b, &slots, &self.clock.data, self.clock.trends);
        self.clock.options.fade(b);
    }

    fn touch_heading(&mut self, b: &Board) {
        let t = b.t;
        let ctx = b.ui.ctx();
        let online = self.online();
        let cpu = self
            .frame
            .device
            .as_ref()
            .map(|d| d.processor.trim())
            .unwrap_or("");
        let model = if self.frame.panel() {
            if cpu.is_empty() {
                "G-FLIP".to_owned()
            } else {
                format!("G-FLIP  ·  {cpu}")
            }
        } else if self.frame.model.is_empty() {
            "系统总览".to_owned()
        } else {
            self.frame.model.clone()
        };
        let title = match self.page {
            Page::Cooling | Page::Power => self.page_name(self.page),
            Page::Settings => "更多功能",
            _ => &model,
        };
        let pencil = if self.docked { 488. } else { 430. };
        let available = pencil - 317.;
        let header = b.ui.interact(
            b.r(241., 0., available + 21., 55.),
            Id::new("touch-title"),
            Sense::click_and_drag(),
        );
        if !self.docked && header.drag_started() {
            ctx.send_viewport_cmd(ViewportCommand::StartDrag);
        }
        b.dot(
            269.,
            31.,
            3.,
            if online {
                rgb(if self.light { 0x198163 } else { 0x78d6bd })
            } else {
                t.muted
            },
        );
        b.fit(b.r(282., 11., available, 40.), title, 17., true, t.fg);
        self.window_buttons(b);
    }
    fn window_buttons(&mut self, b: &Board) {
        let t = b.t;
        let ctx = b.ui.ctx();
        let pencil = if self.docked { 488. } else { 430. };
        let edit = b.hit("edit-screen", b.r(pencil - 27., 4., 54., 54.));
        b.icon_at(
            edit.rect.center(),
            '\u{e70f}',
            17.,
            if edit.hovered() { t.fg } else { t.muted },
        );
        if edit.clicked() {
            self.edit_panel(false);
            return;
        }
        let game = self.clock.options.circuit();
        let fullscreen = ctx.input(|i| i.viewport().fullscreen.unwrap_or(false));
        for (i, icon) in [
            if fullscreen { '\u{e73f}' } else { '\u{e740}' },
            if game {
                '\u{e893}'
            } else if self.light {
                '\u{e708}'
            } else {
                '\u{e706}'
            },
            '\u{e8bb}',
        ]
        .into_iter()
        .enumerate()
        {
            if i == 0 && self.docked
                || i == 1 && game && (!self.clock.options.rotating() || self.page != Page::Home)
            {
                continue;
            }
            let x = 488. + i as f32 * 58.;
            let hit = b.hit(&format!("touch-win-{i}"), b.r(x - 27., 4., 54., 54.));
            b.icon_at(
                hit.rect.center(),
                icon,
                if i == 2 { 14. } else { 18. },
                if hit.hovered() { t.fg } else { t.muted },
            );
            if hit.clicked() && (!self.hosted || self.ready) {
                match i {
                    0 => ctx.send_viewport_cmd(ViewportCommand::Fullscreen(!fullscreen)),
                    1 if game => self.clock.options.next_page(ctx.input(|i| i.time)),
                    1 => {
                        self.light = !self.light;
                        if self.hosted {
                            send(if self.light { "light" } else { "dark" });
                        }
                    }
                    _ => ctx.send_viewport_cmd(ViewportCommand::Close),
                }
            }
        }
    }

    fn sample(&self, key: &str) -> String {
        self.frame.read(key).filter(|_| self.online()).map_or_else(
            || "—".into(),
            |n| {
                if key == "cpu.power.package" {
                    format!("{n:.1}")
                } else {
                    format!("{n:.0}")
                }
            },
        )
    }

    fn touch_home(&mut self, b: &Board) {
        let t = b.t;
        let online = self.online();
        let slots = self.clock.options.current_slots(online, &self.clock.data);
        let top: Vec<_> = slots[..3].iter().filter(|v| !v.is_empty()).collect();
        let rows: Vec<_> = slots[3..].iter().filter(|v| !v.is_empty()).collect();
        if top.is_empty() && rows.is_empty() {
            if key(b, "empty", b.r(345., 141., 190., 60.), "添加读数", false) {
                self.edit_panel(false);
            }
            return;
        }
        if !online && self.clock.options.slots().is_none() && !self.clock.options.second_page() {
            b.fit(
                b.r(265., 65., 351., 38.),
                &self.live.cpu_name,
                21.,
                true,
                t.fg,
            );
            b.fit(
                b.r(265., 104., 351., 30.),
                &i18n::phrase("本机读数    ·    已运行 {}", &[&self.live.duration()]),
                15.,
                false,
                t.muted,
            );
        } else {
            for (index, id) in top.iter().enumerate() {
                let width = 359. / top.len() as f32;
                let x = 265. + index as f32 * width;
                let y = if rows.is_empty() { 144. } else { 84. };
                let item = self.clock.data.find(id);
                let title = match id.as_str() {
                    "fan.rpm.2"
                        if self.clock.options.slots().is_none()
                            && !self.clock.options.second_page() =>
                    {
                        "风扇"
                    }
                    _ => item.map_or("未接入", |r| r.title.as_str()),
                };
                b.fit_raw(
                    b.r(x, y - 15., width - 8., 30.),
                    i18n::metric(if item.is_some() { id } else { "" }, title),
                    16.,
                    false,
                    t.muted,
                );
                let value = item.map_or_else(|| "—".into(), |r| r.formatted());
                label(
                    b,
                    x,
                    y + 34.,
                    &value,
                    item.map_or("", |r| r.unit.as_str()),
                    width - 6.,
                );
            }
        }
        let start = if top.is_empty() { 62. } else { 148. };
        if b.hit("load-mode", b.r(254., start, 373., 289. - start))
            .clicked()
        {
            self.clock.trends = !self.clock.trends;
        }
        for (i, id) in rows.iter().enumerate() {
            let y = start + (i as f32 + 0.5) * (289. - start) / rows.len() as f32;
            if let Some(row) = self.clock.data.find(id)
                && let Some(history) = self.clock.data.history.get(*id)
            {
                panel_data::draw_row(b, y, row, history, self.clock.trends);
            } else {
                b.text(265., y, "未接入", 16., true, t.muted);
                b.fit(b.r(341., y - 16., 217., 32.), id, 16., false, t.muted);
                b.text(590., y, "—", 18., true, t.muted);
            }
        }
    }
    fn touch_controls(&mut self, b: &Board) {
        let t = b.t;
        let fan = self.page == Page::Cooling;
        let a = self.frame.actions.clone().unwrap_or_default();
        let ready = self.ready && self.hosted && self.online() && self.page == self.watch;
        let custom = self.editable_power();
        let can_select = |id: &str| {
            ready
                && if fan {
                    a.fan
                } else {
                    a.power_modes.as_ref().map_or(a.power, |p| p.allows(id))
                }
        };
        let active = if fan { &a.preset } else { &a.tier };
        let readings = if fan {
            self.frame.cooling_metrics()
        } else {
            [
                ("CPU 功率", "cpu.power.package", "W"),
                ("CPU 温度", "cpu.temperature.package", "°C"),
            ]
        };
        for (i, (title, metric, unit)) in readings.into_iter().enumerate() {
            let x = 265. + i as f32 * 184.;
            b.text(x, 79., title, 16., false, t.muted);
            label(b, x, 113., &self.sample(metric), unit, 166.);
        }
        if a.monitor_only {
            b.rect(b.r(262., 150., 356., 57.), 13., t.panel);
            b.center_fit(b.r(274., 150., 332., 57.), "仅监控", 19., true, t.accent);
            b.fit_raw(
                b.r(265., 228., 350., 54.),
                &self.frame.model,
                16.,
                false,
                t.muted,
            );
            return;
        }
        if fan && let Some(dialog) = &a.fan_dialog {
            b.rect(b.r(259., 144., 362., 141.), 14., t.panel);
            b.center_fit_raw(b.r(269., 148., 342., 32.), &dialog.title, 17., true, t.fg);
            b.center_fit_raw(
                b.r(269., 180., 342., 32.),
                &dialog.body,
                15.,
                false,
                t.muted,
            );
            let no = b.act("fan-decline", b.r(270., 220., 164., 54.), &dialog.no, false);
            let yes = b.act("fan-accept", b.r(446., 220., 164., 54.), &dialog.yes, true);
            if ready && (no || yes) {
                let reply = serde_json::json!({"page":"fan", "op":if yes {"yes"} else {"no"}, "question":dialog.question});
                send(&format!("ui:{reply}"));
            }
            return;
        }
        b.rect(b.r(262., 150., 356., 57.), 13., t.panel);
        let stride = if fan { 118. } else { 88.5 };
        let modes = MODES
            .into_iter()
            .chain((!fan).then_some(("custom", "自定义")));
        for (i, (id, name)) in modes.enumerate() {
            let x = 264. + i as f32 * stride;
            let enabled = if id == "custom" {
                custom.is_some()
            } else {
                can_select(id)
            };
            let hit = b.hit(&format!("touch-mode-{id}"), b.r(x, 150., stride - 2., 57.));
            let selected = ready && active == id;
            if selected || enabled && hit.hovered() {
                b.rect(b.r(x + 1., 153., stride - 4., 51.), 11., t.subtle);
            }
            let color = if !enabled {
                t.muted
            } else if selected {
                t.accent
            } else {
                t.fg
            };
            if selected {
                b.rect(b.r(x + stride * 0.5 - 12., 198., 22., 2.), 1., t.accent);
            }
            b.center_fit(
                b.r(x + 5., 150., stride - 12., 57.),
                name,
                18.,
                selected,
                color,
            );
            if enabled && hit.clicked() {
                if id == "custom" {
                    self.clock.custom_watts = custom.map(|r| r.watts);
                } else {
                    send(&format!("{}-{id}", if fan { "fan" } else { "power" }));
                }
            }
        }
        let release = fan
            && self.ready
            && self.hosted
            && a.release
            && self.watch == Page::Cooling
            && self.received.is_some_and(|at| at.elapsed().as_secs() < 5);
        let current = if fan {
            &self.frame.fan
        } else {
            &self.frame.power
        };
        let hint = if !self.service_connected() {
            "设备服务未连接"
        } else if !fan && ready && !a.power_hint.is_empty() {
            &a.power_hint
        } else if custom.is_none() && !MODES.iter().any(|(id, _)| can_select(id)) {
            "等待有效读数或授权"
        } else if current.is_empty() {
            "点选档位即可应用"
        } else {
            current
        };
        let (x, w) = if release { (393., 225.) } else { (265., 353.) };
        if !a.message.is_empty() && ready && a.message != hint {
            let mut job = text::LayoutJob::simple(
                a.message.clone(),
                FontId::proportional(14. * b.s),
                t.muted,
                w * b.s,
            );
            job.wrap.max_rows = 2;
            let msg = b.p.layout_job(job);
            b.fit(b.r(x, 214., w, 27.), hint, 16., true, t.fg);
            b.p.galley(b.pos(x, 242.), msg, t.muted);
        } else {
            b.fit(b.r(x, 217., w, 68.), hint, 17., false, t.muted);
        }
        if release
            && key(
                b,
                "touch-return",
                b.r(262., 224., 118., 56.),
                "交还固件",
                false,
            )
        {
            send("return-fan");
        }
    }
    fn touch_more(&mut self, b: &Board) {
        let t = b.t;
        if !self.hosted {
            for (i, (label, value)) in [
                ("处理器", self.live.cpu_name.clone()),
                ("显卡", self.live.gpu_name.clone()),
                ("运行时间", self.live.duration()),
            ]
            .into_iter()
            .enumerate()
            {
                let y = 60. + i as f32 * 76.;
                b.text(265., y + 17., label, 15., false, t.muted);
                b.fit(b.r(265., y + 30., 352., 34.), &value, 19., true, t.fg);
            }
            return;
        }
        let panel = self.frame.panel_action();
        for (i, (label, icon, op)) in [
            ("处理器", '\u{e9d9}', "cpu"),
            ("显卡", '\u{e7f4}', "gpu"),
            ("存储", '\u{eda2}', "storage"),
            if self.frame.touch_mapping() {
                ("触控", '\u{e815}', "touch")
            } else {
                ("显示", '\u{e7f4}', "display")
            },
            ("设置", '\u{e713}', "settings"),
            ("主界面", '\u{e8a7}', "desktop"),
        ]
        .into_iter()
        .chain(panel.map(|(label, op)| (label, '\u{e7f4}', op)))
        .enumerate()
        {
            let narrow = panel.is_some() && i >= 4;
            let (x, y, w) = if narrow {
                (257. + (i - 4) as f32 * 124., 210., 115.)
            } else {
                (
                    257. + (i % 2) as f32 * 186.,
                    64. + (i / 2) as f32 * 73.,
                    177.,
                )
            };
            let r = b.r(x, y, w, 68.);
            let hit = b.hit(&format!("touch-more-{i}"), r);
            if hit.hovered() {
                b.rect(r, 11., t.panel);
            }
            if narrow {
                b.icon(x + w / 2., y + 17., icon, 17., t.accent);
                b.center_fit(b.r(x + 4., y + 31., w - 8., 34.), label, 16., false, t.fg);
            } else {
                b.icon(x + 24., y + 34., icon, 19., t.accent);
                b.fit(b.r(x + 49., y + 17., w - 56., 34.), label, 17., false, t.fg);
            }
            if i < 4 {
                b.line((x + 8., y + 70.), (x + 168., y + 70.), 0.7, t.line);
            }
            if self.ready && hit.clicked() {
                send(op);
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::{SENT, metrics::Actions};
    use std::time::{Duration, Instant};

    #[test]
    fn stale_gpu_does_not_become_disk_history() {
        let ctx = Context::default();
        let mut app = Desktop::new(&ctx);
        app.frame.online = true;
        app.frame.values.insert("gpu.igpu.load".into(), 77.);
        app.frame.values.insert("cpu.power.package".into(), 36.45);
        app.live.disk = Some(('C', 20., 100.));
        app.received = Some(Instant::now());
        app.update_history();
        assert_eq!(app.clock.data.history["gpu.igpu.load"], [Some(77.)]);
        app.received = Some(Instant::now() - Duration::from_secs(30));
        app.update_history();
        assert_eq!(app.sample("cpu.power.package"), "—");
        assert_eq!(app.clock.data.history["disk"], [Some(20.), Some(20.)]);
        app.received = Some(Instant::now());
        app.frame.values.clear();
        app.update_history();
        assert_eq!(app.clock.data.history["gpu.igpu.load"].back(), Some(&None));
    }

    #[test]
    fn desktop_keeps_brand_but_clock_pages_never_paint_it() {
        let ctx = Context::default();
        let mut app = Desktop::new(&ctx);
        let screen = || RawInput {
            screen_rect: Some(Rect::from_min_size(Pos2::ZERO, vec2(1280., 800.))),
            ..Default::default()
        };
        let desktop = ctx.run(screen(), |ctx| {
            CentralPanel::default().frame(Frame::NONE).show(ctx, |ui| {
                let b = Board::new(ui, palette(false), 1280., 800.);
                app.nav(&b);
            });
        });
        let ids = [app.logo.lockup.id(), app.logo.texture.id()];
        assert!(
            desktop
                .shapes
                .iter()
                .any(|s| matches!(&s.shape, Shape::Mesh(m) if m.texture_id == ids[0]))
        );
        let wordmark = |s: &eframe::egui::epaint::ClippedShape| matches!(&s.shape,Shape::Text(text) if text.galley.text()=="AOOSTAR");
        app.compact = true;
        let game = app.clock.track.signal(Some("performance"));
        for (signal, (page, _)) in [None, Some(game)]
            .into_iter()
            .flat_map(|s| TABS.map(|p| (s, p)))
        {
            app.page = page;
            let output = ctx.run(screen(), |ctx| {
                CentralPanel::default().frame(Frame::NONE).show(ctx, |ui| {
                    let b = Board::new(ui, colors(false), 640., 360.);
                    app.touch_panel(&b, signal);
                });
            });
            assert!(!output.shapes.iter().any(wordmark));
            assert!(
                !output
                    .shapes
                    .iter()
                    .any(|s| matches!(&s.shape, Shape::Mesh(m) if ids.contains(&m.texture_id)))
            );
        }
    }

    #[test]
    fn touch_hit_targets_and_command_guards() {
        for (scale, docked) in [(3., true), (1.25, false)] {
            let ctx = Context::default();
            let mut app = Desktop::new(&ctx);
            app.hosted = true;
            app.ready = true;
            app.compact = true;
            app.docked = docked;
            app.frame.online = true;
            app.frame.actions = Some(Actions {
                fan: true,
                power: true,
                release: true,
                ..Default::default()
            });
            app.received = Some(Instant::now());
            let draw = |a: &mut Desktop, events: Vec<Event>| {
                let _ = ctx.run(
                    RawInput {
                        events,
                        screen_rect: Some(Rect::from_min_size(
                            Pos2::ZERO,
                            vec2(640., 360.) * scale,
                        )),
                        ..Default::default()
                    },
                    |ctx| {
                        CentralPanel::default().frame(Frame::NONE).show(ctx, |ui| {
                            let b = Board::new(ui, palette(a.light), 640., 360.);
                            a.sync_watch();
                            let signal = a.circuit_signal(ctx);
                            a.touch_panel(&b, signal);
                        });
                    },
                );
            };
            let tap = |a: &mut Desktop, x, y, expected: &[&str]| {
                SENT.with_borrow_mut(Vec::clear);
                let pos = pos2(x * scale, y * scale);
                draw(a, vec![Event::PointerMoved(pos)]);
                for pressed in [true, false] {
                    draw(
                        a,
                        vec![Event::PointerButton {
                            pos,
                            button: PointerButton::Primary,
                            pressed,
                            modifiers: Modifiers::NONE,
                        }],
                    );
                }
                draw(a, vec![]);
                SENT.with_borrow(|items| {
                    assert_eq!(items.as_slice(), expected, "tap {x},{y} at {scale}x")
                });
            };
            draw(&mut app, vec![]);
            tap(&mut app, 415., 173., &[]);
            assert!(app.clock.trends);
            tap(&mut app, 340., 263., &[]);
            assert!(!app.clock.trends);
            tap(&mut app, 392., 325., &["watch-fan"]);
            tap(&mut app, 322., 178., &["fan-silent"]);
            app.frame.actions.as_mut().unwrap().fan_dialog = Some(crate::metrics::FanDialog {
                question: "ticket".into(),
                ..Default::default()
            });
            tap(&mut app, 322., 178., &[]);
            for (x, op) in [(321., "no"), (556., "yes")] {
                let reply = serde_json::json!({"page":"fan","op":op,"question":"ticket"});
                tap(&mut app, x, 252., &[&format!("ui:{reply}")]);
            }
            app.frame.actions.as_mut().unwrap().fan_dialog = None;
            tap(&mut app, 556., 252., &[]);
            tap(&mut app, 321., 252., &["return-fan"]);
            app.frame.actions.as_mut().unwrap().monitor_only = true;
            tap(&mut app, 322., 178., &[]);
            tap(&mut app, 321., 252., &[]);
            app.frame.actions.as_mut().unwrap().monitor_only = false;
            tap(&mut app, 440., 178., &["fan-balanced"]);
            tap(&mut app, 558., 178., &["fan-performance"]);
            tap(&mut app, 488., 325., &["watch-power"]);
            tap(&mut app, 484., 178., &["power-performance"]);
            tap(&mut app, 572., 178., &[]);
            assert!(app.clock.custom_watts.is_none());
            app.frame.actions.as_mut().unwrap().custom_power = Some(crate::metrics::CustomPower {
                min: 30,
                max: 45,
                watts: 44,
            });
            tap(&mut app, 572., 178., &[]);
            assert_eq!(app.clock.custom_watts, Some(44));
            tap(&mut app, 577., 204., &[]);
            tap(&mut app, 577., 204., &[]);
            assert_eq!(app.clock.custom_watts, Some(45));
            tap(&mut app, 346., 293., &[]);
            assert!(app.clock.custom_watts.is_none());
            tap(&mut app, 572., 178., &[]);
            tap(&mut app, 297., 204., &[]);
            let request = serde_json::json!({"page":"power","op":"watts","x":43});
            tap(&mut app, 519., 288., &[&format!("ui:{request}")]);
            assert!(app.clock.custom_watts.is_none());
            tap(&mut app, 572., 178., &[]);
            app.frame
                .actions
                .as_mut()
                .unwrap()
                .custom_power
                .as_mut()
                .unwrap()
                .max = 70;
            tap(&mut app, 120., 86., &[]);
            assert_eq!(app.clock.custom_watts, Some(50));
            tap(&mut app, 522., 204., &[]);
            assert_eq!(app.clock.custom_watts, Some(70));
            let max_request = serde_json::json!({"page":"power","op":"watts","x":70});
            tap(&mut app, 519., 293., &[&format!("ui:{max_request}")]);
            tap(&mut app, 572., 178., &[]);
            tap(&mut app, 352., 204., &[]);
            assert_eq!(app.clock.custom_watts, Some(30));
            tap(&mut app, 297., 204., &[]);
            assert_eq!(app.clock.custom_watts, Some(30));
            app.frame.actions.as_mut().unwrap().custom_power = None;
            tap(&mut app, 519., 288., &[]);
            assert!(app.clock.custom_watts.is_none());
            tap(&mut app, 396., 178., &["power-balanced"]);
            tap(&mut app, 322., 178., &["power-silent"]);
            tap(&mut app, 556., 252., &[]);
            app.frame.actions.as_mut().unwrap().monitor_only = true;
            tap(&mut app, 484., 178., &[]);
            app.frame.actions.as_mut().unwrap().monitor_only = false;
            app.received = Some(Instant::now() - Duration::from_secs(20));
            tap(&mut app, 322., 178., &[]);
            app.frame.actions.as_mut().unwrap().power = false;
            app.received = Some(Instant::now());
            tap(&mut app, 484., 178., &[]);
            for (quiet, balanced) in [(true, true), (true, false), (false, false)] {
                let a = app.frame.actions.as_mut().unwrap();
                a.power_modes = Some(crate::metrics::PowerModes {
                    silent: quiet,
                    balanced,
                    performance: false,
                });
                a.power_hint = "Temporary reductions only".into();
                tap(&mut app, 484., 178., &[]);
                tap(
                    &mut app,
                    396.,
                    178.,
                    if balanced { &["power-balanced"] } else { &[] },
                );
                tap(
                    &mut app,
                    322.,
                    178.,
                    if quiet { &["power-silent"] } else { &[] },
                );
            }
            app.frame.actions = Some(serde_json::from_str(
                r#"{"power":true,"power_modes":{"silent":true,"balanced":false,"performance":false}}"#
            ).unwrap());
            tap(&mut app, 396., 178., &[]);
            tap(&mut app, 322., 178., &["power-silent"]);
            app.frame.actions.as_mut().unwrap().monitor_only = true;
            tap(&mut app, 322., 178., &[]);
            app.frame.actions = Some(Actions {
                fan: true,
                release: true,
                ..Default::default()
            });
            tap(&mut app, 584., 325., &["watch-none"]);
            tap(&mut app, 342., 98., &["cpu"]);
            tap(&mut app, 529., 171., &["display"]);
            app.frame.device = Some(crate::metrics::DeviceInfo {
                panel: true,
                touch: true,
                ..Default::default()
            });
            app.frame.detected = "aoostarintel".into();
            tap(&mut app, 529., 171., &["touch"]);
            tap(&mut app, 529., 244., &["desktop"]);
            app.frame.device.as_mut().unwrap().panel_on = Some(true);
            tap(&mut app, 564., 244., &["panel-off"]);
            app.frame.device.as_mut().unwrap().panel_on = Some(false);
            tap(&mut app, 564., 244., &["panel-on"]);
            tap(&mut app, 546., 31., &["light"]);
            tap(&mut app, 296., 325., &["watch-none"]);
            assert!(app.page == Page::Home);
            assert!(app.light);
            tap(&mut app, 546., 31., &["dark"]);
            let dir = std::env::temp_dir().join(format!(
                "aoostar-test-slots-{}-{docked}",
                std::process::id()
            ));
            std::fs::create_dir(&dir).unwrap();
            app.clock.options.dir = Some(dir.clone());
            tap(&mut app, if docked { 488. } else { 430. }, 31., &[]);
            assert!(app.clock.options.editing());
            tap(&mut app, 337., 107., &[]);
            tap(&mut app, 581., 29., &[]);
            tap(&mut app, 593., 31., &[]);
            assert!(!app.clock.options.editing());
            assert_eq!(app.clock.options.slots().unwrap()[0], "");
            tap(&mut app, 120., 90., &[]);
            assert!(app.clock.options.editing());
            tap(&mut app, 302., 161., &[]);
            tap(&mut app, 560., 220., &[]);
            tap(&mut app, 595., 30., &[]);
            assert!(!app.clock.options.editing());
            let settings = dir.join("preferences.json");
            let cfg: serde_json::Value =
                serde_json::from_slice(&std::fs::read(&settings).unwrap()).unwrap();
            assert_eq!(cfg["background"]["scene"], 2);
            tap(&mut app, 120., 90., &[]);
            tap(&mut app, 463., 32., &[]);
            tap(&mut app, 480., 131., &[]);
            tap(&mut app, 520., 260., &[]);
            tap(&mut app, 335., 101., &[]);
            tap(&mut app, 580., 31., &[]);
            tap(&mut app, 598., 30., &[]);
            let updated: serde_json::Value =
                serde_json::from_slice(&std::fs::read(&settings).unwrap()).unwrap();
            assert_eq!(updated["seconds"], 10);
            assert_eq!(updated["secondary"][0], "");
            assert_eq!(updated["slots"], cfg["slots"]);
            tap(&mut app, 120., 90., &[]);
            tap(&mut app, 528., 32., &[]);
            tap(&mut app, 480., 95., &[]);
            tap(&mut app, 274., 32., &[]);
            tap(&mut app, 120., 90., &[]);
            tap(&mut app, 528., 32., &[]);
            tap(&mut app, 480., 95., &[]);
            tap(&mut app, 595., 30., &["gpu-source:rotate10"]);
            tap(&mut app, 120., 90., &[]);
            tap(&mut app, 426., 95., &[]);
            assert!(app.clock.options.circuit());
            app.sync_tier_watch();
            app.sync_tier_watch();
            SENT.with_borrow(|ops| assert_eq!(ops, &["tier-live"]));
            tap(&mut app, 525., 158., &[]);
            assert!(!app.clock.options.follow_controller());
            app.sync_tier_watch();
            SENT.with_borrow(|ops| assert_eq!(ops, &["tier-stop"]));
            tap(&mut app, 274., 32., &[]);
            assert!(!app.clock.options.circuit());
            tap(&mut app, 120., 90., &[]);
            tap(&mut app, 426., 95., &[]);
            assert!(app.clock.options.follow_controller());
            tap(&mut app, 525., 158., &[]);
            tap(&mut app, 595., 30., &[]);
            assert!(app.clock.options.circuit());
            let persisted: serde_json::Value =
                serde_json::from_slice(&std::fs::read(&settings).unwrap()).unwrap();
            assert_eq!(persisted["background"], "circuit");
            assert_eq!(persisted["windows_power"], true);
            assert_eq!(persisted["slots"], cfg["slots"]);
            tap(&mut app, 120., 90., &[]);
            assert!(!app.clock.options.editing());
            assert!(app.clock.trends);
            tap(&mut app, 120., 160., &[]);
            assert!(!app.clock.trends);
            tap(&mut app, 320., 46., &["watch-power"]);
            assert!(app.page == Page::Power);
            tap(&mut app, 242., 328., &["watch-fan"]);
            assert!(app.page == Page::Cooling);
            tap(&mut app, 322., 178., &["fan-silent"]);
            tap(&mut app, 560., 326., &["watch-none"]);
            tap(&mut app, 529., 171., &["touch"]);
            tap(&mut app, 80., 326., &["watch-none"]);
            assert!(app.page == Page::Home);
            tap(&mut app, 546., 31., &[]);
            assert!(!app.light);
            assert!(app.clock.options.second_page());
            tap(&mut app, 120., 28., &[]);
            assert!(app.clock.options.editing());
            tap(&mut app, 314., 92., &[]);
            tap(&mut app, 595., 30., &[]);
            assert!(!app.clock.options.circuit());
            std::fs::remove_file(settings).unwrap();
            std::fs::remove_dir(dir).unwrap();
        }
    }
}

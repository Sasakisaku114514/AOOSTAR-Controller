use super::*;
const SUB: C = rgb(0xa2bfcd);
impl Desktop {
    fn chrome(&mut self, b: &Board, w: f32) {
        let x = 218.;
        let y = 44.;
        let ctx = b.ui.ctx();
        let drag = b.ui.interact(
            b.r(x, 0., w - x - 192., y * 2.),
            Id::new("drag"),
            Sense::click_and_drag(),
        );
        if drag.drag_started() {
            ctx.send_viewport_cmd(ViewportCommand::StartDrag);
        }
        let maximized = ctx.input(|i| i.viewport().maximized.unwrap_or(false));
        if drag.double_clicked() {
            ctx.send_viewport_cmd(ViewportCommand::Maximized(!maximized))
        }
        for (id, glyph, center) in [
            (
                "theme",
                if self.light { '\u{e708}' } else { '\u{e706}' },
                w - 169.,
            ),
            ("min", '\u{e921}', w - 115.),
            (
                "max",
                if maximized { '\u{e923}' } else { '\u{e922}' },
                w - 74.,
            ),
            ("close", '\u{e8bb}', w - 33.),
        ] {
            let r = b.r(center - 18., y - 18., 36., 36.);
            let hit = b.hit(id, r);
            if hit.hovered() {
                b.rect(
                    r,
                    8.,
                    if id == "close" {
                        rgb(0xcf4052)
                    } else {
                        b.t.line
                    },
                );
            }
            b.icon_at(
                r.center(),
                glyph,
                if id == "theme" { 19. } else { 14. },
                if hit.hovered() && id == "close" {
                    WHITE
                } else {
                    b.t.fg
                },
            );
            if hit.clicked() {
                match id {
                    "theme" => {
                        self.light = !self.light;
                        if self.hosted {
                            send(if self.light { "light" } else { "dark" })
                        }
                    }
                    "min" => ctx.send_viewport_cmd(ViewportCommand::Minimized(true)),
                    "max" => ctx.send_viewport_cmd(ViewportCommand::Maximized(!maximized)),
                    _ => ctx.send_viewport_cmd(ViewportCommand::Close),
                }
            }
        }
    }
    fn page_name(&self, page: Page) -> &'static str {
        if page == Page::Display && !self.frame.touch_mapping() {
            "屏幕管理"
        } else {
            MENU.iter().find(|m| m.0 == page).unwrap().2
        }
    }
    pub fn nav(&mut self, b: &Board) {
        let t = b.t;
        b.rect(b.r(0., 0., 218., 800.), 0., t.side);
        b.line((218., 0.), (218., 800.), 1., t.line);
        b.wordmark(&self.logo, b.r(0., 0., 218., 92.).center());
        b.text(28., 119., "工作台", 13., true, t.muted);
        b.text(28., 342., "设备管理", 13., true, t.muted);
        for (i, (page, glyph, _)) in MENU.iter().copied().enumerate() {
            let name = self.page_name(page);
            let cy = [164., 219., 274., 387., 442., 497., 750.][i];
            let r = b.r(16., cy - 23., 186., 46.);
            let response = b.hit(name, r);
            if response.clicked() {
                self.picking = false;
                self.page = page;
            }
            let active = self.page == page;
            if active || response.hovered() {
                b.rect(r, 10., if active { t.subtle } else { t.panel });
            }
            let c = if active {
                t.accent
            } else if response.hovered() {
                t.fg
            } else {
                t.muted
            };
            if active {
                b.rect(b.r(16., cy - 10., 3., 20.), 2., t.accent);
            }
            b.icon(47., cy, glyph, 19., c);
            b.fit(b.r(76., cy - 18., 120., 36.), name, 16., active, c);
        }
        let tile = b.r(18., 592., 182., 102.);
        let hit = b.hit("compact", tile);
        b.rect(tile, 13., t.panel);
        b.stroke(tile, 13., if hit.hovered() { t.accent } else { t.line });
        b.icon(46., 621., '\u{e7f4}', 21., t.accent);
        b.icon(174., 621., '\u{e8a7}', 15., t.muted);
        b.text(
            35.,
            659.,
            if self.frame.panel() {
                "G-FLIP 小窗"
            } else {
                "紧凑小窗"
            },
            17.,
            true,
            t.fg,
        );
        if hit.clicked() {
            self.route("compact")
        }
        b.line((20., 715.), (198., 715.), 1., t.line);
        let name = self.page_name(self.page);
        b.text(
            252.,
            44.,
            if self.picking { "选择机型" } else { name },
            26.,
            true,
            t.fg,
        );
        let service = self.online();
        b.dot(923., 45., 4., if service { t.accent } else { t.blue });
        b.text(
            937.,
            44.,
            if service {
                "设备服务已连接"
            } else if self.hosted {
                "等待设备服务"
            } else {
                "本机实时监控"
            },
            14.,
            false,
            t.muted,
        );
        b.line((1075., 32.), (1075., 56.), 1., t.line);
        self.chrome(b, 1280.);
    }
    fn hero(&mut self, b: &Board) {
        b.chip(251., 91., &self.logo);
        let model = if self.frame.model.is_empty() {
            "本机设备"
        } else {
            &self.frame.model
        };
        b.dot(284., 125., 4., ICE);
        b.fit(b.r(298., 110., 260., 30.), model, 15., true, ICE);
        if self.hosted {
            let r = b.r(572., 108., 114., 34.);
            let hit = b.hit("select-model", r);
            b.rect(
                r,
                8.,
                if hit.hovered() {
                    rgb(0x27626e)
                } else {
                    rgb(0x1b4755)
                },
            );
            b.text(586., 125., "选择机型", 14., true, ICE);
            b.icon(667., 125., '\u{e70d}', 12., ICE);
            if hit.clicked() {
                self.picker.reset();
                self.picking = true;
            }
        }
        b.fit(
            b.r(280., 139., 465., 56.),
            &self.live.cpu_name,
            31.,
            true,
            WHITE,
        );
        b.fit(
            b.r(281., 191., 476., 28.),
            &i18n::phrase(
                "{}  逻辑处理器     /     {}",
                &[
                    &self.live.cores.to_string(),
                    if self.frame.graphics.configured() {
                        self.frame.graphics.name()
                    } else {
                        &self.live.gpu_name
                    },
                ],
            ),
            16.,
            false,
            SUB,
        );
        let button = b.r(281., 236., 142., 38.);
        let response = b.hit("goto-monitor", button);
        b.rect(
            button,
            8.,
            if response.hovered() {
                rgb(0x26606c)
            } else {
                rgb(0x1b4755)
            },
        );
        b.text(298., 255., "查看性能", 15., true, ICE);
        b.icon(398., 255., '\u{e72a}', 15., ICE);
        if response.clicked() {
            self.page = Page::Monitor;
        }
        b.text(
            445.,
            255.,
            &i18n::phrase("运行时间   {}", &[&self.live.duration()]),
            14.,
            false,
            SUB,
        );
    }
    fn card_header(&self, b: &Board, x: f32, y: f32, glyph: char, label: &str, tint: C) {
        b.icon(x + 10., y, glyph, 20., tint);
        b.text(x + 33., y, label, 17., true, b.t.fg);
    }
    pub fn home(&mut self, b: &Board) {
        let t = b.t;
        self.hero(b);
        let cpu = b.r(251., 315., 483., 239.);
        b.panel(cpu);
        self.card_header(b, 276., 351., '\u{e9d9}', "CPU 占用", t.accent);
        let recent = &self.live.recent;
        let avg = recent.iter().flatten().copied().collect::<Vec<_>>();
        let avg = if avg.is_empty() {
            "正在采样".into()
        } else {
            i18n::phrase(
                "均值  {} %",
                &[&format!(
                    "{:.0}",
                    avg.iter().sum::<f64>() / avg.len() as f64
                )],
            )
        };
        b.text(610., 351., &avg, 14., false, t.muted);
        let cpu_text = percent(self.live.cpu);
        b.text(276., 408., &cpu_text, 46., true, t.fg);
        b.area(b.r(276., 457., 432., 70.), recent, t.accent);
        let ram = b.r(753., 315., 494., 239.);
        b.panel(ram);
        self.card_header(b, 777., 351., '\u{e7f8}', "内存", t.violet);
        let used = self.live.ram.map(|(u, total)| 100. * u / total);
        let (used_label, total_label) = match self.live.ram {
            Some((u, total)) => (format!("{u:.1} GB"), format!("{total:.1} GB")),
            None => ("—".into(), "—".into()),
        };
        b.arc(854., 451., 61., 100., 10., t.line);
        b.arc(854., 451., 61., used.unwrap_or_default(), 10., t.violet);
        b.center(854., 451., &percent(used), 26., true, t.fg);
        for (i, (name, value)) in [
            ("已使用", used_label),
            (
                "可用",
                self.live
                    .ram
                    .map(|(u, m)| format!("{:.1} GB", m - u))
                    .unwrap_or("—".into()),
            ),
            ("总容量", total_label),
        ]
        .into_iter()
        .enumerate()
        {
            let cy = 411. + i as f32 * 41.;
            b.text(955., cy, name, 15., false, t.muted);
            b.text(1102., cy, &value, 19., true, t.fg);
        }
        for (i, (name, glyph, tint, page)) in [
            ("系统盘", '\u{eda2}', t.blue, Page::Storage),
            ("散热状态", '\u{e81e}', t.accent, Page::Cooling),
            ("处理器功率", '\u{e945}', t.violet, Page::Power),
        ]
        .into_iter()
        .enumerate()
        {
            let x = 251. + i as f32 * 338.;
            let rect = b.r(x, 574., 320., 194.);
            let hit = b.hit(name, rect);
            b.panel(rect);
            if hit.hovered() {
                b.stroke(rect, 16., tint);
            }
            self.card_header(b, x + 24., 610., glyph, name, tint);
            b.icon(x + 285., 610., '\u{e76c}', 15., t.muted);
            if hit.clicked() {
                self.picking = false;
                self.page = page;
            }
            match i {
                0 => {
                    let usage = self.live.disk.map(|(_, u, m)| 100. * u / m);
                    let detail = if let Some((d, u, m)) = self.live.disk {
                        format!(
                            "{d}:    {}   /   {m:.0} GB",
                            i18n::phrase("{} GB 可用", &[&format!("{:.1}", m - u)])
                        )
                    } else {
                        "—".into()
                    };
                    b.text(x + 24., 662., &percent(usage), 32., true, t.fg);
                    b.rect(b.r(x + 24., 698., 270., 7.), 4., t.line);
                    if let Some(u) = usage {
                        b.rect(b.r(x + 24., 698., 2.7 * u as f32, 7.), 4., t.blue);
                    }
                    b.text(x + 24., 734., &detail, 14., false, t.muted);
                }
                1 => {
                    b.text(
                        x + 24.,
                        662.,
                        &self.reading("cpu.temperature.package", "°C"),
                        32.,
                        true,
                        t.fg,
                    );
                    b.text(x + 24., 708., "CPU 风扇", 14., false, t.muted);
                    b.text(
                        x + 146.,
                        708.,
                        &self.reading("fan.rpm.2", "RPM"),
                        16.,
                        true,
                        t.fg,
                    );
                    b.text(x + 24., 736., "SSD 风扇", 14., false, t.muted);
                    b.text(
                        x + 146.,
                        736.,
                        &self.reading("fan.rpm.3", "RPM"),
                        16.,
                        true,
                        t.fg,
                    );
                }
                _ => {
                    b.text(
                        x + 24.,
                        662.,
                        &self.reading("cpu.power.package", "W"),
                        32.,
                        true,
                        t.fg,
                    );
                    b.text(
                        x + 24.,
                        702.,
                        if self.online() {
                            "当前功耗模式"
                        } else {
                            "设备服务未连接"
                        },
                        15.,
                        false,
                        t.muted,
                    );
                    b.fit(
                        b.r(x + 24., 719., 269., 30.),
                        if self.online() {
                            &self.frame.power
                        } else {
                            "查看功率管理"
                        },
                        15.,
                        true,
                        t.violet,
                    );
                }
            }
        }
    }

    pub fn detail(&mut self, b: &Board) {
        let t = b.t;
        let online = self.online();
        if self.page == Page::Monitor && self.graphics_open {
            return self.graphics_page(b);
        }
        let (name, desc, button, action) = match self.page {
            Page::Monitor => (
                "处理器与内存",
                "实时占用与最近 60 次采样",
                "处理器详情",
                "cpu",
            ),
            Page::Storage => (
                "系统盘",
                "系统卷容量与设备健康状态",
                "所有物理盘与分区",
                "storage",
            ),
            Page::Cooling => (
                "散热与风扇",
                "设备控制由本机服务执行，保留温控保护和固件回退。",
                "打开风扇控制",
                "fan",
            ),
            Page::Power => (
                "功率与能效",
                "查看功率限制、温度和档位。应用设置前会检查设备能力。",
                "管理功率档位",
                "power",
            ),
            Page::Display => return self.display_page(b),
            Page::Settings => return self.settings_page(b),
            _ => return,
        };
        let header = b.r(251., 91., 996., 154.);
        b.panel(header);
        b.text(282., 139., name, 25., true, t.fg);
        b.text(282., 191., desc, 16., false, t.muted);
        if b.act("open", b.r(1017., 143., 198., 50.), button, true) {
            self.route(action)
        }
        if self.page == Page::Monitor {
            for (i, (tag, v, hist, c)) in [
                ("CPU 占用", self.live.cpu, &self.live.recent, t.accent),
                (
                    "内存占用",
                    self.live.ram.map(|(a, m)| 100. * a / m),
                    &self.live.mem_recent,
                    t.violet,
                ),
            ]
            .into_iter()
            .enumerate()
            {
                let x = 251. + i as f32 * 508.;
                b.panel(b.r(x, 267., 488., 269.));
                b.text(x + 28., 307., tag, 17., true, t.muted);
                b.text(x + 28., 361., &percent(v), 34., true, t.fg);
                b.area(b.r(x + 28., 407., 432., 95.), hist, c);
            }
            b.panel(b.r(251., 558., 996., 210.));
            b.fit(
                b.r(282., 585., 536., 43.),
                if self.frame.graphics.configured() {
                    self.frame.graphics.name()
                } else {
                    &self.live.gpu_name
                },
                23.,
                true,
                t.fg,
            );
            if self.hosted
                && b.act(
                    "choose-gpu",
                    b.r(838., 585., 180., 44.),
                    "显卡来源",
                    self.frame.graphics.multi(),
                )
            {
                self.graphics_open = true;
                self.graphics_page = 0;
            }
            if b.act("gpu", b.r(1036., 585., 178., 44.), "显卡详情", false) {
                self.route("gpu")
            }
            for (i, (label, key, unit)) in [
                ("GPU 占用", "gpu.igpu.load", "%"),
                ("核心温度", "gpu.igpu.temperature", "°C"),
                ("已用显存", "gpu.igpu.memory.used", "MB"),
            ]
            .into_iter()
            .enumerate()
            {
                let x = 282. + i as f32 * 318.;
                b.text(x, 666., label, 15., false, t.muted);
                b.text(x, 714., &self.reading(key, unit), 27., true, t.fg);
            }
            return;
        }
        let (left, right, hint, footer) = match self.page {
            Page::Storage => {
                let (used, free) = if let Some((_, a, m)) = self.live.disk {
                    (format!("{a:.1} GB"), format!("{:.1} GB", m - a))
                } else {
                    ("—".into(), "—".into())
                };
                (
                    ("已用容量", used),
                    ("可用容量", free),
                    "系统卷容量来自 Windows。物理盘健康状态以设备报告为准。",
                    "物理盘详细信息",
                )
            }
            Page::Cooling => (
                ("CPU 风扇", self.reading("fan.rpm.2", "RPM")),
                ("SSD 风扇", self.reading("fan.rpm.3", "RPM")),
                "选择安静、平衡或性能档位，也可以编辑风扇曲线。",
                "风扇控制权",
            ),
            _ => (
                ("处理器功率", self.reading("cpu.power.package", "W")),
                ("处理器温度", self.reading("cpu.temperature.package", "°C")),
                "功率上限由机型和温控状态决定。当前读数过期时停止显示。",
                "当前功耗模式",
            ),
        };
        for (i, (label, value)) in [left, right].into_iter().enumerate() {
            let x = 251. + i as f32 * 508.;
            b.panel(b.r(x, 267., 488., 231.));
            b.text(x + 30., 315., label, 18., true, t.muted);
            b.fit(b.r(x + 30., 344., 410., 90.), &value, 42., true, t.fg);
            b.rect(
                b.r(x + 30., 455., 49., 5.),
                2.,
                if i == 0 { t.accent } else { t.violet },
            );
        }
        if matches!(self.page, Page::Cooling | Page::Power) {
            self.presets(b);
            return;
        }
        b.panel(b.r(251., 520., 996., 247.));
        b.text(282., 573., footer, 20., true, t.fg);
        let state = if !online {
            "设备服务未连接"
        } else {
            match self.page {
                Page::Storage => "查看 SMART 与分区",
                Page::Cooling => &self.frame.fan,
                _ => &self.frame.power,
            }
        };
        b.fit(b.r(282., 596., 840., 55.), state, 24., true, t.accent);
        b.text(282., 697., hint, 16., false, t.muted);
    }

    fn presets(&mut self, b: &Board) {
        let t = b.t;
        let fan = self.page == Page::Cooling;
        let a = self.frame.actions.clone().unwrap_or_default();
        let watching = self.ready && self.hosted && self.watch == self.page;
        let enabled = watching && self.online() && if fan { a.fan } else { a.power };
        let selected = if fan { a.preset } else { a.tier };
        let title = if fan { "风扇策略" } else { "功率档位" };
        let hint = if !self.online() {
            "设备服务未连接，当前无法写入。"
        } else if !enabled {
            "等待有效读数或设备授权。"
        } else if fan {
            "应用档位后由软件接管风扇。"
        } else {
            "应用前将重新检查设备温度和功率范围。"
        };
        b.panel(b.r(251., 520., 996., 247.));
        b.text(282., 561., title, 20., true, t.fg);
        if fan
            && a.release
            && watching
            && self.received.is_some_and(|at| at.elapsed().as_secs() < 5)
            && b.act(
                "release",
                b.r(1028., 539., 184., 44.),
                "交还固件控制",
                false,
            )
        {
            self.pending = None;
            send("return-fan");
        }
        let tiers = ["silent", "balanced", "performance"];
        let labels = ["安静", "平衡", "性能"];
        if !enabled {
            self.pending = None
        }
        for (i, key) in tiers.iter().enumerate() {
            let box_ = b.r(282. + i as f32 * 317., 599., 297., 57.);
            let active = selected == *key && self.online();
            if enabled {
                if b.act(key, box_, labels[i], active) {
                    self.pending = Some(i);
                }
            } else {
                b.rect(box_, 9., t.bg);
                b.centered(
                    box_.center(),
                    labels[i],
                    FontId::proportional(16. * b.s),
                    t.muted,
                );
            }
            if self.pending == Some(i) {
                b.stroke(box_, 9., t.accent)
            }
        }
        if let Some(i) = self.pending {
            b.fit(
                b.r(282., 677., 590., 34.),
                &i18n::phrase("确认应用「{}」档位？", &[i18n::tr(labels[i])]),
                17.,
                true,
                t.fg,
            );
            b.fit(b.r(282., 713., 590., 30.), hint, 14., false, t.muted);
            if b.act("cancel", b.r(886., 687., 138., 48.), "取消", false) {
                self.pending = None;
            }
            if b.act("apply", b.r(1040., 687., 173., 48.), "确认应用", true) && enabled {
                send(&format!(
                    "{}-{}",
                    if fan { "fan" } else { "power" },
                    tiers[i]
                ));
                self.pending = None;
            }
        } else {
            let current = if fan {
                &self.frame.fan
            } else {
                &self.frame.power
            };
            let summary = if self.online() && !current.is_empty() {
                current.as_str()
            } else if enabled {
                "选择档位，确认后应用"
            } else {
                hint
            };
            b.fit(b.r(282., 677., 910., 34.), summary, 16., true, t.muted);
            let detail = if !self.online() {
                "连接恢复后自动更新可用操作。"
            } else if !a.message.is_empty() && i18n::tr(&a.message) != i18n::tr(summary) {
                &a.message
            } else {
                hint
            };
            if i18n::tr(detail) != i18n::tr(summary) {
                b.fit(b.r(282., 713., 910., 30.), detail, 15., false, t.muted);
            }
        }
    }
}
fn percent(n: Option<f64>) -> String {
    n.map(|v| format!("{v:.0} %")).unwrap_or_else(|| "—".into())
}

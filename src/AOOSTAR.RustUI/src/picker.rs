use crate::{
    draw::*,
    metrics::{Frame, Profile},
};
use eframe::egui::*;
use std::time::{Duration, Instant};

#[derive(Debug, PartialEq)]
pub enum Event {
    None,
    Close,
    Choose(String),
}

struct Request {
    sequence: u64,
    token: String,
    at: Instant,
}
#[derive(Default)]
pub struct Chooser {
    query: String,
    family: String,
    focus: Option<usize>,
    request_focus: bool,
    pending: Option<Request>,
    status: Option<(String, Instant, bool)>,
}

impl Chooser {
    pub fn reset(&mut self) {
        self.query.clear();
        self.family.clear();
        self.focus = None;
        self.request_focus = true;
        self.status = None;
    }

    fn select(&mut self, frame: &Frame, id: &str) -> Event {
        if self.pending.is_some() || (id != "auto" && frame.profile_name(id).is_none()) {
            return Event::None;
        }
        let sequence = frame
            .device
            .as_ref()
            .and_then(|d| d.receipt.as_ref())
            .map_or(0, |r| r.sequence);
        self.pending = Some(Request {
            sequence,
            token: id.to_owned(),
            at: Instant::now(),
        });
        self.status = None;
        Event::Choose(id.to_owned())
    }

    pub fn reconcile(&mut self, frame: &Frame) {
        let Some(p) = &self.pending else { return };
        let (text, success) = match frame.device.as_ref().and_then(|d| d.receipt.as_ref()) {
            Some(r) if r.sequence > p.sequence && p.token == r.target => match r.result.as_str() {
                "saved" if frame.selected == p.token => (
                    frame.profile_name(&p.token).map_or_else(
                        || "已恢复自动识别".to_owned(),
                        |name| crate::i18n::phrase("已保存  ·  {}", &[name]),
                    ),
                    true,
                ),
                "busy" => ("请先完成小窗中的确认，再选择机型".into(), false),
                _ => ("未能保存机型，请检查配置文件和写入权限".into(), false),
            },
            _ if p.at.elapsed() >= Duration::from_secs(5) => {
                ("未收到保存结果，请检查当前机型后重试".into(), false)
            }
            _ => return,
        };
        self.pending = None;
        self.status = Some((text, Instant::now(), success));
    }

    fn list<'a>(&self, frame: &'a Frame) -> Vec<&'a Profile> {
        let family = &self.family;
        let mut items: Vec<_> = frame
            .profiles
            .iter()
            .filter(|m| (family.is_empty() || &m.family == family) && m.matches(&self.query))
            .collect();
        // The banner already identifies the local machine. Keep families together until a search.
        if self.query.trim().is_empty() {
            return items;
        }
        items.sort_by_key(|m| {
            (
                !m.exact(&self.query),
                m.id != frame.detected,
                m.id != frame.selected,
                !frame.suggested(m),
            )
        });
        items
    }

    fn search(&mut self, b: &Board, fields: &mut Ui, profiles: &[Profile]) -> bool {
        let t = b.t;
        let search = b.r(251., 93., 871., 50.);
        b.rect(search, 11., t.panel);
        b.icon(276., 118., '\u{e721}', 18., t.muted);
        let before = self.query.clone();
        let edit = fields.put(
            b.r(298., 104., 780., 28.),
            TextEdit::singleline(&mut self.query)
                .hint_text(RichText::new(crate::i18n::tr("搜索型号、别名或 CPU")).color(t.muted))
                .text_color(t.fg)
                .font(FontId::proportional(b.s * 16.))
                .frame(false)
                .char_limit(64),
        );
        if self.request_focus
            || b.ui
                .input_mut(|i| i.consume_key(Modifiers::COMMAND, Key::F))
        {
            edit.request_focus();
            self.request_focus = false;
        }
        b.stroke(
            search,
            11.,
            if edit.has_focus() { t.accent } else { t.line },
        );
        if !self.query.is_empty() {
            let clear = b.hit("clear-search", b.r(1079., 98., 40., 40.));
            b.icon_at(clear.rect.center(), '\u{e711}', 14., t.muted);
            if clear.clicked() {
                self.query.clear();
                edit.request_focus();
            }
        }
        let mut families = vec![""];
        for profile in profiles {
            if !families.contains(&profile.family.as_str()) {
                families.push(profile.family.as_str());
            }
        }
        if !families.contains(&self.family.as_str()) {
            self.family.clear();
            self.focus = None;
        }
        let bar = b.r(251., 155., 996., 44.);
        b.rect(bar, 11., t.panel);
        b.stroke(bar, 11., t.line);
        let step = 988. / families.len() as f32;
        for (i, &family) in families.iter().enumerate() {
            let name = if family.is_empty() { "全部" } else { family };
            let x = 255. + i as f32 * step;
            let r = b.r(x, 159., step - 1., 36.);
            let hit = b.hit(&format!("model-group-{i}"), r);
            if hit.clicked() {
                self.family = family.to_owned();
                self.focus = None;
                self.status = None;
            }
            let active = self.family == family;
            if active || hit.hovered() {
                b.rect(r, 8., if active { t.subtle } else { t.line });
            }
            b.center(
                x + step * 0.5,
                177.,
                name,
                14.,
                active,
                if active { t.accent } else { t.fg },
            );
        }
        if before != self.query {
            self.focus = None;
            self.status = None;
        }
        edit.has_focus() || edit.lost_focus()
    }

    fn banner(&self, b: &Board, f: &Frame, ready: bool) -> bool {
        let t = b.t;
        let auto = f.selected == "auto";
        let detected = f.profile_name(&f.detected);
        let current = f.profile_name(&f.selected);
        let device = f.device.as_ref();
        let cpu = device.map_or("", |d| &d.processor);
        let available = device.map_or(0, |d| d.candidates.len());
        let info = if !ready {
            "正在等待控制中心响应".to_string()
        } else if let Some(model) = detected {
            if cpu.is_empty() {
                crate::i18n::phrase("本机  {}", &[model])
            } else {
                format!(
                    "{}    ·    {cpu}",
                    crate::i18n::phrase("本机  {}", &[model])
                )
            }
        } else if available > 0 {
            crate::i18n::phrase(
                "{} 对应 {} 款机型，请按机身标识选择",
                &[cpu, &available.to_string()],
            )
        } else {
            "未识别整机，请按机身标识选择".to_string()
        };
        let r = b.r(251., 211., 996., 54.);
        let hit = b.hit("auto-profile", r);
        b.rect(r, 12., if auto { t.subtle } else { t.panel });
        b.stroke(
            r,
            12.,
            if auto || hit.hovered() {
                t.accent
            } else {
                t.line
            },
        );
        b.icon(
            280.,
            238.,
            if auto { '\u{e9d9}' } else { '\u{e770}' },
            20.,
            t.accent,
        );
        let title = if auto {
            "自动识别".to_owned()
        } else {
            crate::i18n::phrase("已选  {}", &[current.unwrap_or("—")])
        };
        b.fit(b.r(305., 218., 230., 40.), &title, 18., true, t.fg);
        b.fit(b.r(548., 218., 524., 40.), &info, 15., false, t.muted);
        b.center_fit(
            b.r(1080., 218., 154., 40.),
            if auto { "已启用" } else { "恢复自动" },
            15.,
            true,
            t.accent,
        );
        hit.clicked() && !auto
    }

    pub fn show(&mut self, b: &Board, fields: &mut Ui, f: &Frame, cpu: &str, live: bool) -> Event {
        let t = b.t;
        let cpu = f
            .device
            .as_ref()
            .map(|d| d.processor.as_str())
            .filter(|name| !name.trim().is_empty())
            .unwrap_or(cpu);
        let ready = live && !f.profiles.is_empty();
        if b.act("picker-done", b.r(1138., 93., 109., 50.), "返回", false) {
            return Event::Close;
        }
        if b.ui.input(|i| i.key_pressed(Key::Escape)) {
            if self.query.is_empty() && self.family.is_empty() {
                return Event::Close;
            }
            self.reset();
        }
        let editing = self.search(b, fields, &f.profiles);
        let mut chosen = self.banner(b, f, ready).then_some("auto");
        let items = self.list(f);
        let n = items.len();
        if n == 0 {
            self.focus = None;
            b.center(
                749.,
                420.,
                if ready {
                    "没有找到匹配的机型"
                } else {
                    "当前无法读取机型目录"
                },
                20.,
                true,
                t.fg,
            );
            if ready
                && b.act(
                    "reset-filters",
                    b.r(668., 461., 162., 44.),
                    "清除筛选",
                    false,
                )
            {
                self.reset();
            }
        } else {
            let last = n - 1;
            let mut focus = self.focus.map(|x| x.min(last));
            b.ui.input(|i| {
                if i.key_pressed(Key::ArrowDown) {
                    focus = Some(focus.map_or(0, |x| (x + 3).min(last)));
                }
                if i.key_pressed(Key::ArrowUp) {
                    focus = Some(focus.map_or(last, |x| x.saturating_sub(3)));
                }
                if !editing || focus.is_some() {
                    if i.key_pressed(Key::ArrowRight) {
                        focus = Some(focus.map_or(0, |x| (x + 1).min(last)));
                    }
                    if i.key_pressed(Key::ArrowLeft) {
                        focus = Some(focus.map_or(0, |x| x.saturating_sub(1)));
                    }
                }
                if i.key_pressed(Key::Enter)
                    && let Some(index) = focus.or((n == 1).then_some(0))
                {
                    chosen = Some(&items[index].id);
                }
            });
            self.focus = focus;
        }

        let region = b.r(251., 277., 996., 468.);
        let mut grid = fields.new_child(UiBuilder::new().max_rect(region));
        ScrollArea::vertical()
            .id_salt("profile-list")
            .auto_shrink([false, false])
            .show(&mut grid, |ui| {
                let height = (n.div_ceil(3) as f32 * 68. - 8.).max(0.);
                let (area, _) = ui.allocate_exact_size(
                    vec2(ui.available_width(), height * b.layout.y),
                    Sense::hover(),
                );
                let g = b.section(ui, area.min);
                for (index, m) in items.iter().enumerate() {
                    let x = (index % 3) as f32 * 336.;
                    let y = (index / 3) as f32 * 68.;
                    let active = m.id == f.selected;
                    let found = m.id == f.detected;
                    let suggested = f.suggested(m);
                    let focus = self.focus == Some(index);
                    let r = g.r(x, y, 324., 60.);
                    let hit = g.hit(&format!("profile-{}", m.id), r);
                    if focus {
                        hit.scroll_to_me(None);
                    }
                    g.rect(r, 11., if active { t.subtle } else { t.panel });
                    g.stroke(
                        r,
                        11.,
                        if active || hit.hovered() || focus {
                            t.accent
                        } else {
                            t.line
                        },
                    );
                    let color = match m.family.as_str() {
                        "G-FLIP" | "MACO" => t.accent,
                        "NEX" | "WORK" => t.violet,
                        "GOD" | "GT37" => rgb(0xe58b65),
                        _ => t.blue,
                    };
                    g.rect(g.r(x + 16., y + 12., 4., 14.), 2., color);
                    g.fit(g.r(x + 30., y + 4., 179., 29.), &m.name, 18., true, t.fg);
                    if found || suggested {
                        g.center(
                            x + 245.,
                            y + 19.,
                            if found { "本机" } else { "同 CPU" },
                            13.,
                            true,
                            if found { t.accent } else { t.blue },
                        );
                    }
                    if active || focus || hit.hovered() {
                        g.icon(
                            x + 298.,
                            y + 19.,
                            if active { '\u{e73e}' } else { '\u{e72a}' },
                            16.,
                            t.accent,
                        );
                    }
                    let status = m.support_label(&self.query, cpu);
                    let summary = format!("{status}  ·  {}", m.cpu_summary(&self.query, cpu));
                    g.fit(
                        g.r(x + 17., y + 30., 288., 23.),
                        &summary,
                        14.,
                        false,
                        t.muted,
                    );
                    if hit.clicked() {
                        chosen = Some(&m.id);
                        self.focus = None;
                    }
                    hit.on_hover_text(if m.hardware.is_empty() {
                        &m.cpus
                    } else {
                        &m.hardware
                    });
                }
            });
        if let Some(id) = chosen
            && ready
        {
            return self.select(f, id);
        }
        let status = self
            .status
            .as_ref()
            .filter(|(_, at, ok)| !ok || at.elapsed() < Duration::from_secs(4));
        let (message, color) = if self.pending.is_some() {
            ("正在保存机型…", t.accent)
        } else if let Some((text, _, ok)) = status {
            (text.as_str(), if *ok { t.accent } else { t.violet })
        } else if f.selected != "auto" && f.detected != "auto" && f.selected != f.detected {
            (
                "手动选择与本机识别结果不同，硬件控制仍取决于实际设备。",
                t.violet,
            )
        } else {
            (
                "选择后自动保存   ·   方向键定位，Enter 确认，Esc 返回",
                t.muted,
            )
        };
        b.fit(b.r(252., 748., 815., 40.), message, 14., false, color);
        b.center_fit(
            b.r(1080., 748., 167., 40.),
            &crate::i18n::phrase(
                "{} / {} 款",
                &[&n.to_string(), &f.profiles.len().to_string()],
            ),
            14.,
            true,
            t.muted,
        );
        Event::None
    }
}

#[cfg(test)]
mod tests {
    use super::{Chooser, Event as Action};
    use crate::{
        draw::*,
        metrics::{DeviceInfo, Frame, Profile, ProfileUpdate},
    };
    use eframe::egui::{self, *};
    use std::time::Duration;

    fn sample() -> Frame {
        let profiles = [
            ("gem12plus", "GEM12+", "GEM12", "8845HS"),
            ("aoostaramd", "G-FLIP AMD", "G-FLIP", "HX370"),
            ("gt37", "GT37", "GT37", "HX370"),
            ("gem12", "GEM12", "GEM12", "7840HS"),
        ]
        .into_iter()
        .map(|(id, name, family, cpu)| Profile {
            id: id.into(),
            view_only: matches!(id, "gody" | "godz" | "aoostarintel" | "gem12intel"),
            monitor_cpus: Vec::new(),
            name: name.into(),
            cpus: cpu.into(),
            hardware: String::new(),
            family: family.into(),
            search: format!("{name} {id} {cpu}"),
        })
        .collect();
        Frame {
            profiles,
            selected: "auto".into(),
            detected: "auto".into(),
            device: Some(DeviceInfo {
                processor: "HX370".into(),
                candidates: vec!["gt37".into(), "aoostaramd".into()],
                ..Default::default()
            }),
            ..Default::default()
        }
    }
    #[test]
    fn search_ranks_a_full_name_above_variants_and_hints_never_select() {
        let mut c = Chooser::default();
        let f = sample();
        assert_eq!(c.list(&f)[0].id, "gem12plus");
        assert_eq!(f.selected, "auto");
        c.query = "gem12".into();
        assert_eq!(c.list(&f)[0].id, "gem12");
        c.query = "GEM 12+".into();
        assert_eq!(c.list(&f).len(), 1);
        c.family = "G-FLIP".into();
        assert!(c.list(&f).is_empty());
        c.reset();
        assert_eq!(c.list(&f).len(), 4);
    }
    #[test]
    fn series_filters_match_the_entire_product_line() {
        let mut frame = sample();
        frame.detected = "gt37".into();
        let mut picker = Chooser::default();
        assert_eq!(picker.list(&frame)[0].id, "gem12plus");
        let mut pro = frame.profiles[0].clone();
        pro.id = "gem12pro".into();
        pro.cpus = "8845HS / PRO 8845HS / HX370 / 6900HX".into();
        assert_eq!(pro.cpu_summary("", "6850H"), "Zen 3+ / Zen 4 / Zen 5");
        assert!(pro.cpu_summary("8845HS", "").starts_with("8845HS"));
        picker.family = "GEM12".into();
        assert_eq!(picker.list(&frame).len(), 2);
        picker.query = "7840HS".into();
        assert_eq!(picker.list(&frame)[0].id, "gem12");
        picker.reset();
        assert_eq!(picker.list(&frame).len(), 4);
    }

    #[test]
    fn saves_wait_for_matching_receipt_and_handle_timeout_or_rejection() {
        let mut c = Chooser::default();
        let mut f = sample();
        let ack = |sequence, result: &str| {
            Some(ProfileUpdate {
                sequence,
                target: "gt37".into(),
                result: result.into(),
            })
        };
        f.device.as_mut().unwrap().receipt = ack(9, "saved");
        assert_eq!(c.select(&f, "wtrmax"), Action::None);
        assert_eq!(c.select(&f, "gt37"), Action::Choose("gt37".into()));
        c.reconcile(&f);
        assert!(c.pending.is_some());
        assert_eq!(c.select(&f, "auto"), Action::None);
        f.device.as_mut().unwrap().receipt = ack(10, "failed");
        c.reconcile(&f);
        assert!(!c.status.as_ref().unwrap().2);
        c.select(&f, "gt37");
        f.selected = "gt37".into();
        f.device.as_mut().unwrap().receipt = ack(11, "saved");
        c.reconcile(&f);
        assert!(c.status.as_ref().unwrap().2);
        c.select(&f, "auto");
        c.pending.as_mut().unwrap().at -= Duration::from_secs(6);
        c.reconcile(&f);
        assert!(!c.status.as_ref().unwrap().2);
        assert!(c.pending.is_none());
    }

    #[test]
    fn keyboard_and_pointer_navigation_use_filtered_items() {
        let f = sample();
        let ctx = Context::default();
        fonts(&ctx);
        let mut c = Chooser::default();
        c.reset();
        let render = |c: &mut Chooser, events: Vec<egui::Event>| {
            let mut action = Action::None;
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
                            let mut fields = ui.new_child(UiBuilder::new());
                            let b = Board::new(ui, palette(false), 1280., 800.);
                            let result = c.show(&b, &mut fields, &f, "HX370", true);
                            if result != Action::None {
                                action = result;
                            }
                        });
                },
            );
            action
        };
        let key = |key| {
            [true, false]
                .into_iter()
                .map(|pressed| egui::Event::Key {
                    key,
                    physical_key: None,
                    pressed,
                    repeat: false,
                    modifiers: Modifiers::NONE,
                })
                .collect::<Vec<_>>()
        };
        render(&mut c, vec![]);
        render(&mut c, vec![]);
        render(&mut c, vec![egui::Event::Text("HX 370".to_owned())]);
        assert_eq!(c.query, "HX 370");
        assert_eq!(render(&mut c, key(Key::Enter)), Action::None);
        render(&mut c, key(Key::ArrowDown));
        render(&mut c, key(Key::ArrowRight));
        assert_eq!(
            render(&mut c, key(Key::Enter)),
            Action::Choose("gt37".into())
        );
        c.pending = None;
        assert_eq!(render(&mut c, key(Key::Escape)), Action::None);
        assert!(c.query.is_empty());
        let click = |c: &mut Chooser, pos| {
            render(c, vec![egui::Event::PointerMoved(pos)]);
            let button = |pressed| {
                vec![egui::Event::PointerButton {
                    pos,
                    button: PointerButton::Primary,
                    pressed,
                    modifiers: Modifiers::NONE,
                }]
            };
            render(c, button(true));
            render(c, button(false))
        };
        click(&mut c, pos2(1100., 177.));
        assert_eq!(c.family, "GT37");
        assert_eq!(
            click(&mut c, pos2(340., 308.)),
            Action::Choose("gt37".into())
        );
    }
}

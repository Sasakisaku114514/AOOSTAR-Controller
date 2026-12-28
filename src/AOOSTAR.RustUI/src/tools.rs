use super::*;
use serde::Deserialize;
#[path = "confirmation.rs"]
mod confirmation;
#[path = "fan.rs"]
mod fan;
#[path = "forms.rs"]
mod forms;
use serde_json::json;

#[derive(Clone, Default, Deserialize)]
#[serde(default)]
pub(super) struct Console {
    pub(super) monitor_only: bool,
    page: String,
    title: String,
    status: String,
    rows: Vec<Row>,
    actions: Vec<Action>,
    points: Vec<Point>,
    labels: Vec<String>,
    question: String,
    prompt: Option<Prompt>,
    min: f64,
    max: f64,
    watts: f64,
    name: String,
    signed_in: bool,
    editable: bool,
    pub(super) layout: Option<devices::Layout>,
    offset_x: i32,
    offset_y: i32,
    busy: bool,
    pub warning: String,
    pub progress: String,
    pub offer: String,
    elapsed: u64,
    manual: bool,
    fans_linked: bool,
    fan_protected: bool,
    mode: String,
    profile_status: String,
    editor_revision: u64,
    curve_applied: bool,
    template: String,
    issue_url: String,
    feedback_email: String,
    floor: f64,
    ceiling: f64,
}
#[derive(Clone, Deserialize)]
struct Prompt {
    title: String,
    body: String,
    yes: String,
    no: String,
}
#[derive(Clone, Deserialize)]
struct Row {
    #[serde(default)]
    controls: Vec<String>,
    label: String,
    value: String,
    op: String,
    index: i32,
    active: bool,
}
#[derive(Clone, Deserialize)]
struct Action {
    op: String,
    label: String,
    enabled: bool,
    active: bool,
    confirm: String,
}
#[derive(Clone, Copy, PartialEq, Debug, serde::Serialize, Deserialize)]
struct Point {
    x: f64,
    y: f64,
}
impl Console {
    pub(super) fn has_prompt(&self) -> bool {
        self.prompt.is_some()
    }
    fn label(&self, i: usize) -> &str {
        self.labels.get(i).map_or("", String::as_str)
    }
}
#[derive(Default)]
pub(super) struct Tools {
    page: String,
    confirm: Option<Action>,
    answered: Option<String>,
    watts: Option<f64>,
    name: Option<String>,
    offset: Option<[i32; 2]>,
    revision: Option<i32>,
    email: String,
    secret: String,
    feedback: String,
    pub editor: fan::Editor,
    pending: Option<Instant>,
    gif_picker: Option<photo::GifPicker>,
}

impl Tools {
    pub(super) fn language_changed(&mut self) {
        self.confirm = None;
    }
    pub(super) fn apply_layout(&mut self, c: &Console, x: i32, y: i32) {
        if let Some(layout) = c.layout {
            send(&format!(
                "ui:{}",
                json!({"page":c.page,"op":"offset","index":layout.revision,"x":x,"y":y})
            ));
            self.pending = Some(Instant::now());
        }
    }
    pub fn open(&mut self, op: &str) {
        *self = Self {
            page: op.into(),
            editor: std::mem::take(&mut self.editor),
            ..Self::default()
        };
    }
    pub fn close(&mut self) {
        if !self.page.is_empty() {
            send("view-close");
        }
        self.editor.profiles = false;
        *self = Self {
            editor: std::mem::take(&mut self.editor),
            ..Self::default()
        };
    }
    pub fn active(&self) -> bool {
        !self.page.is_empty()
    }
    fn submit(&mut self, c: &Console, op: &str, index: i32, x: i32, y: i32) {
        let (text, secret) = match op {
            "login" | "register" => (self.email.clone(), std::mem::take(&mut self.secret)),
            "feedback" => (self.feedback.clone(), String::new()),
            "save" | "copy" => (
                self.name.clone().unwrap_or_else(|| c.name.clone()),
                String::new(),
            ),
            _ => (String::new(), String::new()),
        };
        if matches!(op, "logout" | "switch") {
            self.feedback.clear();
            self.email.clear();
            self.secret.clear();
        }
        if matches!(op, "profile" | "revert" | "delete") || op.starts_with("template-") {
            self.name = None;
        }
        let mut cmd = json!({"page":self.page,"op":op,"index":index,"x":x,"y":y,"text":text,"secret":secret,"question":c.question});
        if op == "boot" && self.page == "power" {
            let Some(toggle) = c.actions.iter().find(|a| a.op == op && a.enabled) else {
                return;
            };
            cmd["enabled"] = json!(!toggle.active);
        }
        if matches!(op, "curve" | "save" | "copy") && self.page == "fan" {
            cmd["editor_revision"] = json!(c.editor_revision);
            cmd["points"] = json!(self.editor.draft());
        }
        send(&format!("ui:{cmd}"));
        self.pending = (self.page != "power").then(Instant::now);
    }
    fn trigger(&mut self, c: &Console, op: &str) {
        let [x, y] = match op {
            "power-custom" => {
                self.watts = if self.watts.is_none() && c.min > 0. && c.max >= c.min {
                    Some(c.watts.clamp(c.min, c.max))
                } else {
                    None
                };
                return;
            }
            "watts" => {
                let Some(w) = self
                    .watts
                    .take()
                    .filter(|w| c.min > 0. && (c.min..=c.max).contains(w))
                else {
                    return;
                };
                [w.round() as i32, 0]
            }
            "power-silent" | "power-balanced" | "power-performance" | "undo" => {
                self.watts = None;
                [0, 0]
            }
            "offset" => self.offset.unwrap_or([c.offset_x, c.offset_y]),
            _ => [0, 0],
        };
        if op == "offset" {
            self.apply_layout(c, x, y);
            self.offset = None;
        } else {
            self.submit(c, op, -1, x, y);
        }
    }
    fn preference_row(&mut self, ui: &mut Ui, b: &Board, c: &Console, row: &Row) {
        let s = b.s;
        let t = b.t;
        let (area, _) = ui.allocate_exact_size(vec2(ui.available_width(), 94. * s), Sense::hover());
        let b = b.section(ui, area.min);
        b.rect(area, 12., t.bg);
        let mid = area.center().y;
        let toggle = row.controls.len() == 1;
        let left = if toggle {
            area.right() - 86. * s
        } else {
            area.left() + area.width() * 0.36
        };
        let text = |y: f32| {
            Rect::from_min_max(
                pos2(area.left() + 22. * s, y - 13. * s),
                pos2(left - 16. * s, y + 13. * s),
            )
        };
        let heading = if row.value.is_empty() {
            mid
        } else {
            mid - 14. * s
        };
        b.fit_raw(text(heading), &row.label, 18., true, t.fg);
        if !row.value.is_empty() {
            b.fit_raw(text(mid + 15. * s), &row.value, 15., false, t.muted);
        }
        let step = (area.right() - left - 10. * s) / row.controls.len() as f32;
        for (i, op) in row.controls.iter().enumerate() {
            let Some(a) = c.actions.iter().find(|a| a.op == *op) else {
                continue;
            };
            let rect = Rect::from_center_size(
                pos2(left + (i as f32 + 0.5) * step, mid),
                vec2(step - 10. * s, 46. * s),
            );
            let enabled = ui.is_enabled() && self.can_trigger(c, a);
            let hit = ui.interact(
                if toggle { area } else { rect },
                ui.id().with(op),
                if enabled {
                    Sense::click()
                } else {
                    Sense::hover()
                },
            );
            let hit = if enabled {
                hit.on_hover_cursor(CursorIcon::PointingHand)
            } else {
                hit
            };
            let highlight = if enabled { t.accent } else { t.muted };
            if toggle {
                let track = Rect::from_center_size(rect.center(), vec2(54., 30.) * s);
                b.rect(track, 15., if a.active { highlight } else { t.line });
                let dx = if a.active { 12. } else { -12. };
                b.p.circle_filled(
                    track.center() + vec2(dx * s, 0.),
                    11. * s,
                    if a.active { t.bg } else { t.fg },
                );
                if hit.hovered() && enabled {
                    b.stroke(area, 12., t.accent);
                }
            } else {
                b.rect(rect, 9., if a.active { t.subtle } else { t.panel });
                b.stroke(
                    rect,
                    9.,
                    if a.active || (enabled && hit.hovered()) {
                        highlight
                    } else {
                        t.line
                    },
                );
                let fg = if a.active {
                    highlight
                } else if enabled {
                    t.fg
                } else {
                    t.muted
                };
                b.center_fit_raw(rect.shrink(7. * s), &a.label, 15., a.active, fg);
            }
            if enabled && hit.clicked() && (toggle || !a.active) {
                if self.page == "usb-panel" && op == "gif-import" {
                    self.gif_picker = Some(photo::pick_gif(ui.ctx().clone(), a.label.clone()));
                } else if a.confirm.is_empty() {
                    self.trigger(c, op);
                } else {
                    self.confirm = Some(a.clone());
                }
            }
        }
    }

    fn poll_gif_picker(&mut self) {
        let Some(picker) = &self.gif_picker else {
            return;
        };
        let result = match picker.try_recv() {
            Err(std::sync::mpsc::TryRecvError::Empty) => return,
            result => result,
        };
        self.gif_picker = None;
        if self.page != "usb-panel" || matches!(result, Ok(Ok(None))) {
            return;
        }
        let path = match result {
            Ok(Ok(Some(path))) => path.into_os_string().into_string().ok(),
            _ => None,
        };
        // Keep the request within the host's line limit. Cancellation never sends a command.
        let request = path.map(|text| {
            format!(
                "ui:{}",
                json!({"page":"usb-panel","op":"gif-import","text":text})
            )
        });
        if let Some(op) = request.filter(|s| s.len() <= 16000) {
            send(&op);
            self.pending = Some(Instant::now());
        } else {
            send(r#"ui:{"page":"usb-panel","op":"gif-picker-error"}"#);
        }
    }

    fn can_trigger(&self, c: &Console, a: &Action) -> bool {
        a.enabled
            && (a.op != "gif-import" || self.gif_picker.is_none())
            && !c.busy
            && self
                .pending
                .is_none_or(|p| p.elapsed() > Duration::from_millis(350))
    }

    fn contents(&mut self, ui: &mut Ui, b: &Board, c: &Console) {
        let s = b.s;
        let t = b.t;
        let width = ui.available_width();
        match self.page.as_str() {
            "power" if self.watts.is_some() => {
                if let (Some(mut watts), Some(apply)) =
                    (self.watts, c.actions.iter().find(|a| a.op == "watts"))
                {
                    let frame = egui::Frame::NONE
                        .fill(t.subtle)
                        .corner_radius(12.)
                        .inner_margin(Margin::same((16. * s).round() as i8));
                    frame.show(ui, |ui| {
                        ui.visuals_mut().widgets.inactive.bg_fill = t.line;
                        ui.visuals_mut().widgets.active.bg_fill = t.line;
                        ui.visuals_mut().widgets.hovered.bg_fill = t.line;
                        ui.set_min_width((width - 34. * s).max(0.));
                        ui.horizontal_wrapped(|ui| {
                            if let Some(mode) = c.actions.iter().find(|a| a.op == "power-custom") {
                                ui.label(RichText::new(&mode.label).strong().color(t.accent));
                            }
                        });
                        ui.add_space(8. * s);
                        ui.horizontal(|ui| {
                            if c.max > c.min {
                                ui.spacing_mut().slider_width = (width - 350. * s).max(60. * s);
                                ui.add(
                                    Slider::new(&mut watts, c.min..=c.max)
                                        .step_by(1.)
                                        .fixed_decimals(0)
                                        .suffix(" W"),
                                );
                            } else {
                                ui.label(format!("{watts:.0} W"));
                            }
                            self.watts = Some(watts);
                            ui.with_layout(Layout::right_to_left(Align::Center), |ui| {
                                let button =
                                    Button::new(RichText::new(&apply.label).strong().color(t.bg))
                                        .fill(t.accent)
                                        .corner_radius(9.)
                                        .min_size(vec2(126. * s, 43. * s));
                                if ui.add_enabled(self.can_trigger(c, apply), button).clicked() {
                                    self.trigger(c, "watts");
                                }
                            });
                        });
                    });
                }
            }
            "fan" => self.profile_form(ui, b, c),
            "display" | "touch" if c.actions.iter().any(|a| a.op == "offset") => {
                let [x, y] = self.offset.get_or_insert([c.offset_x, c.offset_y]);
                ui.horizontal(|ui| {
                    ui.label(c.label(7));
                    ui.add(DragValue::new(x).prefix("X  ").range(-32768..=32767));
                    ui.add(DragValue::new(y).prefix("Y  ").range(-32768..=32767));
                });
            }
            _ => (),
        }
        if self.page != "power" {
            for row in c.rows.iter().filter(|row| !row.controls.is_empty()) {
                self.preference_row(ui, b, c, row);
            }
        }
        if !c.actions.is_empty()
            && (self.page != "power" || c.actions.iter().any(|a| a.op == "undo"))
        {
            ui.add_space(7. * s);
            ui.horizontal_wrapped(|ui| {
                for a in &c.actions {
                    if c.rows.iter().any(|r| r.controls.contains(&a.op)) {
                        continue;
                    }
                    if self.page == "fan"
                        && (!c.template.is_empty()
                            || !c.manual
                            || !matches!(a.op.as_str(), "save" | "copy" | "delete" | "revert"))
                    {
                        continue;
                    }
                    if a.op.starts_with("power-") || a.op.starts_with("fan-") || a.op == "watts" {
                        continue;
                    }
                    let primary = matches!(a.op.as_str(), "save" | "curve" | "mode");
                    let fill = if !a.enabled {
                        t.bg
                    } else if primary {
                        t.accent
                    } else if a.active {
                        t.accent.gamma_multiply(0.2)
                    } else {
                        t.subtle
                    };
                    let fg = if !a.enabled {
                        t.muted
                    } else if primary {
                        t.bg
                    } else if a.active {
                        t.accent
                    } else {
                        t.fg
                    };
                    let button = Button::new(RichText::new(&a.label).color(fg))
                        .fill(fill)
                        .stroke(Stroke::new(s, if a.active { t.accent } else { t.line }))
                        .corner_radius(9.)
                        .min_size(vec2(104. * s, 43. * s));
                    if ui.add_enabled(self.can_trigger(c, a), button).clicked() {
                        if !a.confirm.is_empty() {
                            self.confirm = Some(a.clone());
                        } else {
                            self.trigger(c, &a.op);
                        }
                    }
                }
            });
            ui.add_space(8. * s);
        }
        if self.page == "fan" {
            ui.add_space(5. * s);
            ui.separator();
            ui.horizontal_wrapped(|ui| {
                ui.label(RichText::new(c.label(27)).size(18. * s).strong());
                ui.label(RichText::new(&c.profile_status).color(t.muted));
            });
            if !c.rows.iter().any(|r| r.op == "profile") {
                ui.add_space(16. * s);
                ui.label(RichText::new(c.label(28)).color(t.muted));
            }
        }
        if c.rows.is_empty() && c.actions.is_empty() {
            ui.label(c.label(8));
        }
        if self.page == "power" && self.watts.is_some() {
            ui.add_space(6. * s);
        }
        for (i, r) in c.rows.iter().enumerate() {
            if self.page == "power" && !r.controls.is_empty() {
                self.preference_row(ui, b, c, r);
            }
            if !r.controls.is_empty() || (self.page == "fan" && r.op != "profile") {
                continue;
            }
            let tint = if r.active { t.accent } else { t.fg };
            let interactive = !r.op.is_empty();
            let (area, response) = ui.allocate_exact_size(
                vec2(width, 45. * s),
                if interactive {
                    Sense::click()
                } else {
                    Sense::hover()
                },
            );
            if interactive && response.clicked() {
                self.submit(c, &r.op, r.index, 0, 0);
            }
            let paint = ui.painter();
            if r.active || (interactive && response.hovered()) || i % 2 == 0 {
                paint.rect_filled(
                    area,
                    8.,
                    if r.active {
                        t.accent.gamma_multiply(0.12)
                    } else {
                        t.subtle
                    },
                );
            }
            let row = b.section(ui, area.min);
            let label_w = width * 0.34;
            let cell = |x, w| Rect::from_min_size(area.min + vec2(x, 0.), vec2(w, area.height()));

            row.fit_raw(
                cell(15. * s, label_w - 24. * s),
                &r.label,
                16.,
                false,
                if r.active { t.accent } else { t.muted },
            );
            row.fit_raw(
                cell(label_w, width - label_w - 40. * s),
                &r.value,
                17.,
                true,
                tint,
            );
            if interactive {
                row.icon_at(
                    area.right_center() - vec2(20. * s, 0.),
                    if r.active { '\u{e73e}' } else { '\u{e76c}' },
                    15.,
                    t.accent,
                );
            }
        }
    }
    fn controls(&mut self, b: &Board, c: &Console, signals: &[(&str, String)]) {
        let t = b.t;
        for (i, (label, value)) in signals.iter().enumerate() {
            let x = if i == 0 { 712. } else { 973. };
            b.fit(b.r(x, 110., 120., 28.), label, 15., false, t.muted);
            b.fit_raw(
                b.r(x, 137., 196., 31.),
                value,
                22.,
                true,
                if i == 0 { t.accent } else { t.violet },
            );
        }
        for (i, a) in c
            .actions
            .iter()
            .filter(|a| a.op.starts_with("power-"))
            .take(4)
            .enumerate()
        {
            let x = 279. + i as f32 * 238.;
            let rect = b.r(x, 188., 226., 76.);
            let hit = b.hit(&a.op, rect);
            let tint = [t.blue, t.accent, t.violet, t.accent][i];
            let enabled = self.can_trigger(c, a) && c.progress.is_empty() && self.confirm.is_none();
            let custom = a.op == "power-custom";
            let editing = custom && self.watts.is_some();
            b.rect(
                rect,
                12.,
                if a.active {
                    tint.gamma_multiply(0.14)
                } else {
                    t.bg
                },
            );
            b.stroke(
                rect,
                12.,
                if a.active || editing || hit.hovered() && enabled {
                    tint
                } else {
                    t.line
                },
            );
            let ink = if enabled || a.active { tint } else { t.muted };
            if custom {
                b.icon(x + 30., 226., '\u{e70f}', 20., ink);
            } else {
                for j in 0..3 {
                    let h = 9. + 7. * j as f32;
                    b.rect(
                        b.r(x + 18. + 9. * j as f32, 237. - h, 5., h),
                        2.,
                        if j <= i { ink } else { t.line },
                    );
                }
            }
            b.fit_raw(
                b.r(x + 54., 206., 143., 40.),
                &a.label,
                18.,
                true,
                if enabled || a.active { t.fg } else { t.muted },
            );
            if a.active {
                b.icon(x + 204., 226., '\u{e73e}', 17., tint);
            }
            if hit.clicked() && enabled {
                self.trigger(c, &a.op);
            }
        }
    }
    fn progress(&self, b: &Board, c: &Console) {
        let t = b.t;
        if c.progress.is_empty() || (self.page == "power" && c.elapsed == 0) {
            return;
        }
        let elapsed = c.elapsed;
        b.rect(b.r(279., 684., 940., 66.), 10., t.subtle);
        b.fit_raw(b.r(299., 688., 760., 45.), &c.progress, 17., true, t.fg);
        b.fit_raw(
            b.r(1106., 687., 100., 45.),
            &format!("{elapsed} s"),
            18.,
            true,
            t.accent,
        );
        let phase = b.ui.input(|i| i.time as f32 * 1.8).sin() * 0.5 + 0.5;
        b.rect(b.r(297., 735., 904., 4.), 2., t.line);
        b.rect(b.r(297. + phase * 750., 735., 154., 4.), 2., t.accent);
        b.ui.ctx().request_repaint_after(Duration::from_millis(33));
    }
    pub fn show(
        &mut self,
        b: &Board,
        fields: &mut Ui,
        c: &Console,
        live: bool,
        signals: &[(&str, String)],
    ) {
        let t = b.t;
        let s = b.s;
        if live && self.page == c.page && !c.busy && c.prompt.is_none() {
            self.poll_gif_picker();
        }
        let revision = c.layout.map(|l| l.revision);
        if revision != self.revision {
            self.offset = None;
            self.revision = revision;
        }
        b.panel(b.r(251., 91., 996., 676.));
        if !live || self.page != c.page || !c.progress.is_empty() || c.prompt.is_some() {
            self.confirm = None;
        }
        if self.page == "power"
            && (!live
                || self.page != c.page
                || c.min <= 0.
                || c.max < c.min
                || self.watts.is_some_and(|w| !(c.min..=c.max).contains(&w))
                || !c
                    .actions
                    .iter()
                    .any(|a| a.op == "power-custom" && a.enabled))
        {
            self.watts = None;
        }
        let control = matches!(self.page.as_str(), "power" | "fan");
        if !control
            && (b.act(
                "back-to-page",
                b.r(278., 116., 125., 45.),
                if c.label(0).is_empty() {
                    "←"
                } else {
                    c.label(0)
                },
                false,
            ) || b.ui.input(|i| i.key_pressed(Key::Escape)))
        {
            self.close();
            return;
        }
        if !live || self.page != c.page {
            b.center(
                749.,
                420.,
                if live { "…" } else { "等待设备服务" },
                20.,
                true,
                t.muted,
            );
            return;
        }
        if control && c.monitor_only {
            self.pending = None;
            self.confirm = None;
            self.watts = None;
            b.fit(
                b.r(283., 120., 560., 44.),
                if self.page == "fan" {
                    "风扇监控"
                } else {
                    "功率监控"
                },
                25.,
                true,
                t.fg,
            );
            b.rect(
                b.r(943., 120., 270., 43.),
                21.,
                t.accent.gamma_multiply(0.12),
            );
            b.center_fit_raw(b.r(957., 120., 242., 43.), &c.title, 16., true, t.accent);
            b.fit_raw(b.r(283., 168., 920., 36.), &c.status, 17., false, t.muted);
            for (i, (label, value)) in signals.iter().take(4).enumerate() {
                let x = 283. + (i % 2) as f32 * 476.;
                let y = 222. + (i / 2) as f32 * 216.;
                b.rect(b.r(x, y, 455., 195.), 16., t.subtle);
                let tint = [t.accent, t.violet, t.blue, t.fg][i];
                b.fit(b.r(x + 28., y + 22., 401., 45.), label, 19., false, t.muted);
                b.fit_raw(b.r(x + 28., y + 74., 401., 90.), value, 42., true, tint);
            }
            b.center_fit(
                b.r(284., 668., 930., 57.),
                "此配置仅监控参数，不调整功耗或风扇。",
                16.,
                false,
                t.muted,
            );
            return;
        }
        let chart = self.page == "fan" && self.fan_panel(b, c, signals);
        if !chart {
            let title_rect = if control {
                b.r(279., 110., 410., 57.)
            } else {
                b.r(427., 110., 787., 57.)
            };
            if self.page != "fan" {
                b.fit_raw(title_rect, &c.title, 23., true, t.fg);
            }
            if self.page == "power" {
                self.controls(b, c, signals);
            }
            let top = if self.page == "power" { 287. } else { 184. };
            let bottom = if c.status.is_empty() && c.progress.is_empty() {
                740.
            } else {
                670.
            };
            let content = b.r(279., top, 940., bottom - top);
            if self.page == "account" {
                self.account_form(b, fields, c);
            } else {
                fields.scope_builder(
                    UiBuilder::new()
                        .id_salt(("detail", &self.page))
                        .max_rect(content),
                    |ui| {
                        ui.set_clip_rect(content);
                        if !c.progress.is_empty() && control {
                            disable_in_theme(ui, t);
                        }
                        ui.set_min_width(content.width());
                        *ui.visuals_mut() = if t.bg.r() < 128 {
                            Visuals::dark()
                        } else {
                            Visuals::light()
                        };
                        ui.visuals_mut().override_text_color = Some(t.fg);
                        ui.visuals_mut().widgets.inactive.weak_bg_fill = t.subtle;
                        ui.visuals_mut().widgets.inactive.bg_stroke = Stroke::new(s, t.line);
                        ui.visuals_mut().widgets.hovered.weak_bg_fill =
                            t.accent.gamma_multiply(0.25);
                        ui.visuals_mut().widgets.hovered.bg_fill = t.subtle;
                        ui.visuals_mut().widgets.hovered.fg_stroke.color = t.fg;
                        ui.visuals_mut().widgets.active.weak_bg_fill = t.subtle;
                        ui.visuals_mut().widgets.active.fg_stroke.color = t.fg;
                        ui.visuals_mut().widgets.noninteractive.bg_fill = t.panel;
                        ui.visuals_mut().slider_trailing_fill = true;
                        ui.visuals_mut().extreme_bg_color = t.subtle;
                        ui.visuals_mut().widgets.inactive.bg_fill = t.subtle;
                        ui.visuals_mut().widgets.inactive.fg_stroke.color = t.accent;
                        ui.visuals_mut().selection.bg_fill = t.accent.gamma_multiply(0.55);
                        ui.style_mut().override_font_id = Some(FontId::proportional(16. * s));
                        ui.spacing_mut().item_spacing = vec2(9. * s, 9. * s);
                        ui.spacing_mut().button_padding = vec2(16. * s, 8. * s);
                        ui.spacing_mut().interact_size.y = 36. * s;
                        ScrollArea::vertical()
                            .auto_shrink([false, false])
                            .max_height(content.height())
                            .show(ui, |ui| self.contents(ui, b, c));
                    },
                );
            }
        }
        if !c.progress.is_empty() {
            self.progress(b, c);
        } else if !chart && !c.status.is_empty() {
            b.rect(b.r(278., 693., 942., 50.), 10., t.subtle);
            b.dot(298., 718., 4., t.accent);
            if c.fan_protected && matches!(self.page.as_str(), "fan" | "power") {
                Self::protection_text(b, &c.status, b.r(317., 694., 883., 48.));
            } else {
                b.fit_raw(b.r(317., 694., 883., 48.), &c.status, 16., false, t.fg);
            }
        }
    }
    pub fn promotion(&mut self, b: &Board, c: &Console) {
        if c.offer.is_empty() || self.active() || c.has_prompt() {
            return;
        }
        let t = b.t;
        let rect = b.r(520., 100., 712., 64.);
        b.rect(rect, 12., t.panel);
        b.stroke(rect, 12., t.line);
        b.fit_raw(b.r(540., 107., 624., 50.), &c.offer, 16., true, t.fg);
        let x = b.r(1172., 108., 47., 47.);
        b.icon_at(x.center(), '\u{e8bb}', 15., t.muted);
        if b.hit("dismiss-promo", x).clicked() {
            self.trigger(c, "dismiss");
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    fn click_at(ctx: &Context, tools: &mut Tools, c: &Console, x: f32, y: f32) {
        let pos = pos2(x, y);
        let click = |pressed| Event::PointerButton {
            pos,
            button: PointerButton::Primary,
            pressed,
            modifiers: Modifiers::NONE,
        };
        SENT.with_borrow_mut(Vec::clear);
        for events in [
            vec![Event::PointerMoved(pos)],
            vec![click(true)],
            vec![click(false)],
            vec![],
        ] {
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
                            tools.show(&b, &mut fields, c, true, &[]);
                        });
                },
            );
        }
    }

    #[test]
    fn startup_switch_sends_the_requested_state_in_both_directions() {
        let ctx = Context::default();
        fonts(&ctx);
        let mut tools = Tools::default();
        tools.open("power");
        for (active, enabled) in [(true, true), (false, true), (false, false)] {
            let c:Console = serde_json::from_value(json!({
                "page":"power",
                "rows":[
                    {"label":"Mode","value":"Balanced","op":"","index":0,"active":false},
                    {"label":"Restore at startup","value":"Setting","op":"","index":0,"active":false,"controls":["boot"]}
                ],
                "actions":[{"op":"boot","label":"Restore","enabled":enabled,"active":active,"confirm":""}]
            })).unwrap();
            click_at(&ctx, &mut tools, &c, 1170., 386.);
            SENT.with_borrow(|sent| {
                assert_eq!(sent.len(), usize::from(enabled));
                if let Some(msg) = sent.first() {
                    let cmd: serde_json::Value =
                        serde_json::from_str(msg.strip_prefix("ui:").unwrap()).unwrap();
                    assert_eq!(cmd["op"], "boot");
                    assert_eq!(cmd["enabled"], !active);
                }
            });
        }
    }

    #[test]
    fn custom_card_only_edits_and_presets_discard_the_draft() {
        let ctx = Context::default();
        fonts(&ctx);
        let mut tools = Tools::default();
        tools.open("power");
        let mut c = Console {
            page: "power".into(),
            min: 30.,
            max: 70.,
            watts: 45.,
            actions: [
                "power-silent",
                "power-balanced",
                "power-performance",
                "power-custom",
                "watts",
            ]
            .into_iter()
            .map(|op| Action {
                op: op.into(),
                label: op.into(),
                enabled: true,
                active: op == "power-balanced",
                confirm: String::new(),
            })
            .collect(),
            ..Default::default()
        };
        for (x, op) in [
            (390., "power-silent"),
            (632., "power-balanced"),
            (868., "power-performance"),
        ] {
            tools.pending = None;
            click_at(&ctx, &mut tools, &c, 1104., 225.);
            assert_eq!(tools.watts, Some(45.));
            SENT.with_borrow(|sent| assert!(sent.is_empty()));
            tools.watts = Some(52.);
            click_at(&ctx, &mut tools, &c, x, 225.);
            assert!(tools.watts.is_none());
            tools.trigger(&c, "watts");
            SENT.with_borrow(|sent| {
                assert_eq!(sent.len(), 1);
                assert!(sent[0].contains(op));
            });
        }
        tools.pending = None;
        click_at(&ctx, &mut tools, &c, 1104., 225.);
        tools.watts = Some(70.);
        click_at(&ctx, &mut tools, &c, 1130., 351.);
        SENT.with_borrow(|sent| {
            assert_eq!(sent.len(), 1);
            let cmd: serde_json::Value =
                serde_json::from_str(sent[0].strip_prefix("ui:").unwrap()).unwrap();
            assert_eq!(cmd["op"], "watts");
            assert_eq!(cmd["x"], 70);
        });
        assert!(tools.watts.is_none());
        tools.pending = None;
        click_at(&ctx, &mut tools, &c, 1104., 225.);
        c.max = 40.;
        click_at(&ctx, &mut tools, &c, 1130., 351.);
        assert!(tools.watts.is_none());
        SENT.with_borrow(|sent| assert!(sent.is_empty()));
    }

    #[test]
    fn control_clicks_send_once_without_confirmation() {
        let ctx = Context::default();
        fonts(&ctx);
        for (page, op, x, y) in [
            ("fan", "fan-silent", 328., 194.),
            ("fan", "unlock", 1100., 194.),
            ("fan", "return", 1100., 194.),
            ("power", "power-balanced", 358., 219.),
        ] {
            for (enabled, busy, monitor_only) in [
                (true, false, false),
                (false, false, false),
                (true, true, false),
                (true, false, true),
            ] {
                let mut tools = Tools::default();
                tools.open(page);
                let c: Console = serde_json::from_value(json!({
                    "page":page, "busy":busy, "monitor_only": monitor_only, "manual":op=="return",
                    "actions":[{"op":op,"label":op,"active":false,"enabled":enabled,"confirm":""}]
                }))
                .unwrap();
                click_at(&ctx, &mut tools, &c, x, y);
                assert!(tools.confirm.is_none());
                let sent = SENT.with_borrow_mut(std::mem::take);
                assert_eq!(
                    sent.len(),
                    usize::from(enabled && !busy && !monitor_only),
                    "{op} {sent:?}"
                );
                if let Some(message) = sent.first() {
                    let data: serde_json::Value =
                        serde_json::from_str(message.strip_prefix("ui:").unwrap()).unwrap();
                    assert_eq!(data["op"], op);
                }
            }
        }
    }
    #[test]
    fn template_and_report_buttons_never_submit_device_writes_or_credentials() {
        let ctx = Context::default();
        fonts(&ctx);
        for (page, op, x, y) in [
            ("fan", "template-performance", 1100., 705.),
            ("account", "report", 785., 602.),
            ("account", "folder", 1037., 602.),
            ("account", "email", 945., 327.),
            ("account", "issues", 945., 268.),
        ] {
            let mut tools = Tools::default();
            tools.open(page);
            tools.secret = "test-only".into();
            let c: Console = serde_json::from_value(json!({
                "page":page, "manual":true, "editable":true, "template":"performance",
                "points":[{"x":30,"y":35},{"x":65,"y":75},{"x":100,"y":100}],
                "issue_url":"example.org/issues","feedback_email":"mail@example.org",
                "actions":[{"op":op,"label":op,"active":false,"enabled":true,"confirm":""},
                    {"op":"curve","label":"curve","active":false,"enabled":true,"confirm":""}]
            }))
            .unwrap();
            let pos = pos2(x, y);
            let click = |pressed| Event::PointerButton {
                pos,
                button: PointerButton::Primary,
                pressed,
                modifiers: Modifiers::NONE,
            };
            SENT.with_borrow_mut(Vec::clear);
            for events in [
                vec![Event::PointerMoved(pos)],
                vec![click(true)],
                vec![click(false)],
                vec![],
            ] {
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
                                tools.show(&b, &mut fields, &c, true, &[]);
                            });
                    },
                );
            }
            let sent = SENT.with_borrow_mut(std::mem::take);
            assert_eq!(sent.len(), 1, "{op}");
            let msg: serde_json::Value =
                serde_json::from_str(sent[0].strip_prefix("ui:").unwrap()).unwrap();
            assert_eq!(msg["op"], op);
            assert_eq!(msg["secret"], "");
            assert!(msg.get("points").is_none());
        }
    }
    #[test]
    fn nex_keeps_both_rpm_labels_on_one_control() {
        let mut frame = crate::metrics::Frame {
            selected: "nex395".into(),
            detected: "aoostaramd".into(),
            fan_layout: "CpuSsd".into(),
            ..Default::default()
        };
        assert_eq!(frame.fan_metrics()[1].0, "SSD 风扇");
        frame.detected = "nex395".into();
        frame.fan_layout = "Linked".into();
        assert_eq!(frame.fan_metrics()[0].0, "风扇 1");
        assert_eq!(frame.fan_metrics()[1].0, "风扇 2");
        let c: Console = serde_json::from_str(r#"{"fans_linked":true}"#).unwrap();
        assert!(c.fans_linked);
        assert!(!Console::default().fans_linked);
    }

    #[test]
    fn translated_confirmation_expires_without_erasing_drafts() {
        let mut tools = Tools {
            watts: Some(73.),
            feedback: "draft".into(),
            confirm: Some(Action {
                label: "old".into(),
                confirm: "old".into(),
                op: "watts".into(),
                active: false,
                enabled: true,
            }),
            ..Tools::default()
        };
        tools.language_changed();
        assert!(tools.confirm.is_none());
        assert_eq!(tools.watts, Some(73.));
        assert_eq!(tools.feedback, "draft");
    }
    #[test]
    fn stale_metrics_do_not_disconnect_a_live_host() {
        let mut d = Desktop::new(&Context::default());
        d.received = Some(Instant::now());
        d.frame.connected = Some(true);
        d.frame.online = false;
        assert!(!d.online());
        assert!(d.service_connected());
        d.frame.connected = Some(false);
        d.frame.online = true;
        assert!(!d.service_connected());
    }

    #[test]
    fn smart_back_and_escape_do_not_reopen_or_exit_the_app() {
        let ctx = Context::default();
        fonts(&ctx);
        let mut app = Desktop::new(&ctx);
        app.hosted = true;
        app.ready = true;
        app.page = Page::Storage;
        let c = Console {
            page: "storage".into(),
            ..Default::default()
        };
        for escape in [false, true] {
            app.route("storage");
            SENT.with_borrow_mut(Vec::clear);
            let mut draw = |events| {
                let input = RawInput {
                    events,
                    screen_rect: Some(Rect::from_min_size(Pos2::ZERO, vec2(1280., 800.))),
                    ..Default::default()
                };
                let _ = ctx.run(input, |ctx| {
                    CentralPanel::default()
                        .frame(egui::Frame::NONE)
                        .show(ctx, |ui| {
                            let mut fields = ui.new_child(UiBuilder::new());
                            let b = Board::new(ui, palette(false), 1280., 800.);
                            app.tools.show(&b, &mut fields, &c, !escape, &[]);
                        });
                });
            };
            if escape {
                draw(vec![Event::Key {
                    key: Key::Escape,
                    physical_key: None,
                    pressed: true,
                    repeat: false,
                    modifiers: Modifiers::NONE,
                }]);
            } else {
                let pos = pos2(333., 139.);
                draw(vec![Event::PointerMoved(pos)]);
                for pressed in [true, false] {
                    draw(vec![Event::PointerButton {
                        pos,
                        button: PointerButton::Primary,
                        pressed,
                        modifiers: Modifiers::NONE,
                    }]);
                }
            }
            app.direct_page(&c);
            assert!(!app.tools.active() && app.page == Page::Storage);
            SENT.with_borrow(|sent| assert_eq!(sent.as_slice(), ["view-close"]));
        }
    }

    #[test]
    fn gif_picker_only_submits_once_after_selection_and_releases_on_cancel_or_failure() {
        crate::SENT.with_borrow_mut(Vec::clear);
        let mut tools = Tools::default();
        tools.open("usb-panel");
        let (tx, rx) = std::sync::mpsc::channel();
        tools.gif_picker = Some(rx);
        tools.poll_gif_picker();
        assert!(tools.pending.is_none());
        tx.send(Ok(None)).unwrap();
        tools.poll_gif_picker();
        assert!(tools.gif_picker.is_none());
        assert!(crate::SENT.with_borrow(Vec::is_empty));
        let (tx, rx) = std::sync::mpsc::channel();
        tools.gif_picker = Some(rx);
        drop(tx);
        tools.poll_gif_picker();
        assert!(tools.gif_picker.is_none());
        assert!(
            crate::SENT
                .with_borrow_mut(Vec::pop)
                .unwrap()
                .contains("gif-picker-error")
        );
        let (tx, rx) = std::sync::mpsc::channel();
        tools.gif_picker = Some(rx);
        let path = r"C:\demo\panel 1.gif";
        tx.send(Ok(Some(path.into()))).unwrap();
        tools.poll_gif_picker();
        tools.poll_gif_picker();
        let cmd = crate::SENT.with_borrow_mut(Vec::pop).unwrap();
        let value: serde_json::Value = serde_json::from_str(&cmd[3..]).unwrap();
        assert_eq!(value["op"], "gif-import");
        assert_eq!(value["text"], path);
        assert!(crate::SENT.with_borrow(Vec::is_empty));
    }

    #[test]
    fn grouped_preferences_respect_enabled_selection_and_busy_state() {
        let ctx = Context::default();
        fonts(&ctx);
        let mut tools = Tools::default();
        tools.open("settings");
        let mut c: Console = serde_json::from_value(json!({
            "page":"settings", "title":"Preferences",
            "rows":[
                {"label":"Start", "value":"", "op":"", "index":0, "active":false, "controls":["start"]},
                {"label":"Fan", "value":"Ask", "op":"", "index":0, "active":false, "controls":["ask","always","never"]}
            ],
            "actions":(["start","ask","always","never"]).map(|op|json!({
                "op":op,"label":op,"active":op=="ask","enabled":op!="always","confirm":""
            }))
        })).unwrap();
        let mut click = |c: &Console, x, y, expected: Option<&str>| {
            tools.pending = None;
            SENT.with_borrow_mut(Vec::clear);
            let pos = pos2(x, y);
            let mut draw = |events| {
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
                                tools.show(&b, &mut fields, c, true, &[]);
                            });
                    },
                );
            };
            draw(vec![]);
            draw(vec![Event::PointerMoved(pos)]);
            for pressed in [true, false] {
                draw(vec![Event::PointerButton {
                    pos,
                    button: PointerButton::Primary,
                    pressed,
                    modifiers: Modifiers::NONE,
                }]);
            }
            SENT.with_borrow(|sent| {
                assert_eq!(sent.len(), usize::from(expected.is_some()), "{x}, {y}");
                if let Some(op) = expected {
                    let cmd: serde_json::Value =
                        serde_json::from_str(sent[0].strip_prefix("ui:").unwrap()).unwrap();
                    assert_eq!(cmd["op"], op);
                }
            });
        };
        click(&c, 1170., 231., Some("start"));
        click(&c, 710., 334., None);
        click(&c, 905., 334., None);
        click(&c, 1100., 334., Some("never"));
        c.busy = true;
        click(&c, 1170., 231., None);
    }

    #[test]
    fn detail_routes_are_inline_and_clear_inputs_on_exit() {
        let mut d = Desktop::new(&Context::default());
        d.hosted = true;
        for key in [
            "cpu", "gpu", "storage", "power", "fan", "touch", "display", "settings", "hardware",
            "panel", "account",
        ] {
            d.route(key);
            assert_eq!(d.tools.page, key);
            d.tools.secret = "draft".into();
            d.tools.close();
            assert!(d.tools.secret.is_empty());
            assert!(!d.tools.active());
        }
        d.compact = true;
        d.route("display");
        assert!(!d.tools.active());
    }

    #[test]
    fn only_login_transmits_password_and_it_is_not_reused() {
        let mut tools = Tools::default();
        tools.open("account");
        tools.secret = "test-only".into();
        let c = Console::default();
        tools.trigger(&c, "update");
        tools.trigger(&c, "login");
        tools.trigger(&c, "login");
        SENT.with_borrow_mut(|out| {
            assert_eq!(out.iter().filter(|s| s.contains("test-only")).count(), 1);
            assert!(out[1].contains("login"));
            out.clear();
        });
    }
}

use super::*;

fn field(ui: &mut Ui, b: &Board, rect: Rect, editor: TextEdit<'_>, enabled: bool) {
    let t = b.t;
    b.rect(rect, 9., t.bg);
    let inset = rect.shrink2(vec2(13., 8.) * b.s);
    let response = ui
        .scope_builder(UiBuilder::new().max_rect(inset), |ui| {
            if !enabled {
                disable_in_theme(ui, t);
            }
            ui.set_clip_rect(ui.clip_rect().intersect(inset));
            ui.visuals_mut().override_text_color = Some(t.fg);

            ui.visuals_mut().selection.bg_fill = t.accent.gamma_multiply(0.4);
            ui.put(
                inset,
                editor
                    .frame(false)
                    .font(FontId::proportional(16. * b.s))
                    .text_color(t.fg)
                    .vertical_align(Align::Center)
                    .desired_width(inset.width()),
            )
        })
        .inner;
    b.stroke(
        rect,
        9.,
        if response.has_focus() {
            t.accent
        } else {
            t.line
        },
    );
}

impl Tools {
    pub(super) fn account_form(&mut self, b: &Board, fields: &mut Ui, c: &Console) {
        let t = b.t;
        let enabled = |op: &str| c.actions.iter().any(|a| a.op == op && a.enabled);
        let caption = |op: &str| {
            c.actions
                .iter()
                .find(|a| a.op == op)
                .map_or("", |a| a.label.as_str())
        };
        let mut clicked = None;
        let mut button = |op: &'static str, r: Rect, primary: bool| {
            if enabled(op) && !c.busy {
                if b.act(op, r, caption(op), primary) {
                    clicked = Some(op);
                }
            } else {
                b.rect(r, 9., t.panel);
                b.stroke(r, 9., t.line);
                b.center_fit_raw(r.shrink(5. * b.s), caption(op), 15., true, t.muted);
            }
        };
        for (x, w, glyph, title) in [(279., 354., '\u{e77b}', 29), (650., 569., '\u{e90a}', 30)] {
            b.rect(b.r(x, 184., w, 481.), 14., t.bg);
            b.stroke(b.r(x, 184., w, 481.), 14., t.line);
            b.icon(x + 24., 217., glyph, 20., t.accent);
            b.fit_raw(
                b.r(x + 56., 195., w - 78., 44.),
                c.label(title),
                20.,
                true,
                t.fg,
            );
        }
        let email = c.rows.get(1).map_or("", |r| r.value.as_str());
        if c.signed_in {
            self.secret.clear();
            b.fit_raw(b.r(301., 250., 310., 31.), email, 16., true, t.muted);
            field(
                fields,
                b,
                b.r(301., 290., 310., 113.),
                TextEdit::multiline(&mut self.feedback)
                    .char_limit(2000)
                    .hint_text(c.label(5)),
                enabled("feedback"),
            );
            button("feedback", b.r(301., 416., 310., 42.), true);
            button("switch", b.r(301., 470., 149., 40.), false);
            button("logout", b.r(462., 470., 149., 40.), false);
        } else {
            let available = enabled("login") || enabled("register");
            b.fit_raw(b.r(301., 251., 310., 28.), c.label(3), 15., true, t.muted);
            field(
                fields,
                b,
                b.r(301., 285., 310., 46.),
                TextEdit::singleline(&mut self.email)
                    .char_limit(320)
                    .hint_text(RichText::new(c.label(39)).color(t.muted)),
                available,
            );
            b.fit_raw(b.r(301., 345., 310., 28.), c.label(4), 15., true, t.muted);
            field(
                fields,
                b,
                b.r(301., 379., 310., 46.),
                TextEdit::singleline(&mut self.secret)
                    .password(true)
                    .char_limit(128)
                    .hint_text(RichText::new(c.label(40)).color(t.muted)),
                available,
            );
            button("login", b.r(301., 449., 149., 46.), true);
            button("register", b.r(462., 449., 149., 46.), false);
        }
        b.line((301., 533.), (611., 533.), 1., t.line);
        if let Some(r) = c.rows.first() {
            b.fit_raw(b.r(301., 543., 179., 44.), &r.label, 16., false, t.muted);
            b.fit_raw(b.r(480., 543., 131., 44.), &r.value, 17., true, t.fg);
        }
        button("update", b.r(301., 597., 310., 45.), false);
        let mut link_click = None;
        let has_email = !c.feedback_email.is_empty();
        for (op, link, y) in [
            ("issues", &c.issue_url, 246.),
            ("email", &c.feedback_email, 301.),
        ] {
            if link.is_empty() {
                continue;
            }
            let r = b.r(672., y, 525., 47.);
            let hit = b.hit(op, r);
            b.rect(
                r,
                8.,
                if hit.hovered() {
                    t.accent.gamma_multiply(0.15)
                } else {
                    t.panel
                },
            );
            b.fit_raw(b.r(685., y, 122., 47.), caption(op), 15., true, t.accent);
            b.fit_raw(
                b.r(816., y, 341., 47.),
                link.trim_start_matches("https://"),
                14.,
                false,
                t.fg,
            );
            b.icon(1167., y + 23., '\u{e8a7}', 15., t.accent);
            if hit.clicked() && enabled(op) && !c.busy {
                link_click = Some(op);
            }
        }
        let top = if has_email { 356. } else { 312. };
        for (index, key) in [31, 36, 32].into_iter().enumerate() {
            let y = top + index as f32 * 45.;
            b.dot(680., y + 22., 3., t.accent);
            Self::protection_text(b, c.label(key), b.r(696., y, 495., 44.));
        }
        b.rect(b.r(672., 501., 525., 67.), 9., t.subtle);
        Self::protection_text(b, c.label(33), b.r(686., 503., 496., 63.));
        button("report", b.r(672., 581., 257., 43.), true);
        button("folder", b.r(941., 581., 256., 43.), false);
        b.center_fit_raw(b.r(672., 629., 525., 28.), c.label(37), 14., false, t.muted);
        if let Some(op) = clicked.or(link_click)
            && c.actions
                .iter()
                .any(|a| a.op == op && self.can_trigger(c, a))
        {
            self.trigger(c, op);
        }
    }

    pub(super) fn profile_form(&mut self, ui: &mut Ui, b: &Board, c: &Console) {
        let t = b.t;
        let s = b.s;
        let mut card = |ui: &mut Ui| {
            egui::Frame::new()
                .fill(t.bg)
                .stroke(Stroke::new(s, t.line))
                .corner_radius(12. * s)
                .inner_margin((18. * s).round() as i8)
                .show(ui, |ui| {
                    ui.set_width(ui.available_width());
                    ui.label(
                        RichText::new(c.label(24))
                            .color(t.fg)
                            .strong()
                            .size(19. * s),
                    );
                    ui.label(
                        RichText::new(if c.manual { c.label(25) } else { c.label(19) })
                            .color(t.muted),
                    );
                    ui.add_space(5. * s);
                    let w = (ui.available_width() - 2. * ui.spacing().item_spacing.x - s) / 3.;
                    ui.horizontal(|ui| {
                        for a in c.actions.iter().filter(|a| a.op.starts_with("template-")) {
                            let button = Button::new(RichText::new(&a.label).color(t.fg).strong())
                                .fill(t.subtle)
                                .stroke(Stroke::new(s, t.line))
                                .corner_radius(9.)
                                .min_size(vec2(w, 46. * s));
                            if ui.add_enabled(self.can_trigger(c, a), button).clicked() {
                                self.trigger(c, &a.op);
                                self.editor.profiles = false;
                            }
                        }
                    });
                })
        };
        card(ui);
        ui.add_space(5. * s);
        if c.template.is_empty() && c.manual {
            ui.horizontal(|ui| {
                ui.label(RichText::new(c.label(6)).strong().color(t.fg));
                ui.label(RichText::new(c.label(38)).size(14. * s).color(t.muted));
            });
            let (r, _) =
                ui.allocate_exact_size(vec2(ui.available_width(), 48. * s), Sense::hover());
            field(
                ui,
                b,
                r,
                TextEdit::singleline(self.name.get_or_insert_with(|| c.name.clone()))
                    .char_limit(24)
                    .hint_text(RichText::new(c.label(26)).color(t.muted)),
                !c.busy,
            );
        }
    }
}

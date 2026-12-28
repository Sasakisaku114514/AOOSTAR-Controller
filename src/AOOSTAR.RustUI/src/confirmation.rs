use super::*;

const SIZE: Vec2 = vec2(484., 224.);

fn dialog_size(owner: Vec2) -> Vec2 {
    let scale = (owner.x / 1280.).min(owner.y / 800.).clamp(1., 1.35);
    (SIZE * scale).round()
}

#[derive(Clone, Copy, Debug, PartialEq)]
enum Reply {
    Dismiss,
    Decline,
    Accept,
    Minimize,
}

impl Tools {
    pub(crate) fn confirming(&mut self, console: Option<&Console>) -> bool {
        if let Some(c) = console
            && c.has_prompt()
        {
            self.confirm = None;
            if self.answered.as_deref() != Some(c.question.as_str()) {
                self.answered = None;
            }
            return true;
        }
        self.answered = None;
        self.confirm.is_some()
    }

    fn reply(&mut self, ctx: &Context, c: &Console, reply: Reply, live: bool) {
        if let Some(a) = self.confirm.take() {
            if reply == Reply::Accept
                && live
                && c.page == self.page
                && !c.busy
                && c.progress.is_empty()
                && !c.has_prompt()
                && c.actions
                    .iter()
                    .any(|now| now.op == a.op && now.confirm == a.confirm && now.enabled)
            {
                self.trigger(c, &a.op);
            }
            return;
        }
        if !live || !c.has_prompt() || self.answered.is_some() {
            return;
        }
        let op = match reply {
            Reply::Accept => "yes",
            Reply::Dismiss if c.question == "fan" => "cancel",
            Reply::Minimize if c.question != "exit" => return,
            _ => "no",
        };
        self.answered = Some(c.question.clone());
        self.trigger(c, op);
        if reply == Reply::Minimize {
            ctx.send_viewport_cmd(ViewportCommand::Minimized(true));
        }
    }

    pub(crate) fn show_confirmation(
        &mut self,
        ctx: &Context,
        frame: &eframe::Frame,
        c: &Console,
        t: Palette,
        live: bool,
    ) {
        if !live || self.answered.is_some() || ctx.input(|i| i.viewport().minimized == Some(true)) {
            self.confirm = None;
            return;
        }
        let local;
        let prompt = if let Some(p) = &c.prompt {
            p
        } else if let Some(a) = &self.confirm {
            if !c
                .actions
                .iter()
                .any(|now| now.op == a.op && now.enabled && now.confirm == a.confirm)
            {
                self.confirm = None;
                return;
            }
            local = Prompt {
                title: a.label.clone(),
                body: if a.op == "delete" {
                    format!("{} · {}", a.confirm, c.name)
                } else {
                    a.confirm.clone()
                },
                yes: c.label(1).to_owned(),
                no: c.label(2).to_owned(),
            };
            &local
        } else {
            return;
        };
        let exit = c.question == "exit";
        let id = ViewportId::from_hash_of(("desktop-confirmation", &c.question, &prompt.title));
        let title = format!("AOOSTAR Controller · {}", prompt.title);
        let owner = ctx.input(|i| i.viewport().inner_rect);
        let size = owner.map_or(SIZE, |r| dialog_size(r.size()));
        let mut builder = ViewportBuilder::default()
            .with_title(&title)
            .with_inner_size(size)
            .with_decorations(false)
            .with_taskbar(false)
            .with_active(!has("--passive"))
            .with_resizable(false);
        if let Some(r) = owner {
            builder = builder.with_position(r.center() - size * 0.5);
        }
        let refocus = ctx.input(|i| i.pointer.any_pressed());
        let reply = ctx.show_viewport_immediate(id, builder, |child, class| {
            if class == ViewportClass::Embedded {
                return Some(Reply::Dismiss);
            }
            own_dialog(frame, &title);
            if refocus {
                child.send_viewport_cmd(ViewportCommand::Focus);
            }
            dialog_contents(child, prompt, exit, t)
        });
        if let Some(reply) = reply {
            self.reply(ctx, c, reply, live);
            ctx.request_repaint();
        }
    }
}

// An owned popup stays with this controller window, including on minimize.
// No global topmost window or foreground activation is needed.
fn own_dialog(frame: &eframe::Frame, title: &str) {
    use raw_window_handle::{HasWindowHandle, RawWindowHandle};
    use windows_sys::Win32::UI::WindowsAndMessaging::{
        FindWindowW, GWLP_HWNDPARENT, GetWindowLongPtrW, GetWindowThreadProcessId,
        SetWindowLongPtrW,
    };
    let Ok(window) = frame.window_handle() else {
        return;
    };
    let RawWindowHandle::Win32(root) = window.as_raw() else {
        return;
    };
    let name: Vec<_> = title.encode_utf16().chain([0]).collect();
    unsafe {
        let child = FindWindowW(std::ptr::null(), name.as_ptr());
        let mut pid = 0;
        if !child.is_null()
            && child as isize != root.hwnd.get()
            && GetWindowThreadProcessId(child, &mut pid) != 0
            && pid == std::process::id()
            && GetWindowLongPtrW(child, GWLP_HWNDPARENT) == 0
        {
            SetWindowLongPtrW(child, GWLP_HWNDPARENT, root.hwnd.get());
        }
    }
}

fn dialog_contents(ctx: &Context, p: &Prompt, exit: bool, t: Palette) -> Option<Reply> {
    if ctx.input(|i| i.viewport().close_requested() || i.key_pressed(Key::Escape)) {
        return Some(Reply::Dismiss);
    }
    CentralPanel::default()
        .frame(egui::Frame::NONE.fill(t.panel))
        .show(ctx, |ui| {
            let b = Board::new(ui, t, SIZE.x, SIZE.y);
            b.stroke(ui.max_rect(), 0., t.line);
            let drag = ui.interact(
                b.r(0., 0., 430., 56.),
                Id::new("move-confirm"),
                Sense::drag(),
            );
            if drag.drag_started() {
                ctx.send_viewport_cmd(ViewportCommand::StartDrag);
            }
            let close = b.r(435., 10., 38., 38.);
            let x = b.hit("close-confirm", close);
            if x.hovered() {
                b.rect(close, 8., t.subtle);
            }
            b.icon_at(close.center(), '\u{e8bb}', 15., t.muted);
            if x.clicked() {
                return Some(Reply::Dismiss);
            }
            b.dot(26., 30., 4., t.accent);
            b.fit_raw(b.r(40., 8., 390., 44.), &p.title, 20., true, t.fg);
            b.line((24., 59.), (460., 59.), 1., t.line);
            let body = if exit {
                format!(
                    "{}\n{}",
                    i18n::tr("最小化后，控制中心将在后台继续运行。"),
                    p.body
                )
            } else {
                p.body.clone()
            };
            let area = b.r(24., 66., 436., 86.);
            let mut size = 16.;
            let text = loop {
                let layout = b.p.layout(
                    body.clone(),
                    FontId::proportional(size * b.s),
                    t.fg,
                    area.width(),
                );
                if layout.size().y <= area.height() || size <= 11. {
                    break layout;
                }
                size -= 1.;
            };
            b.p.galley(
                area.left_center() - vec2(0., text.size().y / 2.),
                text,
                t.fg,
            );
            if exit {
                if b.act("exit-cancel", b.r(24., 158., 113., 44.), &p.no, false) {
                    return Some(Reply::Decline);
                }
                if b.act(
                    "minimize",
                    b.r(148., 158., 188., 44.),
                    "最小化到任务栏",
                    true,
                ) {
                    return Some(Reply::Minimize);
                }
                if b.act("exit", b.r(347., 158., 113., 44.), &p.yes, false) {
                    return Some(Reply::Accept);
                }
            } else {
                if b.act("decline", b.r(24., 158., 212., 44.), &p.no, false) {
                    return Some(Reply::Decline);
                }
                if b.act("confirm", b.r(248., 158., 212., 44.), &p.yes, true) {
                    return Some(Reply::Accept);
                }
            }
            None
        })
        .inner
}

#[cfg(test)]
mod tests {
    use super::*;
    fn question(name: &str) -> Console {
        serde_json::from_value(json!({"question":name,"prompt":{
            "title":"Question","body":"Body","yes":"Yes","no":"No"}}))
        .unwrap()
    }

    #[test]
    fn dialog_scales_with_logical_owner_size_within_bounds() {
        assert_eq!(dialog_size(vec2(1024., 640.)), SIZE);
        assert_eq!(dialog_size(vec2(1600., 1000.)), vec2(605., 280.));
        assert_eq!(dialog_size(vec2(2560., 1440.)), vec2(653., 302.));
        assert_eq!(dialog_size(vec2(3840., 2160.) / 2.), vec2(653., 302.));
    }

    #[test]
    fn detached_dialog_clicks_and_escape() {
        let ctx = Context::default();
        fonts(&ctx);
        let click = |exit: bool, x: f32| {
            let pos = pos2(x, 180.);
            let mut result = None;
            let _ = ctx.run(
                RawInput {
                    screen_rect: Some(Rect::from_min_size(Pos2::ZERO, SIZE)),
                    events: vec![Event::PointerMoved(pos)],
                    ..Default::default()
                },
                |ctx| {
                    dialog_contents(
                        ctx,
                        question("exit").prompt.as_ref().unwrap(),
                        exit,
                        palette(false),
                    );
                },
            );
            for pressed in [true, false] {
                let _ = ctx.run(
                    RawInput {
                        screen_rect: Some(Rect::from_min_size(Pos2::ZERO, SIZE)),
                        events: vec![
                            Event::PointerMoved(pos),
                            Event::PointerButton {
                                pos,
                                button: PointerButton::Primary,
                                pressed,
                                modifiers: Modifiers::NONE,
                            },
                        ],
                        ..Default::default()
                    },
                    |ctx| {
                        result = dialog_contents(
                            ctx,
                            question("exit").prompt.as_ref().unwrap(),
                            exit,
                            palette(false),
                        )
                    },
                );
            }
            result
        };
        assert_eq!(click(true, 90.), Some(Reply::Decline));
        assert_eq!(click(true, 235.), Some(Reply::Minimize));
        assert_eq!(click(true, 420.), Some(Reply::Accept));
        assert_eq!(click(false, 96.), Some(Reply::Decline));
        assert_eq!(click(false, 350.), Some(Reply::Accept));
        let _ = ctx.run(
            RawInput {
                events: vec![Event::Key {
                    key: Key::Escape,
                    physical_key: None,
                    pressed: true,
                    repeat: false,
                    modifiers: Modifiers::NONE,
                }],
                ..Default::default()
            },
            |ctx| {
                assert_eq!(
                    dialog_contents(
                        ctx,
                        question("fan").prompt.as_ref().unwrap(),
                        false,
                        palette(true)
                    ),
                    Some(Reply::Dismiss)
                );
            },
        );
    }
    #[test]
    fn prompt_replies_are_single_use_and_minimize_declines_exit() {
        for (name, reply, live, expected) in [
            ("exit", Reply::Minimize, true, "no"),
            ("exit", Reply::Accept, true, "yes"),
            ("exit", Reply::Decline, true, "no"),
            ("fan", Reply::Dismiss, true, "cancel"),
            ("fan", Reply::Decline, true, "no"),
            ("keep", Reply::Dismiss, true, "no"),
            ("keep", Reply::Minimize, true, ""),
            ("lower-fan-ticket", Reply::Accept, true, "yes"),
            ("exit", Reply::Minimize, false, ""),
            ("lower-fan-ticket", Reply::Accept, false, ""),
        ] {
            let c = question(name);
            let mut tools = Tools {
                watts: Some(54.),
                feedback: "draft".into(),
                ..Tools::default()
            };
            SENT.with_borrow_mut(Vec::clear);
            let out = Context::default().run(RawInput::default(), |ctx| {
                for _ in 0..2 {
                    assert!(tools.confirming(Some(&c)));
                    tools.reply(ctx, &c, reply, live);
                }
            });
            let cmds = &out.viewport_output[&ViewportId::ROOT].commands;
            assert!(!cmds.iter().any(|c| matches!(c, ViewportCommand::Close)));
            assert_eq!(
                cmds.iter()
                    .filter(|c| matches!(c, ViewportCommand::Minimized(true)))
                    .count(),
                usize::from(live && name == "exit" && reply == Reply::Minimize)
            );
            let sent = SENT.with_borrow_mut(std::mem::take);
            assert_eq!(sent.len(), usize::from(!expected.is_empty()));
            if let Some(msg) = sent.first() {
                let a: serde_json::Value =
                    serde_json::from_str(msg.strip_prefix("ui:").unwrap()).unwrap();
                assert_eq!(a["op"], expected);
                assert_eq!(a["question"], name);
            }
            assert_eq!(tools.watts, Some(54.));
            assert_eq!(tools.feedback, "draft");
            assert!(!tools.confirming(None));
        }
    }
    #[test]
    fn local_confirmation_is_rechecked_before_submission() {
        for (page, op) in [("fan", "delete"), ("touch", "bind")] {
            for (enabled, reply) in [
                (true, Reply::Accept),
                (false, Reply::Accept),
                (true, Reply::Dismiss),
            ] {
                let c:Console=serde_json::from_value(json!({"page":page,"actions":[{"op":op,"label":"Run","confirm":"Confirm","enabled":enabled,"active":false}]})).unwrap();
                let mut tools = Tools {
                    page: page.into(),
                    confirm: Some(c.actions[0].clone()),
                    ..Tools::default()
                };
                SENT.with_borrow_mut(Vec::clear);
                tools.reply(&Context::default(), &c, reply, true);
                assert_eq!(
                    SENT.with_borrow_mut(std::mem::take).len(),
                    usize::from(enabled && reply == Reply::Accept)
                );
                assert!(tools.confirm.is_none());
            }
        }
    }
}

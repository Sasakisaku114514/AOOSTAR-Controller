use super::*;
use std::sync::Arc;
use std::sync::atomic::{AtomicBool, Ordering};

const REVISION: &str = "1.0.0-beta.1";
const W: f32 = 912.;
const H: f32 = 660.;
const SECTIONS: [(&str, &str, char); 3] = [
    (
        "测试范围",
        "部分机型、固件和高负载场景仍在验证。使用前请保存工作，并记下原有设置。社区版安装包未签名，请核对来源和文件校验值。",
        '\u{e946}',
    ),
    (
        "硬件控制",
        "调整功率或风扇可能导致过热、死机或数据丢失。请小幅调整并观察温度。出现异常时立即停止负载，恢复原设置并将风扇交还固件。",
        '\u{e945}',
    ),
    (
        "数据与权限",
        "软件读取硬件状态，在本机保存设置和日志。硬件控制可能请求管理员权限。登录、反馈和更新检查会在使用时向配置的服务器发送相关请求。",
        '\u{e72e}',
    ),
];

#[cfg(windows)]
pub(super) fn accepted() -> bool {
    use windows_sys::Win32::System::Registry::{HKEY_CURRENT_USER, RRF_RT_REG_SZ, RegGetValueW};
    let key: Vec<u16> = r"Software\AOOSTARController\Desktop"
        .encode_utf16()
        .chain([0])
        .collect();
    let name: Vec<u16> = "UsageNotice".encode_utf16().chain([0]).collect();
    let mut buf = [0u16; 64];
    let mut size = std::mem::size_of_val(&buf) as u32;
    // SAFETY: both names are terminated, and size describes the entire writable buffer in bytes.
    let status = unsafe {
        RegGetValueW(
            HKEY_CURRENT_USER,
            key.as_ptr(),
            name.as_ptr(),
            RRF_RT_REG_SZ,
            std::ptr::null_mut(),
            buf.as_mut_ptr().cast(),
            &mut size,
        )
    };
    status == 0
        && size as usize == (REVISION.len() + 1) * 2
        && buf[..REVISION.len()]
            .iter()
            .copied()
            .eq(REVISION.encode_utf16())
}
#[cfg(not(windows))]
pub(super) fn accepted() -> bool {
    false
}

#[derive(Clone, Copy, PartialEq, Eq, Debug)]
enum Choice {
    Agree,
    Exit,
}

struct Notice {
    logo: Brand,
    light: bool,
    checked: bool,
    review: bool,
    agreed: Arc<AtomicBool>,
    #[cfg(feature = "preview")]
    capture: Option<PathBuf>,
}
impl Notice {
    fn paragraph(b: &Board, text: &str, x: f32, y: f32, width: f32, height: f32, color: C) {
        let mut size = 16.;
        loop {
            let galley = b.p.layout(
                i18n::tr(text).to_owned(),
                b.font(size, false),
                color,
                width * b.s,
            );
            if galley.size().y <= height * b.s || size <= 11. {
                b.p.galley(b.pos(x, y), galley, color);
                break;
            }
            size -= 0.5;
        }
    }

    fn body(&mut self, b: &Board) -> Option<Choice> {
        let t = b.t;
        let ctx = b.ui.ctx();
        let drag = b.ui.interact(
            b.r(0., 0., W - 70., 64.),
            Id::new("move-notice"),
            Sense::drag(),
        );
        if drag.drag_started() {
            ctx.send_viewport_cmd(ViewportCommand::StartDrag);
        }
        b.wordmark(&self.logo, b.pos(121., 36.));
        b.line((229., 25.), (229., 47.), 1., t.line);
        b.fit_raw(
            b.r(249., 18., 170., 36.),
            env!("CARGO_PKG_VERSION"),
            17.,
            true,
            t.fg,
        );
        let badge = b.r(675., 20., 158., 32.);
        b.rect(badge, 9., t.subtle);
        b.center_fit(badge.shrink(4. * b.s), "测试版", 14., true, t.accent);
        let close = b.hit("close-notice", b.r(848., 14., 46., 44.));
        if close.hovered() {
            b.rect(close.rect, 8., t.panel);
        }
        b.icon(871., 36., '\u{e8bb}', 17., t.muted);
        if close.clicked() || ctx.input(|i| i.key_pressed(Key::Escape)) {
            return Some(Choice::Exit);
        }
        b.line((36., 70.), (876., 70.), 1., t.line);
        b.fit(
            b.r(38., 86., 838., 46.),
            "版本说明与使用须知",
            29.,
            true,
            t.fg,
        );
        b.rect(b.r(36., 148., 840., 107.), 14., t.panel);
        b.rect(b.r(36., 167., 4., 68.), 2., t.accent);
        b.fit(b.r(60., 158., 790., 28.), "本版更新", 17., true, t.accent);
        Self::paragraph(
            b,
            "新版控制中心加入可拖动的风扇曲线和功率后台核验，支持 NEX 395 功率调节。G-FLIP 小屏新增动态图表和多显卡轮换。",
            60.,
            191.,
            794.,
            57.,
            t.fg,
        );
        for (i, (title, body, icon)) in SECTIONS.iter().enumerate() {
            let y = 272. + i as f32 * 96.;
            b.rect(b.r(38., y + 3., 36., 36.), 10., t.panel);
            b.icon(56., y + 21., *icon, 18., t.accent);
            b.fit(b.r(92., y, 782., 25.), title, 18., true, t.fg);
            Self::paragraph(b, body, 92., y + 31., 780., 59., t.muted);
        }
        b.line((36., 564.), (876., 564.), 1., t.line);
        if self.review {
            return b
                .act("back", b.r(596., 588., 280., 48.), "返回控制中心", true)
                .then_some(Choice::Exit);
        }
        let tick = b.hit("read-notice", b.r(36., 580., 408., 64.));
        if tick.clicked() {
            self.checked = !self.checked;
        }
        let square = b.r(38., 601., 22., 22.);
        if self.checked {
            b.rect(square, 5., t.accent);
            b.icon(49., 612., '\u{e73e}', 14., t.bg);
        } else {
            b.stroke(square, 5., if tick.hovered() { t.accent } else { t.muted });
        }
        b.fit(
            b.r(73., 589., 363., 46.),
            "我已阅读并理解测试版使用须知",
            15.,
            false,
            t.fg,
        );
        if b.act("decline", b.r(460., 588., 196., 48.), "不同意并退出", false) {
            return Some(Choice::Exit);
        }
        let go = b.r(668., 588., 208., 48.);
        if self.checked {
            if b.act("agree", go, "同意并进入", true) {
                return Some(Choice::Agree);
            }
        } else {
            b.rect(go, 9., t.panel);
            b.center_fit(go.shrink(6. * b.s), "同意并进入", 15., true, t.muted);
        }
        None
    }
}

impl eframe::App for Notice {
    fn update(&mut self, ctx: &Context, _: &mut eframe::Frame) {
        let t = palette(self.light);
        let decision = CentralPanel::default()
            .frame(egui::Frame::NONE.fill(t.bg))
            .show(ctx, |ui| self.body(&Board::new(ui, t, W, H)))
            .inner;
        if let Some(choice) = decision {
            if !self.review && self.checked && choice == Choice::Agree {
                self.agreed.store(true, Ordering::Release);
            }
            ctx.send_viewport_cmd(ViewportCommand::Close);
        }
        #[cfg(feature = "preview")]
        if let Some(path) = &self.capture {
            if let Some(img) = ctx.input(|i| {
                i.events.iter().find_map(|e| match e {
                    Event::Screenshot { image, .. } => Some(image.clone()),
                    _ => None,
                })
            }) {
                let pixels: Vec<u8> = img.pixels.iter().flat_map(|p| p.to_array()).collect();
                let _ = image::save_buffer(
                    path,
                    &pixels,
                    img.width() as u32,
                    img.height() as u32,
                    image::ColorType::Rgba8,
                );
                ctx.send_viewport_cmd(ViewportCommand::Close);
            } else {
                ctx.send_viewport_cmd(ViewportCommand::Screenshot(Default::default()));
                ctx.request_repaint();
            }
        }
    }
}

pub(super) fn run(review: bool) -> eframe::Result {
    i18n::select(arg("--language=").as_deref().unwrap_or("zh-Hans"));
    let confirmed = Arc::new(AtomicBool::new(false));
    let agreed = confirmed.clone();
    let options = eframe::NativeOptions {
        viewport: ViewportBuilder::default()
            .with_inner_size([W, H])
            .with_min_inner_size([660., 478.])
            .with_decorations(false)
            .with_icon(application_icon()),
        centered: true,
        ..Default::default()
    };
    eframe::run_native(
        &format!("AOOSTAR · {}", i18n::tr("版本说明与使用须知")),
        options,
        Box::new(move |cc| {
            taskbar_icon(cc);
            fonts(&cc.egui_ctx);
            Ok(Box::new(Notice {
                logo: Brand::load(&cc.egui_ctx),
                light: has("--light"),
                checked: false,
                review,
                agreed,
                #[cfg(feature = "preview")]
                capture: arg("--render=").map(PathBuf::from),
            }))
        }),
    )?;
    if confirmed.load(Ordering::Acquire) && !review {
        println!("accepted:{REVISION}");
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    fn frame(ctx: &Context, app: &mut Notice, events: Vec<Event>) -> Option<Choice> {
        let mut result = None;
        let input = RawInput {
            screen_rect: Some(Rect::from_min_size(Pos2::ZERO, vec2(W, H))),
            events,
            ..Default::default()
        };
        let _ = ctx.run(input, |ctx| {
            CentralPanel::default()
                .frame(egui::Frame::NONE)
                .show(ctx, |ui| {
                    result = app.body(&Board::new(ui, palette(false), W, H));
                });
        });
        result
    }

    fn click(ctx: &Context, app: &mut Notice, x: f32, y: f32) -> Option<Choice> {
        let pos = pos2(x, y);
        let event = |pressed| Event::PointerButton {
            pos,
            button: PointerButton::Primary,
            pressed,
            modifiers: Modifiers::NONE,
        };
        frame(ctx, app, vec![Event::PointerMoved(pos), event(true)]);
        frame(ctx, app, vec![event(false)])
    }

    #[test]
    fn explicit_tick_and_separate_accept_click_are_required_in_all_languages() {
        let ctx = Context::default();
        fonts(&ctx);
        let mut app = Notice {
            logo: Brand::load(&ctx),
            light: false,
            checked: false,
            review: false,
            agreed: Arc::default(),
            #[cfg(feature = "preview")]
            capture: None,
        };
        for (tag, _) in i18n::LANGUAGES {
            i18n::select(tag);
            app.review = false;
            app.checked = false;
            frame(&ctx, &mut app, vec![]);
            assert_eq!(click(&ctx, &mut app, 774., 612.), None);
            assert_eq!(click(&ctx, &mut app, 560., 612.), Some(Choice::Exit));
            assert_eq!(click(&ctx, &mut app, 48., 612.), None);
            assert!(app.checked);
            assert_eq!(click(&ctx, &mut app, 871., 36.), Some(Choice::Exit));
            // Closing skips the rest of this frame. Lay out the controls again for the next case.
            frame(&ctx, &mut app, vec![]);
            assert_eq!(click(&ctx, &mut app, 774., 612.), Some(Choice::Agree));
            click(&ctx, &mut app, 48., 612.);
            assert_eq!(click(&ctx, &mut app, 774., 612.), None);
            app.review = true;
            frame(&ctx, &mut app, vec![]);
            assert_eq!(click(&ctx, &mut app, 774., 612.), Some(Choice::Exit));
        }
    }
}

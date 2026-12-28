#![windows_subsystem = "windows"]
mod capsule;
mod circuit;
mod devices;
mod draw;
mod glass_clock;
mod graphics;
mod i18n;
mod landscape;
mod metrics;
mod mist;
mod notice;
mod panel_data;
mod personal;
mod photo;
mod picker;
mod storage;
mod tools;
mod touch;
mod views;
use draw::*;
use eframe::egui::{self, *};
use metrics::{Frame, Inbox, Stats, listen};
#[cfg(feature = "preview")]
use std::path::PathBuf;
use std::time::{Duration, Instant};

#[derive(Clone, Copy, PartialEq, Eq)]
enum Page {
    Home,
    Monitor,
    Storage,
    Cooling,
    Power,
    Display,
    Settings,
}
const MENU: [(Page, char, &str); 7] = [
    (Page::Home, '\u{e80f}', "系统总览"),
    (Page::Monitor, '\u{e9d9}', "性能监控"),
    (Page::Storage, '\u{eda2}', "存储空间"),
    (Page::Cooling, '\u{e81e}', "风扇控制"),
    (Page::Power, '\u{e945}', "功率管理"),
    (Page::Display, '\u{e7f4}', "屏幕与触控"),
    (Page::Settings, '\u{e713}', "设置中心"),
];
struct Desktop {
    live: Stats,
    storage: storage::Storage,
    displays: devices::Displays,
    hosted: bool,
    inbox: Inbox,
    frame: Frame,
    tools: tools::Tools,
    last_navigation: u64,
    received: Option<Instant>,
    picking: bool,
    picker: picker::Chooser,
    watch: Page,
    page: Page,
    language_open: bool,
    graphics_open: bool,
    graphics_page: usize,
    light: bool,
    logo: Brand,
    notice: Option<(String, Instant)>,
    #[cfg(feature = "preview")]
    export: Option<PathBuf>,
    started: Instant,
    #[cfg(feature = "preview")]
    requested: bool,
    ready: bool,
    compact: bool,
    capsule: Option<capsule::Capsule>,
    docked: bool,
    clock: touch::ClockPanel,
}
#[cfg(test)]
thread_local! {
    static SENT: std::cell::RefCell<Vec<String>> = const {std::cell::RefCell::new(Vec::new())};
}
fn send(op: &str) {
    #[cfg(test)]
    SENT.with_borrow_mut(|items| items.push(op.to_owned()));
    #[cfg(not(test))]
    {
        use std::io::Write;
        let _ = writeln!(std::io::stdout().lock(), "{op}");
    }
}
fn application_icon() -> IconData {
    let img = image::load_from_memory_with_format(
        include_bytes!("../../AOOSTAR.UI/Assets/appicon.ico"),
        image::ImageFormat::Ico,
    )
    .expect("bundled application icon")
    .into_rgba8();
    IconData {
        width: img.width(),
        height: img.height(),
        rgba: img.into_raw(),
    }
}
// winit assigns ViewportBuilder::icon to ICON_SMALL only. The Windows taskbar
// requests ICON_BIG separately, before the first frame becomes visible.
fn taskbar_icon(cc: &eframe::CreationContext<'_>) {
    use raw_window_handle::{HasWindowHandle, RawWindowHandle};
    use windows_sys::Win32::{
        System::LibraryLoader::GetModuleHandleW,
        UI::WindowsAndMessaging::{ICON_BIG, LoadIconW, SendMessageW, WM_SETICON},
    };
    let Ok(window) = cc.window_handle() else {
        return;
    };
    let RawWindowHandle::Win32(handle) = window.as_raw() else {
        return;
    };
    // SAFETY: hwnd belongs to this live CreationContext. Resource 1 in app.rc
    // is loaded as a shared icon, owned by Windows for the module's lifetime.
    unsafe {
        let module = GetModuleHandleW(std::ptr::null());
        if !module.is_null() {
            let icon = LoadIconW(module, std::ptr::without_provenance(1));
            if !icon.is_null() {
                SendMessageW(handle.hwnd.get() as _, WM_SETICON, ICON_BIG as _, icon as _);
            }
        }
    }
}
fn capsule_scale() -> f32 {
    if cfg!(feature = "preview") && arg("--render=").is_some() && !has("--native-size") {
        2.
    } else {
        1.
    }
}
fn is_capsule() -> bool {
    has("--compact") && has("--capsule") && !has("--docked")
}
fn arg(key: &str) -> Option<String> {
    std::env::args().find_map(|s| s.strip_prefix(key).map(str::to_owned))
}
fn has(key: &str) -> bool {
    std::env::args().any(|s| s == key)
}
impl Desktop {
    fn new(ctx: &Context) -> Self {
        i18n::select(arg("--language=").as_deref().unwrap_or("zh-Hans"));
        fonts(ctx);
        if has("--compact") {
            ctx.tessellation_options_mut(|options| {
                options.feathering = true;
                options.feathering_size_in_pixels = 1.25;
                options.prerasterized_discs = false;
            });
        }
        let inbox = Inbox::default();
        let hosted = has("--hosted");
        if hosted {
            listen(inbox.clone())
        }
        let logo = Brand::load(ctx);
        let clock = touch::ClockPanel::default();
        #[cfg(feature = "preview")]
        let mut clock = clock;
        #[cfg(feature = "preview")]
        if has("--compact")
            && arg("--render=").is_some()
            && let Some(tab) = arg("--page=")
            && matches!(
                tab.as_str(),
                "fields" | "background" | "rotation" | "crop" | "graphics"
            )
        {
            clock.options.open(tab == "background");
            clock.options.preview(&tab);
        }
        #[cfg(feature = "preview")]
        let initial = arg("--page=");
        #[cfg(not(feature = "preview"))]
        let initial: Option<String> = None;
        let page = match initial.as_deref() {
            Some("monitor" | "graphics") => Page::Monitor,
            Some("fan") => Page::Cooling,
            Some("power") => Page::Power,
            Some("display") => Page::Display,
            Some("storage") => Page::Storage,
            Some("settings" | "language") => Page::Settings,
            _ => Page::Home,
        };
        Self {
            live: Stats::new(),
            displays: devices::Displays::default(),
            inbox,
            frame: Frame::default(),
            tools: {
                #[cfg(feature = "preview")]
                {
                    let mut tools = tools::Tools::default();
                    if let Some(tool) = arg("--detail=") {
                        tools.open(&tool);
                        tools.editor.profiles = tool == "fan" && has("--open-profiles");
                    }
                    tools
                }
                #[cfg(not(feature = "preview"))]
                tools::Tools::default()
            },
            last_navigation: 0,
            received: None,
            hosted,
            page,
            graphics_open: initial.as_deref() == Some("graphics"),
            graphics_page: 0,
            storage: storage::Storage::default(),
            language_open: initial.as_deref() == Some("language"),
            logo,
            picking: initial.as_deref() == Some("models"),
            picker: picker::Chooser::default(),
            watch: Page::Home,
            light: has("--light"),
            notice: None,
            #[cfg(feature = "preview")]
            export: arg("--render=").map(PathBuf::from),
            started: Instant::now(),
            #[cfg(feature = "preview")]
            requested: false,
            ready: false,
            compact: has("--compact"),
            capsule: is_capsule().then(capsule::Capsule::new),
            docked: has("--docked"),
            clock,
        }
    }
    fn service_connected(&self) -> bool {
        self.frame.connected.unwrap_or(self.frame.online) && self.live_pipe()
    }
    fn online(&self) -> bool {
        self.frame.online && self.live_pipe()
    }
    fn live_pipe(&self) -> bool {
        self.received.is_some_and(|t| {
            t.elapsed()
                < Duration::from_millis(self.frame.interval.saturating_mul(3).clamp(3500, 15000))
        })
    }
    fn reading(&self, key: &str, unit: &str) -> String {
        if self.online()
            && let Some(n) = self.frame.read(key)
        {
            return if unit == "W" {
                format!("{n:.1} {unit}")
            } else {
                format!("{n:.0} {unit}")
            };
        }
        "—".into()
    }
    fn route(&mut self, op: &str) {
        if self.hosted {
            if !self.compact
                && matches!(
                    op,
                    "cpu"
                        | "gpu"
                        | "storage"
                        | "fan"
                        | "power"
                        | "display"
                        | "touch"
                        | "settings"
                        | "account"
                        | "hardware"
                        | "panel"
                        | "usb-panel"
                )
            {
                self.tools.open(op);
            }
            send(op);
            return;
        }
        if op == "compact"
            && let Ok(path) = std::env::current_exe()
            && std::process::Command::new(path)
                .args(["--compact", "--capsule"])
                .spawn()
                .is_ok()
        {
            return;
        }
        self.notice = Some((
            "当前为独立监控模式。请从控制中心启动设备控制。".into(),
            Instant::now(),
        ));
    }
    fn direct_page(&mut self, c: &tools::Console) {
        if !self.hosted
            || !self.ready
            || self.compact
            || (self.tools.active() || c.has_prompt())
            || self.picking
        {
            return;
        }
        match self.page {
            Page::Cooling => self.route("fan"),
            Page::Power => self.route("power"),
            _ => (),
        }
    }
    fn sync_watch(&mut self) {
        if self.ready && self.watch != self.page {
            self.watch = self.page;
            if self.hosted {
                send(match self.page {
                    Page::Cooling => "watch-fan",
                    Page::Power => "watch-power",
                    _ => "watch-none",
                })
            }
        }
    }
    // The latest snapshot may be repeated or coalesced by the host. A touch
    // shortcut must not pull users back after they navigate somewhere else.
    fn follow_panel(&mut self) {
        if !self.hosted || self.compact {
            return;
        }
        let Some(nav) = &self.frame.navigation else {
            return;
        };
        if nav.sequence <= self.last_navigation {
            return;
        }
        self.last_navigation = nav.sequence;
        let page = match nav.destination.as_str() {
            "monitor" => Page::Monitor,
            "storage" => Page::Storage,
            "display" => Page::Display,
            "settings" => Page::Settings,
            _ => return,
        };
        self.navigate(page);
    }

    fn navigate(&mut self, page: Page) {
        self.tools.close();
        self.picking = false;
        self.language_open = false;
        self.graphics_open = false;
        self.page = page;
    }

    fn refresh(&mut self, ctx: &Context) {
        self.live.update();
        if let Ok(mut lock) = self.inbox.lock()
            && let Some((at, f)) = lock.take()
        {
            let before = i18n::active();
            i18n::select(&f.language);
            if before != i18n::active() {
                self.tools.language_changed();
            }
            self.light = f.light;
            self.received = Some(at);
            self.frame = f;
        }
        self.follow_panel();
        if self.page != Page::Monitor {
            self.graphics_open = false;
        }
        if self.page != Page::Settings {
            self.language_open = false;
        }
        self.picker.reconcile(&self.frame);
        if !self.ready && self.started.elapsed() > Duration::from_millis(160) {
            self.ready = true;
            if self.hosted {
                send("ready");
            }
        }
        ctx.request_repaint_after(Duration::from_millis(200));
        #[cfg(feature = "preview")]
        if let Some(out) = &self.export {
            if self.started.elapsed() > Duration::from_millis(1800) && !self.requested {
                ctx.send_viewport_cmd(ViewportCommand::Screenshot(Default::default()));
                self.requested = true;
            }
            let image = ctx.input(|input| {
                input.events.iter().find_map(|e| {
                    if let egui::Event::Screenshot { image, .. } = e {
                        Some(image.clone())
                    } else {
                        None
                    }
                })
            });
            if let Some(img) = image {
                let rgba: Vec<u8> = img.pixels.iter().flat_map(|c| c.to_array()).collect();
                let _ = image::save_buffer(
                    out,
                    &rgba,
                    img.width() as u32,
                    img.height() as u32,
                    image::ColorType::Rgba8,
                );
                ctx.send_viewport_cmd(ViewportCommand::Close);
            }
            if self.started.elapsed() > Duration::from_secs(12) {
                ctx.send_viewport_cmd(ViewportCommand::Close);
            }
        }
    }
}
impl eframe::App for Desktop {
    fn clear_color(&self, _: &Visuals) -> [f32; 4] {
        if self.capsule.is_some() {
            [0.; 4]
        } else {
            palette(self.light).bg.to_normalized_gamma_f32()
        }
    }
    fn update(&mut self, ctx: &Context, frame: &mut eframe::Frame) {
        self.refresh(ctx);
        let online = self.online();
        if let Some(panel) = &mut self.capsule {
            let data = capsule::Readings::collect(&self.frame, &self.live, online);
            panel.show(
                ctx,
                frame,
                self.light,
                self.hosted,
                data,
                &self.frame.capsule_fullscreen,
            );
            return;
        }
        let confirming = !self.compact && self.tools.confirming(self.frame.console.as_ref());
        if !cfg!(feature = "preview")
            && self.hosted
            && !self.compact
            && ctx.input(|i| i.viewport().close_requested())
        {
            ctx.send_viewport_cmd(ViewportCommand::CancelClose);
            if !confirming {
                send("request-close");
            }
        }
        let signal = self.circuit_signal(ctx);
        let t = if self.compact {
            signal.map_or_else(|| touch::colors(self.light), |m| m.palette(ctx))
        } else {
            palette(self.light)
        };
        egui::CentralPanel::default()
            .frame(egui::Frame::NONE.fill(t.bg))
            .show(ctx, |ui| {
                let (w, h) = if self.compact {
                    (640., 360.)
                } else {
                    (1280., 800.)
                };
                if confirming {
                    disable_in_theme(ui, t);
                    ctx.input_mut(|i| {
                        i.events
                            .retain(|e| !matches!(e, Event::Key { .. } | Event::Text(_)))
                    });
                }
                let mut fields = ui.new_child(UiBuilder::new());
                let b = Board::new(ui, t, w, h);
                self.sync_watch();
                if self.compact {
                    self.touch_panel(&b, signal);
                    self.sync_tier_watch();
                } else {
                    self.nav(&b);
                    let c = self.frame.console.as_ref().cloned().unwrap_or_default();
                    self.direct_page(&c);
                    if self.tools.active() {
                        let live = self.live_pipe();
                        let power = [
                            ("处理器功率", "cpu.power.package", "W"),
                            ("处理器温度", "cpu.temperature.package", "°C"),
                        ];
                        let fans = self.frame.fan_metrics();
                        let (primary, secondary) = if self.page == Page::Cooling {
                            (fans, power.as_slice())
                        } else {
                            (power.as_slice(), fans)
                        };
                        let mut signals: Vec<_> = primary
                            .iter()
                            .map(|&(label, key, unit)| (label, self.reading(key, unit)))
                            .collect();
                        if c.monitor_only && matches!(self.page, Page::Power | Page::Cooling) {
                            signals.extend(
                                secondary
                                    .iter()
                                    .map(|&(label, key, unit)| (label, self.reading(key, unit))),
                            );
                            if signals.len() < 4 {
                                signals.push((
                                    "CPU 占用",
                                    self.live
                                        .cpu
                                        .map_or_else(|| "—".into(), |v| format!("{v:.0} %")),
                                ));
                            }
                        }
                        self.tools.editor.temp = if self.online() {
                            self.frame.read("cpu.temperature.package")
                        } else {
                            None
                        };
                        self.tools.show(&b, &mut fields, &c, live, &signals);
                    } else if self.picking {
                        let enabled = self.hosted
                            && self
                                .received
                                .is_some_and(|at| at.elapsed() < Duration::from_secs(5));
                        match self.picker.show(
                            &b,
                            &mut fields,
                            &self.frame,
                            &self.live.cpu_name,
                            enabled,
                        ) {
                            picker::Event::Close => self.picking = false,
                            picker::Event::Choose(token) => send(&format!("model:{token}")),
                            picker::Event::None => (),
                        }
                    } else if self.page == Page::Home {
                        self.home(&b)
                    } else {
                        self.detail(&b)
                    }
                    self.tools.promotion(&b, &c);
                    if !c.warning.is_empty() {
                        let card = b.r(294., 85., 912., 56.);
                        b.rect(card, 12., t.subtle);
                        b.stroke(card, 12., t.accent);
                        b.center_fit_raw(card, &c.warning, 17., true, t.fg);
                    } else if let Some((msg, time)) = &self.notice
                        && time.elapsed() < Duration::from_secs(4)
                    {
                        b.rect(b.r(464., 704., 600., 56.), 12., t.subtle);
                        b.center(764., 732., msg, 16., true, t.accent);
                    }
                }
                if !self.docked
                    && !ctx.input(|i| {
                        i.viewport().maximized == Some(true)
                            || i.viewport().fullscreen == Some(true)
                    })
                {
                    b.stroke(ui.max_rect(), 0., t.line);
                }
            });
        if !self.compact
            && let Some(c) = &self.frame.console
        {
            self.tools
                .show_confirmation(ctx, frame, c, t, self.live_pipe());
        }
    }
    fn on_exit(&mut self, _gl: Option<&eframe::glow::Context>) {
        if self.hosted && self.ready {
            send("exit");
        }
    }
}
fn main() -> eframe::Result {
    let small = has("--compact");
    let docked = small && has("--docked");
    #[cfg(feature = "preview")]
    let render = arg("--render=").is_some();
    #[cfg(not(feature = "preview"))]
    let render = false;
    if has("--usage-notice") || has("--release-notes") {
        return notice::run(has("--release-notes"));
    }
    if !render && !notice::accepted() {
        // Only the trusted .NET host can persist a completed decision.
        if !has("--hosted")
            && let Ok(mut host) = std::env::current_exe()
        {
            host.set_file_name("AOOSTARController.UI.exe");
            let _ = std::process::Command::new(host).spawn();
        }
        return Ok(());
    }
    let capsule = is_capsule();
    let size = if capsule {
        capsule::Capsule::initial_size().map(|n| n * capsule_scale())
    } else if small && render && !has("--native-size") {
        [1920., 1080.]
    } else if small {
        [800., 450.]
    } else {
        [1216., 760.]
    };
    #[cfg(feature = "preview")]
    let size = if render && !capsule {
        arg("--render-size=")
            .and_then(|value| {
                let (w, h) = value.split_once('x')?;
                let dims = [w.parse::<u16>().ok()?, h.parse::<u16>().ok()?];
                dims.iter()
                    .all(|n| (240..=8192).contains(n))
                    .then(|| dims.map(f32::from))
            })
            .unwrap_or(size)
    } else {
        size
    };
    let mut viewport = ViewportBuilder::default()
        .with_inner_size(size)
        .with_clamp_size_to_monitor_size(!render)
        .with_decorations(false)
        .with_min_inner_size(if capsule {
            size
        } else if small {
            [480., 270.]
        } else {
            [896., 560.]
        })
        .with_active(!capsule && !docked && !has("--passive"))
        .with_mouse_passthrough(capsule)
        .with_resizable(!docked && !capsule);
    if capsule {
        viewport = viewport
            .with_taskbar(false)
            .with_transparent(true)
            .with_maximize_button(false);
    }
    if small && (capsule || !has("--hosted")) && !has("--passive") {
        viewport = viewport.with_always_on_top();
    }
    viewport = viewport.with_icon(application_icon());
    let options = eframe::NativeOptions {
        viewport,
        centered: true,
        vsync: true,
        ..Default::default()
    };
    eframe::run_native(
        if capsule {
            "AOOSTAR · Mini"
        } else if small {
            "AOOSTAR · Touch"
        } else {
            "AOOSTAR Control Center"
        },
        options,
        Box::new(|cc| {
            if !capsule {
                taskbar_icon(cc);
            }
            Ok(Box::new(Desktop::new(&cc.egui_ctx)))
        }),
    )
}

#[cfg(test)]
mod navigation_tests {
    use super::*;

    #[test]
    fn viewport_fills_each_display_and_keeps_maximize_clickable() {
        let ctx = Context::default();
        let mut desktop = Desktop::new(&ctx);
        for (width, height, dpi) in [
            (2560., 1440., 1.),
            (2560., 1392., 1.25),
            (1920., 1080., 1.5),
            (1920., 1200., 1.25),
            (3840., 2160., 2.),
            (3440., 1440., 1.5),
            (5120., 1440., 1.25),
            (1366., 768., 1.),
            (1024., 768., 1.),
            (1200., 1920., 1.),
            (1024., 600., 1.),
            (800., 480., 1.),
        ] {
            let size = vec2(width, height) / dpi;
            let pos = (size * vec2(1206. / 1280., 44. / 800.)).to_pos2();
            let mut run = |events| {
                let mut input = RawInput {
                    screen_rect: Some(Rect::from_min_size(Pos2::ZERO, size)),
                    events,
                    ..Default::default()
                };
                input
                    .viewports
                    .get_mut(&ViewportId::ROOT)
                    .unwrap()
                    .native_pixels_per_point = Some(dpi);
                ctx.run(input, |ctx| {
                    CentralPanel::default()
                        .frame(egui::Frame::NONE)
                        .show(ctx, |ui| {
                            for (w, h) in [(640., 360.), (1280., 800.)] {
                                let board = Board::new(ui, palette(false), w, h);
                                let rect = board.r(0., 0., w, h);
                                assert!(rect.min.distance(Pos2::ZERO) < 0.01);
                                assert!((rect.size() * dpi - vec2(width, height)).length() < 0.1);
                                let dial = board.uniform_at(w / 2., h / 2.);
                                assert!(dial.pos(w / 2., h / 2.).distance(rect.center()) < 0.01);
                                assert!(
                                    (dial.r(0., 0., 100., 100.).aspect_ratio() - 1.).abs() < 0.001
                                );
                            }
                            let board = Board::new(ui, palette(false), 1280., 800.);
                            desktop.nav(&board);
                            desktop.home(&board);
                        });
                })
            };
            let press = |pressed| Event::PointerButton {
                pos,
                button: PointerButton::Primary,
                pressed,
                modifiers: Modifiers::NONE,
            };
            run(vec![Event::PointerMoved(pos)]);
            run(vec![press(true)]);
            let out = run(vec![press(false)]);
            assert!(
                out.viewport_output[&ViewportId::ROOT]
                    .commands
                    .iter()
                    .any(|cmd| matches!(cmd, ViewportCommand::Maximized(true))),
                "{width}x{height} {dpi}"
            );
        }
    }

    #[test]
    fn touch_routes_once_and_cannot_request_hardware_changes() {
        let mut app = Desktop::new(&Context::default());
        app.hosted = true;
        for (seq, (target, expected)) in [
            ("monitor", Page::Monitor),
            ("storage", Page::Storage),
            ("display", Page::Display),
            ("settings", Page::Settings),
            ("power-performance", Page::Home),
        ]
        .into_iter()
        .enumerate()
        {
            app.frame.navigation = Some(metrics::Navigation {
                sequence: (seq + 1) as u64,
                destination: target.into(),
            });
            app.page = Page::Home;
            app.compact = true;
            app.follow_panel();
            assert!(app.page == Page::Home);
            app.compact = false;
            app.follow_panel();
            assert!(app.page == expected);
            app.page = Page::Home;
            app.follow_panel();
            assert!(app.page == Page::Home);
        }
        assert!(SENT.with(|sent| sent.borrow().is_empty()));
    }
}

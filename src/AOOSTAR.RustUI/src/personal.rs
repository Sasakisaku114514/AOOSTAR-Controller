//! Touch-only preferences. No elevation, service commands or network requests are needed.
use crate::{
    draw::*,
    landscape,
    mist::{self, Artwork, Crop},
    panel_data::{self, Catalog, Slots},
    photo,
};
use eframe::egui::*;
use serde::{Deserialize, Serialize};
use std::{
    fs,
    io::{self, Write},
    path::{Path, PathBuf},
    sync::mpsc::{Receiver, TryRecvError},
};

#[derive(Clone, Copy, Default, Debug, Eq, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
enum Background {
    #[default]
    Auto,
    Scene(u8),
    Circuit,
    Photo,
}

#[derive(Clone, Default, Debug, PartialEq, Serialize, Deserialize)]
#[serde(default)]
struct Config {
    slots: Option<Slots>,
    background: Background,
    windows_power: bool,
    photo: Option<bool>,
    crop: Crop,
    secondary: Option<Slots>,
    seconds: u8,
}

impl Config {
    fn valid(&self) -> bool {
        !matches!(self.background, Background::Scene(12..))
            && (self.background != Background::Photo || self.photo.is_some())
            && self.crop.valid()
            && matches!(self.seconds, 0 | 5 | 10 | 20)
            && self.slots.iter().chain(self.secondary.iter()).all(|s| {
                s.iter().enumerate().all(|(i, id)| {
                    id.is_empty()
                        || panel_data::identifier(id.strip_prefix("ext.").unwrap_or(id))
                            && !s[..i].contains(id)
                })
            })
    }
    fn visible_slots(&self, second: bool, online: bool, catalog: &Catalog) -> Slots {
        let saved = if second { &self.secondary } else { &self.slots };
        let mut slots = saved.clone().unwrap_or_else(|| {
            if second {
                secondary(online)
            } else {
                panel_data::defaults(online)
            }
        });
        // Keep imported profiles intact, but hide absent fans in every preview and page.
        if catalog.find("fan.rpm.3").is_none() {
            for id in &mut slots {
                if id == "fan.rpm.3" {
                    *id = if saved.is_none() {
                        "uptime".into()
                    } else {
                        String::new()
                    };
                }
            }
        }
        slots
    }

    fn assign(&mut self, second: bool, i: usize, id: String, online: bool) {
        if second {
            self.secondary.get_or_insert_with(|| secondary(online));
            std::mem::swap(&mut self.slots, &mut self.secondary);
        }
        self.choose(i, id, online);
        if second {
            std::mem::swap(&mut self.slots, &mut self.secondary);
        }
    }
    fn choose(&mut self, i: usize, id: String, online: bool) {
        let slots = self
            .slots
            .get_or_insert_with(|| panel_data::defaults(online));
        if !id.is_empty()
            && let Some(other) = slots.iter().position(|v| v == &id)
        {
            slots.swap(i, other);
        } else {
            slots[i] = id;
        }
    }
}
const CONFIG: &str = "preferences.json";
fn file_name(slot: bool) -> &'static str {
    if slot { "image-b.png" } else { "image-a.png" }
}
fn replace(dir: &Path, name: &str, bytes: &[u8]) -> io::Result<()> {
    let tmp = dir.join(format!(".{name}.{}.tmp", std::process::id()));
    let mut writer = fs::OpenOptions::new()
        .create_new(true)
        .write(true)
        .open(&tmp)?;
    let result = (|| {
        writer.write_all(bytes)?;
        writer.sync_all()?;
        drop(writer);
        fs::rename(&tmp, dir.join(name))
    })();
    if result.is_err() {
        let _ = fs::remove_file(tmp);
    }
    result
}
fn save(dir: &Path, mut config: Config, png: Option<&[u8]>) -> io::Result<Config> {
    fs::create_dir_all(dir)?;
    if let Some(bytes) = png {
        // Switch the index only after the resized picture has been persisted.
        let next = !config.photo.unwrap_or(true);
        replace(dir, file_name(next), bytes)?;
        config.photo = Some(next);
    }
    if !config.valid() {
        return Err(io::ErrorKind::InvalidData.into());
    }
    replace(dir, CONFIG, &serde_json::to_vec(&config)?)?;
    Ok(config)
}

#[derive(Clone, Copy, Default, PartialEq)]
enum Tab {
    #[default]
    Data,
    Art,
    Rotation,
    Graphics,
    Crop,
    Pick(usize, usize),
}

fn secondary(online: bool) -> Slots {
    if online {
        [
            "ram.free",
            "disk.free",
            "fan.rpm.3",
            "gpu.igpu.temperature",
            "gpu.igpu.memory.used",
            "disk",
        ]
    } else {
        ["ram.free", "uptime", "ram.used", "disk.free", "ram", "cpu"]
    }
    .map(str::to_owned)
}

#[derive(Default)]
struct Rotation {
    second: bool,
    next: Option<f64>,
    changed: Option<f64>,
}
impl Rotation {
    fn advance(&mut self, now: f64) {
        self.second = !self.second;
        self.next = None;
        self.changed = Some(now);
    }
    fn tick(&mut self, now: f64, seconds: u8, active: bool) {
        if seconds == 0 {
            *self = Self::default();
            return;
        }
        if !active {
            self.next = None;
            self.changed = None;
            return;
        }
        let interval = seconds as f64;
        if now >= *self.next.get_or_insert(now + interval) {
            self.advance(now);
            self.next = Some(now + interval);
        }
    }
}

#[derive(Default)]
pub struct Options {
    pub dir: Option<PathBuf>,
    saved: Config,
    draft: Option<Config>,
    tab: Tab,
    builtin: Option<(u8, Artwork)>,
    photo: Option<Artwork>,
    transition: mist::Transition,
    second: bool,
    before_crop: Crop,
    gpu_page: usize,
    gpu_choice: Option<String>,
    rotation: Rotation,
    importing: Option<Receiver<photo::Import>>,
    trial: Option<(Artwork, Vec<u8>)>,
    message: &'static str,
    photo_failed: bool,
    initialized: bool,
}

impl Options {
    fn read(&mut self, dir: PathBuf) {
        match panel_data::limited(&dir.join(CONFIG), 8192) {
            Ok((data, _)) => {
                if let Ok(settings) = serde_json::from_slice::<Config>(&data)
                    && settings.valid()
                {
                    self.saved = settings;
                } else {
                    self.message = "配置损坏，已使用默认值";
                }
            }
            Err(e) if e.kind() == io::ErrorKind::NotFound => {}
            Err(_) => self.message = "无法读取配置",
        }
        if self.draft.is_some() {
            self.draft = Some(self.saved.clone());
        }
        self.dir = Some(dir);
        self.initialized = true;
    }
    pub fn init(&mut self) {
        if !self.initialized && !cfg!(test) {
            self.initialized = true;
            if let Some(base) = std::env::var_os("LOCALAPPDATA")
                .map(PathBuf::from)
                .filter(|p| p.is_absolute())
            {
                self.read(base.join("AOOSTARController").join("SmallScreen"));
            }
        }
    }
    pub fn slots(&self) -> Option<&Slots> {
        self.saved.slots.as_ref()
    }
    pub fn editing(&self) -> bool {
        self.draft.is_some()
    }
    pub fn open(&mut self, wallpaper: bool) {
        self.draft = Some(self.saved.clone());
        self.second = false;
        self.tab = if wallpaper { Tab::Art } else { Tab::Data };
    }
    #[cfg(any(test, feature = "preview"))]
    pub fn preview(&mut self, tab: &str) {
        match tab {
            "graphics" => self.tab = Tab::Graphics,
            "rotation" => self.tab = Tab::Rotation,
            "crop" => self.tab = Tab::Crop,
            _ => (),
        }
    }
    pub fn cancel(&mut self) {
        self.draft = None;
        self.gpu_page = 0;
        self.gpu_choice = None;
        self.trial = None;
        self.importing = None;
        self.message = "";
    }
    fn finish(&mut self) {
        let Some(draft) = self.draft.clone() else {
            return;
        };
        let Some(dir) = self.dir.as_ref() else {
            self.message = "无法访问用户目录";
            return;
        };
        match save(
            dir,
            draft,
            self.trial.as_ref().map(|(_, png)| png.as_slice()),
        ) {
            Ok(new) => {
                if let Some(choice) = self.gpu_choice.take() {
                    crate::send(&format!("gpu-source:{choice}"));
                }
                self.saved = new;
                self.rotation = Rotation::default();
                if let Some((t, _)) = self.trial.take() {
                    self.photo = Some(t);
                    self.photo_failed = false;
                }
                self.cancel();
            }
            Err(_) => self.message = "无法保存，请检查目录权限",
        }
    }
    fn poll(&mut self, ctx: &Context) {
        let Some(rx) = self.importing.as_ref() else {
            return;
        };
        match rx.try_recv() {
            Err(TryRecvError::Empty) => return,
            Ok(Ok(Some(p))) => {
                self.trial = Some((Artwork::new(ctx, p.image), p.png));
                if let Some(d) = &mut self.draft {
                    d.background = Background::Photo;
                    d.crop = Crop::default();
                    self.before_crop = d.crop;
                    self.tab = Tab::Crop;
                }
                self.message = "";
            }
            Ok(Ok(None)) => self.message = "",
            Ok(Err(e)) => self.message = e,
            Err(_) => self.message = "导入失败，请重试",
        }
        self.importing = None;
    }
    pub fn update(&mut self, ctx: &Context) {
        self.init();
        self.poll(ctx);
    }
    pub fn circuit(&self) -> bool {
        self.draft.as_ref().unwrap_or(&self.saved).background == Background::Circuit
    }
    pub fn follow_controller(&self) -> bool {
        self.circuit() && !self.draft.as_ref().unwrap_or(&self.saved).windows_power
    }
    fn image(&mut self, ctx: &Context) -> Option<Artwork> {
        if let Some((t, _)) = &self.trial {
            return Some(t.clone());
        }
        if self.photo.is_none()
            && !self.photo_failed
            && let (Some(dir), Some(i)) = (&self.dir, self.saved.photo)
        {
            if let Ok(p) = photo::load(&dir.join(file_name(i))) {
                self.photo = Some(Artwork::new(ctx, p.image));
            } else {
                self.photo_failed = true;
                self.message = "图片不可用，已回退至自动背景";
            }
        }
        self.photo.clone()
    }
    fn picture(&mut self, ctx: &Context, auto: u8) -> (Artwork, bool, bool) {
        let selection = self.draft.as_ref().unwrap_or(&self.saved).background;
        if selection == Background::Photo
            && let Some(t) = self.image(ctx)
        {
            return (t, true, true);
        }
        let index = if let Background::Scene(id) = selection {
            id
        } else {
            auto
        };
        if self.builtin.as_ref().is_none_or(|(i, _)| *i != index) {
            self.builtin = Some((index, Artwork::season(ctx, landscape::render(index))));
        }
        (
            self.builtin.as_ref().unwrap().1.clone(),
            index % 3 == 2,
            false,
        )
    }
    pub fn paint(&mut self, b: &Board, auto: u8) -> mist::Backdrop<'_> {
        let (art, white, personal) = self.picture(b.ui.ctx(), auto);
        let cfg = self.draft.as_ref().unwrap_or(&self.saved);
        let layer = mist::Layer {
            art,
            white,
            personal,
            crop: if personal {
                cfg.crop
            } else {
                Crop {
                    wide: true,
                    ..Crop::default()
                }
            },
        };
        self.transition.show(b, layer)
    }
    pub fn cropping(&self) -> bool {
        self.draft.is_some() && self.tab == Tab::Crop
    }
    pub fn next_page(&mut self, now: f64) {
        if self.saved.seconds != 0 {
            self.rotation.advance(now);
        }
    }
    pub fn slide(&mut self, now: f64, home: bool) {
        self.rotation
            .tick(now, self.saved.seconds, home && !self.editing());
    }
    pub fn current_slots(&self, online: bool, catalog: &Catalog) -> Slots {
        self.saved.visible_slots(
            self.rotation.second && self.saved.seconds != 0,
            online,
            catalog,
        )
    }
    pub fn rotating(&self) -> bool {
        self.saved.seconds != 0
    }
    pub fn second_page(&self) -> bool {
        self.rotation.second
    }
    pub fn fade(&self, b: &Board) {
        if !self.rotating() {
            return;
        }
        let at = if self.circuit() { 320. } else { 440. };
        let y = if self.circuit() { 292. } else { 286. };
        for i in 0..2 {
            let on = (i == 1) == self.rotation.second;
            let w = if on { 16. } else { 5. };
            b.rect(
                b.r(at - 10. + i as f32 * 20. - w / 2., y, w, 3.),
                1.5,
                if on { b.t.accent } else { b.t.muted },
            );
        }
        if let Some(start) = self.rotation.changed {
            let age = b.ui.input(|i| i.time) - start;
            if (0.0..0.32).contains(&age) {
                let rect = if self.circuit() {
                    b.r(0., 93., 640., 195.)
                } else {
                    b.r(254., 57., 374., 225.)
                };
                b.rect(
                    rect,
                    12.,
                    b.t.bg.gamma_multiply((1. - age as f32 / 0.32) * 0.65),
                );
                b.ui.ctx().request_repaint();
            }
        }
    }

    pub fn draw(
        &mut self,
        b: &Board,
        online: bool,
        catalog: &Catalog,
        auto: u8,
        graphics: &crate::graphics::Graphics,
    ) {
        let t = b.t;
        if self.importing.is_some() {
            b.center(440., 174., "正在导入图片…", 19., true, t.fg);
            return;
        }
        if let Tab::Pick(i, page) = self.tab {
            self.pick(b, online, catalog, i, page);
            return;
        }
        let close = b.hit("edit-cancel", b.r(248., 5., 54., 54.));
        if close.clicked() {
            self.cancel();
            return;
        }
        b.icon_at(close.rect.center(), '\u{e8bb}', 15., t.muted);
        for (x, tab, name) in [
            (333., Tab::Data, "数据"),
            (398., Tab::Art, "背景"),
            (463., Tab::Rotation, "轮换"),
            (528., Tab::Graphics, "GPU"),
        ] {
            if b.hit(name, b.r(x - 32., 4., 64., 56.)).clicked() {
                self.tab = tab;
                self.message = "";
            }
            let on = self.tab == tab;
            b.center_fit(
                b.r(x - 30., 5., 60., 54.),
                name,
                17.,
                on,
                if on { t.accent } else { t.muted },
            );
            if on {
                b.rect(b.r(x - 12., 58., 24., 2.), 1., t.accent);
            }
        }
        if button(b, 563., 5., 65., "完成", false) {
            if self
                .gpu_choice
                .as_deref()
                .is_some_and(|choice| !graphics.can_apply(choice))
            {
                self.message = "显卡未连接";
                self.tab = Tab::Graphics;
                self.gpu_choice = None;
                return;
            }
            self.finish();
            return;
        }
        b.line((261., 61.), (619., 61.), 0.7, t.line);
        if self.tab == Tab::Graphics {
            if let Some(value) = graphics.picker(
                b,
                true,
                &mut self.gpu_page,
                self.gpu_choice.as_deref(),
                online,
            ) {
                self.gpu_choice = Some(value);
                self.message = "";
            }
            if !self.message.is_empty() {
                b.rect(b.r(261., 293., 219., 48.), 6., t.bg);
                b.fit(
                    b.r(265., 292., 211., 50.),
                    self.message,
                    14.,
                    false,
                    t.accent,
                );
            }
        } else if self.tab == Tab::Rotation {
            self.rotation_controls(b, online, catalog)
        } else if self.tab == Tab::Art {
            self.art(b, auto)
        } else {
            self.fields(b, catalog, online)
        }
    }

    fn fields(&mut self, b: &Board, catalog: &Catalog, online: bool) {
        let t = b.t;
        let draft = self.draft.as_mut().unwrap();
        let auto = !self.second && draft.slots.is_none();
        let slots = draft.visible_slots(self.second, online, catalog);
        for (i, id) in slots.iter().enumerate() {
            let x = 261. + (i % 2) as f32 * 184.;
            let y = 75. + (i / 2) as f32 * 71.;
            let r = b.r(x, y, 174., 62.);
            let hit = b.hit(&format!("slot-{i}"), r);
            b.rect(r, 10., if hit.hovered() { t.subtle } else { t.panel });
            let title = if id.is_empty() {
                "已隐藏"
            } else {
                catalog.find(id).map_or("未接入", |v| v.title.as_str())
            };
            b.text(
                x + 12.,
                y + 31.,
                &format!("0{}", i + 1),
                14.,
                true,
                t.accent,
            );
            b.fit_raw(
                b.r(x + 42., y + 4., 103., 54.),
                crate::i18n::metric(if catalog.find(id).is_some() { id } else { "" }, title),
                17.,
                true,
                if id.is_empty() { t.muted } else { t.fg },
            );
            b.icon(x + 155., y + 31., '\u{e70d}', 13., t.muted);
            if hit.clicked() {
                self.tab = Tab::Pick(i, 0);
                self.message = "";
            }
        }
        let hint = if !self.message.is_empty() {
            self.message
        } else if !catalog.feed_status.is_empty() {
            catalog.feed_status
        } else if auto && !online {
            "本机模式 · 编辑后按六项显示"
        } else if auto {
            "自动布局 · 点选位置更换"
        } else {
            "选中已有项可互换位置"
        };
        if draft.seconds == 0 || !self.message.is_empty() {
            b.fit(b.r(263., 297., 218., 51.), hint, 15., false, t.muted);
        } else {
            for (x, on, name) in [(261., false, "A"), (372., true, "B")] {
                if button(b, x, 295., 102., name, self.second == on) {
                    self.second = on;
                }
            }
        }
        if button(b, 492., 295., 127., "恢复默认", false) {
            if self.second {
                draft.secondary = None;
            } else {
                draft.slots = None;
            }
            self.message = "";
        }
    }

    fn pick(&mut self, b: &Board, online: bool, catalog: &Catalog, i: usize, page: usize) {
        let t = b.t;
        let pages = catalog.rows.len().div_ceil(6).max(1);
        let page = page.min(pages - 1);
        if button(b, 255., 5., 71., "返回", false) {
            self.tab = Tab::Data;
            return;
        }
        b.center(
            440.,
            32.,
            &crate::i18n::phrase("位置 0{}", &[&(i + 1).to_string()]),
            17.,
            true,
            t.fg,
        );
        let draft = self.draft.as_mut().unwrap();
        if button(b, 544., 5., 80., "隐藏", false) {
            draft.assign(self.second, i, String::new(), online);
            self.tab = Tab::Data;
            return;
        }
        let slots = draft.visible_slots(self.second, online, catalog);
        for (k, item) in catalog.rows.iter().skip(page * 6).take(6).enumerate() {
            let x = 261. + (k % 2) as f32 * 184.;
            let y = 73. + (k / 2) as f32 * 72.;
            let r = b.r(x, y, 174., 63.);
            let hit = b.hit(&format!("pick-{}", item.id), r);
            let pos = slots.iter().position(|slot| slot == &item.id);
            let on = pos == Some(i);
            b.rect(
                r,
                10.,
                if on || hit.hovered() {
                    t.subtle
                } else {
                    t.panel
                },
            );
            b.fit_raw(
                b.r(x + 12., y + 4., 127., 31.),
                crate::i18n::metric(&item.id, &item.title),
                16.,
                true,
                if on { t.accent } else { t.fg },
            );
            if let Some(p) = pos {
                b.text(
                    x + 144.,
                    y + 18.,
                    &format!("0{}", p + 1),
                    12.,
                    true,
                    t.accent,
                );
            }
            let value = if item.value.is_some() {
                format!("{} {}", item.formatted(), item.unit)
            } else {
                crate::i18n::tr("暂无读数").to_owned()
            };
            let value = if item.id.starts_with("ext.") {
                crate::i18n::phrase("外部 · {}", &[&value])
            } else {
                value
            };
            b.fit(
                b.r(x + 12., y + 33., 150., 24.),
                &value,
                14.,
                false,
                t.muted,
            );
            if hit.clicked() {
                draft.assign(self.second, i, item.id.clone(), online);
                self.tab = Tab::Data;
            }
        }
        if button(b, 261., 294., 99., "上一页", false) {
            self.tab = Tab::Pick(i, (page + pages - 1) % pages);
        }
        if button(b, 519., 294., 99., "下一页", false) {
            self.tab = Tab::Pick(i, (page + 1) % pages);
        }
        b.center(
            440.,
            321.,
            &format!("{} / {}", page + 1, pages),
            15.,
            false,
            t.muted,
        );
    }
    fn rotation_controls(&mut self, b: &Board, online: bool, catalog: &Catalog) {
        let d = self.draft.as_mut().unwrap();
        let t = b.t;
        b.fit(b.r(264., 70., 350., 36.), "参数轮换", 17., true, t.fg);
        for (i, (seconds, name)) in [(0, "关闭"), (5, "5 s"), (10, "10 s"), (20, "20 s")]
            .into_iter()
            .enumerate()
        {
            if button(
                b,
                261. + i as f32 * 91.,
                110.,
                83.,
                name,
                d.seconds == seconds,
            ) {
                d.seconds = seconds;
                if seconds == 0 {
                    self.second = false;
                }
            }
        }
        let groups = [
            d.visible_slots(false, online, catalog),
            d.visible_slots(true, online, catalog),
        ];
        for (i, slots) in groups.iter().enumerate() {
            let enabled = i == 0 || d.seconds > 0;
            let y = 175. + i as f32 * 61.;
            let r = b.r(261., y, 356., 56.);
            let hit = enabled.then(|| {
                b.hit(
                    if i == 0 {
                        "open-group-a"
                    } else {
                        "open-group-b"
                    },
                    r,
                )
            });
            if hit.as_ref().is_some_and(|h| h.hovered()) {
                b.rect(r, 10., t.subtle);
            }
            b.center(
                282.,
                y + 28.,
                if i == 0 { "A" } else { "B" },
                19.,
                true,
                if enabled { t.accent } else { t.muted },
            );
            let mut labels = slots.iter().filter(|id| !id.is_empty()).map(|id| {
                catalog.find(id).map_or_else(
                    || crate::i18n::tr("未接入"),
                    |v| crate::i18n::metric(id, &v.title),
                )
            });
            let top = labels.by_ref().take(3).collect::<Vec<_>>().join("  ·  ");
            let bottom = labels.collect::<Vec<_>>().join("  ·  ");
            let y1 = if bottom.is_empty() { y + 28. } else { y + 16. };
            b.fit_raw(
                b.r(308., y1 - 12., 266., 24.),
                if top.is_empty() {
                    crate::i18n::tr("已隐藏")
                } else {
                    &top
                },
                15.,
                false,
                if enabled { t.fg } else { t.muted },
            );
            b.fit_raw(b.r(308., y + 27., 266., 24.), &bottom, 14., false, t.muted);
            if let Some(hit) = hit {
                b.icon(600., y + 28., '\u{e70f}', 14., t.muted);
                if hit.clicked() {
                    self.second = i == 1;
                    self.tab = Tab::Data;
                    self.message = "";
                }
            } else {
                b.center_fit(b.r(570., y + 11., 46., 34.), "关闭", 13., false, t.muted);
            }
        }
        b.fit(
            b.r(263., 298., 353., 42.),
            if self.message.is_empty() {
                if d.seconds == 0 {
                    "选择间隔后启用 B 组"
                } else {
                    "仅总览页自动轮换"
                }
            } else {
                self.message
            },
            15.,
            false,
            t.muted,
        );
    }
    pub fn crop_editor(&mut self, b: &Board) {
        let Some(art) = self.image(b.ui.ctx()) else {
            self.tab = Tab::Art;
            return;
        };
        let d = self.draft.as_mut().unwrap();
        let t = b.t;
        let c = &mut d.crop;
        let p = &b.p;
        b.center_fit(
            b.r(14., 5., 374., 40.),
            "拖动图片调整显示区域",
            16.,
            true,
            t.fg,
        );
        let size = c.target() * if c.wide { 0.58 } else { 0.81 };
        let r = Rect::from_center_size(b.pos(201., 197.), size * b.s);
        b.rect(r, 3., C::BLACK);
        c.paint(p, &art.image, r, 1., false);
        let drag = b.ui.interact(r, Id::new("reframe"), Sense::drag());
        if drag.dragged() {
            c.pan(drag.drag_delta(), art.image.size_vec2(), r.size());
        }
        b.stroke(r, 2., t.accent);
        if drag.dragged() {
            for f in [1. / 3., 2. / 3.] {
                let v = r.min + r.size() * f;
                let line = Stroke::new(b.s * 0.6, C::from_white_alpha(150));
                p.line_segment([pos2(v.x, r.top()), pos2(v.x, r.bottom())], line);
                p.line_segment([pos2(r.left(), v.y), pos2(r.right(), v.y)], line);
            }
        }
        for (x, wide, title) in [(402., false, "左侧"), (519., true, "全屏")] {
            if button(b, x, 10., 109., title, c.wide == wide) {
                c.wide = wide;
            }
        }
        if button(b, 402., 72., 109., "旋转", false) {
            c.turns = (c.turns + 1) % 4;
            (c.x, c.y) = (1. - c.y, c.x);
        }
        if button(
            b,
            519.,
            72.,
            109.,
            if c.fit { "填满" } else { "适应" },
            false,
        ) {
            c.fit = !c.fit;
            c.zoom = 1.;
            c.x = 0.5;
            c.y = 0.5;
        }
        for (i, (name, v, min, max)) in [
            ("缩放", &mut c.zoom, 1., 5.),
            ("亮度", &mut c.light, 0.35, 1.),
        ]
        .into_iter()
        .enumerate()
        {
            let y = 151. + i as f32 * 65.;
            b.fit(b.r(404., y - 13., 150., 26.), name, 15., false, t.muted);
            b.center(595., y, &format!("{:.0}%", *v * 100.), 15., true, t.fg);
            let track = b.r(409., y + 24., 209., 5.);
            let h = b.ui.interact(
                track.expand2(vec2(8., 17.) * b.s),
                Id::new(("crop-slider", i)),
                Sense::click_and_drag(),
            );
            if (h.clicked() || h.dragged())
                && let Some(pos) = h.interact_pointer_pos()
            {
                *v = min + (max - min) * ((pos.x - track.left()) / track.width()).clamp(0., 1.);
            }
            let w = track.width() * (*v - min) / (max - min);
            b.rect(track, 2., t.line);
            b.rect(
                Rect::from_min_size(track.min, vec2(w, track.height())),
                2.,
                t.accent,
            );
            p.circle_filled(track.left_center() + vec2(w, 0.), 9. * b.s, t.accent);
        }
        if button(b, 394., 287., 73., "返回", false) {
            *c = self.before_crop;
            self.tab = Tab::Art;
        }
        if button(b, 474., 287., 73., "重置", false) {
            *c = Crop::default();
        }
        if button(b, 554., 287., 73., "应用", true) {
            self.tab = Tab::Art;
        }
    }

    fn art(&mut self, b: &Board, auto: u8) {
        let t = b.t;
        let draft = self.draft.as_mut().unwrap();
        let current = match draft.background {
            Background::Scene(id) => id,
            _ => auto,
        };
        let hint = if !self.message.is_empty() {
            self.message
        } else {
            match draft.background {
                Background::Auto => "按季节与时间轮换",
                Background::Circuit => "跟随电源模式",
                Background::Scene(_) => "固定场景",
                Background::Photo => "使用我的图片",
            }
        };
        if self.message.is_empty() {
            b.fit(b.r(496., 70., 128., 48.), hint, 14., false, t.muted);
        } else {
            let text = b.p.layout(
                crate::i18n::tr(hint).into(),
                FontId::proportional(13. * b.s),
                t.fg,
                126. * b.s,
            );
            b.p.galley(b.pos(496., 95.) - vec2(0., text.size().y * 0.5), text, t.fg);
        }
        for (x, title, choice) in [
            (261., "四季自动", Background::Auto),
            (378., "电竞联动", Background::Circuit),
        ] {
            if button(b, x, 68., 108., title, draft.background == choice) {
                draft.background = choice;
                self.message = "";
            }
        }
        if draft.background == Background::Circuit {
            for (x, system, text) in [(261., false, "控制中心优先"), (445., true, "Windows")]
            {
                if button(b, x, 134., 173., text, draft.windows_power == system) {
                    draft.windows_power = system;
                    self.message = "";
                }
            }
            let source = if draft.windows_power {
                "仅跟随 Windows 电源模式"
            } else {
                "读不到功率档位时跟随 Windows"
            };
            b.center_fit(b.r(261., 191., 355., 34.), source, 14., false, t.muted);
            for (x, c, name) in [
                (292., 0x19c4b0, "安静"),
                (410., 0xa47aff, "平衡"),
                (529., 0xf04458, "性能"),
            ] {
                b.dot(x - 22., 247., 4., rgb(c));
                b.center_fit(b.r(x - 12., 231., 94., 32.), name, 16., true, t.fg);
            }
        } else {
            let selected = matches!(draft.background, Background::Auto | Background::Scene(_));
            for (i, season) in ["春", "夏", "秋", "冬"].into_iter().enumerate() {
                let i = i as u8;
                if button(
                    b,
                    261. + i as f32 * 91.,
                    134.,
                    83.,
                    season,
                    selected && current / 3 == i,
                ) {
                    draft.background = Background::Scene(3 * i + current % 3);
                    self.message = "";
                }
            }
            for (i, time) in ["清晨", "白天", "夜晚"].into_iter().enumerate() {
                let i = i as u8;
                if button(
                    b,
                    261. + i as f32 * 122.,
                    199.,
                    113.,
                    time,
                    selected && current % 3 == i,
                ) {
                    draft.background = Background::Scene(current / 3 * 3 + i);
                    self.message = "";
                }
            }
        }
        if button(b, 261., 277., 174., "导入图片", false) {
            self.importing = Some(photo::begin(b.ui.ctx().clone()));
        }
        if button(
            b,
            445.,
            277.,
            173.,
            "我的图片",
            draft.background == Background::Photo,
        ) {
            if self.trial.is_some() || draft.photo.is_some() && !self.photo_failed {
                draft.background = Background::Photo;
                self.before_crop = draft.crop;
                self.tab = Tab::Crop;
                self.message = "";
            } else {
                self.message = "请先导入 JPG、PNG 或 BMP";
            }
        }
    }
}
fn button(b: &Board, x: f32, y: f32, w: f32, title: &str, on: bool) -> bool {
    let t = b.t;
    let r = b.r(x, y, w, 54.);
    let hit = b.hit(&format!("personal-{title}"), r);
    if on || hit.hovered() || y >= 68. {
        b.rect(
            r,
            10.,
            if on || hit.hovered() {
                t.subtle
            } else {
                t.panel
            },
        );
    }
    b.center_fit(
        r.shrink(5. * b.s),
        title,
        17.,
        on,
        if on || title == "完成" {
            t.accent
        } else {
            t.fg
        },
    );
    hit.clicked()
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn swap_hide_or_restore_and_reject_duplicate_config() {
        let mut c = Config::default();
        c.choose(0, "cpu".into(), true);
        let slots = c.slots.as_ref().unwrap();
        assert_eq!(slots[0], "cpu");
        assert_eq!(slots[3], "cpu.temperature.package");
        c.choose(3, String::new(), true);
        c.choose(4, String::new(), true);
        assert!(c.valid());
        c.slots.as_mut().unwrap()[4] = "cpu".into();
        assert!(!c.valid());
        c.slots = None;
        c.background = Background::Scene(12);
        assert!(!c.valid());
    }
    #[test]
    fn crop_controls_edit_the_draft_and_cancel_restores_the_saved_frame() {
        let ctx = Context::default();
        fonts(&ctx);
        let mut opts = Options::default();
        opts.saved.background = Background::Photo;
        opts.saved.photo = Some(true);
        opts.photo = Some(Artwork::new(&ctx, ColorImage::new([50, 30], C::WHITE)));
        opts.open(true);
        opts.preview("crop");
        let render = |o: &mut Options, events: Vec<Event>| {
            let _ = ctx.run(
                RawInput {
                    events,
                    screen_rect: Some(Rect::from_min_size(Pos2::ZERO, vec2(1920., 1080.))),
                    ..Default::default()
                },
                |ctx| {
                    CentralPanel::default().frame(Frame::NONE).show(ctx, |ui| {
                        let b = Board::new(ui, crate::touch::colors(false), 640., 360.);
                        o.crop_editor(&b);
                    });
                },
            );
        };
        let drag = |o: &mut Options, x: f32, y: f32, dx: f32| {
            let p = pos2(x * 3., y * 3.);
            let end = p + vec2(dx * 3., 0.);
            let event = |pos, pressed| Event::PointerButton {
                pos,
                button: PointerButton::Primary,
                pressed,
                modifiers: Modifiers::NONE,
            };
            render(o, vec![Event::PointerMoved(p)]);
            render(o, vec![event(p, true)]);
            render(o, vec![Event::PointerMoved(end)]);
            render(o, vec![event(end, false)]);
        };
        render(&mut opts, vec![]);
        drag(&mut opts, 565., 35., 0.);
        drag(&mut opts, 448., 91., 0.);
        drag(&mut opts, 510., 175., 80.);
        drag(&mut opts, 612., 240., -160.);
        drag(&mut opts, 200., 200., 50.);
        let c = opts.draft.as_ref().unwrap().crop;
        assert!(
            c.wide && c.turns == 1 && c.zoom > 4. && c.light < 0.6 && c.x < 0.5 && c.valid(),
            "{c:?}"
        );
        drag(&mut opts, 425., 312., 0.);
        assert!(!opts.cropping());
        assert_eq!(opts.draft.as_ref().unwrap().crop, opts.saved.crop);
        opts.preview("crop");
        drag(&mut opts, 565., 35., 0.);
        drag(&mut opts, 591., 312., 0.);
        assert!(!opts.cropping());
        assert!(opts.draft.as_ref().unwrap().crop.wide && !opts.saved.crop.wide);
        opts.cancel();
        assert_eq!(opts.saved.crop, Crop::default());
    }
    #[test]
    fn old_preferences_are_static_and_edits_stay_on_their_own_page() {
        let mut c: Config = serde_json::from_str(r#"{"background":{"scene":8}}"#).unwrap();
        assert!(c.valid());
        assert_eq!(c.seconds, 0);
        assert_eq!(c.crop, Crop::default());
        c.assign(true, 0, "ext.abc".into(), true);
        assert!(c.slots.is_none());
        c.assign(false, 1, "ext.abc".into(), false);
        assert_eq!(c.secondary.as_ref().unwrap()[0], "ext.abc");
        assert_eq!(c.slots.as_ref().unwrap()[1], "ext.abc");
        assert!(c.valid());
        c.seconds = 1;
        assert!(!c.valid());
        c.seconds = 20;
        c.crop.zoom = 5.1;
        assert!(!c.valid());
        c.crop.zoom = 1.;
        c.crop.x = f32::NAN;
        assert!(!c.valid());
        c.crop.x = 0.;
        c.secondary.as_mut().unwrap()[3] = "ext.abc".into();
        assert!(!c.valid());
    }
    #[test]
    fn slideshow_pauses_for_controls_and_editors_and_does_not_catch_up() {
        let mut o = Options::default();
        o.saved.seconds = 5;
        o.slide(0., true);
        o.slide(4.9, true);
        assert_eq!(
            o.current_slots(true, &Catalog::default()),
            panel_data::defaults(true)
        );
        o.slide(5., true);
        assert_eq!(o.current_slots(true, &Catalog::default())[2], "uptime");
        o.slide(5.5, false);
        o.slide(100., true);
        assert!(o.second_page());
        o.open(false);
        o.slide(107., true);
        o.cancel();
        o.slide(108., true);
        assert!(o.second_page());
        o.slide(113., true);
        assert!(!o.second_page());
        o.slide(999., true);
        assert!(o.second_page());
        o.slide(999.1, true);
        assert!(o.second_page());
        o.saved.seconds = 0;
        o.slide(1000., true);
        assert!(!o.second_page());
        o.next_page(2000.);
        assert!(!o.second_page());
    }
    #[test]
    fn persist_custom_and_recover_after_source_is_gone() {
        let ctx = Context::default();
        let dir = std::env::temp_dir().join(format!("aoostar-test-picture-{}", std::process::id()));
        fs::create_dir(&dir).unwrap();
        let file = dir.join("测试样张.png");
        image::RgbImage::new(21, 34).save(&file).unwrap();
        let selected = photo::load(&file).unwrap();
        fs::remove_file(&file).unwrap();
        let mut prefs = Options::default();
        prefs.read(dir.clone());
        prefs.open(true);
        let (tx, rx) = std::sync::mpsc::channel();
        prefs.importing = Some(rx);
        tx.send(Ok(Some(selected))).unwrap();
        prefs.poll(&ctx);
        assert!(prefs.cropping());
        let crop = Crop {
            x: 0.3,
            y: 0.75,
            turns: 1,
            fit: true,
            wide: true,
            zoom: 2.,
            light: 0.72,
        };
        let draft = prefs.draft.as_mut().unwrap();
        draft.crop = crop;
        draft.seconds = 10;
        draft.assign(true, 2, "ext.custom".into(), true);
        prefs
            .draft
            .as_mut()
            .unwrap()
            .choose(4, "ext.ups".into(), true);
        prefs.finish();
        let mut again = Options::default();
        again.read(dir.clone());
        assert_eq!(again.slots().unwrap()[4], "ext.ups");
        assert_eq!(again.saved.crop, crop);
        assert_eq!(again.saved.secondary.as_ref().unwrap()[2], "ext.custom");
        assert_eq!(again.saved.seconds, 10);
        assert_eq!(again.saved.background, Background::Photo);
        assert!(again.picture(&ctx, 0).1);
        assert!(again.photo.is_some());
        again.open(true);
        again.draft.as_mut().unwrap().background = Background::Scene(4);
        again.cancel();
        assert_eq!(again.saved.background, Background::Photo);
        fs::remove_file(dir.join("image-a.png")).unwrap();
        again.photo = None;
        assert!(!again.picture(&ctx, 1).1);
        assert!(again.photo_failed);
        fs::write(dir.join(CONFIG), b"{").unwrap();
        let mut recovered = Options::default();
        recovered.read(dir.clone());
        assert_eq!(recovered.saved, Config::default());
        fs::remove_file(dir.join(CONFIG)).unwrap();
        fs::remove_dir(dir).unwrap();
    }
}

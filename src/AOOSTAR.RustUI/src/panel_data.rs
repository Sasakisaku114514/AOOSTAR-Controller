//! A display-only catalog. Input here never becomes a service frame or a control action.
use crate::{Desktop, draw::*};
use serde::Deserialize;
use std::{
    collections::{HashMap, VecDeque},
    fs,
    io::Read,
    path::Path,
    time::{Duration, Instant, SystemTime},
};

pub type Slots = [String; 6];

pub fn defaults(online: bool) -> Slots {
    if online {
        [
            "cpu.temperature.package",
            "cpu.power.package",
            "fan.rpm.2",
            "cpu",
            "gpu.igpu.load",
            "ram",
        ]
    } else {
        ["ram.used", "disk.free", "uptime", "cpu", "disk", "ram"]
    }
    .map(str::to_owned)
}

#[derive(Clone, Debug)]
pub struct Reading {
    pub id: String,
    pub title: String,
    pub source: String,
    pub unit: String,
    pub value: Option<f64>,
    pub max: Option<f64>,
    digits: u8,
}
impl Reading {
    pub fn formatted(&self) -> String {
        self.value
            .map_or_else(|| "—".into(), |v| format!("{:.*}", self.digits as usize, v))
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct Feed {
    v: u8,
    items: Vec<Item>,
}
#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct Item {
    id: String,
    label: String,
    unit: String,
    value: Option<f64>,
    max: Option<f64>,
    #[serde(default)]
    decimals: u8,
}
pub fn identifier(s: &str) -> bool {
    (1..=32).contains(&s.len())
        && s.bytes()
            .all(|c| c.is_ascii_alphanumeric() || matches!(c, b'-' | b'_' | b'.'))
}
fn text_ok(s: &str, n: usize) -> bool {
    s.trim() == s
        && s.chars().count() <= n
        && s.chars()
            .all(|c| c.is_alphanumeric() || " %°/.-+·".contains(c))
}
fn parse(data: &[u8], fresh: bool) -> Option<Vec<Reading>> {
    let feed =
        serde_json::from_slice::<Feed>(data.strip_prefix(&[239, 187, 191]).unwrap_or(data)).ok()?;
    if feed.v != 1 || feed.items.len() > 16 {
        return None;
    }
    let mut out: Vec<Reading> = vec![];
    for item in feed.items {
        let id = format!("ext.{}", item.id);
        if !identifier(&item.id)
            || item.label.is_empty()
            || !text_ok(&item.label, 8)
            || !text_ok(&item.unit, 5)
            || item.decimals > 2
            || item
                .value
                .is_some_and(|v| !v.is_finite() || v.abs() > 99999999.)
            || item.max.is_some_and(|m| !(0.0001..=1e9).contains(&m))
            || out.iter().any(|r| r.id == id)
        {
            return None;
        }
        out.push(Reading {
            id,
            title: item.label,
            source: String::new(),
            unit: item.unit,
            value: item.value.filter(|_| fresh),
            max: item.max,
            digits: item.decimals,
        });
    }
    Some(out)
}

pub fn limited(path: &Path, n: u64) -> std::io::Result<(Vec<u8>, SystemTime)> {
    use std::os::windows::fs::{MetadataExt, OpenOptionsExt};
    use windows_sys::Win32::Storage::FileSystem::{
        FILE_ATTRIBUTE_REPARSE_POINT, FILE_FLAG_OPEN_REPARSE_POINT,
    };
    let file = fs::OpenOptions::new()
        .read(true)
        .custom_flags(FILE_FLAG_OPEN_REPARSE_POINT)
        .open(path)?;
    let meta = file.metadata()?;
    if !meta.is_file()
        || meta.len() > n
        || meta.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT != 0
    {
        return Err(std::io::ErrorKind::InvalidData.into());
    }
    let mut bytes = Vec::with_capacity(meta.len() as usize);
    file.take(n + 1).read_to_end(&mut bytes)?;
    if bytes.len() as u64 > n {
        return Err(std::io::ErrorKind::InvalidData.into());
    }
    Ok((bytes, meta.modified()?))
}

#[derive(Default)]
pub struct Catalog {
    pub rows: Vec<Reading>,
    pub history: HashMap<String, VecDeque<Option<f64>>>,
    last: Option<(Instant, bool)>,
    gpu_identity: String,
    pub feed_status: &'static str,
}
impl Catalog {
    pub fn find(&self, id: &str) -> Option<&Reading> {
        self.rows.iter().find(|r| r.id == id)
    }
    fn ingest(&mut self, path: Option<&Path>) {
        self.feed_status = "";
        let Some(dir) = path else { return };
        match limited(&dir.join("readings.json"), 16384) {
            Ok((data, stamp)) => {
                let fresh = stamp
                    .elapsed()
                    .is_ok_and(|age| age <= Duration::from_secs(15));
                if let Some(rows) = parse(&data, fresh) {
                    self.feed_status = if !fresh {
                        "外部数据过期"
                    } else if rows.is_empty() {
                        ""
                    } else {
                        "外部数据已接入"
                    };
                    self.rows.extend(rows);
                } else {
                    self.feed_status = "外部数据格式错误";
                }
            }
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => {}
            Err(_) => self.feed_status = "无法读取外部数据",
        }
    }
}
impl Desktop {
    pub(super) fn update_history(&mut self) {
        let online = self.online();
        let gpu = &self.frame.graphics;
        let identity = if gpu.multi() {
            format!("{}:{}", gpu.active, gpu.name())
        } else {
            gpu.active.clone()
        };
        let c = &self.clock.data;
        if c.gpu_identity == identity
            && c.last
                .is_some_and(|(last, was)| was == online && last.elapsed() < Duration::from_secs(1))
        {
            return;
        }
        let s = &self.live;
        let local = [
            ("cpu", "CPU", "%", s.cpu, 0),
            (
                "ram",
                "内存",
                "%",
                s.ram.and_then(|(u, m)| (m > 0.).then_some(100. * u / m)),
                0,
            ),
            (
                "disk",
                "系统盘",
                "%",
                s.disk
                    .and_then(|(_, u, m)| (m > 0.).then_some(100. * u / m)),
                0,
            ),
            ("ram.used", "已用内存", "GB", s.ram.map(|(u, _)| u), 1),
            ("ram.free", "可用内存", "GB", s.ram.map(|(u, m)| m - u), 1),
            (
                "disk.free",
                "可用空间",
                "GB",
                s.disk.map(|(_, u, m)| m - u),
                0,
            ),
            ("uptime", "运行时间", "h", Some(s.uptime as f64 / 3600.), 1),
        ];
        let sensors = [
            ("cpu.temperature.package", "温度", "°C", 0),
            ("cpu.power.package", "功率", "W", 1),
            ("fan.rpm.2", self.frame.fan_metrics()[0].0, "RPM", 0),
            ("gpu.igpu.load", "GPU", "%", 0),
            ("gpu.igpu.temperature", "GPU 温度", "°C", 0),
            ("gpu.igpu.memory.used", "显存", "MB", 0),
        ];
        let c = &mut self.clock.data;
        if c.last
            .is_some_and(|(at, _)| at.elapsed() > Duration::from_secs(3))
        {
            c.history.clear();
        }
        c.gpu_identity = identity;
        c.last = Some((Instant::now(), online));
        let old = std::mem::take(&mut c.rows);
        for (id, title, unit, val, digits) in local.into_iter().chain(
            sensors
                .into_iter()
                .chain(
                    self.frame
                        .fan_metrics()
                        .get(1)
                        .map(|&(title, id, unit)| (id, title, unit, 0)),
                )
                .map(|(id, title, unit, digits)| {
                    (
                        id,
                        title,
                        unit,
                        self.frame.read(id).filter(|_| online),
                        digits,
                    )
                }),
        ) {
            c.rows.push(Reading {
                id: id.into(),
                source: if id.starts_with("gpu.") {
                    c.gpu_identity.clone()
                } else {
                    String::new()
                },
                title: if id.starts_with("gpu.") && gpu.multi() {
                    gpu.title(id)
                } else {
                    title.into()
                },
                unit: unit.into(),
                value: val.filter(|n| n.is_finite()),
                digits,
                max: (unit == "%").then_some(100.),
            });
        }
        c.ingest(self.clock.options.dir.as_deref());
        // Never join unrelated samples if a provider reuses an id with a different scale.
        c.history.retain(|id, _| {
            let prev = old.iter().find(|r| &r.id == id);
            let now = c.rows.iter().find(|r| &r.id == id);
            prev.zip(now).is_some_and(|(a, b)| {
                a.source == b.source && a.title == b.title && a.unit == b.unit && a.max == b.max
            })
        });
        for r in &c.rows {
            let h = c.history.entry(r.id.clone()).or_default();
            if h.len() >= 60 {
                h.pop_front();
            }
            h.push_back(r.value);
        }
    }
}

pub fn normalized(r: &Reading, history: &VecDeque<Option<f64>>) -> VecDeque<Option<f64>> {
    let floor = history.iter().flatten().copied().fold(0.0, f64::min);
    let ceil = r
        .max
        .unwrap_or_else(|| history.iter().flatten().copied().fold(1., f64::max));
    history
        .iter()
        .map(|v| v.map(|v| 100. * (v - floor) / (ceil - floor)))
        .collect()
}

pub fn draw_row(b: &Board, y: f32, r: &Reading, history: &VecDeque<Option<f64>>, trends: bool) {
    use eframe::egui::*;
    let t = b.t;
    let title = crate::i18n::metric(&r.id, &r.title);
    let left = if title.chars().count() <= 3 {
        332.
    } else {
        360.
    };
    b.fit_raw(
        b.r(265., y - 16., left - 272., 32.),
        title,
        16.,
        true,
        t.muted,
    );
    let text = if r.value.is_some() {
        format!("{}{}", r.formatted(), r.unit)
    } else {
        "—".into()
    };
    let text_size = 19. * b.s;
    let measure = |s| {
        b.p.layout_no_wrap(
            text.clone(),
            FontId::new(s, FontFamily::Name("strong".into())),
            t.fg,
        )
    };
    let mut g = measure(text_size);
    if g.size().x > 116. * b.s {
        g = measure(text_size * 116. * b.s / g.size().x);
    }
    let right = 615. - (g.size().x / b.layout.x + 13.).max(75.);
    b.p.galley(
        b.pos(615., y) - crate::draw::ink(&g).right_center().to_vec2(),
        g,
        t.fg,
    );
    let width = right - left;
    if trends || r.max.is_none() {
        let scaled = normalized(r, history);
        b.area(b.r(left, y - 12., width, 24.), &scaled, t.accent);
    } else if let Some(max) = r.max {
        let ticks = (width / 4.5).round() as usize;
        for j in 0..ticks {
            let active = r
                .value
                .is_some_and(|v| v > 0. && (j as f64) < (v / max * ticks as f64).round().max(1.));
            // Rounding both sides separately would alternate thin and thick ticks.
            b.p.add(
                epaint::RectShape::filled(
                    b.r(left + j as f32 * width / ticks as f32, y - 7., 2.4, 14.),
                    1.2 * b.s,
                    if active { t.accent } else { t.line },
                )
                .with_round_to_pixels(false),
            );
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn feed_has_isolated_ids_and_no_control_channel() {
        let msg = r#"{"v":1,"items":[{"id":"cpu","label":"室温","value":23.5,"decimals":1,"unit":"°C"}]}"#;
        let fresh = parse(msg.as_bytes(), true).unwrap();
        assert_eq!(fresh[0].id, "ext.cpu");
        assert_eq!(fresh[0].formatted(), "23.5");
        let old = parse(msg.as_bytes(), false).unwrap();
        assert_eq!(old[0].formatted(), "—");
        assert_eq!(old[0].title, "室温");
        for invalid in [
            msg.replace("\"v\":1", "\"v\":2"),
            msg.replace("\"v\":1", r#""v":1,"fan":true"#),
            msg.replace("室温", "cmd\nfoo"),
            msg.replace("cpu", "../test"),
            msg.replace("23.5", "1e150"),
            msg.replace("decimals\":1", "decimals\":9"),
        ] {
            assert!(parse(invalid.as_bytes(), true).is_none());
        }
        let item = r#"{"id":"load","label":"UPS","value":50,"unit":"%","max":100}"#;
        let dup = format!("{{\"v\":1,\"items\":[{item},{item}]}}");
        assert!(parse(dup.as_bytes(), true).is_none());
    }
    #[test]
    fn invalid_feed_does_not_interrupt_local_data() {
        let root = std::env::temp_dir().join(format!("aoostar-test-feed-{}", std::process::id()));
        fs::create_dir(&root).unwrap();
        let path = root.join("readings.json");
        fs::write(&path, vec![0u8; 16385]).unwrap();
        let mut c = Catalog::default();
        c.ingest(Some(&root));
        assert!(!c.feed_status.is_empty());
        fs::write(
            &path,
            br#"{"v":1,"items":[{"id":"ups","label":"UPS","value":75,"unit":"%","max":100}]}"#,
        )
        .unwrap();
        c.ingest(Some(&root));
        assert_eq!(c.find("ext.ups").unwrap().value, Some(75.));
        fs::remove_file(&path).unwrap();
        fs::remove_dir(root).unwrap();
    }
}

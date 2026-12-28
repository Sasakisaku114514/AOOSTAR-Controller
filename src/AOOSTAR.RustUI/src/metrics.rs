use serde::Deserialize;
use std::{
    collections::{HashMap, VecDeque},
    io::{BufRead, Read},
    sync::{Arc, Mutex},
    time::{Duration, Instant},
};
use windows_sys::Win32::{
    Foundation::FILETIME,
    Graphics::Gdi::{DISPLAY_DEVICEW, EnumDisplayDevicesW},
    Storage::FileSystem::GetDiskFreeSpaceExW,
    System::{
        SystemInformation::{
            GetSystemDirectoryW, GetTickCount64, GlobalMemoryStatusEx, MEMORYSTATUSEX,
        },
        Threading::GetSystemTimes,
    },
};

#[derive(Clone, Default, Deserialize)]
#[serde(default)]
pub struct FanDialog {
    pub question: String,
    pub title: String,
    pub body: String,
    pub yes: String,
    pub no: String,
}
#[derive(Clone, Default, Deserialize)]
#[serde(default)]
pub struct PowerModes {
    pub silent: bool,
    pub balanced: bool,
    pub performance: bool,
}
impl PowerModes {
    pub fn allows(&self, id: &str) -> bool {
        match id {
            "silent" => self.silent,
            "balanced" => self.balanced,
            "performance" => self.performance,
            _ => false,
        }
    }
}

#[derive(Clone, Copy, Deserialize)]
pub struct CustomPower {
    pub min: i32,
    pub max: i32,
    pub watts: i32,
}

#[derive(Clone, Default, Deserialize)]
#[serde(default)]
pub struct Actions {
    pub fan_dialog: Option<FanDialog>,
    pub monitor_only: bool,
    pub fan: bool,
    pub power: bool,
    pub power_modes: Option<PowerModes>,
    pub power_hint: String,
    pub custom_power: Option<CustomPower>,
    pub release: bool,
    pub preset: String,
    pub tier: String,
    pub message: String,
}
#[derive(Clone, Default, Deserialize)]
#[serde(default)]
pub struct Profile {
    pub view_only: bool,
    pub monitor_cpus: Vec<String>,
    pub id: String,
    pub name: String,
    pub cpus: String,
    pub hardware: String,
    pub search: String,
    pub family: String,
}
impl Profile {
    pub fn support_label(&self, query: &str, local: &str) -> String {
        let monitor = crate::i18n::tr("仅监控");
        if self.view_only {
            return monitor.to_owned();
        }
        let supported = crate::i18n::tr("支持");
        if self.monitor_cpus.is_empty() {
            return supported.to_owned();
        }
        let target = if query.trim().is_empty() {
            local
        } else {
            query
        };
        let key = Self::key(target);
        if let Some(cpu) = self
            .monitor_cpus
            .iter()
            .find(|cpu| key.contains(&Self::key(cpu)))
        {
            return format!("{cpu} · {monitor}");
        }
        if self
            .cpus
            .split(" / ")
            .any(|cpu| key.contains(&Self::key(cpu)))
        {
            return supported.to_owned();
        }
        format!("{} · {monitor}", self.monitor_cpus.join(" / "))
    }

    pub fn cpu_summary(&self, query: &str, local: &str) -> String {
        fn cpu_key(value: &str) -> String {
            value
                .chars()
                .filter(|c| c.is_ascii_alphanumeric())
                .flat_map(char::to_lowercase)
                .collect()
        }
        let query = cpu_key(query);
        let local = cpu_key(local);
        let mut cpus: Vec<_> = self.cpus.split(" / ").collect();
        if cpus.len() <= 3 {
            return self.cpus.clone();
        }
        cpus.sort_by_key(|cpu| {
            let key = cpu_key(cpu);
            let hit = !query.is_empty() && (key.contains(&query) || query.contains(&key));
            (!hit, !local.contains(&key), !key.starts_with("hx"))
        });
        format!("{}  +{}", cpus[..3].join(" / "), cpus.len() - 3)
    }

    fn key(s: &str) -> String {
        s.replace('+', "plus")
            .chars()
            .filter(|c| c.is_alphanumeric())
            .flat_map(char::to_lowercase)
            .collect()
    }
    pub fn exact(&self, query: &str) -> bool {
        let key = Self::key(query);
        !key.is_empty() && (Self::key(&self.name) == key || self.id == key)
    }
    pub fn matches(&self, query: &str) -> bool {
        if query.trim().is_empty() {
            return true;
        }
        let lookup = Self::key(&self.search);
        let term = Self::key(query);
        !term.is_empty()
            && (lookup.contains(&term)
                || query
                    .split_whitespace()
                    .all(|word| lookup.contains(&Self::key(word))))
    }
}
#[cfg(test)]
mod profile_tests {
    use super::Profile;
    #[test]
    fn mixed_models_identify_the_monitor_only_cpu() {
        let profile = Profile {
            cpus: "6800H / 7735HS / 7840HS / 7940HS / N100".into(),
            monitor_cpus: vec!["N100".into()],
            ..Default::default()
        };
        crate::i18n::select("en");
        assert_eq!(profile.support_label("", "N100"), "N100 · Monitor only");
        assert_eq!(
            profile.support_label("N100", "6800H"),
            "N100 · Monitor only"
        );
        assert_eq!(profile.support_label("", "6800H"), "Supported");
        assert_eq!(profile.support_label("", ""), "N100 · Monitor only");
        crate::i18n::select("zh-Hans");
    }
    #[test]
    fn summary_prioritizes_matches() {
        let m = Profile {
            cpus: "H255 / 8745HS / 8945HS / HX370 / 8845HS".into(),
            ..Default::default()
        };
        assert!(
            m.cpu_summary("8845", "Ryzen 9 HX 370")
                .starts_with("8845HS / HX370")
        );
        assert!(m.cpu_summary("", "").starts_with("HX370"));
    }
    #[test]
    fn product_names_and_cpus_are_searchable() {
        let m = Profile {
            search: "GEM12+ Pro gem12pluspro Pro8845HS".into(),
            ..Default::default()
        };
        for q in [
            "",
            "GEM 12+",
            "gem-12_plus pro",
            "8845hs",
            "8845HS GEM",
            "pro",
        ] {
            assert!(m.matches(q), "{q}");
        }
        for q in ["#", "GEM 10", "HX370", "GOD57", "WTR"] {
            assert!(!m.matches(q));
        }
        let m = Profile {
            search: "GOD Y 游刃Y".into(),
            ..Default::default()
        };
        assert!(m.matches("游刃 y"));
    }
}
#[derive(Clone, Default, Deserialize)]
#[serde(default)]
pub struct ProfileUpdate {
    pub sequence: u64,
    pub result: String,
    pub target: String,
}

#[derive(Clone, Default, Deserialize)]
#[serde(default)]
pub struct DeviceInfo {
    pub processor: String,
    pub candidates: Vec<String>,
    pub panel: bool,
    pub panel_on: Option<bool>,
    pub usb_panel: bool,
    pub usb_status: String,
    pub touch: bool,
    pub receipt: Option<ProfileUpdate>,
}

#[derive(Clone, Default, Deserialize)]
#[serde(default)]
pub struct Navigation {
    pub sequence: u64,
    pub destination: String,
}

#[derive(Clone, Default, Deserialize)]
#[serde(default)]
pub struct LunarDate {
    pub date: u32,
    pub cycle: u8,
    pub month: u8,
    pub day: u8,
    pub leap: bool,
}

#[derive(Clone, Default, Deserialize)]
#[serde(default)]
pub struct Frame {
    pub navigation: Option<Navigation>,
    pub device: Option<DeviceInfo>,
    pub profiles: Vec<Profile>,
    pub selected: String,
    pub detected: String,
    pub fan_layout: String,
    pub actions: Option<Actions>,
    pub v: u8,
    pub values: HashMap<String, f64>,
    pub light: bool,
    pub theme: String,
    pub theme_unsaved: bool,
    pub prefer_capsule: bool,
    pub style_unsaved: bool,
    pub capsule_fullscreen: String,
    pub capsule_unsaved: bool,
    pub graphics: crate::graphics::Graphics,
    pub language: String,
    pub lunar: Option<LunarDate>,
    pub language_unsaved: bool,
    pub model: String,
    pub online: bool,
    pub connected: Option<bool>,
    pub console: Option<crate::tools::Console>,
    pub cloud: bool,
    pub fan: String,
    pub power: String,
    pub interval: u64,
}
impl Frame {
    // The host supplies the physical layout, independent of the selected profile.
    pub fn fan_metrics(&self) -> &'static [(&'static str, &'static str, &'static str)] {
        match self.fan_layout.as_str() {
            "CpuOnly" => &[("CPU 风扇", "fan.rpm.2", "RPM")],
            "CpuSsd" => &[
                ("CPU 风扇", "fan.rpm.2", "RPM"),
                ("SSD 风扇", "fan.rpm.3", "RPM"),
            ],
            "Linked" => &[
                ("风扇 1", "fan.rpm.2", "RPM"),
                ("风扇 2", "fan.rpm.3", "RPM"),
            ],
            _ if self.read("fan.rpm.3").is_some_and(|n| n > 0.) => &[
                ("风扇 1", "fan.rpm.2", "RPM"),
                ("风扇 2", "fan.rpm.3", "RPM"),
            ],
            _ => &[("风扇", "fan.rpm.2", "RPM")],
        }
    }

    pub fn cooling_metrics(&self) -> [(&'static str, &'static str, &'static str); 2] {
        let fans = self.fan_metrics();
        [
            fans[0],
            fans.get(1)
                .copied()
                .unwrap_or(("CPU 温度", "cpu.temperature.package", "°C")),
        ]
    }

    pub fn suggested(&self, m: &Profile) -> bool {
        self.detected == "auto"
            && self
                .device
                .as_ref()
                .is_some_and(|d| d.candidates.contains(&m.id))
    }
    pub fn panel(&self) -> bool {
        self.device.as_ref().is_some_and(|d| d.panel)
    }
    pub fn panel_window(&self) -> bool {
        self.panel() && !self.prefer_capsule
    }
    pub fn touch_mapping(&self) -> bool {
        // The host checks firmware identity separately from the selected model.
        self.device.as_ref().is_some_and(|d| d.panel && d.touch)
            && !self.detected.is_empty()
            && self.detected != "auto"
    }
    pub fn panel_action(&self) -> Option<(&'static str, &'static str)> {
        if !self.touch_mapping() {
            return None;
        }
        self.device.as_ref()?.panel_on.map(|on| {
            if on {
                ("关闭小屏", "panel-off")
            } else {
                ("开启小屏", "panel-on")
            }
        })
    }
    pub fn profile_name(&self, id: &str) -> Option<&str> {
        self.profiles
            .iter()
            .find(|m| m.id == id)
            .map(|m| m.name.as_str())
    }
    pub fn read(&self, key: &str) -> Option<f64> {
        if self.graphics.configured()
            && let Some(kind) = key.strip_prefix("gpu.igpu.")
        {
            return self.graphics.sample(kind);
        }
        self.values.get(key).copied().filter(|n| n.is_finite())
    }
}
pub type Inbox = Arc<Mutex<Option<(Instant, Frame)>>>;
pub fn listen(inbox: Inbox) {
    std::thread::spawn(move || {
        let mut input = std::io::stdin().lock();
        let mut line = String::new();
        loop {
            line.clear();
            let Ok(1..=65535) = (&mut input).take(65536).read_line(&mut line) else {
                break;
            };
            if let Ok(f) = serde_json::from_str::<Frame>(&line)
                && f.v == 1
                && let Ok(mut lock) = inbox.lock()
            {
                *lock = Some((Instant::now(), f));
            }
        }
        // 仅随主进程存活。控制端关闭后不在后台保留过期读数。
        std::process::exit(0);
    });
}

fn ticks() -> Option<(u64, u64)> {
    let (mut idle, mut kernel, mut user) = (
        FILETIME::default(),
        FILETIME::default(),
        FILETIME::default(),
    );
    // SAFETY: all three buffers are initialized FILETIME values owned by this thread.
    if unsafe { GetSystemTimes(&mut idle, &mut kernel, &mut user) } == 0 {
        return None;
    }
    let n = |t: FILETIME| (t.dwHighDateTime as u64) << 32 | t.dwLowDateTime as u64;
    Some((n(idle), n(kernel).checked_add(n(user))?))
}

fn load(old: (u64, u64), new: (u64, u64)) -> Option<f64> {
    let total = new.1.checked_sub(old.1)?;
    let used = total.checked_sub(new.0.checked_sub(old.0)?)?;
    (total > 0).then(|| 100.0 * used as f64 / total as f64)
}
fn memory() -> Option<(f64, f64)> {
    let mut s = MEMORYSTATUSEX {
        dwLength: std::mem::size_of::<MEMORYSTATUSEX>() as u32,
        ..Default::default()
    };
    // SAFETY: dwLength matches this local buffer.
    if unsafe { GlobalMemoryStatusEx(&mut s) } == 0 || s.ullTotalPhys == 0 {
        return None;
    }
    Some((
        (s.ullTotalPhys.checked_sub(s.ullAvailPhys)?) as f64 / GIB,
        s.ullTotalPhys as f64 / GIB,
    ))
}
const GIB: f64 = 1073741824.;
fn system_disk() -> Option<(char, f64, f64)> {
    let mut dir = [0u16; 512];
    // SAFETY: sizes are in UTF-16 code units. Never enumerate removable drives.
    let len = unsafe { GetSystemDirectoryW(dir.as_mut_ptr(), dir.len() as u32) } as usize;
    if !(3..dir.len()).contains(&len) || dir[1] != 58 || dir[2] != 92 {
        return None;
    }
    let (mut total, mut free) = (0, 0);
    if unsafe { GetDiskFreeSpaceExW(dir.as_ptr(), std::ptr::null_mut(), &mut total, &mut free) }
        == 0
        || total == 0
    {
        return None;
    }
    Some((
        char::from_u32(dir[0] as u32)?,
        total.checked_sub(free)? as f64 / GIB,
        total as f64 / GIB,
    ))
}
fn brand() -> String {
    #[cfg(target_arch = "x86_64")]
    {
        use std::arch::x86_64::__cpuid;
        if __cpuid(0x80000000).eax >= 0x80000004 {
            let mut bytes = Vec::new();
            for i in 2..=4 {
                let v = __cpuid(0x80000000 + i);
                for w in [v.eax, v.ebx, v.ecx, v.edx] {
                    bytes.extend_from_slice(&w.to_le_bytes());
                }
            }
            let name = String::from_utf8_lossy(&bytes)
                .trim_matches(['\0', ' '])
                .replace("(R)", "")
                .replace("(TM)", "");
            if !name.is_empty() {
                return name
                    .split(" w/ ")
                    .next()
                    .unwrap_or(&name)
                    .trim()
                    .to_string();
            }
        }
    }
    std::env::consts::ARCH.into()
}
fn graphics() -> String {
    let mut d = DISPLAY_DEVICEW {
        cb: std::mem::size_of::<DISPLAY_DEVICEW>() as u32,
        ..Default::default()
    };
    for i in 0..32 {
        // SAFETY: d.cb is the exact structure size. Null enumerates adapters.
        if unsafe { EnumDisplayDevicesW(std::ptr::null(), i, &mut d, 0) } == 0 {
            break;
        }
        if d.StateFlags & 4 != 0 {
            let end = d
                .DeviceString
                .iter()
                .position(|c| *c == 0)
                .unwrap_or(d.DeviceString.len());
            return String::from_utf16_lossy(&d.DeviceString[..end]).replace("(TM)", "");
        }
    }
    "—".into()
}
// RelationProcessorCore returns one group affinity per physical core.
#[repr(C)]
#[derive(Clone, Copy, Default)]
struct CoreRecord {
    relation: i32,
    size: u32,
    core: windows_sys::Win32::System::SystemInformation::PROCESSOR_RELATIONSHIP,
}

fn topology(records: &[CoreRecord]) -> Option<(usize, usize)> {
    let mut threads = 0;
    for record in records {
        if record.relation != windows_sys::Win32::System::SystemInformation::RelationProcessorCore
            || record.size as usize != size_of::<CoreRecord>()
            || record.core.GroupCount != 1
        {
            return None;
        }
        let mask = record.core.GroupMask[0].Mask;
        if mask == 0 {
            return None;
        }
        threads += mask.count_ones() as usize;
    }
    (threads > 0).then_some((records.len(), threads))
}

fn processor_counts() -> Option<(usize, usize)> {
    use windows_sys::Win32::System::SystemInformation::{
        GetLogicalProcessorInformationEx, RelationProcessorCore,
    };
    let mut bytes = 0;
    unsafe {
        GetLogicalProcessorInformationEx(RelationProcessorCore, std::ptr::null_mut(), &mut bytes)
    };
    let stride = size_of::<CoreRecord>();
    if bytes == 0 || !(bytes as usize).is_multiple_of(stride) {
        return None;
    }
    let mut records = vec![CoreRecord::default(); bytes as usize / stride];
    // The buffer is aligned for the native records and spans exactly the requested byte count.
    let ok = unsafe {
        GetLogicalProcessorInformationEx(
            RelationProcessorCore,
            records.as_mut_ptr().cast(),
            &mut bytes,
        )
    };
    if ok == 0 || bytes as usize != records.len() * stride {
        return None;
    }
    topology(&records)
}

pub struct Stats {
    pub cpu_name: String,
    pub gpu_name: String,
    pub processor_counts: Option<(usize, usize)>,
    pub cpu: Option<f64>,
    pub ram: Option<(f64, f64)>,
    pub disk: Option<(char, f64, f64)>,
    pub uptime: u64,
    pub recent: VecDeque<Option<f64>>,
    pub mem_recent: VecDeque<Option<f64>>,
    last: Option<(u64, u64)>,
    last_tick: Instant,
    last_disk: Instant,
}
impl Stats {
    pub fn new() -> Self {
        Self {
            cpu_name: brand(),
            gpu_name: graphics(),
            processor_counts: processor_counts(),
            cpu: None,
            ram: memory(),
            disk: system_disk(),
            uptime: unsafe { GetTickCount64() } / 1000,
            recent: Default::default(),
            mem_recent: Default::default(),
            last: ticks(),
            last_tick: Instant::now(),
            last_disk: Instant::now(),
        }
    }
    pub fn update(&mut self) {
        let elapsed = self.last_tick.elapsed();
        if elapsed < Duration::from_millis(if self.recent.is_empty() { 250 } else { 1000 }) {
            return;
        }
        let next = ticks();
        self.cpu = self.last.zip(next).and_then(|(a, b)| load(a, b));
        self.last = next;
        self.ram = memory();
        self.uptime = unsafe { GetTickCount64() } / 1000;
        if elapsed.as_secs() > 3 {
            self.recent.clear();
            self.mem_recent.clear();
            self.cpu = None
        }
        self.recent.push_back(self.cpu);
        self.mem_recent
            .push_back(self.ram.map(|(u, t)| 100. * u / t));
        if self.recent.len() > 60 {
            self.recent.pop_front();
            self.mem_recent.pop_front();
        }
        if self.last_disk.elapsed() >= Duration::from_secs(10) {
            self.disk = system_disk();
            self.last_disk = Instant::now();
        }
        self.last_tick = Instant::now();
    }
    pub fn duration(&self) -> String {
        format!("{}h {:02}m", self.uptime / 3600, (self.uptime / 60) % 60)
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn counts_physical_cores_and_active_threads_separately() {
        let mut core = CoreRecord {
            size: size_of::<CoreRecord>() as u32,
            ..Default::default()
        };
        core.core.GroupCount = 1;
        core.core.GroupMask[0].Mask = 3;
        assert_eq!(topology(&[core; 16]), Some((16, 32)));
        assert_eq!(topology(&[core; 8]), Some((8, 16)));
        let mut single = core;
        single.core.GroupMask[0].Mask = 4;
        assert_eq!(topology(&[single; 8]), Some((8, 8)));
        assert_eq!(topology(&[core, single]), Some((2, 3)));
        assert_eq!(topology(&[]), None);
        assert_eq!(topology(&[CoreRecord::default()]), None);
        let (cores, threads) = processor_counts().unwrap();
        println!("CPU topology: {cores} cores, {threads} threads");
        assert!(cores > 0 && threads >= cores);
    }

    #[test]
    fn load_uses_idle_once() {
        assert_eq!(load((11, 20), (41, 60)), Some(25.0));
    }
    #[test]
    fn rejects_stalled_or_reset_time() {
        assert_eq!(load((20, 20), (20, 20)), None);
        assert_eq!(load((10, 12), (2, 5)), None);
        assert_eq!(load((0, 0), (10, 9)), None);
    }
    #[test]
    fn no_made_up_values() {
        let frame: Frame = serde_json::from_str(r#"{"v":1,"values":{"fan.rpm.2":1234}}"#).unwrap();
        assert_eq!(frame.read("fan.rpm.2"), Some(1234.));
        assert_eq!(frame.read("fan.rpm.3"), None);
    }
    #[test]
    fn single_cpu_layout_ignores_stray_secondary_and_selected_profile() {
        let frame: Frame = serde_json::from_str(r#"{"fan_layout":"CpuOnly","selected":"aoostaramd","values":{"fan.rpm.2":1710,"fan.rpm.3":1234}}"#).unwrap();
        assert_eq!(frame.fan_metrics(), &[("CPU 风扇", "fan.rpm.2", "RPM")]);
        assert_eq!(frame.cooling_metrics()[1].1, "cpu.temperature.package");
    }

    #[test]
    fn no_ssd_label_without_confirmed_wiring() {
        let mut frame = Frame::default();
        assert_eq!(frame.fan_metrics().len(), 1);
        frame.values.insert("fan.rpm.3".into(), 1500.);
        assert_eq!(frame.fan_metrics()[1].0, "风扇 2");
    }

    #[test]
    fn reads_local_counters() {
        assert!(ticks().is_some());
        assert!(memory().is_some());
        assert!(system_disk().is_some());
        assert!(!brand().is_empty())
    }
}

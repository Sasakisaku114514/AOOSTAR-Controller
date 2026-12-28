use crate::{Desktop, draw::Board, i18n};
use std::{
    sync::mpsc::{self, Receiver, TryRecvError},
    time::{Duration, Instant},
};
use windows_sys::Win32::{
    Storage::FileSystem::{
        GetDiskFreeSpaceExW, GetDriveTypeW, GetLogicalDrives, GetVolumeNameForVolumeMountPointW,
    },
    System::SystemInformation::GetSystemDirectoryW,
};

const GIB: u64 = 1 << 30;
const DRIVE_FIXED: u32 = 3;
const ROWS: usize = 4;

#[derive(Clone, Copy, Debug, PartialEq)]
pub(super) struct Space {
    pub total: u64,
    pub free: u64,
}

impl Space {
    fn checked(total: u64, free: u64) -> Option<Self> {
        (total > 0 && free <= total).then_some(Self { total, free })
    }

    fn percent(self) -> f32 {
        (100. * (self.total - self.free) as f64 / self.total as f64) as f32
    }

    fn hundredths(self) -> [u128; 3] {
        let units = |bytes: u64| (u128::from(bytes) * 100 + u128::from(GIB / 2)) / u128::from(GIB);
        let total = units(self.total);
        let free = units(self.free);
        [total, total - free, free]
    }
}

pub(super) fn system_letter() -> Option<char> {
    let mut path = [0u16; 512];
    // SAFETY: the buffer length is measured in UTF-16 code units.
    let len = unsafe { GetSystemDirectoryW(path.as_mut_ptr(), path.len() as u32) } as usize;
    if !(3..path.len()).contains(&len) || path[1] != 58 || path[2] != 92 {
        return None;
    }
    char::from_u32(path[0].into())
        .filter(char::is_ascii_alphabetic)
        .map(|c| c.to_ascii_uppercase())
}

fn root(letter: char) -> [u16; 4] {
    [letter as u16, b':' as u16, b'\\' as u16, 0]
}

pub(super) fn volume_space(letter: char) -> Option<Space> {
    let (mut total, mut free) = (0, 0);
    // Use the caller's quota for both numbers. The last result is volume-wide.
    // SAFETY: the root is NUL-terminated and both output pointers are writable.
    let ok = unsafe {
        GetDiskFreeSpaceExW(
            root(letter).as_ptr(),
            &mut free,
            &mut total,
            std::ptr::null_mut(),
        )
    };
    if ok == 0 {
        return None;
    }
    Space::checked(total, free)
}

struct Volume {
    letter: char,
    space: Option<Space>,
}

fn unique_letters(mut roots: Vec<(char, [u16; 64])>, system: Option<char>) -> Vec<char> {
    roots.sort_by_key(|(letter, _)| (Some(*letter) != system, *letter));
    let mut seen = std::collections::HashSet::new();
    roots
        .into_iter()
        .filter_map(|(letter, id)| seen.insert(id).then_some(letter))
        .collect()
}

fn read_local(system: Option<char>) -> Vec<Volume> {
    // SAFETY: no pointers are passed to GetLogicalDrives.
    let mask = unsafe { GetLogicalDrives() };
    let mut roots = Vec::new();
    for (bit, letter) in ('A'..='Z').enumerate() {
        if mask & (1 << bit) == 0 {
            continue;
        }
        let path = root(letter);
        let mut guid = [0u16; 64];
        // SAFETY: path is a drive root with a trailing slash and NUL. The GUID buffer
        // holds 64 UTF-16 code units. Skip mapped, removable and substituted paths.
        let fixed = unsafe { GetDriveTypeW(path.as_ptr()) == DRIVE_FIXED };
        if !fixed {
            continue;
        }
        let ok = unsafe {
            GetVolumeNameForVolumeMountPointW(path.as_ptr(), guid.as_mut_ptr(), guid.len() as u32)
        };
        if ok != 0 {
            roots.push((letter, guid));
        }
    }
    unique_letters(roots, system)
        .into_iter()
        .map(|letter| Volume {
            letter,
            space: volume_space(letter),
        })
        .collect()
}

// Add the displayed volume amounts at the same precision as the rows.
fn labels(spaces: impl IntoIterator<Item = Space>) -> [String; 3] {
    let mut values = spaces.into_iter().map(Space::hundredths);
    let Some(mut sums) = values.next() else {
        return std::array::from_fn(|_| "—".to_owned());
    };
    for row in values {
        for (total, amount) in sums.iter_mut().zip(row) {
            *total += amount;
        }
    }
    sums.map(|x| format!("{}.{:02} GB", x / 100, x % 100))
}

#[derive(Default)]
pub(super) struct Storage {
    volumes: Vec<Volume>,
    page: usize,
    sampled: Option<Instant>,
    pending: Option<Receiver<(Instant, Vec<Volume>)>>,
}

impl Storage {
    fn refresh(&mut self, system: Option<char>) {
        if self
            .sampled
            .is_some_and(|time| time.elapsed() >= Duration::from_secs(15))
        {
            self.sampled = None;
            self.volumes.clear();
        }
        if let Some(reader) = &self.pending {
            let (at, rows) = match reader.try_recv() {
                Ok(result) => result,
                Err(TryRecvError::Empty) => return,
                Err(TryRecvError::Disconnected) => (Instant::now(), Vec::new()),
            };
            self.pending = None;
            if at.elapsed() < Duration::from_secs(5) {
                self.volumes = rows;
                self.sampled = Some(at);
            }
        }
        if self
            .sampled
            .is_some_and(|at| at.elapsed() < Duration::from_secs(5))
        {
            return;
        }
        // A sleeping drive must never block navigation or queue overlapping scans.
        let (tx, rx) = mpsc::channel();
        if std::thread::Builder::new()
            .name("volume-space".into())
            .spawn(move || {
                let rows = read_local(system);
                let _ = tx.send((Instant::now(), rows));
            })
            .is_ok()
        {
            self.pending = Some(rx);
        } else {
            self.volumes.clear();
            self.sampled = Some(Instant::now());
        }
    }
}

impl Desktop {
    pub(super) fn storage_page(&mut self, b: &Board) {
        let t = b.t;
        let system = self
            .live
            .disk
            .map(|(letter, _, _)| letter)
            .or_else(system_letter);
        self.storage.refresh(system);
        b.panel(b.r(251., 91., 996., 260.));
        b.text(282., 146., "本地存储", 25., true, t.fg);
        if self.hosted
            && b.act(
                "view-smart",
                b.r(985., 119., 230., 50.),
                "物理盘与 SMART",
                true,
            )
        {
            self.route("storage");
            return;
        }
        let state = &mut self.storage;
        let count = state.volumes.len();
        let ready = state.volumes.iter().filter(|v| v.space.is_some()).count();
        if ready < count {
            b.fit(
                b.r(537., 125., 416., 42.),
                &i18n::phrase(
                    "已读取 {} / {} 个分区",
                    &[&ready.to_string(), &count.to_string()],
                ),
                16.,
                false,
                t.muted,
            );
        }
        let spaces = state.volumes.iter().filter_map(|v| v.space);
        let (total, free) = spaces.clone().fold((0u128, 0u128), |(total, free), s| {
            (total + u128::from(s.total), free + u128::from(s.free))
        });
        let columns = ["总容量", "已用容量", "可用容量"];
        for (i, (label, value)) in columns.into_iter().zip(labels(spaces)).enumerate() {
            let x = 282. + i as f32 * 320.;
            if i > 0 {
                b.line((x - 26., 199.), (x - 26., 279.), 1., t.line);
            }
            b.fit(b.r(x, 188., 279., 28.), label, 16., false, t.muted);
            b.fit(
                b.r(x, 219., 289., 63.),
                &value,
                34.,
                true,
                [t.fg, t.accent, t.violet][i],
            );
        }
        b.rect(b.r(282., 303., 933., 9.), 4., t.line);
        if total > 0 {
            let used = (total - free) as f64 / total as f64;
            b.rect(b.r(282., 303., 933. * used as f32, 9.), 4., t.accent);
        }

        b.panel(b.r(251., 371., 996., 397.));
        b.text(282., 412., "本地分区", 20., true, t.fg);
        let pages = count.div_ceil(ROWS).max(1);
        state.page = state.page.min(pages - 1);
        if pages > 1 {
            for (i, sign) in ["‹", "›"].into_iter().enumerate() {
                if b.act(
                    &format!("storage-page-{i}"),
                    b.r(1075. + 96. * i as f32, 392., 44., 40.),
                    sign,
                    false,
                ) {
                    state.page = (state.page + if i == 0 { pages - 1 } else { 1 }) % pages;
                }
            }
            b.center(
                1145.,
                412.,
                &format!("{}/{}", state.page + 1, pages),
                14.,
                false,
                t.muted,
            );
        }
        if count == 0 {
            b.center(
                749.,
                580.,
                if state.sampled.is_none() {
                    "正在采样"
                } else {
                    "未读取到本地分区"
                },
                18.,
                false,
                t.muted,
            );
            return;
        }
        let xs = [660., 857., 1050.];
        for (x, label) in xs.into_iter().zip(columns) {
            b.fit(b.r(x, 445., 164., 28.), label, 15., false, t.muted);
        }
        for (i, v) in state
            .volumes
            .iter()
            .skip(state.page * ROWS)
            .take(ROWS)
            .enumerate()
        {
            let y = 515. + i as f32 * 66.;
            b.line((282., y - 33.), (1215., y - 33.), 1., t.line);
            b.text(282., y, &format!("{}:", v.letter), 20., true, t.fg);
            if Some(v.letter) == system {
                b.fit(b.r(325., y - 16., 112., 32.), "系统盘", 14., false, t.muted);
            }
            if let Some(s) = v.space {
                b.rect(b.r(449., y - 3., 121., 6.), 3., t.line);
                b.rect(b.r(449., y - 3., 1.21 * s.percent(), 6.), 3., t.accent);
                b.text(
                    584.,
                    y,
                    &format!("{:.0}%", s.percent()),
                    15.,
                    false,
                    t.muted,
                );
            }
            for (x, value) in xs.into_iter().zip(labels(v.space)) {
                b.fit(b.r(x, y - 20., 164., 40.), &value, 18., true, t.fg);
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn capacity_breakdown_handles_distinct_and_unreadable_volumes() {
        let c = Space::checked(299 * GIB, 149 * GIB + 2 * GIB / 5).unwrap();
        let d = Space::checked(400 * GIB, 300 * GIB).unwrap();
        assert_eq!(labels(Some(c)), ["299.00 GB", "149.60 GB", "149.40 GB"]);
        assert_eq!(
            labels([Some(c), None, Some(d)].into_iter().flatten()),
            ["699.00 GB", "249.60 GB", "449.40 GB"]
        );
        assert_eq!(labels(None), ["—", "—", "—"]);
        assert!(Space::checked(3, 4).is_none());
        assert!(Space::checked(0, 0).is_none());
        assert_eq!(Space::checked(300, 300).unwrap().percent(), 0.);
        assert_eq!(Space::checked(300, 0).unwrap().percent(), 100.);
        let large = Space::checked(u64::MAX, 0).unwrap();
        assert_eq!(large.hundredths()[0], large.hundredths()[1]);
    }

    #[test]
    fn totals_agree_with_displayed_amounts_after_rounding() {
        let volumes = [
            Space::checked(1_023_038_279_680, 101_339_725_824).unwrap(),
            Space::checked(1_024_208_138_240, 75_400_785_920).unwrap(),
        ];
        assert_eq!(labels(volumes), ["1906.65 GB", "1742.05 GB", "164.60 GB"]);
    }

    #[test]
    fn mounted_aliases_count_once_and_system_letter_wins() {
        let one = [1; 64];
        let two = [2; 64];
        let roots = vec![('D', two), ('A', one), ('E', two), ('C', one)];
        assert_eq!(unique_letters(roots, Some('C')), ['C', 'D']);
    }

    #[test]
    fn local_volume_scan_includes_the_running_windows_volume() {
        let system = system_letter().unwrap();
        let rows = read_local(Some(system));
        assert_eq!(rows.first().map(|v| v.letter), Some(system));
        assert_eq!(
            rows[0].space.unwrap().total,
            volume_space(system).unwrap().total
        );
        for v in rows {
            if let Some(space) = v.space {
                println!(
                    "{}: total={} free={} display={:?}",
                    v.letter,
                    space.total,
                    space.free,
                    labels(Some(space))
                );
            }
        }
    }
}

//! Localized strings are display data only. Protocol verbs, profile IDs,
//! wallpaper filenames and metric keys stay invariant across languages.
use std::{cell::Cell, collections::HashMap, sync::LazyLock};

pub const LANGUAGES: [(&str, &str); 7] = [
    ("zh-Hans", "简体中文"),
    ("zh-Hant", "繁體中文"),
    ("en", "English"),
    ("ja", "日本語"),
    ("de", "Deutsch"),
    ("ru", "Русский"),
    ("es", "Español"),
];
const TABLE: &str = include_str!("strings.tsv");
static WORDS: LazyLock<HashMap<&'static str, [&'static str; LANGUAGES.len()]>> =
    LazyLock::new(|| {
        TABLE
            .lines()
            .map(|line| {
                let row: [&str; LANGUAGES.len()] = line
                    .split('\t')
                    .collect::<Vec<_>>()
                    .try_into()
                    .expect("one column per supported language");
                (row[0], row)
            })
            .collect()
    });
thread_local! { static ACTIVE:Cell<usize>=const{Cell::new(0)}; }

pub fn select(tag: &str) {
    if let Some(i) = LANGUAGES.iter().position(|v| v.0 == tag) {
        ACTIVE.set(i);
    }
}
pub fn active() -> (&'static str, &'static str) {
    LANGUAGES[ACTIVE.get()]
}

pub fn tr(key: &str) -> &str {
    if key.is_ascii() || ACTIVE.get() == 0 {
        return key;
    }
    WORDS.get(key).map_or(key, |row| row[ACTIVE.get()])
}

// Preserve a user's feed labels even when they happen to match UI text.
pub fn metric<'a>(id: &str, title: &'a str) -> &'a str {
    if id.starts_with("ext.") {
        title
    } else {
        tr(title)
    }
}

pub fn phrase(key: &str, values: &[&str]) -> String {
    let mut parts = tr(key).split("{}");
    let mut text = parts.next().unwrap_or_default().to_owned();
    for arg in values {
        text.push_str(arg);
        text.push_str(parts.next().unwrap_or_default());
    }
    text
}
pub fn date(month: u16, day: u16, weekday: Option<u16>) -> String {
    let i = ACTIVE.get();
    let mut s = match i {
        0 | 1 | 3 => format!("{month}月{day}日"),
        2 => format!("{month:02}/{day:02}"),
        6 => format!("{day:02}/{month:02}"),
        _ => format!("{day:02}.{month:02}."),
    };
    if let Some(d) = weekday {
        let weekdays = [
            ["周日", "周一", "周二", "周三", "周四", "周五", "周六"],
            ["週日", "週一", "週二", "週三", "週四", "週五", "週六"],
            ["Sun", "Mon", "Tue", "Wed", "Thu", "Fri", "Sat"],
            ["日", "月", "火", "水", "木", "金", "土"],
            ["So", "Mo", "Di", "Mi", "Do", "Fr", "Sa"],
            ["Вс", "Пн", "Вт", "Ср", "Чт", "Пт", "Сб"],
            ["dom", "lun", "mar", "mié", "jue", "vie", "sáb"],
        ];
        s.push_str("   ");
        s.push_str(weekdays[i][usize::from(d) % 7]);
    }
    s
}

// Month numbers come from ChineseLunisolarCalendar with the leap-month
// offset already removed. Keep the script choice with the weekday names.
pub fn lunar(l: &crate::metrics::LunarDate) -> Option<String> {
    let (months, extra) = match active().0 {
        "zh-Hans" => ("正二三四五六七八九十冬腊", "闰"),
        "zh-Hant" => ("正二三四五六七八九十冬臘", "閏"),
        _ => return None,
    };
    if !(1..=60).contains(&l.cycle) || !(1..=12).contains(&l.month) || !(1..=30).contains(&l.day) {
        return None;
    }
    let cycle = usize::from(l.cycle - 1);
    let stem = "甲乙丙丁戊己庚辛壬癸".chars().nth(cycle % 10)?;
    let branch = "子丑寅卯辰巳午未申酉戌亥".chars().nth(cycle % 12)?;
    let m = months.chars().nth(usize::from(l.month - 1))?;
    let leap = if l.leap { extra } else { "" };
    let day = match l.day {
        10 => "初十".to_owned(),
        20 => "二十".to_owned(),
        30 => "三十".to_owned(),
        d => format!(
            "{}{}",
            "初十廿".chars().nth(usize::from(d / 10))?,
            "十一二三四五六七八九".chars().nth(usize::from(d % 10))?
        ),
    };
    Some(format!("{stem}{branch}年{leap}{m}月{day}"))
}

#[cfg(test)]
mod tests {
    #[test]
    fn lunar_boundary_labels_follow_script_changes() {
        let mut l = crate::metrics::LunarDate {
            cycle: 40,
            month: 2,
            day: 1,
            leap: true,
            ..Default::default()
        };
        select("zh-Hant");
        assert_eq!(lunar(&l).as_deref(), Some("癸卯年閏二月初一"));
        select("zh-Hans");
        assert_eq!(lunar(&l).as_deref(), Some("癸卯年闰二月初一"));
        l.leap = false;
        l.month = 12;
        for (d, expected) in [(10, "初十"), (20, "二十"), (29, "廿九"), (30, "三十")] {
            l.day = d;
            assert_eq!(lunar(&l).unwrap(), format!("癸卯年腊月{expected}"));
        }
        l.day = 31;
        assert!(lunar(&l).is_none());
    }
    use super::*;
    #[test]
    fn complete_catalog_no_duplicates_or_broken_placeholders() {
        assert_eq!(WORDS.len(), TABLE.lines().count());
        for (key, row) in WORDS.iter() {
            for (i, text) in row.iter().enumerate() {
                assert!(!text.trim().is_empty());
                assert_eq!(
                    key.matches("{}").count(),
                    text.matches("{}").count(),
                    "{key} -> {text}"
                );
                if !matches!(LANGUAGES[i].0, "zh-Hans" | "zh-Hant" | "ja") {
                    assert!(
                        !text.chars().any(|c| ('\u{4e00}'..='\u{9fff}').contains(&c)),
                        "{text}"
                    );
                }
            }
        }
    }
    #[test]
    fn all_display_literals_are_in_the_catalog() {
        let mut used = std::collections::HashSet::new();
        for source in [
            include_str!("main.rs"),
            include_str!("capsule.rs"),
            include_str!("notice.rs"),
            include_str!("circuit.rs"),
            include_str!("devices.rs"),
            include_str!("draw.rs"),
            include_str!("graphics.rs"),
            include_str!("glass_clock.rs"),
            include_str!("metrics.rs"),
            include_str!("panel_data.rs"),
            include_str!("personal.rs"),
            include_str!("photo.rs"),
            include_str!("picker.rs"),
            include_str!("touch.rs"),
            include_str!("touch/power.rs"),
            include_str!("views.rs"),
            include_str!("storage.rs"),
            include_str!("tools.rs"),
            include_str!("confirmation.rs"),
            include_str!("fan.rs"),
            include_str!("mist.rs"),
            include_str!("landscape.rs"),
        ] {
            let mut tests = false;
            for line in source.lines() {
                if line.starts_with("mod ") && line.ends_with("tests {") {
                    tests = true;
                }
                if tests {
                    if line.trim_end() == "}" {
                        tests = false;
                    }
                    continue;
                }
                let line = line.trim();
                if line.starts_with("//") {
                    continue;
                }
                for key in line.split('"').skip(1).step_by(2) {
                    if key.chars().any(|c| ('\u{4e00}'..='\u{9fff}').contains(&c)) {
                        assert!(WORDS.contains_key(key), "Missing {key}");
                        used.insert(key);
                    }
                }
            }
        }
        for key in WORDS.keys() {
            assert!(used.contains(key), "Old key {key}");
        }
    }

    #[test]
    fn live_language_keeps_raw_data_and_rejects_unknown_commands() {
        for (tag, _) in LANGUAGES {
            select(tag);
            assert_eq!(tr("设置中心"), WORDS["设置中心"][ACTIVE.get()]);
            assert!(phrase("本机  {}", &["X{}"]).ends_with("X{}"));
            assert_eq!(tr("HX 370"), "HX 370");
            assert_eq!(metric("ext.user", "设置中心"), "设置中心");
            assert_eq!(metric("cpu", "设置中心"), tr("设置中心"));
            select("power-performance");
            assert_eq!(active().0, tag);
        }
        select("ru");
        assert_eq!(date(1, 5, Some(6)), "05.01.   Сб");
        select("es");
        assert_eq!(date(1, 5, Some(6)), "05/01   sáb");
        assert_eq!(date(12, 23, Some(3)), "23/12   mié");
        assert_eq!(tr("设置中心"), "Ajustes");
        select("zh-Hans");
    }
}

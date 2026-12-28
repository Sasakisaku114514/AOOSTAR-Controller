//! Both renderers receive the same card selection and clock from the host.
//! Choice only changes telemetry. It cannot select a display or assign an application to a GPU.
use crate::{Desktop, draw::*, i18n::tr, send};
use serde::Deserialize;

#[derive(Default, Clone, Deserialize)]
#[serde(default)]
pub struct Graphics {
    pub cards: Vec<Card>,
    choice: String,
    pub active: String,
    unsaved: bool,
}
#[derive(Default, Clone, Deserialize)]
#[serde(default)]
pub struct Card {
    pub id: String,
    pub name: String,
    integrated: bool,
    load: Option<f64>,
    temperature: Option<f64>,
    used: Option<f64>,
    total: Option<f64>,
    power: Option<f64>,
}

impl Graphics {
    fn selected(&self) -> Option<&Card> {
        self.cards.iter().find(|c| c.id == self.active)
    }
    pub fn sample(&self, kind: &str) -> Option<f64> {
        let c = self.selected()?;
        match kind {
            "load" => c.load.filter(|n| (0.0..=100.).contains(n)),
            "temperature" => c.temperature.filter(|n| *n > 0. && *n < 150.),
            "power" => c.power.filter(|n| *n >= 0.),
            "memory.total" => c.total.filter(|n| *n > 0.),
            "memory.used" => c.used.filter(|n| *n >= 0.),
            _ => None,
        }
        .filter(|n| n.is_finite())
    }
    pub fn configured(&self) -> bool {
        !self.cards.is_empty() || !self.active.is_empty()
    }
    pub fn name(&self) -> &str {
        self.selected()
            .map_or_else(|| tr("显卡未连接"), |c| c.name.as_str())
    }
    pub fn short(&self) -> String {
        let Some(card) = self.selected() else {
            return "GPU —".into();
        };
        let name = card.name.replace("(TM)", "").replace("(R)", "");
        let name = name
            .replace(" SUPER", " S")
            .replace(" Laptop GPU", "")
            .replace(" Laptop", "")
            .replace(" XT", "XT");
        let mut short = name.trim();
        for s in ["NVIDIA ", "AMD ", "Intel ", "GeForce ", "Radeon "] {
            if let Some(rest) = short.strip_prefix(s) {
                short = rest.trim();
            }
        }
        short = short.strip_suffix(" Graphics").unwrap_or(short);
        let compact = short
            .replace("RTX ", "RTX")
            .replace("RX ", "RX")
            .replace(" Ti", "Ti");
        let short = if short.chars().count() > 11 {
            compact.as_str()
        } else {
            short
        };
        if !short.is_empty() && short.chars().count() <= 11 {
            short.to_owned()
        } else if card.integrated {
            "iGPU".to_owned()
        } else {
            let n = self.cards.iter().position(|c| c.id == card.id).unwrap_or(0);
            format!("GPU {}", n + 1)
        }
    }
    pub fn title(&self, kind: &str) -> String {
        if self.selected().is_none() {
            return "GPU —".into();
        }
        let name = self.short();
        match kind {
            "gpu.igpu.load" => name,
            "gpu.igpu.temperature" => format!("{name} °C"),
            _ => format!("{name} MB"),
        }
    }
    pub fn multi(&self) -> bool {
        self.cards.len() > 1
            || self.choice.starts_with("card-")
            || self.choice.starts_with("rotate")
            || self.cards.first().is_some_and(|c| !c.integrated)
    }
    pub fn show_picker(&self) -> bool {
        self.unsaved
            || self.cards.len() > 1
            || self.choice.starts_with("card-")
            || self.choice.starts_with("rotate")
    }
    pub fn can_apply(&self, choice: &str) -> bool {
        choice
            .strip_prefix("card-")
            .is_none_or(|id| self.cards.iter().any(|c| c.id == id))
    }
    pub fn picker(
        &self,
        b: &Board,
        compact: bool,
        page: &mut usize,
        pending: Option<&str>,
        online: bool,
    ) -> Option<String> {
        let t = b.t;
        let selected = pending.unwrap_or(&self.choice);
        let mut change = None;
        let (x, y, w, h, gap, rows) = if compact {
            (261., 70., 356., 51., 7., 3)
        } else {
            (282., 199., 930., 64., 14., 5)
        };
        let step = (w + gap) / 4.;
        for (i, (value, label)) in [
            ("auto", "自动"),
            ("rotate5", "5 s"),
            ("rotate10", "10 s"),
            ("rotate20", "20 s"),
        ]
        .into_iter()
        .enumerate()
        {
            let r = b.r(x + i as f32 * step, y, step - gap, h);
            let available = compact || i == 0 || self.cards.len() > 1;
            let hit = available.then(|| b.hit(&format!("gpu-source-{i}"), r));
            let on = selected == value || selected.is_empty() && i == 0;
            b.rect(
                r,
                10.,
                if on || hit.as_ref().is_some_and(|h| h.hovered()) {
                    t.subtle
                } else if !compact {
                    t.bg
                } else {
                    t.panel
                },
            );
            if on {
                b.stroke(r, 10., t.accent);
            }
            let caption = if compact || i == 0 {
                tr(label).to_owned()
            } else {
                crate::i18n::phrase("每 {} 秒轮换", &[label.trim_end_matches(" s")])
            };
            b.center_fit(
                r.shrink(b.s * 5.),
                &caption,
                if compact { 16. } else { 19. },
                on,
                if on {
                    t.accent
                } else if available {
                    t.fg
                } else {
                    t.muted
                },
            );
            if hit.is_some_and(|h| h.clicked()) {
                change = Some(value.into());
            }
        }
        let count = self.cards.len().div_ceil(rows).max(1);
        *page = (*page).min(count - 1);
        let row_h = if compact { 52. } else { 74. };
        let top = if compact { 128. } else { 286. };
        if self.cards.is_empty() {
            b.center_fit(
                b.r(x, top, w, 2. * row_h),
                "暂无可用显卡",
                18.,
                true,
                t.muted,
            );
        }
        for (i, c) in self.cards.iter().skip(*page * rows).take(rows).enumerate() {
            let value = format!("card-{}", c.id);
            let on = selected == value;
            let y = top + i as f32 * row_h;
            let r = b.r(x, y, w, row_h - 3.);
            let hit = b.hit(&value, r);
            b.rect(
                r,
                9.,
                if on || hit.hovered() {
                    t.subtle
                } else if !compact {
                    t.bg
                } else {
                    t.panel
                },
            );
            let col = if on { t.accent } else { t.fg };
            let cy = y + (row_h - 3.) / 2.;
            let badge = if compact { 63. } else { 135. };
            let tail = if compact { 54. } else { 110. };
            b.dot(
                x + 12.,
                cy,
                3.3,
                if c.id == self.active && online {
                    t.accent
                } else {
                    t.line
                },
            );
            b.center_fit(
                b.r(x + 19., cy - 15., badge - 9., 30.),
                if c.integrated { "核显" } else { "独显" },
                if compact { 13. } else { 16. },
                true,
                t.muted,
            );
            b.fit_raw(
                b.r(x + badge + 16., cy - 16., w - badge - tail - 24., 32.),
                &c.name,
                if compact { 16. } else { 19. },
                true,
                col,
            );
            let load = c
                .load
                .filter(|_| online)
                .map_or_else(|| "—".into(), |n| format!("{n:.0}%"));
            b.center_fit(
                b.r(x + w - tail, cy - 16., tail - 4., 32.),
                &load,
                if compact { 15. } else { 19. },
                true,
                col,
            );
            if on {
                b.stroke(r, 9., t.accent);
            }
            if hit.clicked() {
                change = Some(value);
            }
        }
        let footer = if compact { 292. } else { 677. };
        let hint = if self.unsaved {
            "偏好未能写入，仅本次生效"
        } else if !self.can_apply(selected) {
            "显卡未连接"
        } else if selected.starts_with("card-") {
            "固定显示所选显卡"
        } else if selected.starts_with("rotate") {
            "轮换有占用读数的显卡"
        } else if compact {
            "自动优先核显，选秒数轮换"
        } else if self.cards.is_empty() {
            "显卡未连接"
        } else {
            "自动模式优先显示核显数据。点击列表中的显卡可固定显示。"
        };
        let width = if count > 1 { w - 142. } else { w };
        b.fit(
            b.r(x + 1., footer, width, 50.),
            hint,
            if compact { 14. } else { 17. },
            false,
            t.muted,
        );
        if count > 1 {
            for (i, sign) in ["‹", "›"].into_iter().enumerate() {
                let r = b.r(x + w - 132. + i as f32 * 79., footer, 52., 52.);
                if b.act(&format!("gpu-pg-{i}"), r, sign, false) {
                    *page = (*page + if i == 0 { count - 1 } else { 1 }) % count;
                }
            }
        }
        change
    }
}
impl Desktop {
    pub(super) fn graphics_page(&mut self, b: &Board) {
        let t = b.t;
        b.panel(b.r(251., 91., 996., 677.));
        b.text(282., 126., "选择监控显卡", 25., true, t.fg);
        b.fit(
            b.r(282., 148., 730., 34.),
            "只切换监控数据，不影响游戏或应用使用的显卡。",
            16.,
            false,
            t.muted,
        );
        if b.act("gpu-back", b.r(1035., 120., 177., 48.), "返回", false)
            || b.ui.input(|i| i.key_pressed(eframe::egui::Key::Escape))
        {
            self.graphics_open = false;
            return;
        }
        if !self.live_pipe() {
            b.center(749., 420., "等待设备服务", 20., true, t.muted);
            return;
        }
        let online = self.online();
        if let Some(choice) =
            self.frame
                .graphics
                .picker(b, false, &mut self.graphics_page, None, online)
            && self.hosted
            && (self.frame.graphics.unsaved || choice != self.frame.graphics.choice)
        {
            send(&format!("gpu-source:{choice}"));
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::time::Instant;
    #[test]
    fn only_offer_selection_for_multiple_cards_or_to_recover_a_preference() {
        let mut gpu: Graphics =
            serde_json::from_str(r#"{"choice":"auto","cards":[{"id":"a","integrated":false}]}"#)
                .unwrap();
        assert!(!gpu.show_picker());
        gpu.choice = "card-b".into();
        assert!(gpu.show_picker());
        assert!(!gpu.can_apply("card-b"));
        gpu.cards.clear();
        assert!(gpu.show_picker() && gpu.can_apply("auto"));
        gpu.choice = "rotate10".into();
        assert!(gpu.show_picker());
        gpu.choice = "auto".into();
        assert!(!gpu.show_picker());
        gpu.unsaved = true;
        assert!(gpu.show_picker());
    }
    #[test]
    fn switching_keeps_metrics_coherent_and_clears_the_previous_trace() {
        let ctx = eframe::egui::Context::default();
        let mut app = Desktop::new(&ctx);
        app.received = Some(Instant::now());
        app.frame.online = true;
        app.frame.values.insert("gpu.igpu.load".into(), 100.);
        app.frame.graphics=serde_json::from_str(r#"{"choice":"rotate10","active":"a","cards":[
          {"id":"a","name":"AMD Radeon(TM) 890M Graphics","integrated":true,"load":0.0,"temperature":44.0,"used":512.0,"total":16384.0,"power":2.5},
          {"id":"b","name":"NVIDIA GeForce RTX 4070 SUPER","integrated":false,"load":79.0,"temperature":68.0,"used":4096.0}
        ]}"#).unwrap();
        app.update_history();
        assert_eq!(app.frame.graphics.short(), "890M");
        assert_eq!(app.clock.data.history["gpu.igpu.load"], [Some(0.)]);
        assert_eq!(app.frame.read("gpu.igpu.power"), Some(2.5));
        assert_eq!(app.frame.read("gpu.igpu.memory.total"), Some(16384.));
        app.frame.graphics.active = "b".into();
        assert_eq!(app.frame.read("gpu.igpu.power"), None);
        assert_eq!(app.frame.read("gpu.igpu.memory.total"), None);
        app.update_history();
        assert_eq!(app.frame.graphics.short(), "RTX 4070 S");
        assert_eq!(app.frame.read("gpu.igpu.temperature"), Some(68.));
        assert_eq!(app.frame.read("gpu.igpu.memory.used"), Some(4096.));
        assert_eq!(app.clock.data.history["gpu.igpu.load"], [Some(79.)]);
        app.frame.graphics.cards.pop();
        app.update_history();
        assert_eq!(app.clock.data.history["gpu.igpu.load"], [None]);
        assert!(app.frame.read("gpu.igpu.memory.used").is_none());
        assert!(!app.frame.graphics.can_apply("card-b"));
    }
}

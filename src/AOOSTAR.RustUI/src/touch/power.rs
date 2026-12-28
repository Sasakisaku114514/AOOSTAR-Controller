use super::*;
use crate::metrics::CustomPower;
use std::f32::consts::PI;

const SWEEP: f32 = PI * 1.45;

fn arc_pos(f: f32, radius: f32) -> Pos2 {
    let (s, c) = ((f - 0.5) * SWEEP).sin_cos();
    pos2(120. + s * radius, 180. - c * radius)
}

fn pick(range: CustomPower, f: f32) -> i32 {
    range.min + (f.clamp(0., 1.) * (range.max - range.min) as f32).round() as i32
}

fn step(b: &Board, x: f32, plus: bool, enabled: bool) -> bool {
    let rect = b.r(x - 27., 177., 54., 54.);
    let hit = b.hit(if plus { "power-plus" } else { "power-minus" }, rect);
    let t = b.t;
    let c = if enabled {
        t.fg
    } else {
        t.muted.gamma_multiply(0.45)
    };
    b.rect(
        rect,
        16.,
        if enabled && hit.hovered() {
            t.subtle
        } else {
            t.panel
        },
    );
    b.stroke(rect, 16., t.line);
    b.line((x - 9., 204.), (x + 9., 204.), 2.3, c);
    if plus {
        b.line((x, 195.), (x, 213.), 2.3, c);
    }
    enabled && hit.clicked()
}

fn dial(b: &Board, watts: i32, f: f32, accent: C) {
    let b = b.uniform_at(120., 180.);
    let at = |f, radius| {
        let p = arc_pos(f, radius);
        b.pos(p.x, p.y)
    };
    let center = b.pos(120., 180.);
    let color = if b.t.bg.r() > 128 {
        rgb(0xb4e6ff)
    } else {
        accent
    };
    b.p.circle_filled(
        center,
        107. * b.s,
        C::from_rgba_unmultiplied(6, 16, 35, 192),
    );
    b.p.circle_stroke(
        center,
        107. * b.s,
        Stroke::new(b.s, C::from_white_alpha(76)),
    );
    let arc = |end: f32, width: f32, c: C| {
        let points = (0..=144).map(|i| at(end * i as f32 / 144., 94.)).collect();
        b.p.add(Shape::line(points, Stroke::new(width * b.s, c)));
    };
    arc(1., 6., C::from_white_alpha(44));
    b.p.circle_filled(at(1., 94.), 3. * b.s, C::from_white_alpha(44));
    if f > 0. {
        arc(f, 13., color.gamma_multiply(0.10));
        arc(f, 6., color);
        b.p.circle_filled(at(0., 94.), 3. * b.s, color);
    }
    for i in 0..=40 {
        let tick = i as f32 / 40.;
        let major = i % 5 == 0;
        let c = if tick <= f {
            color
        } else {
            C::from_white_alpha(95)
        };
        b.p.line_segment(
            [at(tick, if major { 73. } else { 79. }), at(tick, 83.)],
            Stroke::new(if major { 1.8 } else { 0.85 } * b.s, c),
        );
    }
    let thumb = at(f, 94.);
    b.p.circle_filled(thumb, 12. * b.s, color.gamma_multiply(0.24));
    b.p.circle_filled(thumb, 7. * b.s, WHITE);
    b.p.circle_filled(thumb, 4. * b.s, color);
    b.icon(120., 133., '\u{e945}', 22., color);
    let digits = watts.to_string();
    let w = b.text_width(&digits, 52., true);
    let x = 120. - (w + 21.) * 0.5;
    b.text(x, 179., &digits, 52., true, WHITE);
    b.text(x + w + 3., 191., "W", 18., true, color);
    b.center_fit(
        b.r(55., 209., 130., 31.),
        "目标功耗",
        15.,
        false,
        rgb(0xd4e4fa),
    );
}

fn action(b: &Board, apply: bool) -> bool {
    let t = b.t;
    let (id, rect, label) = if apply {
        ("power-apply", b.r(434., 263., 171., 60.), "应用")
    } else {
        ("power-back", b.r(268., 263., 152., 60.), "返回")
    };
    let hit = b.hit(id, rect);
    let fill = if apply {
        t.accent
    } else if hit.hovered() {
        t.subtle
    } else {
        t.panel
    };
    let ink = if apply { t.bg } else { t.fg };
    b.rect(
        rect,
        17.,
        if hit.is_pointer_button_down_on() {
            fill.gamma_multiply(0.80)
        } else {
            fill
        },
    );
    if !apply {
        b.stroke(rect, 17., t.line);
    }
    let label = i18n::tr(label);
    let cx = if apply { 519.5 } else { 344. };
    let x = cx - b.text_width(label, 19., true) * 0.5 - 12.;
    let shape = if apply {
        [(x - 7., 293.), (x - 2., 298.), (x + 8., 288.)]
    } else {
        [(x + 4., 286.), (x - 3., 293.), (x + 4., 300.)]
    };
    b.p.add(Shape::line(
        shape.map(|(x, y)| b.pos(x, y)).to_vec(),
        Stroke::new(2.2 * b.s, ink),
    ));
    b.center(cx + 13., 293., label, 19., true, ink);
    hit.clicked()
}

impl Desktop {
    pub(super) fn editable_power(&self) -> Option<CustomPower> {
        let a = self.frame.actions.as_ref()?;
        a.custom_power.filter(|r| {
            self.page == Page::Power
                && self.ready
                && self.hosted
                && self.online()
                && self.watch == Page::Power
                && !a.monitor_only
                && r.min > 0
                && (r.min..=r.max).contains(&r.watts)
        })
    }

    pub(super) fn power_editor(&mut self, b: &Board, game: bool) -> bool {
        let Some(range) = self.editable_power() else {
            self.clock.custom_watts = None;
            return false;
        };
        let Some(mut w) = self.clock.custom_watts.take() else {
            return false;
        };
        if !(range.min..=range.max).contains(&w) {
            return false;
        }
        let t = b.t;
        let mut time = SYSTEMTIME::default();
        unsafe { GetLocalTime(&mut time) };
        if game {
            for i in 0..=18 {
                b.line(
                    (i as f32 * 18. - 96., 360.),
                    (i as f32 * 18. + 6., 0.),
                    0.6,
                    t.line.gamma_multiply(0.3),
                );
            }
            b.rect(b.r(240., 6., 393., 348.), 23., t.bg);
            b.stroke(b.r(240., 6., 393., 348.), 23., t.line);
        } else {
            let auto = landscape::scheduled(time.wMonth, time.wHour);
            #[cfg(feature = "preview")]
            let auto = crate::arg("--scene=")
                .and_then(|v| v.parse::<u8>().ok())
                .filter(|&v| v < 12)
                .unwrap_or(auto);
            self.clock.options.paint(b, auto);
        }
        let title = b.r(253., 8., 365., 61.);
        if b.ui
            .interact(title, Id::new("power-title"), Sense::drag())
            .drag_started()
            && !self.docked
        {
            b.ui.ctx().send_viewport_cmd(ViewportCommand::StartDrag);
        }
        for (y, knob) in [(37., 275.), (47., 283.)] {
            b.line((269., y), (289., y), 1.8, t.accent);
            b.dot(knob, y, 3.6, t.accent);
            b.dot(knob, y, 1.7, t.bg);
        }
        b.fit(b.r(302., 21., 225., 41.), "自定义功耗", 21., true, t.fg);
        b.center(
            574.,
            42.,
            &format!("{:02}:{:02}", time.wHour, time.wMinute),
            17.,
            true,
            t.muted,
        );
        let line = if t.bg.r() > 128 {
            C::from_black_alpha(40)
        } else {
            C::from_white_alpha(48)
        };
        b.line((268., 72.), (605., 72.), 0.8, line);
        b.line((436., 94.), (436., 151.), 0.8, line);
        for (x, name, key, unit) in [
            (269., "CPU 功率", "cpu.power.package", "W"),
            (465., "CPU 温度", "cpu.temperature.package", "°C"),
        ] {
            b.fit(b.r(x, 86., 145., 28.), name, 15., false, t.muted);
            label(b, x, 138., &self.sample(key), unit, 143.);
        }
        if step(b, 295., false, w > range.min) {
            w -= 1;
        }
        if step(b, 578., true, w < range.max) {
            w += 1;
        }
        let slider =
            b.ui.interact(
                b.r(324., 177., 225., 54.),
                Id::new("watts-scrub"),
                Sense::click_and_drag(),
            )
            .on_hover_cursor(CursorIcon::PointingHand);
        if (slider.clicked() || slider.dragged())
            && let Some(pos) = slider.interact_pointer_pos()
        {
            w = pick(range, (pos.x - b.pos(352., 0.).x) / (170. * b.layout.x));
        }
        let ring = b.ui.interact(
            b.r(4., 65., 232., 230.),
            Id::new("watts-dial"),
            Sense::click_and_drag(),
        );
        if (ring.clicked() || ring.dragged())
            && let Some(pos) = ring.interact_pointer_pos()
        {
            let v = (pos - b.pos(120., 180.)) / b.s;
            if v.length() >= 63. {
                let angle = v.x.atan2(-v.y);
                if angle.abs() <= SWEEP * 0.5 + 0.13 {
                    w = pick(range, 0.5 + angle / SWEEP);
                }
            }
        }
        let f = (w - range.min) as f32 / (range.max - range.min).max(1) as f32;
        dial(b, w, f, t.accent);
        let x = 352. + 170. * f;
        b.rect(b.r(352., 201., 170., 6.), 3., line);
        b.rect(b.r(352., 201., 170. * f, 6.), 3., t.accent);
        b.dot(x, 204., 15., t.accent.gamma_multiply(0.24));
        b.dot(x, 204., 10., t.accent);
        b.dot(x, 204., 5., t.bg);
        let cancel = action(b, false);
        let apply = action(b, true);
        if apply && !cancel {
            let request = serde_json::json!({"page":"power","op":"watts","x":w});
            send(&format!("ui:{request}"));
        } else if !cancel {
            self.clock.custom_watts = Some(w);
        }
        true
    }
}

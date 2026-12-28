use super::*;

const GAP: f64 = 1.;
const SLOPE: f64 = 4.5;
const MAX: usize = 8;
const MIN: usize = 3;

#[derive(Default)]
pub(crate) struct Editor {
    revision: u64,
    source: Vec<Point>,
    points: Vec<Point>,
    undo: Vec<Vec<Point>>,
    redo: Vec<Vec<Point>>,
    picked: usize,
    drag: Option<Vec<Point>>,
    pub profiles: bool,
    pub temp: Option<f64>,
    floor: f64,
    ceiling: f64,
}

fn valid(p: &[Point], low: f64, high: f64) -> bool {
    (MIN..=MAX).contains(&p.len())
        && p[0].x <= 30.
        && p.last() == Some(&Point { x: 100., y: 100. })
        && p.iter()
            .all(|a| (0.0..=100.).contains(&a.x) && (low..=high).contains(&a.y))
        && p.windows(2).all(|w| {
            w[1].x - w[0].x >= GAP
                && w[1].y >= w[0].y
                && w[1].y - w[0].y <= SLOPE * (w[1].x - w[0].x)
        })
}

fn interpolate(p: &[Point], x: f64) -> Option<f64> {
    let first = p.first()?;
    if x <= first.x {
        return Some(first.y);
    }
    for w in p.windows(2) {
        if x <= w[1].x {
            return Some(w[0].y + (w[1].y - w[0].y) * (x - w[0].x) / (w[1].x - w[0].x));
        }
    }
    p.last().map(|a| a.y)
}

impl Editor {
    fn load(&mut self, c: &Console) {
        self.floor = c.floor.max(15.);
        self.ceiling = if c.ceiling > 0. {
            c.ceiling.min(100.)
        } else {
            100.
        };
        if (self.revision != c.editor_revision || self.source != c.points)
            && !c.points.is_empty()
            && !c.busy
        {
            self.revision = c.editor_revision;
            self.points.clone_from(&c.points);
            self.source.clone_from(&c.points);
            self.undo.clear();
            self.redo.clear();
            self.drag = None;
            self.picked = self.points.len().saturating_sub(1).min(3);
        }
    }
    pub(super) fn draft(&self) -> &[Point] {
        &self.points
    }
    fn remember(&mut self, before: Vec<Point>) {
        if before == self.points {
            return;
        }
        if self.undo.len() >= 64 {
            self.undo.remove(0);
        }
        self.undo.push(before);
        self.redo.clear();
    }
    fn restore(&mut self, redo: bool) {
        let (from, to) = if redo {
            (&mut self.redo, &mut self.undo)
        } else {
            (&mut self.undo, &mut self.redo)
        };
        if let Some(prev) = from.pop() {
            to.push(std::mem::replace(&mut self.points, prev));
            self.picked = self.picked.min(self.points.len() - 1);
        }
    }
    fn move_to(&mut self, x: f64, y: f64) {
        let i = self.picked;
        if i + 1 >= self.points.len() || !x.is_finite() || !y.is_finite() {
            return;
        }
        let next = self.points[i + 1];
        let mut low = self.floor;
        let mut high = self.ceiling.min(next.y);
        let mut temp = self.points[0].x;
        if i > 0 {
            let prev = self.points[i - 1];
            if prev.x + GAP > next.x - GAP {
                return;
            }
            temp = ((x * 2.).round() * 0.5).clamp(prev.x + GAP, next.x - GAP);
            low = low.max(prev.y);
            high = high.min(prev.y + SLOPE * (temp - prev.x));
        }
        low = low.max(next.y - SLOPE * (next.x - temp));
        if low > high {
            return;
        }
        let was = self.points[i];
        self.points[i] = Point {
            x: temp,
            y: y.round().clamp(low, high),
        };
        if !valid(&self.points, self.floor, self.ceiling) {
            self.points[i] = was;
        }
    }
    fn insert(&mut self, near: Option<f64>) {
        if self.points.len() >= MAX {
            return;
        }
        let mut gaps: Vec<_> = self
            .points
            .windows(2)
            .enumerate()
            .filter(|(_, w)| w[1].x - w[0].x >= 2. * GAP)
            .collect();
        gaps.sort_by(|a, b| (b.1[1].x - b.1[0].x).total_cmp(&(a.1[1].x - a.1[0].x)));
        for (i, w) in gaps {
            let mid = (w[0].x + w[1].x) * 0.5;
            let x = near.unwrap_or(mid);
            if x < w[0].x + GAP || x > w[1].x - GAP {
                continue;
            }
            let x = (x * 2.).round() / 2.;
            let y = interpolate(&self.points, x).unwrap_or(w[0].y);
            let mut next = self.points.clone();
            next.insert(i + 1, Point { x, y });
            if valid(&next, self.floor, self.ceiling) {
                let old = std::mem::replace(&mut self.points, next);
                self.picked = i + 1;
                self.move_to(x, y);
                self.remember(old);
                return;
            }
        }
    }
    fn remove(&mut self) {
        if self.picked == 0 || self.picked + 1 >= self.points.len() || self.points.len() <= MIN {
            return;
        }
        let old = self.points.clone();
        self.points.remove(self.picked);
        self.picked -= 1;
        self.remember(old);
    }
    fn graph(&mut self, b: &Board, editable: bool) {
        let t = b.t;
        let rect = b.r(339., 315., 842., 218.);
        let hit = b.ui.interact(
            rect.expand(17. * b.s),
            Id::new("fan-plot"),
            if editable {
                Sense::click_and_drag()
            } else {
                Sense::hover()
            },
        );
        // Existing profiles may start below 30 °C. Keep the original anchor.
        let origin = (self.points[0].x.clamp(0., 30.) / 10.).floor() * 10.;
        let span = 100. - origin;
        let at = |p: Point| {
            pos2(
                rect.left() + ((p.x - origin) / span) as f32 * rect.width(),
                rect.bottom() - p.y as f32 * rect.height() / 100.,
            )
        };
        let cursor = hit.interact_pointer_pos().or_else(|| hit.hover_pos());
        let nearest = |pos: Pos2, points: &[Point]| {
            points
                .iter()
                .enumerate()
                .filter_map(|(i, p)| {
                    let d = at(*p).distance(pos);
                    (d <= 21. * b.s).then_some((i, d))
                })
                .min_by(|a, b| a.1.total_cmp(&b.1))
                .map(|p| p.0)
        };
        let convert = |pos: Pos2| Point {
            x: origin + span * ((pos.x - rect.left()) / rect.width()) as f64,
            y: 100. * ((rect.bottom() - pos.y) / rect.height()) as f64,
        };
        if !editable || b.ui.input(|i| i.key_pressed(Key::Escape)) {
            if let Some(old) = self.drag.take() {
                self.points = old;
            }
        } else if let Some(pos) = cursor {
            if hit.drag_started() {
                let origin = b.ui.input(|i| i.pointer.press_origin()).unwrap_or(pos);
                if let Some(i) = nearest(origin, &self.points) {
                    self.picked = i;
                    self.drag = Some(self.points.clone());
                }
            }
            if hit.clicked() {
                if let Some(i) = nearest(pos, &self.points) {
                    self.picked = i;
                } else if hit.double_clicked() {
                    self.insert(Some(convert(pos).x));
                }
            }
            if hit.dragged() && self.drag.is_some() {
                let p = convert(pos);
                self.move_to(p.x, p.y);
            }
        }
        if (hit.drag_stopped() || !b.ui.input(|i| i.pointer.primary_down()))
            && let Some(old) = self.drag.take()
        {
            self.remember(old);
        }
        let hover = cursor.and_then(|pos| nearest(pos, &self.points));
        if editable && (hover.is_some() || self.drag.is_some()) {
            b.ui.ctx().set_cursor_icon(CursorIcon::Grab);
        }
        for n in 0..=5 {
            let y = 533. - 43.6 * n as f32;
            b.line((339., y), (1181., y), 1., t.line);
            b.center(306., y, &format!("{}%", n * 20), 13., false, t.muted);
        }
        for n in 0..=(span as i32 / 10) {
            let x = 339. + 842. * (n * 10) as f32 / span as f32;
            b.line((x, 315.), (x, 533.), 1., t.line);
            b.center(
                x,
                555.,
                &format!("{}°", origin as i32 + n * 10),
                14.,
                false,
                t.muted,
            );
        }
        // Draw exactly the same piecewise-linear function as the control service.
        // Decorative smoothing here would imply different targets between two points.
        let mut area = egui::Mesh::default();
        for w in self.points.windows(2) {
            let left = at(w[0]);
            let right = at(w[1]);
            let first = area.vertices.len() as u32;
            for p in [left, right] {
                area.colored_vertex(p, t.accent.gamma_multiply(0.30));
                area.colored_vertex(pos2(p.x, rect.bottom()), t.accent.gamma_multiply(0.015));
            }
            area.add_triangle(first, first + 1, first + 2);
            area.add_triangle(first + 2, first + 1, first + 3);
        }
        b.p.add(area);
        if self.points != self.source {
            for w in self.source.windows(2) {
                b.p.add(Shape::dashed_line(
                    &[at(w[0]), at(w[1])],
                    Stroke::new(1.3 * b.s, t.muted),
                    6. * b.s,
                    5. * b.s,
                ));
            }
        }
        if let Some(x) = self.temp
            && let Some(y) = interpolate(&self.points, x)
        {
            let live = at(Point {
                x: x.clamp(origin, 100.),
                y,
            });
            b.p.add(Shape::dashed_line(
                &[pos2(live.x, rect.top()), pos2(live.x, rect.bottom())],
                Stroke::new(1.4 * b.s, t.violet),
                5. * b.s,
                4. * b.s,
            ));
            b.p.circle_filled(live, 11. * b.s, t.violet.gamma_multiply(0.25));
            b.p.circle_filled(live, 5. * b.s, t.violet);
        }
        for w in self.points.windows(2) {
            b.p.line_segment([at(w[0]), at(w[1])], Stroke::new(3. * b.s, t.accent));
        }
        for (i, p) in self.points.iter().enumerate() {
            let pt = at(*p);
            let selected = editable && i == self.picked;
            if selected || hover == Some(i) {
                b.p.circle_filled(pt, 15. * b.s, t.accent.gamma_multiply(0.22));
            }
            b.p.circle(
                pt,
                if selected { 8. * b.s } else { 6. * b.s },
                if selected { t.accent } else { t.panel },
                Stroke::new(2.5 * b.s, t.accent),
            );
        }
        if let Some(i) = hover.or_else(|| self.drag.is_some().then_some(self.picked)) {
            let p = self.points[i];
            let pt = at(p);
            let center = pos2(
                pt.x.clamp(rect.left() + 60. * b.s, rect.right() - 60. * b.s),
                pt.y + if p.y > 80. { 32. * b.s } else { -33. * b.s },
            );
            let r = Rect::from_center_size(center, vec2(141., 34.) * b.s);
            b.rect(r, 8., t.fg);
            b.center_fit_raw(
                r,
                &format!("{:.1}°C   ·   {:.1}%", p.x, p.y),
                15.,
                true,
                t.panel,
            );
        }
    }
}

fn key(b: &Board, id: &str, r: Rect, label: &str, enabled: bool, primary: bool) -> bool {
    let t = b.t;
    let response = b.hit(id, r);
    let hover = response.hovered() && enabled;
    let fill = if primary && enabled {
        t.accent
    } else if hover {
        t.subtle
    } else {
        t.bg
    };
    b.rect(r, 9., fill);
    b.stroke(r, 9., if hover { t.accent } else { t.line });
    let fg = if !enabled {
        t.muted.gamma_multiply(0.65)
    } else if primary {
        t.bg
    } else {
        t.fg
    };
    b.center_fit_raw(r.shrink(5. * b.s), label, 15., true, fg);
    enabled && response.clicked()
}

impl Tools {
    pub(super) fn protection_text(b: &Board, message: &str, r: Rect) {
        let color = b.t.fg;
        for size in (12..=16).rev() {
            let text = b.p.layout(
                message.to_owned(),
                b.font(size as f32, false),
                color,
                r.width(),
            );
            if text.size().y <= r.height() {
                b.p.galley(r.left_center() - vec2(0., text.size().y / 2.), text, color);
                return;
            }
        }
        b.fit_raw(r, message, 12., false, color);
    }

    pub(super) fn fan_panel(&mut self, b: &Board, c: &Console, signals: &[(&str, String)]) -> bool {
        let t = b.t;
        let blocked = self.confirm.is_some() || !c.progress.is_empty() || c.busy;
        let edit = c.template.is_empty() && c.editable && !blocked;
        if c.editor_revision != self.editor.revision && !c.busy {
            self.name = None;
            self.confirm = None;
        }
        self.editor.load(c);
        let prof = self.editor.profiles;
        let tab = if prof { &c.title } else { c.label(11) };
        if key(
            b,
            "library",
            b.r(1068., 111., 151., 43.),
            tab,
            !blocked,
            false,
        ) {
            self.editor.profiles = !prof;
        }
        if self.editor.profiles {
            b.fit_raw(b.r(279., 105., 735., 56.), c.label(11), 23., true, t.fg);
            return false;
        }
        let title = if c.fans_linked {
            crate::i18n::tr("双风扇联动曲线")
        } else {
            &c.title
        };
        b.fit_raw(b.r(279., 105., 251., 56.), title, 24., true, t.fg);
        for (i, (label, value)) in signals.iter().enumerate() {
            let x = 555. + 236. * i as f32;
            b.text(x, 132., label, 14., false, t.muted);
            b.fit_raw(
                b.r(x + 85., 111., 147., 42.),
                value,
                19.,
                true,
                if i == 0 { t.accent } else { t.violet },
            );
        }
        for (i, a) in c
            .actions
            .iter()
            .filter(|a| a.op.starts_with("fan-"))
            .enumerate()
        {
            let r = b.r(279. + i as f32 * 153., 176., 143., 44.);
            if key(b, &a.op, r, &a.label, !blocked && a.enabled, a.active) {
                self.trigger(c, &a.op);
            }
        }
        if let Some(a) = c.actions.iter().find(|a| {
            if c.manual {
                a.op == "return"
            } else {
                matches!(a.op.as_str(), "take" | "unlock")
            }
        }) {
            let label = if c.manual || a.op == "unlock" {
                &a.label
            } else {
                c.label(12)
            };
            if key(
                b,
                &a.op,
                b.r(1032., 176., 187., 44.),
                label,
                !blocked && a.enabled,
                !c.manual,
            ) {
                self.trigger(c, &a.op);
            }
        }
        b.fit_raw(b.r(754., 177., 267., 42.), &c.mode, 15., false, t.muted);
        b.rect(b.r(279., 239., 940., 338.), 13., t.bg);
        b.dot(306., 270., 4., t.accent);
        b.fit_raw(b.r(321., 252., 252., 36.), c.label(13), 15., true, t.fg);
        if let Some(temp) = self.editor.temp
            && let Some(y) = interpolate(&self.editor.points, temp)
        {
            b.dot(820., 270., 4., t.violet);
            b.fit_raw(b.r(835., 252., 148., 36.), c.label(14), 14., true, t.muted);
            b.fit_raw(
                b.r(981., 250., 220., 40.),
                &format!("{temp:.1} °C    →    {y:.1} %"),
                18.,
                true,
                t.violet,
            );
        }
        if self.editor.points.len() < MIN {
            b.center(749., 422., c.label(8), 18., false, t.muted);
            return true;
        }
        self.editor.graph(b, edit);
        if !c.template.is_empty() {
            let base = c
                .actions
                .iter()
                .find(|a| a.op.strip_prefix("template-") == Some(&c.template));
            let name = base.map_or("", |a| a.label.as_str());
            b.rect(b.r(279., 596., 940., 60.), 10., t.subtle);
            b.icon(300., 626., '\u{e72e}', 17., t.muted);
            b.fit_raw(b.r(334., 598., 166., 56.), name, 17., true, t.accent);
            b.fit_raw(b.r(506., 598., 692., 56.), c.label(23), 16., false, t.fg);
            if self.confirm.is_none() && c.progress.is_empty() {
                let status = if c.status.is_empty() {
                    if c.manual { c.label(25) } else { c.label(19) }
                } else {
                    &c.status
                };
                Self::protection_text(b, status, b.r(280., 675., 663., 68.));
                if let Some(a) = base
                    && key(
                        b,
                        "copy-template",
                        b.r(960., 684., 259., 50.),
                        c.label(24),
                        self.can_trigger(c, a) && !blocked,
                        true,
                    )
                {
                    self.trigger(c, &a.op);
                }
            }
            return true;
        }
        let draft_label = if self.editor.points == self.editor.source && c.curve_applied {
            c.label(34)
        } else {
            c.label(35)
        };
        b.center_fit_raw(b.r(568., 250., 229., 40.), draft_label, 15., true, t.accent);
        let mut apply_curve = false;
        let e = &mut self.editor;
        let i = e.picked;
        let p = e.points[i];
        let inner = i > 0 && i + 1 < e.points.len();
        let unlocked = edit && e.drag.is_none();
        let commands = unlocked && !b.ui.ctx().wants_keyboard_input();
        let k = |key: Key| commands && b.ui.input(|i| i.key_pressed(key));
        let mut dx = 0.;
        let mut dy = 0.;
        for (j, txt) in [format!("{:.1} °C", p.x), format!("{:.1} %", p.y)]
            .iter()
            .enumerate()
        {
            let x = 279. + 219. * j as f32;
            let permit = unlocked
                && if j == 0 {
                    inner
                } else {
                    i + 1 < e.points.len()
                };
            let less = key(
                b,
                &format!("minus{j}"),
                b.r(x, 596., 46., 44.),
                "−",
                permit,
                false,
            );
            let more = key(
                b,
                &format!("plus{j}"),
                b.r(x + 160., 596., 46., 44.),
                "+",
                permit,
                false,
            );
            b.center_fit_raw(b.r(x + 49., 596., 108., 44.), txt, 17., true, t.fg);
            if j == 0 && inner {
                dx = 0.5
                    * (i32::from(more || k(Key::ArrowRight)) - i32::from(less || k(Key::ArrowLeft)))
                        as f64;
            }
            if j == 1 {
                dy = (i32::from(more || k(Key::ArrowUp)) - i32::from(less || k(Key::ArrowDown)))
                    as f64;
            }
        }
        if dx != 0. || dy != 0. {
            let old = e.points.clone();
            e.move_to(p.x + dx, p.y + dy);
            e.remember(old);
        }
        for (j, (id, caption, enabled)) in [
            ("insert", 15, e.points.len() < MAX),
            ("remove", 16, e.points.len() > MIN && inner),
            ("undo", 17, !e.undo.is_empty()),
            ("redo", 18, !e.redo.is_empty()),
        ]
        .into_iter()
        .enumerate()
        {
            let x = 733. + 123. * j as f32;
            let shortcut = match id {
                "remove" => k(Key::Delete),
                "undo" => k(Key::Z) && b.ui.input(|i| i.modifiers.command && !i.modifiers.shift),
                "redo" => k(Key::Y) && b.ui.input(|i| i.modifiers.command),
                _ => false,
            };
            if key(
                b,
                id,
                b.r(x, 596., 115., 44.),
                c.label(caption),
                unlocked && enabled,
                false,
            ) || (unlocked && enabled && shortcut)
            {
                match id {
                    "insert" => e.insert(None),
                    "remove" => e.remove(),
                    "undo" => e.restore(false),
                    _ => e.restore(true),
                }
            }
        }
        b.line((279., 662.), (1219., 662.), 1., t.line);
        if c.busy && self.confirm.is_none() && c.progress.is_empty() {
            b.fit_raw(b.r(279., 684., 900., 53.), &c.status, 16., true, t.accent);
        }
        if !blocked && c.fan_protected {
            b.rect(b.r(279., 678., 940., 64.), 10., t.subtle);
            b.dot(299., 710., 4., t.accent);
            Self::protection_text(b, &c.status, b.r(318., 681., 884., 58.));
        } else if !blocked {
            let dirty = e.points != e.source;
            let message = if !c.status.is_empty() {
                &c.status
            } else if !c.manual {
                c.label(19)
            } else if dirty {
                c.label(20)
            } else {
                c.label(21)
            };
            b.fit_raw(
                b.r(279., 684., 558., 53.),
                message,
                15.,
                false,
                if dirty { t.accent } else { t.muted },
            );
            if key(
                b,
                "reset-draft",
                b.r(858., 686., 130., 49.),
                c.label(22),
                dirty && unlocked,
                false,
            ) {
                let old = std::mem::replace(&mut e.points, e.source.clone());
                e.picked = e.picked.min(e.points.len() - 1);
                e.remember(old);
            }
            if let Some(a) = c.actions.iter().find(|a| a.op == "curve")
                && key(
                    b,
                    "send-curve",
                    b.r(1001., 686., 218., 49.),
                    &a.label,
                    unlocked && a.enabled && valid(&e.points, e.floor, e.ceiling),
                    true,
                )
            {
                apply_curve = true;
            }
        }
        b.ui.ctx()
            .request_repaint_after(Duration::from_millis(if e.drag.is_some() {
                16
            } else {
                250
            }));
        if apply_curve {
            self.trigger(c, "curve");
        }
        true
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    fn fixture() -> Editor {
        let points = [
            (30., 30.),
            (50., 35.),
            (60., 45.),
            (70., 60.),
            (78., 80.),
            (85., 95.),
            (90., 100.),
            (100., 100.),
        ]
        .map(|(x, y)| Point { x, y })
        .to_vec();
        Editor {
            points: points.clone(),
            source: points,
            picked: 3,
            floor: 15.,
            ceiling: 100.,
            ..Editor::default()
        }
    }
    #[test]
    fn every_drag_stays_inside_hardware_and_thermal_limits() {
        let mut e = fixture();
        e.floor = 30.;
        for i in 0..8 {
            e.picked = i;
            for x in 0..250 {
                for y in [-100., 0., 15., 42., 60., 95., 120., f64::NAN] {
                    e.move_to(x as f64 / 2., y);
                    assert!(valid(&e.points, 30., 100.));
                }
            }
        }
        assert_eq!(e.points.last().unwrap(), &Point { x: 100., y: 100. });
    }
    #[test]
    fn insert_delete_and_history_are_local_and_reversible() {
        let mut e = fixture();
        e.insert(None);
        assert_eq!(e.points.len(), 8);
        e.remove();
        assert_eq!(e.points.len(), 7);
        e.insert(Some(70.5));
        assert_eq!(e.points[3].x, 70.5);
        e.restore(false);
        e.restore(false);
        assert_eq!(e.points, e.source);
        e.restore(true);
        assert_eq!(e.points.len(), 7);
        assert!(valid(&e.points, 15., 100.));
        assert_eq!(interpolate(&e.points, 55.), Some(40.));
        assert_eq!(interpolate(&e.points, 105.), Some(100.));
        SENT.with_borrow(|v| assert!(v.is_empty()));
    }
    #[test]
    fn real_pointer_drag_produces_one_undo_step_and_no_device_writes() {
        let ctx = Context::default();
        fonts(&ctx);
        let mut e = fixture();
        let draw = |e: &mut Editor, events, editable| {
            let _ = ctx.run(
                RawInput {
                    events,
                    screen_rect: Some(Rect::from_min_size(Pos2::ZERO, vec2(1280., 800.))),
                    ..Default::default()
                },
                |ctx| {
                    CentralPanel::default()
                        .frame(egui::Frame::NONE)
                        .show(ctx, |ui| {
                            let b = Board::new(ui, palette(false), 1280., 800.);
                            e.graph(&b, editable);
                        });
                },
            );
        };
        let start = pos2(820., 402.);
        let end = pos2(850., 387.);
        let press = |pos, pressed| egui::Event::PointerButton {
            pos,
            button: PointerButton::Primary,
            pressed,
            modifiers: Modifiers::NONE,
        };
        for editable in [false, true] {
            draw(&mut e, vec![egui::Event::PointerMoved(start)], editable);
            draw(&mut e, vec![press(start, true)], editable);
            draw(
                &mut e,
                vec![egui::Event::PointerMoved(pos2(840., 400.))],
                editable,
            );
            draw(&mut e, vec![egui::Event::PointerMoved(end)], editable);
            draw(&mut e, vec![press(end, false)], editable);
            if !editable {
                assert_eq!(e.points, e.source);
                assert!(e.undo.is_empty());
            }
        }
        assert_eq!(e.picked, 3);
        assert_eq!(e.points[3].x, 72.5);
        assert_eq!(e.points[3].y, 67.);
        assert_eq!(e.undo.len(), 1);
        e.restore(false);
        assert_eq!(e.points, e.source);
        SENT.with_borrow(|v| assert!(v.is_empty()));
    }
}

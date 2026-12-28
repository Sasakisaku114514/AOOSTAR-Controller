use eframe::egui::{self, *};
use std::collections::VecDeque;
use std::f32::consts::TAU;
pub type C = Color32;
pub const fn rgb(c: u32) -> C {
    C::from_rgb((c >> 16) as u8, (c >> 8) as u8, c as u8)
}
pub const ICE: C = rgb(0x58e7e5);
pub const WHITE: C = rgb(0xf6fbff);
#[derive(Clone, Copy)]
pub struct Palette {
    pub bg: C,
    pub side: C,
    pub panel: C,
    pub line: C,
    pub fg: C,
    pub muted: C,
    pub accent: C,
    pub violet: C,
    pub blue: C,
    pub subtle: C,
}
pub fn palette(light: bool) -> Palette {
    let [
        bg,
        side,
        panel,
        line,
        fg,
        muted,
        accent,
        violet,
        blue,
        subtle,
    ] = if light {
        [
            0xeff3f8, 0xf9fbfe, 0xffffff, 0xdce5ee, 0x13243b, 0x556a80, 0x007a82, 0x7353cc,
            0x2171bd, 0xe0f4f5,
        ]
    } else {
        [
            0x0a0e15, 0x0e141e, 0x141c28, 0x233040, 0xecf3fe, 0x91a2b8, 0x52e4dc, 0xad96ff,
            0x70aeff, 0x153337,
        ]
    }
    .map(rgb);
    Palette {
        bg,
        side,
        panel,
        line,
        fg,
        muted,
        accent,
        violet,
        blue,
        subtle,
    }
}

pub(super) fn disable_in_theme(ui: &mut Ui, theme: Palette) {
    // egui snapshots this tint when disabling a UI. The OS and app themes can differ.
    ui.visuals_mut().widgets.noninteractive.weak_bg_fill = theme.bg;
    ui.disable();
}

pub fn fonts(ctx: &Context) {
    let mut f = FontDefinitions::default();
    let root =
        std::path::PathBuf::from(std::env::var_os("SystemRoot").unwrap_or("C:\\Windows".into()))
            .join("Fonts");
    let regular = FontFamily::Proportional;
    let strong = FontFamily::Name("strong".into());
    let signs = FontFamily::Name("icons".into());
    for k in [strong.clone(), signs.clone()] {
        f.families.insert(k, f.families[&regular].clone());
    }
    for (key, names, family) in [
        (
            "zh",
            &["Deng.ttf", "msyh.ttc", "simsun.ttc"][..],
            regular.clone(),
        ),
        (
            "zhbold",
            &["Dengb.ttf", "msyhbd.ttc", "msyh.ttc"][..],
            strong.clone(),
        ),
        ("ui", &["segoeui.ttf"][..], regular),
        ("semibold", &["seguisb.ttf"][..], strong),
        ("mdl", &["SegoeIcons.ttf", "segmdl2.ttf"][..], signs),
    ] {
        if let Some(bytes) = names
            .iter()
            .find_map(|name| std::fs::read(root.join(name)).ok())
        {
            f.font_data
                .insert(key.into(), FontData::from_owned(bytes).into());
            f.families.get_mut(&family).unwrap().insert(0, key.into());
        }
    }
    for (key, names) in [
        ("ja", &["YuGothM.ttc", "meiryo.ttc", "msgothic.ttc"][..]),
        ("hant", &["msjh.ttc"][..]),
    ] {
        if let Some(bytes) = names
            .iter()
            .find_map(|name| std::fs::read(root.join(name)).ok())
        {
            f.font_data
                .insert(key.into(), FontData::from_owned(bytes).into());
            for family in [FontFamily::Proportional, FontFamily::Name("strong".into())] {
                f.families.get_mut(&family).unwrap().push(key.into());
            }
        }
    }
    let mut gauge = f.families[&FontFamily::Name("strong".into())].clone();
    f.font_data.insert(
        "gauge".into(),
        FontData::from_static(include_bytes!("../fonts/AOOSTAR-Gauge.ttf")).into(),
    );
    gauge.insert(0, "gauge".into());
    f.families.insert(FontFamily::Name("gauge".into()), gauge);
    ctx.set_fonts(f);
}
// Font ascent, descent and side bearings vary by Windows font and DPI.
pub(super) fn ink(g: &Galley) -> Rect {
    if g.mesh_bounds.is_positive() {
        g.mesh_bounds
    } else {
        g.rect
    }
}

pub struct Brand {
    pub(crate) texture: TextureHandle,
    pub(crate) lockup: TextureHandle,
    uv: Rect,
    aspect: f32,
    chip_center: Vec2,
}

impl Brand {
    pub fn load(ctx: &Context) -> Self {
        let img = image::load_from_memory(include_bytes!("../../AOOSTAR.UI/Assets/badge-dark.png"))
            .expect("bundled mark")
            .into_rgba8();
        let full =
            image::load_from_memory(include_bytes!("../../AOOSTAR.UI/Assets/brand-dark.png"))
                .expect("bundled brand")
                .into_rgba8();
        let lockup = ctx.load_texture(
            "AOOSTAR wordmark",
            ColorImage::from_rgba_unmultiplied(
                [full.width() as _, full.height() as _],
                full.as_raw(),
            ),
            TextureOptions::LINEAR,
        );
        let size = vec2(img.width() as f32, img.height() as f32);
        // Measure once in both projections. Transparent padding and the pointed tip
        // otherwise shift the apparent centre on the angled chip.
        let mut visible = Rect::NOTHING;
        let mut projected = Rect::NOTHING;
        for (x, y, p) in img.enumerate_pixels() {
            if p[3] > 0 {
                let a = pos2(x as f32, y as f32);
                visible.extend_with(a);
                visible.extend_with(a + Vec2::splat(1.));
                projected.extend_with(pos2(a.x - a.y, a.x + a.y + 1.));
            }
        }
        assert!(visible.is_positive());
        let mid = visible.center();
        let tex =
            ColorImage::from_rgba_unmultiplied([img.width() as _, img.height() as _], img.as_raw());
        Self {
            lockup,
            texture: ctx.load_texture("AOOSTAR", tex, TextureOptions::LINEAR),
            uv: Rect::from_min_max(
                (visible.min.to_vec2() / size).to_pos2(),
                (visible.max.to_vec2() / size).to_pos2(),
            ),
            aspect: visible.aspect_ratio(),
            chip_center: (projected.center() - pos2(mid.x - mid.y, mid.x + mid.y))
                / visible.height(),
        }
    }
}

pub struct Board<'a> {
    pub ui: &'a Ui,
    pub p: Painter,
    pub t: Palette,
    // Layout and hit targets fill both axes. Glyphs, dials and stroke widths stay proportional.
    pub layout: Vec2,
    pub s: f32,
    o: Pos2,
}
impl<'a> Board<'a> {
    pub fn new(ui: &'a Ui, t: Palette, w: f32, h: f32) -> Self {
        let r = ui.max_rect();
        let layout = r.size().max(Vec2::splat(0.01)) / vec2(w, h);
        Self {
            ui,
            p: ui.painter().clone(),
            t,
            s: layout.min_elem(),
            layout,
            o: r.min,
        }
    }
    pub fn uniform_at(&self, x: f32, y: f32) -> Board<'_> {
        let mut board = self.section(self.ui, self.pos(x, y) - vec2(x, y) * self.s);
        board.layout = Vec2::splat(self.s);
        board.p = self.p.clone();
        board
    }
    pub fn section<'b>(&self, ui: &'b Ui, origin: Pos2) -> Board<'b> {
        Board {
            ui,
            p: ui.painter().clone(),
            t: self.t,
            s: self.s,
            layout: self.layout,
            o: origin,
        }
    }
    pub fn pos(&self, x: f32, y: f32) -> Pos2 {
        self.o + vec2(x, y) * self.layout
    }
    pub fn r(&self, x: f32, y: f32, w: f32, h: f32) -> Rect {
        Rect::from_min_max(self.pos(x, y), self.pos(x + w, y + h))
    }
    pub fn hit(&self, id: &str, rect: Rect) -> Response {
        self.ui
            .interact(rect, Id::new(id), Sense::click())
            .on_hover_cursor(CursorIcon::PointingHand)
    }
    pub fn rect(&self, r: Rect, radius: f32, c: C) {
        self.p.rect_filled(r, radius * self.s, c);
    }
    pub fn stroke(&self, r: Rect, radius: f32, c: C) {
        self.p.rect_stroke(
            r,
            radius * self.s,
            Stroke::new(self.s, c),
            StrokeKind::Inside,
        );
    }
    pub fn panel(&self, r: Rect) {
        self.rect(r, 16., self.t.panel);
        self.stroke(r, 16., self.t.line);
    }
    pub fn line(&self, a: (f32, f32), b: (f32, f32), width: f32, c: C) {
        self.p.line_segment(
            [self.pos(a.0, a.1), self.pos(b.0, b.1)],
            (width * self.s, c),
        );
    }
    pub fn dot(&self, x: f32, y: f32, r: f32, c: C) {
        self.p.circle_filled(self.pos(x, y), r * self.s, c);
    }
    pub(crate) fn font(&self, size: f32, bold: bool) -> FontId {
        FontId::new(
            size * self.s,
            if bold {
                FontFamily::Name("strong".into())
            } else {
                FontFamily::Proportional
            },
        )
    }
    fn left(&self, at: Pos2, g: std::sync::Arc<Galley>, c: C) {
        self.p.galley(at - vec2(0., ink(&g).center().y), g, c);
    }
    pub fn text_width(&self, txt: &str, size: f32, bold: bool) -> f32 {
        self.p
            .layout_no_wrap(crate::i18n::tr(txt).into(), self.font(size, bold), C::WHITE)
            .size()
            .x
            / self.layout.x
    }
    pub fn text(&self, x: f32, y: f32, txt: &str, size: f32, bold: bool, c: C) {
        let txt = crate::i18n::tr(txt);
        let g = self.p.layout_no_wrap(txt.into(), self.font(size, bold), c);
        self.left(self.pos(x, y), g, c);
    }
    pub fn fit(&self, r: Rect, txt: &str, size: f32, bold: bool, c: C) {
        self.fit_raw(r, crate::i18n::tr(txt), size, bold, c);
    }
    pub fn fit_raw(&self, r: Rect, txt: &str, size: f32, bold: bool, c: C) {
        let mut f = self.font(size, bold);
        let mut g = self.p.layout_no_wrap(txt.into(), f.clone(), c);
        if g.size().x > r.width() {
            f.size *= r.width() / g.size().x;
            g = self.p.layout_no_wrap(txt.into(), f, c);
        }
        self.left(r.left_center(), g, c);
    }
    pub fn center_fit(&self, r: Rect, txt: &str, size: f32, bold: bool, c: C) {
        self.center_fit_raw(r, crate::i18n::tr(txt), size, bold, c);
    }
    pub fn center_fit_raw(&self, r: Rect, txt: &str, size: f32, bold: bool, c: C) {
        let mut font = self.font(size, bold);
        let g = self.p.layout_no_wrap(txt.into(), font.clone(), c);
        if g.size().x > r.width() {
            font.size *= r.width() / g.size().x;
        }
        self.centered_raw(r.center(), txt, font, c);
    }
    pub fn centered(&self, at: Pos2, txt: impl Into<String>, font: FontId, c: C) {
        let owned = txt.into();
        self.centered_raw(at, crate::i18n::tr(&owned), font, c);
    }
    fn centered_raw(&self, at: Pos2, txt: &str, font: FontId, c: C) {
        let g = self.p.layout_no_wrap(txt.into(), font, c);
        self.p.galley(at - ink(&g).center().to_vec2(), g, c);
    }
    pub fn center(&self, x: f32, y: f32, txt: &str, size: f32, bold: bool, c: C) {
        self.centered(self.pos(x, y), txt, self.font(size, bold), c);
    }
    pub fn icon_at(&self, at: Pos2, glyph: char, size: f32, color: C) {
        self.centered(
            at,
            glyph,
            FontId::new(size * self.s, FontFamily::Name("icons".into())),
            color,
        );
    }
    pub fn icon(&self, x: f32, y: f32, glyph: char, size: f32, color: C) {
        self.icon_at(self.pos(x, y), glyph, size, color);
    }
    pub fn wordmark(&self, logo: &Brand, at: Pos2) {
        let size = logo.lockup.size_vec2();
        self.p.image(
            logo.lockup.id(),
            Rect::from_center_size(at, size * (170. * self.s / size.x)),
            Rect::from_min_max(Pos2::ZERO, pos2(1., 1.)),
            if self.t.side.r() > 128 {
                rgb(0x0e0204)
            } else {
                Color32::WHITE
            },
        );
    }
    pub fn act(&self, id: &str, r: Rect, label: &str, primary: bool) -> bool {
        let hit = self.hit(id, r);
        let fill = if primary {
            self.t.accent
        } else {
            self.t.subtle
        };
        self.rect(
            r,
            9.,
            if hit.hovered() {
                fill.gamma_multiply(0.84)
            } else {
                fill
            },
        );
        let c = if primary { self.t.bg } else { self.t.accent };
        self.center_fit(r.shrink(6. * self.s), label, 15., true, c);
        hit.clicked()
    }
    pub fn arc(&self, x: f32, y: f32, r: f32, n: f64, width: f32, c: C) {
        let count = (n.clamp(0., 100.) * 1.5).round() as u32;
        if count == 0 {
            return;
        }
        if count == 150 {
            self.p
                .circle_stroke(self.pos(x, y), r * self.s, Stroke::new(width * self.s, c));
            return;
        }
        let points = (0..=count)
            .map(|i| {
                let a = TAU * i as f32 / 150.;
                self.pos(x, y) + vec2(a.sin(), -a.cos()) * (r * self.s)
            })
            .collect();
        self.p
            .add(Shape::line(points, Stroke::new(width * self.s, c)));
    }
    pub fn area(&self, r: Rect, history: &VecDeque<Option<f64>>, color: C) {
        let w = r.width();
        let h = r.height();
        for i in 0..=3 {
            let y = r.top() + h * i as f32 / 3.;
            self.p.line_segment(
                [pos2(r.left(), y), pos2(r.right(), y)],
                (self.s, self.t.line),
            );
        }
        let mut prev: Option<Pos2> = None;
        let n = history.len();
        let mut mesh = Mesh::default();
        for (i, v) in history.iter().enumerate() {
            let Some(v) = v else {
                prev = None;
                continue;
            };
            let x = r.left() + w * (i + 1) as f32 / n as f32;
            let y = r.bottom() - h * (*v as f32).clamp(0., 100.) / 100.;
            if let Some(a) = prev {
                let idx = mesh.vertices.len() as u32;
                for p in [a, pos2(x, y)] {
                    mesh.colored_vertex(p, color.gamma_multiply(0.30));
                    mesh.colored_vertex(pos2(p.x, r.bottom()), color.gamma_multiply(0.01));
                }
                mesh.add_triangle(idx, idx + 1, idx + 2);
                mesh.add_triangle(idx + 1, idx + 2, idx + 3);
                self.p.line_segment([a, pos2(x, y)], (2. * self.s, color));
            }
            prev = Some(pos2(x, y));
        }
        self.p.add(Shape::mesh(mesh));
        if let Some(a) = prev {
            self.p
                .circle_filled(a, 7. * self.s, color.gamma_multiply(0.18));
            self.p.circle_filled(a, 3.2 * self.s, color);
        }
    }

    // Draw the package, contact pads and traces in the same coordinate system as the live view.
    pub fn chip(&self, x: f32, y: f32, logo: &Brand) {
        let r = self.r(x, y, 996., 204.);
        self.rect(r, 18., rgb(0x102839));
        let p = self.p.with_clip_rect(r.shrink(2.));
        let o = self.pos(x + 752., y + 96.);
        let projection = vec2(1.27, 0.55);
        let q =
            |u: f32, v: f32, z: f32| o + (vec2(u - v, u + v) * projection - vec2(0., z)) * self.s;
        for i in 0..17 {
            let d = (i as f32 - 8.) * 13.;
            for k in [-1., 1.] {
                let wave = (((i * 17) % 9) as f32) * 6.;
                let a = k * (100. + wave);
                let b = k * (125. + wave);
                let points = vec![
                    q(d, k * 65., 0.),
                    q(d, a, 0.),
                    q(d - 30., b, 0.),
                    q(d - 30., k * 230., 0.),
                ];
                let c = if i % 4 == 0 {
                    rgb(0x276373)
                } else {
                    rgb(0x1c4255)
                };
                p.add(Shape::line(points, (self.s, c)));
                p.circle_filled(q(d, a, 0.), 2. * self.s, c);
                p.line_segment([q(k * 65., d, 0.), q(k * 250., d, 0.)], (self.s, c));
            }
        }
        let plane = |s: f32, z: f32, c: C, edge: C| {
            p.add(Shape::convex_polygon(
                vec![q(-s, -s, z), q(s, -s, z), q(s, s, z), q(-s, s, z)],
                c,
                (self.s, edge),
            ));
        };
        for i in (0..18).rev() {
            plane(
                77. + i as f32,
                -10.,
                rgb(0x071321).gamma_multiply(0.12),
                Color32::TRANSPARENT,
            );
        }
        for z in -10..=8 {
            let color = match z {
                -9..=-7 => rgb(0x145d73),
                -6..=-5 => ICE,
                -4..=0 => rgb(0x0d2435),
                _ => rgb(0x23526b),
            };
            plane(74., z as f32, color, color)
        }
        plane(74., 9., rgb(0x123141), rgb(0x4d9aa6));
        for a in -8..=8 {
            for i in [1., -1.] {
                let d = a as f32 * 7.;
                p.line_segment(
                    [q(d, 60. * i, 10.), q(d, 68. * i, 10.)],
                    (2.2 * self.s, rgb(0x62c0c6)),
                );
                p.line_segment(
                    [q(60. * i, d, 10.), q(68. * i, d, 10.)],
                    (2.2 * self.s, rgb(0x62c0c6)),
                );
            }
        }
        for i in 0..9 {
            plane(54., 10. + i as f32, rgb(0x0d1b2a), rgb(0x18394f));
        }
        plane(54., 19., rgb(0x23475d), rgb(0x81def1));
        plane(49., 19., rgb(0x16384c), rgb(0x437485));
        let mut mesh = egui::Mesh::with_texture(logo.texture.id());
        let height = 49.;
        let shift = logo.chip_center * projection * height * self.s;
        for (u, v) in [(0., 0.), (1., 0.), (1., 1.), (0., 1.)] {
            mesh.vertices.push(egui::epaint::Vertex {
                pos: q((u - 0.5) * height * logo.aspect, (v - 0.5) * height, 19.) - shift,
                uv: logo.uv.min + vec2(u, v) * logo.uv.size(),
                color: ICE,
            });
        }
        mesh.add_triangle(0, 1, 2);
        mesh.add_triangle(0, 2, 3);
        p.add(Shape::mesh(mesh));
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn disabled_owner_uses_app_colors_and_restores_on_dismissal() {
        let ctx = Context::default();
        for light in [false, true] {
            let t = palette(light);
            ctx.set_visuals(if light {
                Visuals::dark()
            } else {
                Visuals::light()
            });
            for disabled in [false, true, false] {
                let output = ctx.run(RawInput::default(), |ctx| {
                    CentralPanel::default().frame(Frame::NONE).show(ctx, |ui| {
                        if disabled {
                            disable_in_theme(ui, t);
                        }
                        let b = Board::new(ui, t, 1280., 800.);
                        let rect = b.r(260., 100., 900., 400.);
                        assert_eq!(b.hit("background", rect).enabled(), !disabled);
                        b.rect(rect, 8., t.panel);
                        ui.scope(|child| {
                            assert_eq!(child.is_enabled(), !disabled);
                            child.painter().rect_filled(rect.shrink(5.), 4., t.side);
                        });
                    });
                });
                let fills: Vec<_> = output
                    .shapes
                    .into_iter()
                    .filter_map(|s| match s.shape {
                        Shape::Rect(r) if r.fill != C::TRANSPARENT => Some(r.fill),
                        _ => None,
                    })
                    .collect();
                assert_eq!(fills.len(), 2);
                for (actual, base) in fills.into_iter().zip([t.panel, t.side]) {
                    let expected = if disabled {
                        ecolor::tint_color_towards(base, t.bg)
                    } else {
                        base
                    };
                    assert_eq!(actual, expected);
                }
            }
        }
    }

    #[test]
    fn icon_and_wordmark_centres_follow_rendered_bounds_at_each_scale() {
        let ctx = Context::default();
        fonts(&ctx);
        let logo = Brand::load(&ctx);
        for dpi in [1., 1.25, 1.5, 1.75, 2., 3.] {
            ctx.set_pixels_per_point(dpi);
            for compact in [false, true] {
                let anchor = pos2(145.25, 60.5);
                let glyphs = [
                    '\u{e921}', '\u{e8bb}', '\u{e70f}', '\u{e740}', '\u{e706}', '\u{e80f}',
                ];
                let output = ctx.run(RawInput::default(), |ctx| {
                    CentralPanel::default().frame(Frame::NONE).show(ctx, |ui| {
                        let mut b = Board::new(ui, palette(compact), 640., 360.);
                        b.s = if compact { 1.25 } else { 0.95 };
                        b.wordmark(&logo, anchor);
                        for icon in glyphs {
                            b.icon_at(anchor + vec2(0., 80.), icon, 17., WHITE);
                        }
                    });
                });
                let mut group = Rect::NOTHING;
                let mut icons = 0;
                let mut mark = false;
                for shape in output.shapes {
                    match shape.shape {
                        Shape::Mesh(m) if m.texture_id == logo.lockup.id() => {
                            let r = m.calc_bounds();
                            assert!((r.center().y - anchor.y).abs() < 0.01);
                            assert!((r.aspect_ratio() - 6398. / 1241.).abs() < 0.001);
                            group = group.union(r);
                            mark = true;
                        }
                        Shape::Text(t) => {
                            let r = ink(&t.galley).translate(t.pos.to_vec2());
                            if r.center().y > 100. {
                                assert!((r.center() - anchor - vec2(0., 80.)).length() * dpi < 1.);
                                icons += 1;
                            } else {
                                group = group.union(r);
                            }
                        }
                        _ => (),
                    }
                }
                assert!(mark);
                assert_eq!(icons, glyphs.len());
                assert!((group.center() - anchor).length() * dpi < 1.);
            }
        }
    }

    #[test]
    fn application_icon_is_square_and_its_visible_mark_is_centred() {
        let icon = crate::application_icon();
        assert_eq!(icon.width, icon.height);
        assert!(icon.width >= 32);
        let mut r = Rect::NOTHING;
        for (i, p) in icon.rgba.as_chunks::<4>().0.iter().enumerate() {
            if p[3] > 127 && p[0] > 120 {
                let x = i as u32 % icon.width;
                let y = i as u32 / icon.width;
                r.extend_with(pos2(x as f32 + 0.5, y as f32 + 0.5));
            }
        }
        assert!(r.is_positive());
        assert!(
            (r.center().to_vec2() - Vec2::splat(icon.width as f32 / 2.))
                .abs()
                .max_elem()
                <= 0.5
        );
    }
}

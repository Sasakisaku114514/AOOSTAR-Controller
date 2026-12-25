//! Compositing for the 640 × 360 touch surface. Keep source pixels independent
//! of the viewport. The small diffuse texture is built only when the source changes.
use crate::draw::*;
use eframe::egui::*;
use serde::{Deserialize, Serialize};

#[derive(Clone, Copy, Debug, PartialEq, Serialize, Deserialize)]
#[serde(default)]
pub struct Crop {
    pub x: f32,
    pub y: f32,
    pub zoom: f32,
    pub turns: u8,
    pub wide: bool,
    pub fit: bool,
    pub light: f32,
}

impl Default for Crop {
    fn default() -> Self {
        Self {
            x: 0.5,
            y: 0.5,
            zoom: 1.,
            turns: 0,
            wide: false,
            fit: false,
            light: 1.,
        }
    }
}

impl Crop {
    pub fn valid(&self) -> bool {
        (0.0..=1.).contains(&self.x)
            && (0.0..=1.).contains(&self.y)
            && (1.0..=5.).contains(&self.zoom)
            && self.turns < 4
            && (0.35..=1.).contains(&self.light)
    }
    pub fn target(&self) -> Vec2 {
        vec2(if self.wide { 640. } else { 240. }, 360.)
    }
    fn scaled(self, src: Vec2, size: Vec2) -> Vec2 {
        let base = if self.turns % 2 == 1 {
            vec2(src.y, src.x)
        } else {
            src
        };
        let ratio = size / base;
        base * (if self.fit {
            ratio.min_elem()
        } else {
            ratio.max_elem()
        }) * self.zoom
    }
    pub fn pan(&mut self, delta: Vec2, src: Vec2, size: Vec2) {
        let extent = self.scaled(src, size) - size;
        if extent.x > 0.01 {
            self.x = (self.x - delta.x / extent.x).clamp(0., 1.);
        }
        if extent.y > 0.01 {
            self.y = (self.y - delta.y / extent.y).clamp(0., 1.);
        }
    }
    fn geometry(&self, src: Vec2, area: Rect) -> (Rect, [Pos2; 4]) {
        let scaled = self.scaled(src, area.size());
        let size = area.size().min(scaled);
        let span = (size / scaled).min(Vec2::splat(1.));
        let min = vec2(self.x, self.y) * (Vec2::splat(1.) - span);
        let points = [(0., 0.), (1., 0.), (1., 1.), (0., 1.)].map(|(x, y)| {
            let p = min + span * vec2(x, y);
            match self.turns {
                1 => pos2(p.y, 1. - p.x),
                2 => pos2(1. - p.x, 1. - p.y),
                3 => pos2(1. - p.y, p.x),
                _ => p.to_pos2(),
            }
        });
        (Rect::from_center_size(area.center(), size), points)
    }
    pub fn paint(self, p: &Painter, t: &TextureHandle, area: Rect, a: f32, blend: bool) {
        let (r, uv) = self.geometry(t.size_vec2(), area);
        let mut mesh = Mesh::with_texture(t.id());
        let i = (self.light * 255.) as u8;
        let color = C::from_rgba_unmultiplied(i, i, i, (a * 255.) as u8);
        // Fade just the last part of a portrait, keeping the crop guide exact in the editor.
        // The diffuse texture behind this mesh continues across the entire display.
        let strips = if blend && !self.wide { 24 } else { 1 };
        for n in 0..=strips {
            let u = n as f32 / strips as f32;
            let x = r.left() + r.width() * u;
            let f = if strips == 1 {
                1.
            } else {
                ((area.right() - x) / (area.width() * 0.21)).clamp(0., 1.)
            };
            let color = color.gamma_multiply(f * f * (3. - 2. * f));
            for (y, start, end) in [(r.top(), uv[0], uv[1]), (r.bottom(), uv[3], uv[2])] {
                mesh.vertices.push(epaint::Vertex {
                    pos: pos2(x, y),
                    uv: start.lerp(end, u),
                    color,
                });
            }
            if n > 0 {
                let j = n * 2;
                mesh.add_triangle(j - 2, j, j + 1);
                mesh.add_triangle(j - 2, j + 1, j - 1);
            }
        }
        p.add(Shape::mesh(mesh));
    }
}

#[derive(Clone)]
pub struct Artwork {
    pub image: TextureHandle,
    haze: TextureHandle,
}
impl Artwork {
    pub fn season(ctx: &Context, img: ColorImage) -> Self {
        let [w, h] = img.size;
        let low = image::RgbaImage::from_fn(320, 180, |x, y| {
            let mut sum = [0u16; 3];
            for j in 0..3 {
                for i in 0..3 {
                    let px = img[(
                        (x as usize * 3 + i) * w / 960,
                        (y as usize * 3 + j) * h / 540,
                    )];
                    for (n, channel) in sum.iter_mut().zip(px.to_array()) {
                        *n += channel as u16;
                    }
                }
            }
            let [r, g, b] = sum.map(|n| (n / 9) as u8);
            image::Rgba([r, g, b, 255])
        });
        let blur = image::imageops::blur(&low, 2.9);
        let haze = ColorImage::from_rgba_unmultiplied([320, 180], blur.as_raw());
        Self {
            image: ctx.load_texture(
                "panorama",
                img,
                TextureOptions::LINEAR.with_mipmap_mode(Some(TextureFilter::Linear)),
            ),
            haze: ctx.load_texture("frost", haze, TextureOptions::LINEAR),
        }
    }
    pub fn new(ctx: &Context, img: ColorImage) -> Self {
        // Area sample before uploading. No framebuffer copies or per-frame blurs.
        let mut low = ColorImage::new([24, 32], C::BLACK);
        let [w, h] = img.size;
        for y in 0..32 {
            for x in 0..24 {
                let mut sum = [0u32; 3];
                for j in 0..8 {
                    for i in 0..8 {
                        let px = img[(
                            ((x * 8 + i) * w / 192).min(w - 1),
                            ((y * 8 + j) * h / 256).min(h - 1),
                        )];
                        for (n, v) in sum.iter_mut().zip(px.to_array()) {
                            *n += v as u32;
                        }
                    }
                }
                let [r, g, b] = sum.map(|v| (v / 64) as u8);
                low[(x, y)] = C::from_rgb(r, g, b);
            }
        }
        let raw = image::RgbaImage::from_raw(
            24,
            32,
            low.pixels.iter().flat_map(|c| c.to_array()).collect(),
        )
        .unwrap();
        let blur = image::imageops::blur(&raw, 2.6);
        let haze = ColorImage::from_rgba_unmultiplied([24, 32], blur.as_raw());
        Self {
            image: ctx.load_texture(
                "scene",
                img,
                TextureOptions::LINEAR.with_mipmap_mode(Some(TextureFilter::Linear)),
            ),
            haze: ctx.load_texture("diffuse", haze, TextureOptions::LINEAR),
        }
    }
}

pub fn wash(p: &Painter, r: Rect, colors: [C; 4]) {
    let mut m = Mesh::default();
    for (v, c) in [
        r.left_top(),
        r.right_top(),
        r.right_bottom(),
        r.left_bottom(),
    ]
    .into_iter()
    .zip(colors)
    {
        m.colored_vertex(v, c);
    }
    m.add_triangle(0, 1, 2);
    m.add_triangle(0, 2, 3);
    p.add(Shape::mesh(m));
}

#[derive(Clone)]
pub struct Layer {
    pub art: Artwork,
    pub crop: Crop,
    pub white: bool,
    pub personal: bool,
}
// Each vertex samples the same GPU image and crop as the wallpaper. Only
// the clock's refracted coordinates differ. Uncovered areas in Fit mode
// have no source pixel, so the clear glass simply shows the haze below.
impl Layer {
    fn region(&self, b: &Board) -> Rect {
        let size = self.crop.target();
        b.r(0., 0., size.x, size.y)
    }

    pub fn refract(&self, b: &Board, mut lens: Mesh, opacity: f32) -> Mesh {
        let area = self.region(b);
        let (bounds, uv) = self.crop.geometry(self.art.image.size_vec2(), area);
        lens.texture_id = self.art.image.id();
        let gain = (255. * self.crop.light) as u8;
        for v in &mut lens.vertices {
            let f = (v.uv - bounds.min) / bounds.size();
            let alpha = if bounds.contains(v.uv) {
                (v.color.a() as f32 * opacity).round() as u8
            } else {
                0
            };
            v.uv = uv[0] + (uv[1] - uv[0]) * f.x + (uv[3] - uv[0]) * f.y;
            v.color = C::from_rgba_unmultiplied(gain, gain, gain, alpha);
        }
        lens
    }

    fn paint_season(&self, b: &Board, opacity: f32) {
        let all = b.r(0., 0., 640., 360.);
        let p = &b.p;
        let alpha = |c: C| c.gamma_multiply(opacity);
        self.crop.paint(p, &self.art.image, all, opacity, false);
        if !self.white {
            let shade = alpha(C::from_rgba_unmultiplied(10, 20, 40, 151));
            wash(
                p,
                b.r(0., 0., 640., 166.),
                [shade, shade, C::TRANSPARENT, C::TRANSPARENT],
            );
        }

        let pane = b.r(240., 6., 393., 348.);
        let radius = 23. * b.s;
        p.add(
            epaint::RectShape::filled(
                pane.translate(vec2(0., 2. * b.s)),
                radius,
                alpha(C::from_black_alpha(70)),
            )
            .with_blur_width(10. * b.s),
        );
        let (bounds, corners) = self.crop.geometry(self.art.image.size_vec2(), all);
        let uv = |point: Pos2| {
            let f = (point - bounds.min) / bounds.size();
            corners[0] + (corners[1] - corners[0]) * f.x + (corners[3] - corners[0]) * f.y
        };
        let area = Rect::from_min_max(uv(pane.min), uv(pane.max));
        p.add(
            epaint::RectShape::filled(pane, radius, alpha(C::WHITE))
                .with_texture(self.art.haze.id(), area),
        );
        let veil = if b.t.bg.r() > 128 {
            C::from_rgba_premultiplied(150, 153, 157, 160)
        } else {
            C::from_rgba_premultiplied(4, 10, 21, 157)
        };
        b.rect(pane, 23., alpha(veil));

        // Fade the refracted rim over one physical pixel at any DPI.
        let mut rim = Mesh::with_texture(self.art.image.id());
        let corners = pane.shrink(radius);
        let centers = [
            corners.right_top(),
            corners.right_bottom(),
            corners.left_bottom(),
            corners.left_top(),
        ];
        let pixel = 1. / (b.s * b.ui.ctx().pixels_per_point());
        let profile = [
            (-0.45 * pixel, 0., 0),
            (0.55 * pixel, 0., 142),
            (1., 8., 113),
            (2.5, 4., 55),
            (5., 0., 0),
        ];
        let stride = profile.len() as u32;
        for (q, center) in centers.into_iter().enumerate() {
            for step in 0..=32 {
                let angle = (q as f32 - 1. + step as f32 / 32.) * std::f32::consts::FRAC_PI_2;
                let normal = Vec2::angled(angle);
                for (depth, bend, strength) in profile {
                    let pos = center + normal * (radius - depth * b.s);
                    rim.vertices.push(epaint::Vertex {
                        pos,
                        uv: uv(pos - normal * (bend * b.s)),
                        color: alpha(C::from_white_alpha(strength)),
                    });
                }
            }
        }
        let count = rim.vertices.len() as u32;
        for i in (0..count).step_by(stride as usize) {
            let j = (i + stride) % count;
            for k in 0..stride - 1 {
                rim.add_triangle(i + k, j + k, j + k + 1);
                rim.add_triangle(i + k, j + k + 1, i + k + 1);
            }
        }
        p.add(Shape::mesh(rim));
        b.stroke(pane, 23., alpha(C::from_white_alpha(103)));
    }

    fn paint(&self, b: &Board, opacity: f32) {
        if !self.personal && self.crop.wide {
            self.paint_season(b, opacity);
            return;
        }
        let all = b.r(0., 0., 640., 360.);
        let p = &b.p;
        let alpha = |c: C| c.gamma_multiply(opacity);
        let day = b.t.bg.r() > 128;
        let right = b.r(240., 0., 400., 360.);
        let full = self.crop.wide;
        p.image(
            self.art.haze.id(),
            all,
            Rect::from_min_max(Pos2::ZERO, pos2(1., 1.)),
            alpha(C::WHITE),
        );
        let region = self.region(b);
        self.crop.paint(p, &self.art.image, region, opacity, true);
        if self.personal || !self.white {
            let shadow = alpha(C::from_rgba_unmultiplied(
                10,
                20,
                40,
                if self.personal { 185 } else { 161 },
            ));
            let fade = if self.personal { 245. } else { 163. };
            wash(
                p,
                b.r(0., 0., 240., fade),
                [shadow, shadow, C::TRANSPARENT, C::TRANSPARENT],
            );
            wash(
                p,
                b.r(240., 0., 84., fade),
                [shadow, C::TRANSPARENT, C::TRANSPARENT, C::TRANSPARENT],
            );
        }
        let base = b.t.bg;
        let veil = |c: C, a: u8| alpha(C::from_rgba_unmultiplied(c.r(), c.g(), c.b(), a));
        let clear = C::TRANSPARENT;
        let top = veil(base, if full { 222 } else { 213 });
        let bottom = veil(base, if full { 238 } else { 229 });
        let highlight = veil(C::WHITE, 15);
        let tint = veil(if day { rgb(0x527afb) } else { rgb(0x84dcff) }, 24);
        // Match both endpoints of the fog and highlight at the split. No frame or stroke.
        wash(p, b.r(160., 0., 80., 360.), [clear, top, bottom, clear]);
        wash(p, right, [top, bottom, bottom, bottom]);
        wash(
            p,
            b.r(160., 0., 80., 190.),
            [clear, highlight, clear, clear],
        );
        wash(
            p,
            b.r(240., 0., 400., 190.),
            [highlight, tint, clear, clear],
        );
        // Keep the last digit and lunar text clear of the white settings veil.
        if day {
            let mut m = Mesh::default();
            const COLS: u32 = 25;
            for row in 0..=12 {
                let y = row as f32 * 14.;
                for col in 0..COLS {
                    let x = 143. + col as f32 * 5.;
                    let smooth = |v: f32| {
                        let t = v.clamp(0., 1.);
                        t * t * (3. - 2. * t)
                    };
                    let falloff = smooth((x - 143.) / 87.)
                        * smooth((263. - x) / 42.)
                        * smooth((168. - y) / 105.);
                    let i = m.vertices.len() as u32;
                    m.colored_vertex(b.pos(x, y), veil(rgb(0x142337), (falloff * 138.) as u8));
                    if row > 0 && col > 0 {
                        m.add_triangle(i - COLS - 1, i - COLS, i);
                        m.add_triangle(i - COLS - 1, i, i - 1);
                    }
                }
            }
            p.add(Shape::mesh(m));
        }
    }
}

#[derive(Default)]
pub struct Transition {
    current: Option<Layer>,
    previous: Option<Layer>,
    started: f64,
}
pub struct Backdrop<'a> {
    pub front: &'a Layer,
    pub previous: Option<&'a Layer>,
    pub progress: f32,
}

impl Transition {
    pub fn show(&mut self, b: &Board, layer: Layer) -> Backdrop<'_> {
        let now = b.ui.input(|i| i.time);
        if self
            .current
            .as_ref()
            .is_none_or(|c| c.art.image.id() != layer.art.image.id() || c.crop != layer.crop)
        {
            self.previous = self.current.replace(layer);
            self.started = now;
        }
        let current = self.current.as_ref().unwrap();
        let t = ((now - self.started) / 0.72).clamp(0., 1.) as f32;
        let progress = t * t * (3. - 2. * t);
        if t >= 1. {
            self.previous = None;
        }
        if let Some(prev) = self.previous.as_ref() {
            prev.paint(b, 1.);
            current.paint(b, progress);
            b.ui.ctx().request_repaint();
            return Backdrop {
                front: current,
                previous: Some(prev),
                progress,
            };
        }
        current.paint(b, 1.);
        Backdrop {
            front: current,
            previous: None,
            progress: 1.,
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn drag_and_rotate_stay_in_source_for_wide_and_portrait_photos() {
        for src in [vec2(3024., 4032.), vec2(3072., 860.), vec2(1., 1.)] {
            for wide in [true, false] {
                for fit in [true, false] {
                    for turns in 0..4 {
                        let mut c = Crop {
                            turns,
                            wide,
                            fit,
                            ..Default::default()
                        };
                        let r = Rect::from_min_size(pos2(13., 33.), c.target());
                        for zoom in [1., 1.37, 5.] {
                            c.zoom = zoom;
                            for delta in [Vec2::ZERO, Vec2::splat(1e6), Vec2::splat(-1e6)] {
                                c.pan(delta, src, r.size());
                                assert!(c.valid());
                                let (rect, uv) = c.geometry(src, r);
                                assert!((rect.center() - r.center()).length() < 0.001);
                                if !fit {
                                    assert!((r.size() - rect.size()).length() < 0.001);
                                }
                                for p in uv {
                                    assert!((-0.00001..=1.00001).contains(&p.x));
                                    assert!((-0.00001..=1.00001).contains(&p.y));
                                }
                                let width = ((uv[1] - uv[0]) * src).length();
                                let height = ((uv[3] - uv[0]) * src).length();
                                assert!((width / height - rect.aspect_ratio()).abs() < 0.002);
                            }
                        }
                    }
                }
            }
        }
        let mut c = Crop::default();
        let src = vec2(1920., 1080.);
        let r = Rect::from_min_size(Pos2::ZERO, c.target());
        c.pan(vec2(1000., 0.), src, c.target());
        assert_eq!(c.geometry(src, r).1[0], Pos2::ZERO);
        c.pan(vec2(-1000., 0.), src, c.target());
        assert_eq!(c.geometry(src, r).1[2], pos2(1., 1.));
        c.turns = 1;
        c.fit = true;
        assert_eq!(c.geometry(src, r).1[0], pos2(0., 1.));
    }

    #[test]
    fn scene_and_crop_changes_crossfade_and_release_the_old_texture() {
        let ctx = Context::default();
        let a = Artwork::new(&ctx, ColorImage::new([2, 3], C::WHITE));
        let b = Artwork::new(&ctx, ColorImage::new([2, 3], C::BLACK));
        let mut state = Transition::default();
        let mut draw = |time, art: &Artwork, white, zoom| {
            let layer = Layer {
                art: art.clone(),
                white,
                personal: false,
                crop: Crop {
                    zoom,
                    ..Default::default()
                },
            };
            let mut ink = false;
            let _ = ctx.run(
                RawInput {
                    time: Some(time),
                    ..Default::default()
                },
                |ctx| {
                    CentralPanel::default().show(ctx, |ui| {
                        let board = Board::new(ui, crate::touch::colors(false), 640., 360.);
                        let scene = state.show(&board, layer.clone());
                        ink = if scene.progress < 0.5 {
                            scene.previous.unwrap().white
                        } else {
                            scene.front.white
                        };
                    });
                },
            );
            (ink, state.previous.is_some())
        };
        assert_eq!(draw(0., &a, false, 1.), (false, false));
        assert_eq!(draw(1., &b, true, 1.), (false, true));
        assert_eq!(draw(1.5, &b, true, 1.), (true, true));
        assert_eq!(draw(1.8, &b, true, 1.), (true, false));
        assert_eq!(draw(2., &b, true, 2.), (true, true));
        assert_eq!(draw(5., &b, true, 2.), (true, false));
    }
}

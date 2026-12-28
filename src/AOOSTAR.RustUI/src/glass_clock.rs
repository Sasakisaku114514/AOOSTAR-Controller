//! Local time on the seasonal/photo panel. Cache the eleven glyphs and the
//! current refraction mesh. No screen capture or CPU wallpaper copy.
use crate::{draw::*, i18n, metrics::LunarDate, mist};
use ab_glyph::{Font, FontVec, point};
use eframe::egui::*;
use image::{GrayImage, ImageBuffer, Luma, imageops::blur};
use std::cell::OnceCell;
use windows_sys::Win32::Foundation::SYSTEMTIME;

const CAP: f32 = 202.;
const PAD: u32 = 16;

#[derive(Default)]
pub struct Clock {
    glyphs: OnceCell<Option<Vec<Glyph>>>,
    cached: Option<(LensKey, Shape)>,
}

#[derive(PartialEq)]
struct LensKey {
    minute: u16,
    image: TextureId,
    crop: mist::Crop,
    origin: Pos2,
    layout: Vec2,
}

struct Glyph {
    texture: TextureHandle,
    lens: Mesh,
    size: Vec2,
}

fn caption(time: &SYSTEMTIME, lunar: Option<&LunarDate>) -> String {
    let civil = u32::from(time.wYear) * 10000 + u32::from(time.wMonth) * 100 + u32::from(time.wDay);
    let date = i18n::date(time.wMonth, time.wDay, Some(time.wDayOfWeek));
    if let Some(info) = lunar.filter(|l| l.date == civil).and_then(i18n::lunar) {
        return format!("{} · {info}", date.replace("   ", ""));
    }
    date
}

fn load(ctx: &Context) -> Option<Vec<Glyph>> {
    let root = std::path::PathBuf::from(std::env::var_os("SystemRoot")?).join("Fonts");
    let font = ["segoeuib.ttf", "seguisb.ttf", "arialbd.ttf"]
        .into_iter()
        .find_map(|name| FontVec::try_from_vec(std::fs::read(root.join(name)).ok()?).ok())?;
    let zero = font.glyph_id('0');
    let scale = CAP * CAP
        / font
            .outline_glyph(zero.with_scale(CAP))?
            .px_bounds()
            .height();
    "0123456789:"
        .chars()
        .map(|ch| {
            let outline = font.outline_glyph(
                font.glyph_id(ch)
                    .with_scale_and_position(scale, point(0., 0.)),
            )?;
            let size = outline.px_bounds();
            let (w, h) = (size.width() as u32, size.height() as u32);
            if w == 0 || h == 0 || w > 320 || h > 320 {
                return None;
            }
            let mut mask = GrayImage::new(w + PAD * 2, h + PAD * 2);
            outline
                .draw(|x, y, a| mask.put_pixel(x + PAD, y + PAD, Luma([(255. * a).round() as u8])));
            let size = mask_size(w, h, ch == ':');
            let (light, lens) = glass(&mask, size);
            let texture = ctx.load_texture(
                "clock-rim",
                light,
                TextureOptions::LINEAR.with_mipmap_mode(Some(TextureFilter::Linear)),
            );
            Some(Glyph {
                texture,
                lens,
                size,
            })
        })
        .collect()
}

fn mask_size(w: u32, h: u32, colon: bool) -> Vec2 {
    let scale: f32 = if colon { 0.26 } else { 63. / CAP };
    let x = scale.min(46. / w as f32);
    vec2((w + 2 * PAD) as f32 * x, (h + 2 * PAD) as f32 * scale)
}

// A single sample at a steep coverage threshold aliases on diagonal strokes.
// Integrate the silhouette and its specular band together in premultiplied
// space. Only pixels near the rim need subpixel coverage.
fn coverage(t: f32, gradient: Vec2) -> (f32, f32) {
    if t <= 0.29 {
        return (0., 0.);
    }
    if t >= 0.89 {
        return (1., 0.);
    }
    let mut fill = 0.;
    let mut edge = 0.;
    for y in [-0.375, -0.125, 0.125, 0.375] {
        for x in [-0.375, -0.125, 0.125, 0.375] {
            let f = t + gradient.dot(vec2(x, y));
            let a = ((f - 0.43) / 0.13).clamp(0., 1.);
            fill += a;
            edge += a * ((0.745 - f) * 4.4).clamp(0., 1.);
        }
    }
    (fill / 16., edge / 16.)
}

// Smooth the corners of the type, then derive a surface normal and a
// narrow highlight from the coverage field. The face stays clear.
fn glass(mask: &GrayImage, size: Vec2) -> (ColorImage, Mesh) {
    let (w, h) = mask.dimensions();
    let field = ImageBuffer::from_fn(w, h, |x, y| Luma([mask.get_pixel(x, y)[0] as f32 / 255.]));
    let edge = blur(&field, 3.8);
    let bulge = blur(&field, 9.);
    let mut out = ColorImage::new([w as usize, h as usize], C::TRANSPARENT);
    let mut mesh = Mesh::default();
    let sample = |img: &ImageBuffer<Luma<f32>, Vec<f32>>, x, y| img.get_pixel(x, y)[0];
    // The wallpaper is a separate texture. Its interpolated triangles must
    // end inside the stroke, even where a cell straddles the outline.
    let step = 2u32;
    let cols = (w - 8).div_ceil(step);
    for y in 4..h - 4 {
        for x in 4..w - 4 {
            let t = sample(&edge, x, y);
            let gradient = vec2(
                sample(&edge, x + 1, y) - sample(&edge, x - 1, y),
                sample(&edge, x, y + 1) - sample(&edge, x, y - 1),
            ) * 0.5;
            let (a, rim) = coverage(t, gradient);
            let f = sample(&bulge, x, y);
            let dir = vec2(
                sample(&bulge, x + 4, y) - sample(&bulge, x - 4, y),
                sample(&bulge, x, y + 4) - sample(&bulge, x, y - 4),
            );
            let n = dir.normalized();
            let uv = vec2((x as f32 + 0.5) / w as f32, (y as f32 + 0.5) / h as f32);
            let pos = (uv - Vec2::splat(0.5)) * size;
            // Sample across the curved lip, magnify slightly at the centre.
            // Mesh positions and samples are relative to each digit's centre.
            if x % step == 0 && y % step == 0 {
                let i = mesh.vertices.len() as u32;
                let ray = pos * 0.91 + dir * 49.;
                let g = ((t - 0.78) / 0.19).clamp(0., 1.);
                let lens_alpha = g * g * (3. - 2. * g) * (0.12 + (1. - f) * 1.05);
                mesh.vertices.push(epaint::Vertex {
                    pos: pos.to_pos2(),
                    uv: ray.to_pos2(),
                    color: C::from_white_alpha((lens_alpha * 255.).round() as u8),
                });
                if x > 4
                    && y > 4
                    && [i, i - 1, i - cols, i - cols - 1]
                        .iter()
                        .any(|j| mesh.vertices[*j as usize].color.a() > 0)
                {
                    mesh.add_triangle(i - cols - 1, i - cols, i);
                    mesh.add_triangle(i - cols - 1, i, i - 1);
                }
            }
            if f == 0. && a == 0. {
                continue;
            }
            let incidence = n.dot(vec2(0.44, 0.90));
            let glint = 0.51 + 0.56 * incidence.abs().powi(3);
            let sweep = (1. - (uv.y + 0.35 * uv.x - 0.48).abs() * 5.2).max(0.);
            let film = 0.195 + 0.11 * sweep + 0.13 * uv.y;
            let shine = (a * (film + 0.28 * dir.length() * incidence.max(0.)) + rim * glint).min(a);
            let inside = (a - rim) * (1. - f) * 0.43;
            let outside = (1. - a) * (sample(&edge, x, y - 1) * 0.48 + f * 0.09);
            let alpha = (shine + inside + outside).min(1.);
            out[(x as usize, y as usize)] = C::from_rgba_premultiplied(
                (shine * 248.) as u8,
                (shine * 252.) as u8,
                (shine * 255.) as u8,
                (alpha * 255.) as u8,
            );
        }
    }
    // Drop the empty grid around and inside the glyph before caching it.
    // Indices include the transparent vertices needed for interpolation.
    let mut remap = vec![u32::MAX; mesh.vertices.len()];
    let mut used = Vec::new();
    for index in &mut mesh.indices {
        let i = *index as usize;
        if remap[i] == u32::MAX {
            remap[i] = used.len() as u32;
            used.push(mesh.vertices[i]);
        }
        *index = remap[i];
    }
    mesh.vertices = used;
    (out, mesh)
}

impl Clock {
    pub fn paint(
        &mut self,
        b: &Board,
        time: &SYSTEMTIME,
        lunar: Option<&LunarDate>,
        art: mist::Backdrop<'_>,
    ) {
        let date = caption(time, lunar);
        let line = b.r(17., 26., 206., 22.);
        b.center_fit_raw(
            line.translate(vec2(0., 0.7 * b.s)),
            &date,
            14.8,
            true,
            C::from_black_alpha(70),
        );
        b.center_fit_raw(line, &date, 14.8, true, WHITE);
        let value = format!("{:02}:{:02}", time.wHour, time.wMinute);
        let Some(glyphs) = self.glyphs.get_or_init(|| load(b.ui.ctx())) else {
            b.center_fit_raw(b.r(12., 49., 216., 74.), &value, 80., true, WHITE);
            return;
        };
        let digits = b.uniform_at(120., 84.);
        let slots = value
            .bytes()
            .zip([36., 85.5, 120., 154.5, 204.])
            .map(|(c, x)| {
                // A narrow leading or trailing one otherwise leaves a large hole.
                let offset = if c == b'1' && x == 36. {
                    6.
                } else if c == b'1' && x == 204. {
                    -6.
                } else {
                    0.
                };
                (c, x + offset)
            });
        let key = LensKey {
            minute: time.wHour * 60 + time.wMinute,
            image: art.front.art.image.id(),
            crop: art.front.crop,
            origin: b.pos(0., 0.),
            layout: b.layout,
        };
        if let Some((old, shape)) = &self.cached
            && old == &key
            && art.previous.is_none()
        {
            b.p.add(shape.clone());
        } else {
            let mut lens = Mesh::default();
            for (c, x) in slots.clone() {
                let g = &glyphs[usize::from(c - b'0')];
                let start = lens.vertices.len();
                lens.append_ref(&g.lens);
                for v in &mut lens.vertices[start..] {
                    v.pos = digits.pos(x + v.pos.x, 84. + v.pos.y);
                    v.uv = digits.pos(x + v.uv.x, 84. + v.uv.y);
                }
            }
            if let Some(old) = art.previous {
                b.p.add(Shape::mesh(old.refract(b, lens.clone(), 1. - art.progress)));
            }
            let shape = Shape::mesh(art.front.refract(b, lens, art.progress));
            if art.previous.is_none() {
                self.cached = Some((key, shape.clone()));
            }
            b.p.add(shape);
        }
        for (c, x) in slots {
            let g = &glyphs[usize::from(c - b'0')];
            let p = digits.pos(x, 84.);
            b.p.image(
                g.texture.id(),
                Rect::from_center_size(p, g.size * b.s),
                Rect::from_min_max(Pos2::ZERO, pos2(1., 1.)),
                WHITE,
            );
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn glass_has_clear_centres_highlights_and_bent_rays() {
        let mut mask = GrayImage::new(88, 106);
        for y in 16..90 {
            for x in 18..70 {
                mask.put_pixel(x, y, Luma([255]));
            }
        }
        let (light, lens) = glass(&mask, vec2(28., 34.));
        assert!(lens.is_valid());
        assert_eq!(light[(0, 0)], C::TRANSPARENT);
        assert!((30..103).contains(&light[(44, 53)].a()));
        assert!(light.pixels.iter().any(|c| c.r() > 210));
        assert!(
            lens.vertices
                .iter()
                .any(|v| v.color.a() > 50 && v.pos.distance(v.uv) > 6.)
        );
        assert!(
            lens.vertices
                .iter()
                .all(|v| v.pos.is_finite() && v.uv.is_finite())
        );
    }
    #[test]
    fn refraction_stays_inside_both_contours_even_between_vertices() {
        // Inspect a slanted inner and outer arc at several subpixel alignments.
        // A coarse grid can have all nonzero vertices inside the digit and
        // still interpolate a bright wedge across its boundary.
        for offset in [0., 0.33, 0.67] {
            let centre = vec2(0.5 + offset, -0.3 + offset);
            let mask = GrayImage::from_fn(161, 157, |x, y| {
                let d = (vec2(x as f32 - 80., y as f32 - 78.) - centre).length();
                Luma([if (25.0..=58.0).contains(&d) { 255 } else { 0 }])
            });
            let (_, m) = glass(&mask, vec2(161., 157.));
            assert!(m.is_valid() && !m.indices.is_empty());
            for tri in m.indices.as_chunks::<3>().0 {
                let [a, b, c] = tri.map(|i| m.vertices[i as usize]);
                for u in 0..=4 {
                    for v in 0..=4 - u {
                        let w = 4 - u - v;
                        let alpha = (a.color.a() as u32 * u
                            + b.color.a() as u32 * v
                            + c.color.a() as u32 * w)
                            / 4;
                        if alpha == 0 {
                            continue;
                        }
                        let p = (a.pos.to_vec2() * u as f32
                            + b.pos.to_vec2() * v as f32
                            + c.pos.to_vec2() * w as f32)
                            * 0.25;
                        let r = (p - centre).length();
                        assert!(
                            (25.0..=58.0).contains(&r),
                            "leak at radius {r} with alpha {alpha}"
                        );
                    }
                }
            }
        }
    }

    #[test]
    fn lens_cache_tracks_crop_resolution_and_minute_rollover() {
        let ctx = Context::default();
        crate::draw::fonts(&ctx);
        let mut clock = Clock::default();
        let mut layer = mist::Layer {
            art: mist::Artwork::new(&ctx, ColorImage::new([8, 6], C::WHITE)),
            white: true,
            personal: true,
            crop: Default::default(),
        };
        let mut show = |hour, minute, width, crop: mist::Crop| {
            layer.crop = crop;
            let now = SYSTEMTIME {
                wHour: hour,
                wMinute: minute,
                ..Default::default()
            };
            let _ = ctx.run(
                RawInput {
                    screen_rect: Some(Rect::from_min_size(
                        Pos2::ZERO,
                        vec2(width, width * 9. / 16.),
                    )),
                    ..Default::default()
                },
                |ctx| {
                    CentralPanel::default().show(ctx, |ui| {
                        let b = Board::new(ui, crate::touch::colors(false), 640., 360.);
                        clock.paint(
                            &b,
                            &now,
                            None,
                            mist::Backdrop {
                                front: &layer,
                                previous: None,
                                progress: 1.,
                            },
                        );
                    });
                },
            );
            let (key, Shape::Mesh(mesh)) = clock.cached.as_ref().unwrap() else {
                panic!("missing clock mesh")
            };
            assert_eq!(key.minute, hour * 60 + minute);
            assert_eq!(mesh.texture_id, layer.art.image.id());
            assert!(mesh.is_valid());
            assert!(
                mesh.vertices
                    .iter()
                    .all(|v| v.pos.is_finite() && v.uv.is_finite())
            );
            mesh.clone()
        };
        let crop = mist::Crop::default();
        let before = show(23, 59, 1920., crop);
        let same = show(23, 59, 1920., crop);
        let after = show(0, 0, 1920., crop);
        let small = show(0, 0, 640., crop);
        let rotated = show(
            0,
            0,
            640.,
            mist::Crop {
                turns: 1,
                zoom: 2.,
                ..crop
            },
        );
        use std::sync::Arc;
        assert!(Arc::ptr_eq(&before, &same));
        assert!(!Arc::ptr_eq(&before, &after));
        assert!(!Arc::ptr_eq(&after, &small));
        assert!(!Arc::ptr_eq(&small, &rotated));
    }

    #[test]
    fn ignores_stale_lunar_labels_and_keeps_local_dates() {
        let time = SYSTEMTIME {
            wYear: 2026,
            wMonth: 12,
            wDay: 24,
            wDayOfWeek: 4,
            ..Default::default()
        };
        let mut info = LunarDate {
            date: 20261224,
            cycle: 43,
            month: 11,
            day: 16,
            leap: false,
        };
        i18n::select("zh-Hans");
        assert_eq!(caption(&time, Some(&info)), "12月24日周四 · 丙午年冬月十六");
        i18n::select("zh-Hant");
        assert!(caption(&time, Some(&info)).contains("週四"));
        for lang in ["en", "de", "ja", "ru", "es"] {
            i18n::select(lang);
            assert_eq!(caption(&time, Some(&info)), caption(&time, None));
        }
        i18n::select("zh-Hans");
        info.date -= 1;
        assert_eq!(caption(&time, Some(&info)), caption(&time, None));
    }
}

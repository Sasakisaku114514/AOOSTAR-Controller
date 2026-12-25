//! Original procedural lake scene for the always-on clock. Rasterized on scene changes.
use eframe::egui::{Color32, ColorImage};

#[derive(Copy, Clone)]
struct Ink([f32; 3]);
fn ink(hex: u32) -> Ink {
    Ink([
        ((hex >> 16) & 255) as f32,
        ((hex >> 8) & 255) as f32,
        (hex & 255) as f32,
    ])
}
impl Ink {
    fn blend(self, to: Ink, amount: f32) -> Self {
        let t = amount.clamp(0., 1.);
        Self(std::array::from_fn(|i| {
            self.0[i] + t * (to.0[i] - self.0[i])
        }))
    }
    fn pixel(self, grain: f32) -> Color32 {
        let [r, g, b] = self.0.map(|v| (v + grain + 0.5) as u8);
        Color32::from_rgb(r, g, b)
    }
}

fn rand(x: i32, y: i32) -> f32 {
    let mut n = (x as u32).wrapping_mul(0x85ebca6b) ^ (y as u32).wrapping_mul(0xc2b2ae35);
    n = (n ^ (n >> 16)).wrapping_mul(0x7feb352d);
    n = (n ^ (n >> 15)).wrapping_mul(0x846ca68b);
    (n ^ (n >> 16)) as f32 / u32::MAX as f32
}
fn mix(a: f32, b: f32, t: f32) -> f32 {
    a + t * (b - a)
}
fn noise(x: f32, y: f32) -> f32 {
    let (i, j) = (x.floor() as i32, y.floor() as i32);
    let smooth = |t: f32| t * t * (3. - 2. * t);
    let (u, v) = (smooth(x - i as f32), smooth(y - j as f32));
    mix(
        mix(rand(i, j), rand(i + 1, j), u),
        mix(rand(i, j + 1), rand(i + 1, j + 1), u),
        v,
    )
}
fn haze(x: f32, y: f32) -> f32 {
    noise(x, y) * 0.55
        + noise(x * 2.2, y * 2.2) * 0.28
        + noise(x * 5., y * 5.) * 0.12
        + noise(x * 13., y * 13.) * 0.05
}
fn band(stops: &[(f32, u32)], height: f32) -> Ink {
    for pair in stops.windows(2) {
        let [(a, c), (b, d)] = [pair[0], pair[1]];
        if height <= b {
            return ink(c).blend(ink(d), (height - a) / (b - a));
        }
    }
    ink(stops.last().unwrap().1)
}
const LAKE: f32 = 246.;
const SCALE: usize = 3;
const W: usize = 640 * SCALE;
const H: usize = 360 * SCALE;

fn silhouette(x: f32, layer: usize, reverse: bool) -> f32 {
    // Two distant ridges, two alternating foothills and trees on the near shore.
    const RIDGES: [[f32; 13]; 5] = [
        [
            185., 190., 184., 199., 192., 178., 191., 199., 203., 193., 185., 183., 176.,
        ],
        [
            177., 188., 199., 205., 216., 211., 202., 213., 217., 203., 207., 195., 192.,
        ],
        [
            183., 198., 208., 212., 221., 229., 223., 220., 215., 209., 205., 191., 184.,
        ],
        [
            199., 210., 215., 224., 226., 231., 236., 238., 245., 250., 258., 256., 259.,
        ],
        [
            264., 272., 268., 264., 256., 250., 242., 239., 233., 230., 221., 222., 214.,
        ],
    ];
    // Continue the original clock-side composition with independent ridges
    // every 20 points, sharing the final anchor at x = 240.
    const EAST: [[f32; 20]; 5] = [
        [
            165., 152., 167., 173., 184., 175., 160., 155., 129., 145., 132., 151., 162., 176.,
            181., 169., 153., 157., 144., 139.,
        ],
        [
            176., 185., 177., 163., 181., 192., 203., 192., 179., 175., 164., 189., 173., 187.,
            196., 188., 177., 182., 165., 158.,
        ],
        [
            185., 194., 191., 202., 210., 193., 189., 205., 219., 208., 212., 196., 192., 175.,
            170., 164., 177., 190., 178., 174.,
        ],
        [
            253., 248., 236., 231., 223., 213., 209., 215., 218., 224., 238., 242., 230., 219.,
            210., 208., 214., 204., 199., 195.,
        ],
        [
            207., 211., 225., 230., 235., 238., 243., 250., 257., 268., 258., 252., 246., 238.,
            233., 224., 216., 219., 204., 194.,
        ],
    ];
    let height = |k: usize| {
        if k <= 12 {
            RIDGES[layer][if reverse { 12 - k } else { k }]
        } else {
            EAST[layer][k - 13]
        }
    };
    let i = (x / 20.) as usize;
    let base = mix(height(i), height(i + 1), x / 20. - i as f32);
    let seed = layer as f32 * 53. + 2.;
    let mut rough = 0.;
    for (step, amp) in [(9., 6.), (3.2, 3.5), (1.15, 1.9), (0.38, 1.05)] {
        rough += (noise(x / step, seed) - 0.5) * amp;
    }
    base + rough * if layer < 2 { 1. } else { 0.54 }
}

pub fn scheduled(month: u16, hour: u16) -> u8 {
    let season = match month {
        3..=5 => 0,
        6..=8 => 1,
        9..=11 => 2,
        _ => 3,
    };
    let phase = match hour {
        5..=10 => 0,
        11..=17 => 1,
        _ => 2,
    };
    season * 3 + phase
}

// The calendar affects the terrain, water and foliage. The sky follows local time,
// independently of the desktop's accessibility/theme setting.
pub fn render(index: u8) -> ColorImage {
    let season = (index / 3) as usize;
    let phase = index % 3;
    let night = phase == 2;
    let noon = phase == 1;
    let sky_colors = [
        [
            [0x91acce, 0xf3c7cd, 0xffdfbf, 0xffb498, 0xffb293],
            [0x669dd7, 0xb4dbf4, 0xf6eafa, 0xfccfd2, 0xfbd9d1],
            [0x111534, 0x433c73, 0x916998, 0xf5a7ac, 0xe994a9],
        ],
        [
            [0x62b3cb, 0xbce2dc, 0xffe9b9, 0xffbe79, 0xf2c586],
            [0x399ce0, 0x91d7f8, 0xc5edf7, 0xd1f0f1, 0x98d4d7],
            [0x041630, 0x12527c, 0x4b86a3, 0xf4aa88, 0xffbb7d],
        ],
        [
            [0x9cacc5, 0xfcd2a4, 0xffda95, 0xf9945b, 0xf4a05c],
            [0x659fc2, 0xc7dfe7, 0xffdfae, 0xffca84, 0xfdb069],
            [0x1b1932, 0x573c63, 0xbb606c, 0xfd9867, 0xffac62],
        ],
        [
            [0x80a8d3, 0xd7dced, 0xffdecd, 0xf6c1af, 0xd3d8e6],
            [0x6697be, 0xc5e0f0, 0xebf5fa, 0xffffff, 0xabc8de],
            [0x051232, 0x254575, 0x626fa7, 0xf1b4bd, 0xc0cfed],
        ],
    ][season][phase as usize];
    let gradient = [
        (0., sky_colors[0]),
        (112., sky_colors[1]),
        (146., sky_colors[2]),
        (187., sky_colors[3]),
        (246., sky_colors[4]),
    ];
    let ranges = [
        [0xcb98ad, 0x9a83a3, 0x797da0, 0x435878, 0x283a58],
        [0x8db6c4, 0x598e9d, 0x328480, 0x1d6961, 0x124653],
        [0xc7937c, 0xb27153, 0xb9582b, 0x813928, 0x522733],
        [0xb9cfe6, 0x98b6d6, 0x739abe, 0x486c94, 0x243e68],
    ][season];
    let cast = if night {
        0.53
    } else if noon {
        0.
    } else {
        0.12
    };
    let ranges = ranges.map(|v| ink(v).blend(ink(0x071630), cast));
    let (orb_x, orb_y, orb_r) = match phase {
        0 => (76., 166., 10.),
        1 => (189., 148., 13.),
        _ => (166., 155., 9.),
    };
    let ridges: Vec<[f32; 5]> = (0..W)
        .map(|i| {
            let x = i as f32 / SCALE as f32;
            std::array::from_fn(|k| {
                let summit = if k < 2 && season == 3 {
                    (1. - (x - 123.).abs() / 76.).max(0.) * 26.
                } else {
                    0.
                };
                silhouette(x, k, k < 3 && !season.is_multiple_of(2)) - summit
            })
        })
        .collect();
    // Precompute the near bank and evergreen silhouettes at native panel width.
    let bank: Vec<f32> = (0..W)
        .map(|i| {
            let x = i as f32 / SCALE as f32;
            let shore = 319. - 0.23 * x.min(240.)
                + 53. * ((x - 240.).max(0.) / 135.).sin()
                + 11. * (x / 58.).sin()
                + haze(x / 7., 43.) * 8.;
            let mut edge = shore;
            for cell in (x / 3.) as i32 - 2..=(x / 3.) as i32 + 2 {
                let dx = (x - (cell as f32 + rand(cell, 21)) * 3.).abs();
                let height =
                    (4. + rand(cell, 5).powi(3) * 18.) * (0.3 + 0.7 * (x / 218.).min(1.1).powi(2));
                edge = edge.min(shore - height + dx * 6. + rand(i as i32, cell) * dx * 4.);
            }
            edge
        })
        .collect();
    let mut pixels = Vec::with_capacity(W * H);
    let near = ink([0x172639, 0x0e363c, 0x341e29, 0x152d4c][season]).blend(ink(0x061022), cast);
    let frost = ink(0xf5fcff).blend(ink(0x6786c2), cast);
    let sun = if night { ink(0xfff3d3) } else { ink(0xfffadd) };
    let light = ink(if noon { 0xe6f9ff } else { 0xffc59a });
    for j in 0..H {
        let y = j as f32 / SCALE as f32;
        let sky = band(&gradient, y);
        for i in 0..W {
            let x = i as f32 / SCALE as f32;
            let grain = rand(i as i32, j as i32) - 0.5;
            let dx = x - orb_x;
            let mut color;
            if y < LAKE {
                let distance = dx.hypot(y - orb_y);
                let glow = 1. / (1. + distance * distance * 0.0011);
                let cloud = (haze(
                    x * 0.017 + 5.,
                    y * if noon { 0.049 } else { 0.16 } + x * 0.029,
                ) - 0.46)
                    .max(0.);
                let cover = if noon {
                    (cloud * 2.7).min(0.9)
                } else {
                    cloud * ((y - 120.) / 24.).clamp(0., 1.) * 0.36
                };
                color = sky.blend(if noon { ink(0xffffff) } else { light }, cover);
                color = color.blend(
                    sun,
                    glow * if night {
                        0.36 * ((y - 115.) / 37.).clamp(0., 1.)
                    } else {
                        0.79
                    },
                );
                if night && y < 142. && rand(i as i32 + 19, j as i32) > 0.99918 {
                    color = color.blend(
                        ink(0xf3f5fe),
                        rand(j as i32, i as i32) * 0.8 * (1. - y / 155.),
                    );
                }
                color = color.blend(sun, 0.5 + (orb_r - distance) * 2.2);
                for (layer, &top) in ridges[i].iter().enumerate() {
                    if y + 0.5 < top {
                        continue;
                    }
                    let mut shade = ranges[layer];
                    let d = y - top;
                    if season == 3 && layer < 3 {
                        let pattern = haze(x * 0.095 + y * 0.04, y * 0.085);
                        let extent = if layer < 2 {
                            (194. - top).clamp(4., 37.)
                        } else {
                            7.
                        };
                        shade = shade.blend(frost, (extent * (0.25 + pattern) - d) * 0.58);
                    } else if layer >= 2 && season != 3 {
                        let leaves = ink([0xf69dbb, 0x70ba61, 0xffac38][season]);
                        let clusters = (haze(x * 0.07, y * 0.11) - 0.51).max(0.);
                        shade = shade.blend(
                            leaves,
                            clusters * (1. - cast) * (1. - d / 21.).max(0.) * 2.2,
                        );
                    }
                    let mist = if layer < 3 {
                        (d / 37.).clamp(0., 1.) * 0.30 + glow * 0.72
                    } else {
                        0.
                    };
                    color = color.blend(shade.blend(light, mist), 0.5 + (y - top) * 1.65);
                }
            } else {
                let depth = (y - LAKE) / (360. - LAKE);
                let ripple = noise(x / (2.3 + 8. * depth), y * 2.5);
                let k = (x + (ripple - 0.5) * (4. + depth * 18.))
                    .clamp(0., (W - 1) as f32 / SCALE as f32);
                let reflected =
                    LAKE - (y - LAKE) * 1.1 + (noise(k / 6., y * 2.) - 0.5) * (5. + 30. * depth);
                let hills = ridges[(k * SCALE as f32) as usize];
                let mut water = ink([0x9cb3cd, 0x53bbcc, 0xd69774, 0xb8d4ea][season])
                    .blend(ink(0x203751), cast);
                for (layer, &top) in hills.iter().enumerate() {
                    let coverage = (0.5 + (reflected - top) * 0.55).clamp(0., 1.);
                    water =
                        water.blend(ranges[layer], coverage * if layer < 3 { 0.5 } else { 0.86 });
                }
                let glint = dx / (5. + depth * 24.);
                let streak = (1. / (1. + glint * glint))
                    * (0.16 + 1.6 * ripple * ripple)
                    * (1. - depth * 1.4).max(0.);
                color = water.blend(light, streak).blend(near, depth * 1.23);
                let coast = (0.5 + (y - bank[i] - grain * 0.3) * 1.45).clamp(0., 1.);
                if coast > 0. {
                    let mut trees = near;
                    if season == 3 {
                        trees = trees.blend(
                            frost,
                            ((8. - (y - bank[i])) * 0.12).max(0.) * (0.7 + grain * 0.45),
                        );
                    }
                    color = color.blend(trees, coast);
                }
            }
            if season == 3 && y > 137. && y < 310. && rand(i as i32 + 11, j as i32 + 92) > 0.9985 {
                color = color.blend(frost, 0.73);
            }
            pixels.push(color.pixel(grain * 4.));
        }
    }
    if season == 0 || season == 2 {
        bough(&mut pixels, season == 0, cast);
    }
    ColorImage {
        size: [W, H],
        pixels,
    }
}

// A flowering branch over the lake in spring, and warm maple leaves in autumn.
fn bough(pixels: &mut [Color32], spring: bool, cast: f32) {
    let mut dot = |x: f32, y: f32, r: f32, col: Ink| {
        let r = r * SCALE as f32;
        let cx = x * SCALE as f32;
        let cy = y * SCALE as f32;
        for j in (cy - r - 1.).max(0.) as usize..((cy + r + 1.) as usize).min(H) {
            for i in (cx - r - 1.).max(0.) as usize..((cx + r + 1.) as usize).min(W) {
                let a = (r + 0.5 - (i as f32 - cx).hypot(j as f32 - cy)).clamp(0., 1.);
                let p = &mut pixels[j * W + i];
                *p = Ink([p.r() as f32, p.g() as f32, p.b() as f32])
                    .blend(col, a)
                    .pixel(0.);
            }
        }
    };
    let bark = ink(0x2d2032).blend(ink(0x111727), cast);
    for branch in 0..7 {
        let x0 = [0., 0., 13., 31., 50., 0., 15.][branch];
        let y0 = [290., 270., 277., 266., 261., 294., 284.][branch];
        let x1 = [88., 54., 44., 71., 106., 32., 64.][branch];
        let y1 = [242., 231., 216., 229., 264., 250., 274.][branch];
        let point = |t: f32| {
            (
                mix(x0, x1, t),
                mix(y0, y1, t) - 4. * (t * std::f32::consts::PI).sin() + 1.5 * (t * 14.).sin(),
            )
        };
        for step in 0..340 {
            let f = step as f32 / 340.;
            let (x, y) = point(f);
            dot(
                x,
                y,
                0.18 + (1. - f) * if branch == 0 { 3.3 } else { 1.35 },
                bark,
            );
        }
        for group in 0..12 {
            let key = branch as i32 * 71 + group;
            let (x, y) = point(rand(key, 57) * 0.67 + 0.33);
            for n in 0..18 {
                let x = x + (rand(key, n * 3) - 0.5) * 14.;
                let y = y + (rand(key, n * 3 + 1) - 0.5) * 13.;
                let factor = rand(key, n * 3 + 2);
                let col = if spring {
                    ink(0xb14270).blend(ink(0xffe0e6), factor)
                } else {
                    ink(0x982118).blend(ink(0xffb63a), factor)
                };
                let col = col.blend(bark, cast * 0.72);
                let size = rand(key + 71, n) * 1.45 + 0.8;
                let turn = rand(key + 176, n) * 5.;
                for k in 0..5 {
                    let angle = turn + k as f32 * std::f32::consts::TAU / 5.;
                    let (s, c) = angle.sin_cos();
                    if spring {
                        dot(x + c * size * 0.57, y + s * size * 0.57, size * 0.5, col);
                    } else {
                        for i in 1..=5 {
                            let v = i as f32 / 5.;
                            dot(
                                x + c * size * v,
                                y + s * size * v,
                                size * (0.45 - 0.33 * v),
                                col,
                            );
                        }
                    }
                }
                if spring {
                    dot(x, y, size * 0.21, ink(0xf5ae6e));
                }
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn calendar_covers_every_month_and_hour() {
        for (m, season) in [3u8, 3, 0, 0, 0, 1, 1, 1, 2, 2, 2, 3]
            .into_iter()
            .enumerate()
        {
            for h in 0..24 {
                let period = if (5..11).contains(&h) {
                    0
                } else if (11..18).contains(&h) {
                    1
                } else {
                    2
                };
                assert_eq!(scheduled(m as u16 + 1, h), season * 3 + period);
            }
        }
        assert_eq!(scheduled(12, 23), scheduled(1, 0));
    }

    #[test]
    fn all_twelve_backgrounds_are_distinct_and_full_size() {
        use std::{
            collections::HashSet,
            hash::{DefaultHasher, Hasher},
        };
        let mut seen = HashSet::new();
        let mut grid = image::RgbImage::new(4 * 644 + 4, 3 * 364 + 4);
        for index in 0..12 {
            let scene = render(index);
            assert_eq!(scene.size, [1920, 1080]);
            assert_eq!(scene.pixels.len(), 1920 * 1080);
            let mut digest = DefaultHasher::new();
            let (col, row) = ((index / 3) as u32, (index % 3) as u32);
            for y in 0..360 {
                for x in 0..640 {
                    let mut rgb = [0u16; 3];
                    for j in y * 3..y * 3 + 3 {
                        for i in x * 3..x * 3 + 3 {
                            let c = scene.pixels[j * 1920 + i];
                            assert_eq!(c.a(), 255);
                            for (ch, n) in rgb.iter_mut().zip(c.to_array()) {
                                *ch += n as u16
                            }
                        }
                    }
                    let pixel = rgb.map(|c| (c / 9) as u8);
                    digest.write(&pixel);
                    grid.put_pixel(
                        4 + col * 644 + x as u32,
                        4 + row * 364 + y as u32,
                        image::Rgb(pixel),
                    );
                }
            }
            assert!(seen.insert(digest.finish()));
        }
        if let Some(dest) = std::env::var_os("AOOSTAR_TEST_SCENE_GRID") {
            grid.save(dest).unwrap();
        }
    }
}

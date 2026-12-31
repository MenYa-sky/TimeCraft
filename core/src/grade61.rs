//! Spatially adaptive enhancement for dim point sources and soft structures.
use super::{luma, smoothstep, Controls, Features, Layer, Neighborhood, NEAR};

// Adjacent taps around the outer ring. Differencing reduces the contribution
// of broad sky gradients and samples both sensor parities.
const OUTER_PAIRS: [[(isize, isize); 2]; 8] = [
    [(-2, -2), (-1, -2)], [(0, -2), (1, -2)],
    [(2, -2), (2, -1)], [(2, 0), (2, 1)],
    [(2, 2), (1, 2)], [(0, 2), (-1, 2)],
    [(-2, 2), (-2, 1)], [(-2, 0), (-2, -1)],
];

const NEAR_WEIGHT: f32 = 6.8;

#[derive(Clone, Copy)]
struct Tap {
    rgb: [f32; 3],
    offset: f32,
    weight: f32,
}

impl Neighborhood<'_> {
    pub(in super::super) fn sample_stellar(
        &self, layer: Layer, x: usize, y: usize, source: [f32; 3],
    ) -> Option<Features> {
        if !source.iter().all(|v| v.is_finite()) {
            return None;
        }
        let center = luma(source);
        let perceptual = 0.026 * (center.max(0.) + 0.0035).sqrt();
        let visit = |dx: isize, dy: isize, kernel: f32| {
            let xx = x.checked_add_signed(dx).filter(|&i| i < self.dims[0])?;
            let yy = y.checked_add_signed(dy).filter(|&i| i < self.dims[1])?;
            let alpha = match layer {
                Layer::Global => 1.,
                Layer::Sky => (self.sky)(xx, yy),
                Layer::Ground => 1. - (self.sky)(xx, yy),
            };
            if alpha <= 0. {
                return None;
            }
            let rgb = (self.source)(yy * self.dims[0] + xx);
            rgb.iter().all(|v| v.is_finite()).then(|| Tap {
                rgb, offset: luma(rgb) - center, weight: kernel * alpha,
            })
        };

        let index = |dx: isize, dy: isize| ((dy + 2) * 5 + dx + 2) as usize;
        let mut grid = [f32::NAN; 25];
        grid[index(0, 0)] = 0.;
        let mut surround = 0.;
        let mut surround_weight = 0.;
        let mut variation = 0.;
        let mut variation_weight = 0.;
        for pair in OUTER_PAIRS {
            let taps = pair.map(|(dx, dy)| visit(dx, dy, 1.).map(|mut tap| {
                grid[index(dx, dy)] = tap.offset;
                tap.weight *= 1. - smoothstep((tap.offset.abs() / perceptual - 2.) / 4.);
                surround += tap.offset * tap.weight;
                surround_weight += tap.weight;
                tap
            }));
            if let [Some(a), Some(b)] = taps {
                let weight = a.weight.min(b.weight);
                variation += weight * (a.offset - b.offset).abs().min(2. * perceptual);
                variation_weight += weight;
            }
        }
        let background = surround / surround_weight.max(1e-6);
        let sigma = (0.85 * (variation + 0.28 * perceptual)
            / (variation_weight + 1.)).max(0.29 * perceptual);
        let peak = -background / sigma;
        let direction = peak.signum();
        let close = NEAR.map(|(dx, dy, kernel)| {
            let tap = visit(dx, dy, kernel)?;
            grid[index(dx, dy)] = tap.offset;
            Some(tap)
        });

        let mut core = 0.;
        let mut core_weight = 0.;
        let mut light = 0.;
        let mut chroma = [0.; 3];
        for ((dx, dy, _), tap) in NEAR.into_iter().zip(close) {
            let Some(tap) = tap else { continue };
            core += tap.offset.clamp(-6. * perceptual, 6. * perceptual) * tap.weight;
            core_weight += tap.weight;

            // Equal and opposite exchanges keep faint aperture flux stable as
            // stars move across the pixel grid. The range and parallel gradient
            // tests use the same evidence from either end of the pair.
            let pair_scale = 0.026 * ((center + 0.5 * tap.offset).max(0.) + 0.0035).sqrt();
            let relative = tap.offset.abs() / pair_scale;
            let gradient = |px, py| {
                let delta = grid[index(dx + px, dy + py)] - grid[index(px, py)];
                if delta.is_finite() { delta } else { 0. }
            };
            let parallel = (gradient(-dy, dx) + gradient(dy, -dx))
                * (0.5 * tap.offset.signum() / pair_scale);
            let structured = smoothstep((relative - 0.20) / 0.70)
                * smoothstep((parallel - 0.08) / 0.37);
            let range = 1. - smoothstep((relative - 0.72) / 1.55);
            light += tap.offset * tap.weight * range * (1. - 0.90 * structured);

            let diff: [f32; 3] = std::array::from_fn(|i| tap.rgb[i] - source[i] - tap.offset);
            let chroma_edge = diff.into_iter().map(f32::abs).fold(0., f32::max) / pair_scale;
            let color_range = 1. - smoothstep((relative - 1.18) / 2.6);
            let weight = tap.weight * color_range * (1. - 0.72 * structured)
                * (1. - smoothstep((chroma_edge - 1.65) / 3.6));
            for (sum, delta) in chroma.iter_mut().zip(diff) {
                *sum += delta * weight;
            }
        }

        // Require a surrounding footprint for low-contrast points and ridges.
        // Opposite taps respond to centered stars. The core mean also supports
        // stars whose centroids fall between pixels.
        let pair_support = close.chunks_exact(2).filter_map(|pair| {
            let [Some(a), Some(b)] = pair else { return None };
            Some(((a.offset - background) * direction).min((b.offset - background) * direction)
                * a.weight.min(b.weight) / sigma)
        }).fold(0., f32::max);
        let core_support = (core / core_weight.max(1e-6) - background) * direction / sigma;
        let coverage = smoothstep((surround_weight - 2.) / 4.);
        let footprint = 0.75 * core_support + 0.25 * pair_support;
        let structured = smoothstep((peak.abs() - 0.75) / 1.65)
            * smoothstep((footprint - 0.25) / 0.90);
        let isolated_peak = smoothstep((peak - 3.8) / 1.8);
        let signal = coverage * structured.max(isolated_peak);
        Some(Features {
            center, near: center + light / NEAR_WEIGHT, wide: center + background,
            limit: sigma, signal, chroma_delta: chroma.map(|v| v / NEAR_WEIGHT),
        })
    }
}

impl Controls {
    pub(super) fn apply_stellar(&self, rgb: [f32; 3], s: Features, weight: f32,
        remaining: &mut [f32; 2],
    ) -> [f32; 3] {
        let scale = ((luma(rgb).max(0.) + s.limit) / (s.center.max(0.) + s.limit)).min(16.);
        let dark = 1. - 0.65 * smoothstep((s.center - 0.055) / 0.42);
        let near = s.center - s.near;
        let texture = s.near - s.wide;
        let denoise = self.luminance * dark;
        let contrast = (s.center - s.wide).abs().min(7. * s.limit);
        let sharp_gate = smoothstep((s.signal - 0.30) / 0.65)
            * smoothstep((near.abs() / s.limit - 0.65) / 1.7);
        // Softening should avoid compact peaks and dust lanes. Only positive
        // texture is allowed to preferentially target resolved structures.
        let texture_gate = if self.texture < 0. {
            let point = smoothstep(((s.center - s.wide) / s.limit - 1.) / 1.4);
            (1. - s.signal).powi(2) * (1. - 0.94 * point)
        } else {
            smoothstep((s.signal - 0.20) / 0.70)
        } * smoothstep((texture.abs() / s.limit - 0.40) / 1.5);
        let sharp = 0.54 * self.sharpen * sharp_gate * (1. - 0.45 * denoise)
            * near.clamp(-0.42 * contrast, 0.42 * contrast);
        let structure = 0.39 * self.texture * texture_gate * texture.clamp(-contrast, contrast);
        let light = -0.98 * remaining[0] * denoise * near + sharp + structure;
        let chroma = 0.96 * remaining[1] * self.color;
        remaining[0] *= 1. - weight * self.luminance;
        remaining[1] *= 1. - weight * self.color;
        let adjusted = std::array::from_fn(|i| rgb[i] + scale * (light + chroma * s.chroma_delta[i]));

        // Compress opposing chroma toward the adjusted luminance if it would
        // drive a developed nonnegative channel below black. Keep signed input
        // values valid for earlier grading stages that can produce them.
        let floor = rgb.into_iter().fold(0., f32::min);
        let min = adjusted.into_iter().fold(f32::INFINITY, f32::min);
        if min < floor {
            let y = luma(adjusted).max(floor);
            let chroma = (y - floor) / (y - min);
            adjusted.map(|v| (y + (v - y) * chroma).max(floor))
        } else {
            adjusted
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    const WIDTH: usize = 144;
    const HEIGHT: usize = 104;
    const LEVEL: f32 = 0.017;
    const STARS: [(f32, f32, f32, f32); 12] = [
        (12.40, 12.16, 0.58, 0.0044), (37.16, 12.70, 0.68, 0.0054),
        (62.77, 12.25, 0.80, 0.0043), (88.20, 13.51, 0.95, 0.0036),
        (113.01, 14.02, 1.16, 0.0036), (133.50, 13.50, 1.42, 0.0042),
        (12.76, 34.65, 1.28, 0.0042), (38.51, 36.45, 1.11, 0.0056),
        (62.40, 36.20, 0.96, 0.0063), (87.32, 33.62, 0.81, 0.0042),
        (112.31, 34.21, 0.67, 0.0060), (131.57, 35.23, 0.59, 0.0056),
    ];

    fn noise(i: usize, seed: u32) -> f32 {
        // Deterministic near-Gaussian noise without a dependency or shared state.
        (0..6).map(|n| {
            let mut bits = (i as u32).wrapping_mul(0x9e37_79b9)
                ^ seed.wrapping_mul(0xc2b2_ae35) ^ (n + 1_u32).wrapping_mul(0x85eb_ca6b);
            bits ^= bits >> 16;
            bits = bits.wrapping_mul(0x7feb_352d);
            bits ^= bits >> 15;
            bits = bits.wrapping_mul(0x846c_a68b);
            bits ^= bits >> 16;
            (bits >> 8) as f32 / 16_777_216. - 0.5
        }).sum::<f32>() * std::f32::consts::SQRT_2
    }

    fn scene(feat: impl Fn(usize, usize) -> f32, frame: u32) -> Vec<[f32; 3]> {
        (0..WIDTH * HEIGHT).map(|i| {
            let variation = 0.00115 * noise(i, 4 * frame);
            let color = [
                noise(i, 4 * frame + 1),
                noise(i, 4 * frame + 2),
                noise(i, 4 * frame + 3),
            ];
            let mean_color = luma(color);
            let feature = feat(i % WIDTH, i / WIDTH);
            let levels = [1.14, 1., 0.72];
            std::array::from_fn(|c| LEVEL + variation + 0.00135 * (color[c] - mean_color) + feature * levels[c])
        }).collect()
    }

    fn render(input: &[[f32; 3]], sliders: [f32; 4]) -> Vec<[f32; 3]> {
        let [texture, sharpen, luminance, color] = sliders;
        let controls = Controls::decode(&[0., 0., texture, sharpen, luminance, color]).unwrap().unwrap();
        let source = |i| input[i];
        let field = Neighborhood::new(WIDTH, HEIGHT, &source, &|_, _| 1.);
        input.iter().copied().enumerate().map(|(i, rgb)| {
            let x = i % WIDTH;
            let y = i / WIDTH;
            let sample = if controls.stellar() {
                field.sample_stellar(Layer::Sky, x, y, rgb)
            } else {
                field.sample(Layer::Sky, x, y, rgb)
            };
            controls.apply(rgb, sample)
        }).collect()
    }

    fn point(x: f32, y: f32, star: (f32, f32, f32, f32)) -> f32 {
        let (cx, cy, width, amp) = star;
        amp * (-((x - cx).powi(2) + (y - cy).powi(2)) / (2. * width * width)).exp()
    }

    fn aperture(
        star: (f32, f32, f32, f32), image: &[[f32; 3]], background: &[[f32; 3]],
    ) -> (f32, f32) {
        let (cx, cy, width, _) = star;
        let radius = 3. * width + 0.75;
        let mut area = (0., 0.);
        for y in (cy - radius).floor() as usize..=(cy + radius).ceil() as usize {
            for x in (cx - radius).floor() as usize..=(cx + radius).ceil() as usize {
                if (x as f32 - cx).hypot(y as f32 - cy) <= radius {
                    let i = y * WIDTH + x;
                    let a = image[i];
                    let b = background[i];
                    area.0 += luma(a) - luma(b);
                    area.1 += (a[0] - a[2]) - (b[0] - b[2]);
                }
            }
        }
        area
    }

    fn noise_p95(pixels: &[[f32; 3]]) -> (f32, f32) {
        let read = |channel: fn([f32; 3]) -> f32| {
            let mut errors: Vec<_> = pixels[55 * WIDTH..99 * WIDTH].iter()
                .map(|&rgb| channel(rgb).abs()).collect();
            errors.sort_unstable_by(f32::total_cmp);
            errors[errors.len() * 95 / 100]
        };
        (read(|rgb| luma(rgb) - LEVEL), read(|[b, _, r]| b - r))
    }

    #[test]
    fn negative_texture_protects_faint_peaks_and_positive_texture_keeps_energy() {
        let blank = vec![[0.017; 3]; WIDTH * HEIGHT];
        for amp in [0.0044, 0.006, 0.014] {
            let star = (36., 39., 1.1, amp);
            let input:Vec<_> = (0..WIDTH*HEIGHT).map(|i| {
                [0.017 + point((i % WIDTH) as f32, (i / WIDTH) as f32, star); 3]
            }).collect();
            for t in [-1., 1.] {
                let result = render(&input, [t, 0., 2., 0.]);
                let peak = (luma(result[39*WIDTH+36]) - 0.017) / amp;
                let flux = aperture(star, &result, &blank).0 / aperture(star, &input, &blank).0;
                assert!(peak >= 0.94 && peak <= 1.4 && flux >= 0.91 && flux <= 1.4,
                    "texture {t}, amplitude {amp}, peak {peak}, flux {flux}");
            }
        }
    }

    #[test]
    fn dark_noise_and_subpixel_stars_are_measured_on_matched_fields() {
        let frame = 1;
        let blank = scene(|_, _| 0., frame);
        let stars = scene(|x, y| STARS.iter().map(|&star| point(x as f32, y as f32, star)).sum(), frame);
        let before = noise_p95(&blank);
        for (label, sliders) in [
            ("legacy", [0., 0., 0.75, 0.80]),
            ("stellar", [0., 0., 2.75, 0.80]),
        ] {
            let clean_blank = render(&blank, sliders);
            let clean_stars = render(&stars, sliders);
            let after = noise_p95(&clean_blank);
            let ratios: Vec<_> = STARS.into_iter().map(|star| {
                let original = aperture(star, &stars, &blank);
                let adjusted = aperture(star, &clean_stars, &clean_blank);
                (adjusted.0 / original.0, adjusted.1 / original.1)
            }).collect();
            let min_luma = ratios.iter().map(|p| p.0).fold(f32::INFINITY, f32::min);
            let min_color = ratios.iter().map(|p| p.1).fold(f32::INFINITY, f32::min);
            let mut peak_ratios = STARS.map(|(cx, cy, _, _)| {
                let i = cy.round() as usize * WIDTH + cx.round() as usize;
                let input_peak = luma(stars[i]) - luma(blank[i]);
                let output_peak = luma(clean_stars[i]) - luma(clean_blank[i]);
                output_peak / input_peak
            });
            peak_ratios.sort_unstable_by(f32::total_cmp);
            let median_peak = 0.5 * (peak_ratios[5] + peak_ratios[6]);
            let peak_visibility = median_peak * before.0 / after.0;
            println!("{label} P95 luma/chroma {before:?} -> {after:?}, min aperture flux {min_luma:.4}/{min_color:.4}, median peak {median_peak:.4}, median peak/P95 gain {peak_visibility:.4}");
            if label == "stellar" {
                assert!(after.0 < 0.50 * before.0 && after.1 < 0.42 * before.1);
                assert!(ratios.iter().all(|&(y, c)| {
                    (0.96..=1.04).contains(&y) && (0.95..=1.05).contains(&c)
                }));
                assert!(peak_visibility > 1.35);
            }
        }
    }

    #[test]
    fn curved_galaxy_ridges_and_dust_hold_their_low_contrast() {
        let features = |x: usize, y: usize| {
            let distance = y as f32 - 49. - 7. * (x as f32 / 25.).sin();
            let ridge = 0.0028 * (-(distance / 2.8).powi(2)).exp()
                + 0.0016 * (-((distance - 7.) / 5.8).powi(2)).exp();
            let dust = -0.0022 * (-((distance + 6.) / 3.6).powi(2)).exp();
            [ridge, dust]
        };
        let frame = 7;
        let blank = scene(|_, _| 0., frame);
        let structure = scene(|x, y| features(x, y).into_iter().sum(), frame);
        let sliders = [0., 0., 3., 1.];
        let out_blank = render(&blank, sliders);
        let out_structure = render(&structure, sliders);
        let mut contrast = [[0.; 2]; 2];
        for y in 12..HEIGHT - 12 {
            for x in 12..WIDTH - 12 {
                let i = y * WIDTH + x;
                let original = luma(structure[i]) - luma(blank[i]);
                let adjusted = luma(out_structure[i]) - luma(out_blank[i]);
                for (data, target) in contrast.iter_mut().zip(features(x, y)) {
                    data[0] += original * target;
                    data[1] += adjusted * target;
                }
            }
        }
        let ratios = contrast.map(|[original, adjusted]| adjusted / original);
        println!("galaxy luminous ridge / dust contrast: {ratios:?}");
        assert!(ratios.into_iter().all(|ratio| (0.88..=1.12).contains(&ratio)));
    }

    #[test]
    fn sharpening_adds_point_contrast_without_noise_or_boundary_halos() {
        let star = (68.24, 46.15, 1.18, 0.0059);
        let frame = 12;
        let blank = scene(|_, _| 0., frame);
        let image = scene(|x, y| point(x as f32, y as f32, star), frame);
        let soft = [0., 0., 2.7, 0.8];
        let sharpen = [0., 1., 2.7, 0.8];
        let texture = [1., 0., 2.7, 0.8];
        let response = |sliders| {
            let sky = render(&blank, sliders);
            let clean = render(&image, sliders);
            let center = 46 * WIDTH + 68;
            (luma(clean[center]) - luma(sky[center]), noise_p95(&sky).0)
        };
        let (soft_peak, soft_noise) = response(soft);
        let (sharp_peak, sharp_noise) = response(sharpen);
        let (texture_peak, _) = response(texture);
        println!("dark point peak neutral/sharpen/texture {soft_peak:.7}/{sharp_peak:.7}/{texture_peak:.7}, luma P95 {soft_noise:.7} -> {sharp_noise:.7}");
        assert!(sharp_peak > 1.025 * soft_peak && sharp_peak < 1.28 * soft_peak);
        assert!((texture_peak - sharp_peak).abs() > 0.00002);
        assert!(sharp_noise < 1.07 * soft_noise);

        let input = |i: usize| if i % 16 < 8 { [0.013, 0.019, 0.023] } else { [0.1, 0.4, 0.7] };
        let field = Neighborhood::new(16, 16, &input, &|x, _| if x < 8 { 1. } else { 0. });
        let controls = Controls::decode(&[0., 0., 1., 1., 3., 1.]).unwrap().unwrap();
        let sky = input(7);
        assert_eq!(controls.apply(sky, field.sample_stellar(Layer::Sky, 7, 7, sky)), sky);
        let ground = input(8);
        assert_eq!(controls.apply(ground, field.sample_stellar(Layer::Ground, 8, 7, ground)), ground);
        // The high-contrast edge must also remain clean in a global adjustment.
        for (x, rgb) in [(7, sky), (8, ground)] {
            let actual = controls.apply(rgb, field.sample_stellar(Layer::Global, x, 7, rgb));
            assert!(actual.into_iter().zip(rgb).all(|(a, b)| (a - b).abs() < 1e-7));
        }
    }

    #[test]
    fn consecutive_noisy_frames_keep_faint_star_apertures_stable() {
        let mut ratios = Vec::new();
        let sliders = [0.1, 0.25, 2.75, 0.8];
        for frame in 0..6 {
            let offset = 0.17 * frame as f32;
            let stars = STARS.map(|(cx, cy, width, amp)| (cx + offset, cy - 0.5 * offset, width, amp));
            let blank = scene(|_, _| 0., frame);
            let input = scene(|x, y| stars.into_iter().map(|star| point(x as f32, y as f32, star)).sum(), frame);
            let clean_blank = render(&blank, sliders);
            let clean_stars = render(&input, sliders);
            let measured: Vec<_> = stars.into_iter().map(|star| {
                aperture(star, &clean_stars, &clean_blank).0 / aperture(star, &input, &blank).0
            }).collect();
            ratios.push(measured);
        }
        let peak_step = ratios.windows(2).flat_map(|adjacent| {
            adjacent[0].iter().zip(&adjacent[1]).map(|(a, b)| (a - b).abs())
        }).fold(0., f32::max);
        let means: Vec<_> = ratios.iter().map(|row| row.iter().sum::<f32>() / row.len() as f32).collect();
        let mean_step = means.windows(2).map(|pair| (pair[0] - pair[1]).abs()).fold(0., f32::max);
        println!("stellar adjacent aperture flux max step {peak_step:.4}, max ensemble mean step {mean_step:.4} ({means:?})");
        assert!(peak_step < 0.08 && mean_step < 0.015);
    }

    #[test]
    fn stellar_near_black_is_finite_and_preserves_an_exact_black_field() {
        let controls = Controls::decode(&[0., 0., 1., 1., 3., 1.]).unwrap().unwrap();
        let black = Neighborhood::new(1, 1, &|_| [0.; 3], &|_, _| 1.);
        let features = black.sample_stellar(Layer::Sky, 0, 0, [0.; 3]);
        assert_eq!(controls.apply([0.; 3], features), [0.; 3]);
        let input = |i| match i % 5 {
            0 => [0., 0.0001, 0.00002],
            1 => [0.00005, 0.00012, 0.],
            2 => [0., 0., 0.00045],
            3 => [0., 0., 0.],
            _ => [0.00027, 0.00001, 0.00008],
        };
        let field = Neighborhood::new(16, 16, &input, &|_, _| 1.);
        for x in 0..16 {
            let rgb = input(x + 7 * 16);
            let output = controls.apply(rgb, field.sample_stellar(Layer::Sky, x, 7, rgb));
            assert!(output.into_iter().all(|v| (0. ..0.0005).contains(&v)), "{output:?}");
        }
    }
}

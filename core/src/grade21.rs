//! V21 tone and color controls and a bounded, parent-weighted luma field.
use super::{display_to_linear, linear_to_display, luma, smoothstep, Layer};

pub(super) const EXTRA: usize = 16;

pub(super) struct Controls {
    tone: [f32; 4],
    vibrance: f32,
    pub(super) clarity: f32,
    dehaze: f32,
    tint: [[f32; 3]; 3],
    light: [f32; 3],
}

impl Controls {
    pub(super) fn decode(v: &[f32]) -> Option<Option<Self>> {
        if v[..7].iter().any(|p| !(-1. ..=1.).contains(p))
            || v[7..].chunks_exact(3).any(|p| {
                !(0. ..=360.).contains(&p[0]) || !(0. ..=1.).contains(&p[1])
                    || !(-1. ..=1.).contains(&p[2])
            })
        {
            return None;
        }
        if v[..7].iter().all(|&p| p == 0.)
            && v[7..].chunks_exact(3).all(|p| p[1] == 0. && p[2] == 0.)
        {
            return Some(None);
        }
        let tint = std::array::from_fn(|i| {
            let p = &v[7 + i * 3..][..3];
            let hue = p[0].rem_euclid(360.) / 60.;
            let k = 1. - (hue % 2. - 1.).abs();
            let bgr = match hue as u8 {
                0 => [0., k, 1.],
                1 => [0., 1., k],
                2 => [k, 1., 0.],
                3 => [1., k, 0.],
                4 => [1., 0., k],
                _ => [k, 0., 1.],
            };
            let y = luma(bgr);
            bgr.map(|c| p[1] * (c - y))
        });
        Some(Some(Self {
            tone: v[..4].try_into().expect("four tone controls"),
            vibrance: v[4],
            clarity: v[5],
            dehaze: v[6],
            tint,
            light: [v[9], v[12], v[15]],
        }))
    }

    pub(super) fn apply(&self, mut rgb: [f32; 3], detail: f32) -> [f32; 3] {
        let y = luma(rgb);
        if !y.is_finite() {
            return rgb;
        }
        let t = linear_to_display(y);
        let low = 1. - smoothstep((t - 0.08) / 0.57);
        let high = smoothstep((t - 0.38) / 0.55);
        let white = smoothstep((t - 0.62) / 0.38);
        let black = 1. - smoothstep(t / 0.36);
        let zones = [1. - smoothstep(t / 0.62),
            smoothstep(t / 0.5) * (1. - smoothstep((t - 0.5) / 0.5)),
            smoothstep((t - 0.38) / 0.62)];
        let [highlights, shadows, whites, blacks] = self.tone;
        let grade_light = (0..3).map(|i| self.light[i] * zones[i]).sum::<f32>();
        let lift = highlights * high * 0.43 + shadows * low * 0.30
            + whites * white * 0.65 + blacks * black * 0.51 + grade_light * 0.36;
        // An atmospheric veil raises dark values and compresses color differences.
        // Keep the reference fixed for every frame and taper the positive adjustment
        // around pure black to avoid driving the low end abruptly below zero.
        let haze = self.dehaze * (1. - t) * 0.22;
        let tone_delta = lift * if lift >= 0. { 1. - t } else { t };
        let haze_delta = if haze > 0. { -haze * smoothstep(t / 0.42) } else { -haze };
        let next = (t + tone_delta + haze_delta + self.clarity * detail).clamp(0., 1.);
        if next != t {
            let adjusted = display_to_linear(next) + (y - y.clamp(0., 1.));
            if adjusted < y && y > 0. {
                rgb = rgb.map(|c| c * (adjusted / y));
            } else {
                rgb = rgb.map(|c| c + (adjusted - y));
            }
        }
        if self.vibrance != 0. || self.dehaze != 0. {
            let max = rgb[0].max(rgb[1]).max(rgb[2]);
            let min = rgb[0].min(rgb[1]).min(rgb[2]);
            let chroma = ((max - min) / (max.max(0.) + 0.04)).clamp(0., 1.);
            let emphasis = if self.vibrance >= 0. { 1. - chroma } else { 0.4 + 0.6 * chroma };
            let saturation = 1. + 0.85 * self.vibrance * emphasis + 0.85 * haze;
            let gray = luma(rgb);
            rgb = rgb.map(|c| gray + saturation * (c - gray));
        }
        if self.tint != [[0.; 3]; 3] {
            let span = 0.6 * next * (1. - next);
            for (i, c) in rgb.iter_mut().enumerate() {
                let tint = (0..3).map(|j| self.tint[j][i] * zones[j]).sum::<f32>();
                let room = if tint < 0. { c.max(0.) } else { (1. - *c).max(0.) };
                *c += (span * tint).clamp(-room, room);
            }
        }
        rgb
    }
}

/// Luma sums and weights for the frame, sky, and ground in that order.
type Cell = [[f32; 2]; 3];
const FIELD_LIMIT: usize = 256;
const KERNEL: [f32; 7] = [1., 2., 3., 4., 3., 2., 1.];

pub(in super::super) struct DetailMap {
    cells: Vec<Cell>,
    dims: [usize; 2],
    image: [usize; 2],
}

impl DetailMap {
    pub(super) fn new(
        w: usize, h: usize, enabled: [bool; 3],
        source: impl Fn(usize) -> [f32; 3], sky: impl Fn(usize, usize) -> f32,
    ) -> Self {
        let size = |n: usize| (n * FIELD_LIMIT).div_ceil(w.max(h)).min(n);
        let (gw, gh) = (size(w), size(h));
        let mut cells = vec![[[0.; 2]; 3]; gw * gh];
        let bounds: Vec<_> = (0..=gw).map(|x| (x * w).div_ceil(gw)).collect();
        let masked = enabled[1] || enabled[2];
        for y in 0..h {
            let row = &mut cells[(y * gh / h) * gw..][..gw];
            for (cell, range) in row.iter_mut().zip(bounds.windows(2)) {
                for x in range[0]..range[1] {
                    let brightness = luma(source(y * w + x));
                    if !brightness.is_finite() {
                        continue;
                    }
                    let t = if masked { sky(x, y) } else { 0. };
                    let weights = [1., t, 1. - t];
                    for ((acc, on), weight) in cell.iter_mut().zip(enabled).zip(weights) {
                        if on {
                            acc[0] += brightness.clamp(0., 1.) * weight;
                            acc[1] += weight;
                        }
                    }
                }
            }
        }
        let mut filtered = vec![[[0.; 2]; 3]; gw * gh];
        for horizontal in [true, false] {
            for y in 0..gh {
                for x in 0..gw {
                    let mut sum = [[0.; 2]; 3];
                    for (i, &k) in KERNEL.iter().enumerate() {
                        let (sx, sy) = if horizontal {
                            ((x + i).saturating_sub(3).min(gw - 1), y)
                        } else {
                            (x, (y + i).saturating_sub(3).min(gh - 1))
                        };
                        for (out, src) in sum.iter_mut().zip(cells[sy * gw + sx]) {
                            out[0] += k * src[0];
                            out[1] += k * src[1];
                        }
                    }
                    filtered[y * gw + x] = sum;
                }
            }
            std::mem::swap(&mut cells, &mut filtered);
        }
        Self { cells, dims: [gw, gh], image: [w, h] }
    }

    pub(super) fn sample(&self, layer: Layer, x: usize, y: usize, source: f32) -> f32 {
        if !source.is_finite() {
            return 0.;
        }
        let axis = |p: usize, g: usize, n: usize| (((p as f32 + 0.5) * g as f32 / n as f32) - 0.5)
            .clamp(0., (g - 1) as f32);
        let [gw, gh] = self.dims;
        let u = axis(x, gw, self.image[0]);
        let v = axis(y, gh, self.image[1]);
        let (x, y) = (u as usize, v as usize);
        let (tx, ty) = (u.fract(), v.fract());
        let (x1, y1) = ((x + 1).min(gw - 1), (y + 1).min(gh - 1));
        let at = |x: usize, y: usize| self.cells[y * gw + x][layer as usize];
        let (a, b, c, d) = (at(x, y), at(x1, y), at(x, y1), at(x1, y1));
        let interp = |i: usize| {
            (1. - ty) * (a[i] + tx * (b[i] - a[i])) + ty * (c[i] + tx * (d[i] - c[i]))
        };
        let weight = interp(1);
        if weight <= 1e-6 {
            return 0.;
        }
        let t = linear_to_display(source);
        let difference = t - linear_to_display(interp(0) / weight);
        difference.clamp(-0.20, 0.20) * 0.85 * smoothstep(t / 0.2)
            * (1. - smoothstep((t - 0.82) / 0.18))
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn tone_controls_target_their_ranges_and_keep_signed_effects() {
        let effect = |index: usize, amount, t| {
            let mut v = [0.; EXTRA];
            v[index] = amount;
            let input = [display_to_linear(t); 3];
            let output = Controls::decode(&v).unwrap().unwrap().apply(input, 0.);
            linear_to_display(output[0]) - t
        };
        for (index, near, far) in [(0, 0.72, 0.2), (1, 0.24, 0.84),
            (2, 0.89, 0.5), (3, 0.12, 0.6)]
        {
            assert!(effect(index, 0.5, near) > 0.01);
            assert!(effect(index, -0.5, near) < -0.01);
            assert!(effect(index, 0.5, far).abs() < 0.001);
        }
        assert!(effect(6, 0.5, 0.45) < -0.02);
        assert!(effect(6, -0.5, 0.45) > 0.02);
    }

    #[test]
    fn vibrance_and_three_way_grade_have_distinct_controls() {
        let mut v = [0.; EXTRA];
        v[4] = 1.;
        let grade = Controls::decode(&v).unwrap().unwrap();
        let soft = [0.27, 0.3, 0.37];
        let bold = [0.02, 0.3, 0.75];
        let chroma = |p: [f32; 3]| p[2] - p[0];
        let gain = |p| chroma(grade.apply(p, 0.)) / chroma(p);
        assert!(gain(soft) > gain(bold));
        assert!(gain(bold) > 1.);
        for (band, tone) in [0.16, 0.50, 0.86].into_iter().enumerate() {
            let mut v = [0.; EXTRA];
            v[7 + band * 3] = [240., 120., 0.][band];
            v[8 + band * 3] = 1.;
            let input = [display_to_linear(tone); 3];
            let output = Controls::decode(&v).unwrap().unwrap().apply(input, 0.);
            assert!(output[band] > output[(band + 1) % 3]);
            assert!(output[band] > output[(band + 2) % 3]);
        }
        let mut endpoints = [0.; EXTRA];
        endpoints[8] = 1.;
        let sample = [0.05; 3];
        let red = Controls::decode(&endpoints).unwrap().unwrap().apply(sample, 0.);
        endpoints[7] = 360.;
        assert_eq!(Controls::decode(&endpoints).unwrap().unwrap().apply(sample, 0.), red);
    }

    #[test]
    fn clarity_uses_source_neighborhoods_and_respects_parent_boundaries() {
        let sky = |_: usize, y: usize| if y < 32 { 1. } else { 0. };
        let source = |i: usize| if sky(0, i / 256) == 1. { [0.32; 3] } else { [0.04; 3] };
        let map = DetailMap::new(256, 64, [true; 3], source, sky);
        assert!(map.sample(Layer::Sky, 128, 31, 0.32).abs() < 1e-6);
        assert!(map.sample(Layer::Ground, 128, 32, 0.04).abs() < 1e-6);
        assert!(map.sample(Layer::Global, 128, 31, 0.32) > 0.01);
        let edge = |i: usize| if i % 256 < 128 { [0.24; 3] } else { [0.35; 3] };
        let map = DetailMap::new(256, 64, [true, false, false], edge, sky);
        let doubled = DetailMap::new(512, 128, [true, false, false],
            |i| edge((i / 512 / 2) * 256 + (i % 512 / 2)), |_, _| 1.);
        let a = map.sample(Layer::Global, 127, 24, 0.24);
        let b = map.sample(Layer::Global, 128, 24, 0.35);
        assert!(a < -0.01 && b > 0.01);
        assert!((a - doubled.sample(Layer::Global, 254, 48, 0.24)).abs() < 0.01);
        assert!((b - doubled.sample(Layer::Global, 256, 48, 0.35)).abs() < 0.01);
        let mut controls = [0.; EXTRA];
        controls[5] = 1.;
        let sharp = Controls::decode(&controls).unwrap().unwrap();
        assert!(sharp.apply([0.24; 3], a)[0] < 0.24);
        assert!(sharp.apply([0.35; 3], b)[0] > 0.35);
        controls[5] = -1.;
        let soft = Controls::decode(&controls).unwrap().unwrap();
        assert!(soft.apply([0.24; 3], a)[0] > 0.24);
        assert!(soft.apply([0.35; 3], b)[0] < 0.35);
    }
}

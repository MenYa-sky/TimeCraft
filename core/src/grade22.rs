//! Fine-scale adjustments on immutable linear BGR samples.
use super::{luma, smoothstep, Layer};
#[path = "grade61.rs"]
mod grade61;
#[path = "grade78.rs"]
mod grade78;

pub(super) const EXTRA: usize = 6;
const NEAR: [(isize, isize, f32); 8] = [
    (-1, 0, 1.), (1, 0, 1.), (0, -1, 1.), (0, 1, 1.),
    (-1, -1, 0.7), (1, 1, 0.7), (-1, 1, 0.7), (1, -1, 0.7),
];

pub(super) struct Controls {
    gain: [f32; 3],
    texture: f32,
    sharpen: f32,
    luminance: f32,
    color: f32,
    stellar: bool,
}

impl Controls {
    pub(super) fn decode(values: &[f32]) -> Option<Option<Self>> {
        let &[temperature, tint, texture, sharpen, luminance, color] = values else {
            return None;
        };
        // Preserve the original parameter record and its legacy range. The
        // disjoint second range opts a track into stellar detail processing.
        let stellar = (2. ..=3.).contains(&luminance);
        let luminance = if stellar { luminance - 2. } else { luminance };
        if values[..3].iter().any(|v| !(-1. ..=1.).contains(v))
            || [sharpen, luminance, color].iter().any(|v| !(0. ..=1.).contains(v))
        {
            return None;
        }
        if [temperature, tint, texture, sharpen, luminance, color].iter().all(|&v| v == 0.) {
            return Some(None);
        }
        // Relative, luminance-normalized correction in the developed image.
        // Positive tint moves green towards magenta and positive temperature warms the image.
        let raw = [(-0.65 * temperature + 0.30 * tint).exp2(), (-0.22 * tint).exp2(),
            (0.52 * temperature + 0.30 * tint).exp2()];
        let white = luma(raw);
        Some(Some(Self {
            gain: raw.map(|g| g / white), texture, sharpen, luminance, color, stellar,
        }))
    }

    pub(super) fn stellar(&self) -> bool {
        self.stellar
    }

    pub(super) fn spatial(&self) -> bool {
        self.texture != 0. || self.sharpen != 0. || self.luminance != 0. || self.color != 0.
    }

    #[cfg(test)]
    fn apply(&self, rgb: [f32; 3], features: Option<Features>) -> [f32; 3] {
        self.apply_layer(rgb, features, 1., &mut [1.; 2])
    }

    pub(super) fn apply_layer(&self, mut rgb: [f32; 3], features: Option<Features>,
        weight: f32, remaining: &mut [f32; 2]) -> [f32; 3] {
        if let Some(s) = features {
            if self.stellar {
                rgb = self.apply_stellar(rgb, s, weight, remaining);
                return std::array::from_fn(|i| rgb[i] * self.gain[i]);
            }
            // Express the reference correction in the scale of the current grade,
            // preserving the effect of exposure and earlier applicable tracks.
            let scale = ((luma(rgb).max(0.) + s.limit) / (s.center.max(0.) + s.limit)).min(16.);
            let dark = 1. - 0.65 * smoothstep((s.center - 0.06) / 0.5);
            let preserve = 1. - s.signal;
            let denoise = self.luminance * dark * preserve;
            let wash = self.color * (1. - 0.92 * s.signal);
            let near = s.center - s.near;
            let texture = s.near - s.wide;
            let confidence = smoothstep((near.abs() / s.limit - 0.35) / 0.9);
            let texture_gate = if self.texture < 0. {
                preserve
            } else {
                smoothstep((texture.abs() / s.limit - 0.25) / 0.75) * (1. - 0.75 * denoise)
            };
            // Every overlapping edit reads the same original pixels. Do not remove
            // the same residual twice. The caller blends the edit by weight.
            let light = -0.86 * remaining[0] * denoise * near
                + 0.9 * self.sharpen * confidence * (1. - denoise) * near.clamp(-4. * s.limit, 4. * s.limit)
                + 0.65 * self.texture * texture_gate * texture.clamp(-8. * s.limit, 8. * s.limit);
            rgb = std::array::from_fn(|i| rgb[i] + scale * (light + 0.86 * remaining[1] * wash * s.chroma_delta[i]));
            remaining[0] *= 1. - weight * self.luminance;
            remaining[1] *= 1. - weight * self.color;
        }
        std::array::from_fn(|i| rgb[i] * self.gain[i])
    }
}

#[derive(Clone, Copy)]
pub(super) struct Features {
    center: f32,
    near: f32,
    wide: f32,
    limit: f32,
    signal: f32,
    chroma_delta: [f32; 3],
}

#[derive(Clone)]
pub(in super::super) struct Neighborhood<'a> {
    dims: [usize; 2],
    source: &'a (dyn Fn(usize) -> [f32; 3] + Sync),
    sky: &'a (dyn Fn(usize, usize) -> f32 + Sync),
    diagonal: isize,
    axial: isize,
    interior: Option<grade78::Interior>,
}

impl<'a> Neighborhood<'a> {
    pub(in super::super) fn new(w: usize, h: usize,
        source: &'a (dyn Fn(usize) -> [f32; 3] + Sync),
        sky: &'a (dyn Fn(usize, usize) -> f32 + Sync),
    ) -> Self {
        // Keep texture coarser than sharpening, including at full resolution.
        let diagonal = w.max(h).div_ceil(1800).clamp(2, 6) as isize;
        let axial = (diagonal as f32 * std::f32::consts::SQRT_2).round() as isize | 1;
        Self { dims: [w, h], source, sky, diagonal, axial, interior: None }
    }

    pub(super) fn sample(&self, layer: Layer, x: usize, y: usize, source: [f32; 3]) -> Option<Features> {
        if let Some(block) = &self.interior {
            if let Some(result) = block.at(layer, x, y) { return Some(result); }
        }
        if !source.iter().all(|v| v.is_finite()) {
            return None;
        }
        let center = luma(source);
        // Approximate a fixed perceptual range in linear light. The floor makes
        // the filter usable at black level and against 8-bit preview quantization.
        let limit = 0.026 * (center.max(0.) + 0.0035).sqrt();
        let mut close = [0.; 8];
        let mut near = [center, 1.];
        let mut wide = [0.; 2];
        let mut surround = [0.; 2];
        let mut chroma_weight = 1.;
        let mut chroma_delta = [0.; 3];
        let visit = |dx: isize, dy: isize| {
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
            rgb.iter().all(|v| v.is_finite()).then(|| (rgb, luma(rgb), alpha))
        };
        for (i, (dx, dy, kernel)) in NEAR.into_iter().enumerate() {
            if let Some((rgb, y, alpha)) = visit(dx, dy) {
                close[i] = (y - center) * alpha;
                let weight = kernel * alpha;
                let edge = (y - center).abs() / limit;
                let y_weight = weight * (1. - smoothstep((edge - 0.70) / 2.65));
                near[0] += y * y_weight;
                near[1] += y_weight;
                // Average color residuals separately from luminance. As color
                // diverges, taper towards zero to keep colored edges and stars.
                let diff: [f32; 3] = std::array::from_fn(|j| (rgb[j] - y) - (source[j] - center));
                let max_diff = diff.into_iter().map(f32::abs).fold(0., f32::max) / limit;
                let c_weight = weight * (1. - smoothstep((edge - 1.10) / 3.2))
                    * (1. - smoothstep((max_diff - 2.0) / 4.0));
                for (delta, diff) in chroma_delta.iter_mut().zip(diff) {
                    *delta += c_weight * diff;
                }
                chroma_weight += c_weight;
            }
            // Keep samples on both pixel parities so regular sensor noise does
            // not masquerade as a stable reference for point detail.
            let step = if dx == 0 || dy == 0 { self.axial } else { self.diagonal };
            if let Some((_, y, alpha)) = visit(dx * step, dy * step) {
                let weight = kernel * alpha;
                let edge = (y - center).abs() / limit;
                let detail_weight = weight * (1. - smoothstep((edge - 2.) / 8.));
                wide[0] += detail_weight * y;
                wide[1] += detail_weight;
                // A wider reference samples beside the star as well as within
                // the near core. Limit bright edges' effect on the reference.
                surround[0] += weight * (y - center).clamp(-6. * limit, 6. * limit);
                surround[1] += weight;
            }
        }
        let near = near[0] / near[1];
        let wide = if wide[1] > 1e-6 { wide[0] / wide[1] } else { near };
        let peak = if surround[1] > 1e-6 { -surround[0] / surround[1] / limit } else { 0. };
        // Coherent point/line structure gets protection before the isolated
        // peak threshold. Opposite pairs reduce triggering on random noise.
        let support = close.chunks_exact(2).map(|p| (p[0].min(p[1]) / limit + peak).max(0.))
            .fold(0., f32::max);
        let signal = smoothstep((peak - 0.76) / 1.05)
            .max(0.88 * smoothstep((peak - 0.32) / 0.8) * smoothstep((support - 0.27) / 0.68));
        Some(Features {
            center, near, wide, limit, signal,
            chroma_delta: chroma_delta.map(|v| v / chroma_weight),
        })
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn controls(v: [f32; 6]) -> Controls {
        Controls::decode(&v).unwrap().unwrap()
    }

    #[test]
    fn white_balance_has_independent_temperature_and_green_tint_axes() {
        let gray = [0.18; 3];
        let warm = controls([1., 0., 0., 0., 0., 0.]).apply(gray, None);
        let cool = controls([-1., 0., 0., 0., 0., 0.]).apply(gray, None);
        let magenta = controls([0., 1., 0., 0., 0., 0.]).apply(gray, None);
        let green = controls([0., -1., 0., 0., 0., 0.]).apply(gray, None);
        assert!(warm[2] > gray[2] && warm[0] < gray[0]);
        assert!(cool[0] > gray[0] && cool[2] < gray[2]);
        assert!(magenta[1] < gray[1] && magenta[0] > gray[0] && magenta[2] > gray[2]);
        assert!(green[1] > gray[1] && green[0] < gray[0] && green[2] < gray[2]);
        for rgb in [warm, cool, magenta, green] {
            assert!((luma(rgb) - luma(gray)).abs() < 1e-6);
        }
        assert!(Controls::decode(&[0.; 6]).unwrap().is_none());
        assert!(Controls::decode(&[0., f32::NAN, 0., 0., 0., 0.]).is_none());
        assert!(Controls::decode(&[0., 0., 0., -0.01, 0., 0.]).is_none());
    }

    #[test]
    fn dark_sky_luma_and_color_noise_reduce_while_faint_colored_star_survives() {
        let (w, h) = (48, 40);
        let (sx, sy) = (24, 20);
        let level = 0.022;
        let source = |i: usize| {
            let (x, y) = (i % w, i / w);
            let p = if (x + y) % 2 == 0 { 1. } else { -1. };
            let noise = 0.0018 * p;
            let (dx, dy) = (x.abs_diff(sx), y.abs_diff(sy));
            let star = match (dx, dy) {
                (0, 0) => 0.007,
                (0, 1) | (1, 0) => 0.0035,
                (1, 1) => 0.00125,
                _ => 0.,
            };
            [level + noise + 0.0012 * p + star * 1.3, level + noise + star,
                level + noise - 0.0012 * p + star * 0.7]
        };
        let field = Neighborhood::new(w, h, &source, &|_, _| 1.);
        let denoise = controls([0., 0., 0., 0., 1., 1.]);
        let render = |x, y| {
            let input = source(y * w + x);
            denoise.apply(input, field.sample(Layer::Sky, x, y, input))
        };
        let noise_error = |read: &dyn Fn(usize, usize) -> [f32; 3]| {
            let mut light = 0.;
            let mut color = 0.;
            for y in 4..14 {
                for x in 4..44 {
                    let p = read(x, y);
                    light += (luma(p) - level).powi(2);
                    color += (p[0] - p[2]).powi(2);
                }
            }
            (light, color)
        };
        let before = noise_error(&|x, y| source(y * w + x));
        let after = noise_error(&render);
        assert!(after.0 < 0.35 * before.0, "{before:?} -> {after:?}");
        assert!(after.1 < 0.35 * before.1, "{before:?} -> {after:?}");
        let input = source(sy * w + sx);
        let output = render(sx, sy);
        assert!((luma(output) - level) / (luma(input) - level) > 0.90);
        assert!((output[0] - output[2]) / (input[0] - input[2]) > 0.82);
        let aperture = |read: &dyn Fn(usize, usize) -> [f32; 3]| {
            let mut flux = 0.;
            for y in sy - 1..=sy + 1 {
                for x in sx - 1..=sx + 1 {
                    flux += luma(read(x, y)) - level;
                }
            }
            flux
        };
        assert!(aperture(&render) > 0.80 * aperture(&|x, y| source(y * w + x)));
    }

    #[test]
    fn detail_preserves_parent_boundary_and_sharpen_differs_from_texture() {
        let source = |i: usize| if i % 12 >= 6 { [0.50; 3] } else { [0.03; 3] };
        let field = Neighborhood::new(12, 12, &source, &|x, _| if x < 6 { 1. } else { 0. });
        let p = field.sample(Layer::Sky, 5, 5, [0.03; 3]).unwrap();
        let all = controls([0., 0., 1., 1., 1., 1.]);
        assert!((all.apply([0.03; 3], Some(p))[0] - 0.03).abs() < 1e-7);
        let sharp = controls([0., 0., 0., 1., 0., 0.]);
        let texture = controls([0., 0., 1., 0., 0., 0.]);
        let p = Features { center: 0.04, near: 0.035, wide: 0.02, limit: 0.004, signal: 0.,
            chroma_delta: [0.; 3] };
        assert!(sharp.apply([0.04; 3], Some(p))[0] > 0.04);
        assert!(texture.apply([0.04; 3], Some(p))[0] > sharp.apply([0.04; 3], Some(p))[0]);
        let soften = controls([0., 0., -1., 0., 0., 0.]);
        assert!(soften.apply([0.04; 3], Some(p))[0] < 0.04);
    }
}

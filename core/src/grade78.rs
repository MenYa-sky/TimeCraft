//! Dense native RAW detail. All 17 taps for every lane must belong to the
//! same hard matte. Otherwise use the general, alpha-weighted V22 sampler.
use super::{luma, smoothstep, Features, Layer, Neighborhood, NEAR};

#[derive(Clone)]
pub(super) struct Interior {
    x: usize,
    y: usize,
    layer: Layer,
    pixels: [Features; 8],
}

impl Interior {
    pub(super) fn at(&self, layer: Layer, x: usize, y: usize) -> Option<Features> {
        if self.y != y || (!matches!(layer, Layer::Global) && layer as usize != self.layer as usize) {
            return None;
        }
        self.pixels.get(x.wrapping_sub(self.x)).copied()
    }
}

impl Neighborhood<'_> {
    pub(in super::super::super) fn supports_blocks() -> bool {
        #[cfg(target_arch = "x86_64")]
        { std::is_x86_feature_detected!("avx2") && std::env::var("TIMECRAFT_GRADE_BLOCKS").as_deref() != Ok("0") }
        #[cfg(not(target_arch = "x86_64"))]
        { false }
    }

    pub(in super::super::super) fn prepare_block(&mut self, raw: &[[f32; 3]], boundary: &[i32],
        layers: [bool; 3], x: usize, y: usize) {
        self.interior = None;
        let [w, h] = self.dims;
        let m = self.axial.max(self.diagonal) as usize;
        if x < m || y < m || x + 8 + m > w || y + m >= h { return; }
        let layer = if boundary.is_empty() {
            Layer::Global
        } else if boundary[x] > y as i32 {
            Layer::Sky
        } else {
            Layer::Ground
        };
        if !layers[layer as usize] { return; }
        if !boundary.is_empty() {
            // Include all intervening columns: a one-pixel ridge or a branch
            // inside a seemingly uniform strip must not leak into the kernel.
            let band = &boundary[x-m..x+8+m];
            if match layer {
                Layer::Sky => band.iter().any(|&r| r <= (y + m) as i32),
                Layer::Ground => band.iter().any(|&r| r > (y - m) as i32),
                Layer::Global => true,
            } { return; }
        }
        #[cfg(target_arch = "x86_64")]
        if std::is_x86_feature_detected!("avx2") {
            // SAFETY: runtime feature check. All pixel access uses checked slices.
            if let Some(pixels) = unsafe { eight(raw, w, y*w+x, self.diagonal, self.axial) } {
                self.interior = Some(Interior { x, y, layer, pixels });
            }
        }
    }
}

// Use the same coefficient order, divisions, thresholds and tap order as V22.
// Lanes are adjacent output pixels, never a horizontal reduction over neighbors.
// No reciprocal approximation, fused multiply-add or relaxed FP contract.
#[cfg(target_arch = "x86_64")]
#[target_feature(enable = "avx2")]
unsafe fn eight(raw: &[[f32; 3]], w: usize, i: usize, diagonal: isize, axial: isize)
    -> Option<[Features; 8]> {
    let read = |i: usize| {
        let rgb: &[[f32; 3]; 8] = raw[i..i+8].try_into().unwrap();
        rgb.map(|[r,g,b]| [b,g,r])
    };
    let src = read(i);
    let center = src.map(luma);
    let limit = center.map(|v| 0.026 * (v.max(0.) + 0.0035).sqrt());
    let mut close = [[0.; 8]; 8];
    let mut near = center;
    let mut near_weight = [1.; 8];
    let mut wide = [0.; 8];
    let mut wide_weight = [0.; 8];
    let mut surround = [0.; 8];
    let mut total = 0.;
    let mut chroma = [[0.; 8]; 3];
    let mut chroma_weight = [1.; 8];
    let mut max_abs = src.map(|p| p[0].abs()+p[1].abs()+p[2].abs());
    for (j, (dx, dy, weight)) in NEAR.into_iter().enumerate() {
        let step = if dx == 0 || dy == 0 { axial } else { diagonal };
        let offset = dx + dy * w as isize;
        let adjacent = read(i.wrapping_add_signed(offset));
        let distant = read(i.wrapping_add_signed(offset * step));
        total += weight;
        for n in 0..8 {
            let rgb = adjacent[n];
            let other = distant[n];
            max_abs[n] += rgb[0].abs()+rgb[1].abs()+rgb[2].abs()
                +other[0].abs()+other[1].abs()+other[2].abs();
            let y = luma(rgb);
            let d = y - center[n];
            close[j][n] = d;
            let edge = d.abs() / limit[n];
            let lum = weight * (1. - smoothstep((edge - 0.70) / 2.65));
            near[n] += y * lum;
            near_weight[n] += lum;
            let diff: [f32; 3] = std::array::from_fn(|k| (rgb[k] - y) - (src[n][k] - center[n]));
            let range = diff[0].abs().max(diff[1].abs()).max(diff[2].abs()) / limit[n];
            let c = weight * (1. - smoothstep((edge - 1.10) / 3.2))
                * (1. - smoothstep((range - 2.) / 4.));
            for k in 0..3 { chroma[k][n] += c * diff[k]; }
            chroma_weight[n] += c;
            let y = luma(other);
            let d = y - center[n];
            let edge = d.abs() / limit[n];
            let detail = weight * (1. - smoothstep((edge - 2.) / 8.));
            wide[n] += detail * y;
            wide_weight[n] += detail;
            // The validated limit is positive. Express both saturated rails
            // directly so the compiler can vectorize the entire inner loop.
            surround[n] += weight * d.max(-6. * limit[n]).min(6. * limit[n]);
        }
    }
    // Exceptional inputs need the scalar sampler's per-tap validity checks.
    if !max_abs.iter().all(|&v| v < 1e20) { return None; }
    Some(std::array::from_fn(|n| {
        let near = near[n] / near_weight[n];
        let wide = if wide_weight[n] > 1e-6 { wide[n] / wide_weight[n] } else { near };
        let peak = -surround[n] / total / limit[n];
        let support = close.chunks_exact(2).map(|p| (p[0][n].min(p[1][n]) / limit[n] + peak).max(0.))
            .fold(0., f32::max);
        let signal = smoothstep((peak - 0.76) / 1.05)
            .max(0.88 * smoothstep((peak - 0.32) / 0.8) * smoothstep((support - 0.27) / 0.68));
        Features { center: center[n], near, wide, limit: limit[n], signal,
            chroma_delta: std::array::from_fn(|k| chroma[k][n] / chroma_weight[n]) }
    }))
}

#[cfg(test)]
mod tests {
    use super::*;

    fn bits(f: Features) -> [u32; 8] {
        [f.center, f.near, f.wide, f.limit, f.signal,
            f.chroma_delta[0], f.chroma_delta[1], f.chroma_delta[2]].map(f32::to_bits)
    }

    #[test]
    fn dense_raw_blocks_equal_weighted_sampler_including_stars_and_ridges() {
        if !Neighborhood::supports_blocks() { return; }
        let (w, h) = (103, 71);
        let mut seed = 27u32;
        let raw = (0..w*h).map(|i| std::array::from_fn(|k| {
            seed = seed.wrapping_mul(1664525).wrapping_add(1013904223);
            let noise = ((seed >> 8) as f32 / 16777216. - 0.3) * 0.013;
            match i % 157 {
                7 => 3.1 + noise * k as f32,
                8 | 9 => 0.032 + noise,
                26..=34 => 0.,
                _ => noise,
            }
        })).collect::<Vec<[f32; 3]>>();
        let line = (0..w).map(|x| if x == 59 { 14 } else { 33 + (x / 23) as i32 }).collect::<Vec<_>>();
        let source = |i: usize| { let [r,g,b] = raw[i]; [b,g,r] };
        let sky = |x: usize, y: usize| f32::from(u8::from(line[x] > y as i32));
        for diagonal in 2..=6 {
            let mut reference = Neighborhood::new(w, h, &source, &sky);
            reference.diagonal = diagonal;
            reference.axial = (diagonal as f32 * std::f32::consts::SQRT_2).round() as isize | 1;
            let mut batched = reference.clone();
            let mut hits = [0; 3];
            for y in 0..h {
                for x in (0..w).step_by(8) {
                    batched.prepare_block(&raw, &line, [true; 3], x, y);
                    for xx in x..(x+8).min(w) {
                        let pixel = source(y*w+xx);
                        let side = if sky(xx,y) == 1. { Layer::Sky } else { Layer::Ground };
                        for layer in [side, Layer::Global] {
                            let expected = reference.sample(layer, xx, y, pixel).map(bits);
                            let actual = batched.sample(layer, xx, y, pixel).map(bits);
                            assert_eq!(actual, expected, "step={diagonal}, x={xx}, y={y}");
                            if batched.interior.is_some() { hits[layer as usize] += 1; }
                        }
                    }
                }
            }
            assert!(hits.iter().all(|&n| n > 100));
            batched.prepare_block(&raw, &line, [true; 3], 56, 16);
            assert!(batched.interior.is_none(), "narrow ridge inside the batch");
            batched.prepare_block(&raw, &line, [false; 3], 24, 16);
            assert!(batched.interior.is_none(), "skip disabled layers");
        }
    }

    #[test]
    fn exceptional_raw_tap_or_incomplete_group_does_not_reuse_previous_block() {
        if !Neighborhood::supports_blocks() { return; }
        let (w, h) = (53, 27);
        let mut raw = vec![[0.02; 3]; w*h];
        raw[13*w+30][2] = f32::NAN;
        let source = |i: usize| { let [r,g,b] = raw[i]; [b,g,r] };
        let mut field = Neighborhood::new(w, h, &source, &|_,_| 1.);
        for (x, cached) in [(8,true), (24,false), (40,true), (48,false)] {
            field.prepare_block(&raw, &[], [true; 3], x, 13);
            assert_eq!(field.interior.is_some(), cached);
        }
    }
}

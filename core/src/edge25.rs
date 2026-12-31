//! Local color matting around the projected single-photo skyline.

const MAX_PIXELS: usize = 105_000_000;
const SAMPLE_RADIUS: isize = 4;
const SAMPLES_PER_AXIS: usize = 2 * SAMPLE_RADIUS as usize + 1;
const MAX_SAMPLES: usize = SAMPLES_PER_AXIS * SAMPLES_PER_AXIS;
const MIN_ANCHORS: usize = 4;

pub(super) type Color = [f32; 3];

fn difference(a: Color, b: Color) -> Color {
    [a[0] - b[0], a[1] - b[1], a[2] - b[2]]
}

fn dot(a: Color, b: Color) -> f32 {
    a[0] * b[0] + a[1] * b[1] + a[2] * b[2]
}

fn luminance(rgb: Color) -> f32 {
    dot(rgb, [0.2126, 0.7152, 0.0722])
}

pub(super) struct Guide<'a> {
    pub(super) bytes: &'a [u8],
    pub(super) width: usize,
    pub(super) height: usize,
    pub(super) stride: usize,
}

impl Guide<'_> {
    pub(super) fn color(&self, pixel: usize) -> Color {
        let i = self.stride * pixel;
        if self.stride == 4 {
            return [
                self.bytes[i + 2] as f32,
                self.bytes[i + 1] as f32,
                self.bytes[i] as f32,
            ];
        }

        let channel = |k| {
            u16::from_le_bytes([self.bytes[i + k], self.bytes[i + k + 1]]) as f32 / 257.
        };
        [channel(0), channel(2), channel(4)]
    }

    pub(super) fn without_bright_impulse(&self, x: usize, y: usize, rgb: Color, brightest: f32, prominence: f32) -> Color {
        let peak = luminance(rgb);
        if peak <= brightest + prominence
            || x == 0
            || y == 0
            || x + 1 == self.width
            || y + 1 == self.height
        {
            return rgb;
        }

        // A lone bright point above both classes is not a sky/ground anchor.
        // Use the surrounding color for its weight, leaving the image intact.
        let mut neighbors = [[0.; 3]; 8];
        let mut count = 0;
        for row in y - 1..=y + 1 {
            for col in x - 1..=x + 1 {
                if row == y && col == x {
                    continue;
                }
                let sample = self.color(row * self.width + col);
                if luminance(sample) + prominence >= peak {
                    return rgb;
                }
                neighbors[count] = sample;
                count += 1;
            }
        }
        neighbors.sort_unstable_by(|a, b| luminance(*a).total_cmp(&luminance(*b)));
        neighbors[3]
    }
}

#[derive(Clone, Copy)]
pub(super) struct Appearance {
    ground: Color,
    difference: Color,
    inverse_contrast_sq: f32,
    tolerance_sq: f32,
    confidence: f32,
    pub(super) brightest: f32,
}

impl Appearance {
    pub(super) fn adjustment(self, rgb: Color, prior: f32) -> f32 {
        let offset = difference(rgb, self.ground);
        let mix = (dot(offset, self.difference) * self.inverse_contrast_sq).clamp(0., 1.);
        let expected = self.difference.map(|value| value * mix);
        let error = difference(offset, expected);
        let residual = dot(error, error);
        // Off-model colors keep the projected weight. Close matches retain
        // a continuous estimate for pixels mixing sky and foreground.
        let reliability = (2. - residual / self.tolerance_sq).clamp(0., 1.);
        (mix - prior) * reliability * self.confidence
    }
}

fn anchor_statistics(colors: &[Color]) -> (Color, f32) {
    let mut statistics = [0.; MAX_SAMPLES];
    let mut center = [0.; 3];
    let count = colors.len();
    for (channel, value) in center.iter_mut().enumerate() {
        for (slot, sample) in statistics.iter_mut().zip(colors) {
            *slot = sample[channel];
        }
        *value = *statistics[..count]
            .select_nth_unstable_by(count / 2, f32::total_cmp)
            .1;
    }
    for (slot, sample) in statistics.iter_mut().zip(colors) {
        let residual = difference(*sample, center);
        *slot = dot(residual, residual);
    }
    let spread_sq = *statistics[..count]
        .select_nth_unstable_by(3 * count / 4, f32::total_cmp)
        .1;
    (center, spread_sq.sqrt())
}

fn sample_axis(center: usize, step: usize, length: usize) -> ([usize; SAMPLES_PER_AXIS], usize) {
    let mut coordinates = [0; SAMPLES_PER_AXIS];
    let mut count = 0;
    for offset in -SAMPLE_RADIUS..=SAMPLE_RADIUS {
        let position = center as isize + offset * step as isize;
        if position >= 0 && position < length as isize {
            coordinates[count] = position as usize;
            count += 1;
        }
    }
    (coordinates, count)
}

#[derive(Clone, Copy)]
pub(super) enum Anchors {
    Legacy,
    Sky,
    Brush,
}

fn anchor(weight: u8, low: u8, high: u8) -> Option<usize> {
    if weight <= low {
        Some(0)
    } else if weight >= high {
        Some(1)
    } else {
        None
    }
}

pub(super) fn local_appearance(
    guide: &Guide<'_>,
    weights: &[u8],
    x: usize,
    y: usize,
    step: usize,
    mode: Anchors,
) -> Option<Appearance> {
    let (xs, nx) = sample_axis(x, step, guide.width);
    let (ys, ny) = sample_axis(y, step, guide.height);
    let (low, high) = match mode {
        Anchors::Legacy | Anchors::Sky => (20, 235),
        Anchors::Brush => {
            let mut low = u8::MAX;
            let mut high = u8::MIN;
            for &row in &ys[..ny] {
                for &col in &xs[..nx] {
                    let weight = weights[row * guide.width + col];
                    low = low.min(weight);
                    high = high.max(weight);
                }
            }
            let span = high - low;
            if span < 32 {
                return None;
            }
            (low + span / 6, high - span / 6)
        }
    };
    let mut counts = [0; 2];
    for &row in &ys[..ny] {
        for &col in &xs[..nx] {
            if let Some(class) = anchor(weights[row * guide.width + col], low, high) {
                counts[class] += 1;
            }
        }
    }
    if counts.iter().any(|&count| count < MIN_ANCHORS) {
        return None;
    }

    let mut colors = [[[0.; 3]; MAX_SAMPLES]; 2];
    counts = [0; 2];
    for &row in &ys[..ny] {
        for &col in &xs[..nx] {
            let pixel = row * guide.width + col;
            if let Some(class) = anchor(weights[pixel], low, high) {
                colors[class][counts[class]] = guide.color(pixel);
                counts[class] += 1;
            }
        }
    }
    let (ground, ground_spread) = anchor_statistics(&colors[0][..counts[0]]);
    let (sky, sky_spread) = anchor_statistics(&colors[1][..counts[1]]);
    let delta = difference(sky, ground);
    let contrast_sq = dot(delta, delta);
    let contrast = contrast_sq.sqrt();
    let spread = ground_spread.max(sky_spread);
    let confidence = match mode {
        Anchors::Legacy => (contrast - 7. - 1.75 * spread) / 10.,
        Anchors::Sky => (contrast - 0.9 - 2.5 * spread) / 2.2,
        Anchors::Brush => (contrast - 3. - 2.5 * spread) / 6.,
    }
    .clamp(0., 1.);
    if confidence == 0. {
        return None;
    }
    let noise_floor = if matches!(mode, Anchors::Sky) { 0.8 } else { 4. };
    let tolerance = noise_floor + spread + contrast * 0.25;
    Some(Appearance {
        ground,
        difference: delta,
        inverse_contrast_sq: contrast_sq.recip(),
        tolerance_sq: tolerance * tolerance,
        confidence,
        brightest: luminance(ground).max(luminance(sky)),
    })
}

fn update_models(
    line: &mut [Option<Appearance>],
    guide: &Guide<'_>,
    weights: &[u8],
    tile_y: usize,
    step: usize,
) {
    for (tile_x, model) in line.iter_mut().enumerate() {
        *model = local_appearance(guide, weights, tile_x * step, tile_y * step, step / 2, Anchors::Legacy);
    }
}

fn refine(guide: &Guide<'_>, weights: &mut [u8], scale: f32) -> Option<()> {
    let step = 2 * (scale.ceil() as usize).clamp(3, 64);
    let across = guide.width.div_ceil(step);
    let down = guide.height.div_ceil(step);
    let mut lines: [Vec<Option<Appearance>>; 3] = std::array::from_fn(|_| Vec::new());
    for line in &mut lines {
        line.try_reserve_exact(across + 1).ok()?;
        line.resize(across + 1, None);
    }
    for (tile_y, line) in lines[..2].iter_mut().enumerate() {
        update_models(line, guide, weights, tile_y, step);
    }

    for tile_y in 0..down {
        // A model reads up to two tiles above its center. Compute it
        // before that band is overwritten, even for a hard (binary) prior.
        let future = tile_y + 2;
        if future <= down {
            update_models(&mut lines[future % 3], guide, weights, future, step);
        }

        let top = &lines[tile_y % 3];
        let bottom = &lines[(tile_y + 1) % 3];
        let y0 = tile_y * step;
        for tile_x in 0..across {
            let models = [
                top[tile_x],
                top[tile_x + 1],
                bottom[tile_x],
                bottom[tile_x + 1],
            ];
            let brightest = models
                .iter()
                .flatten()
                .map(|model| model.brightest)
                .reduce(f32::max);
            let Some(brightest) = brightest else {
                continue;
            };
            let x0 = tile_x * step;
            for y in y0..(y0 + step).min(guide.height) {
                let v = (y - y0) as f32 / step as f32;
                for x in x0..(x0 + step).min(guide.width) {
                    let u = (x - x0) as f32 / step as f32;
                    let influence = [(1. - u) * (1. - v), u * (1. - v), (1. - u) * v, u * v];
                    let index = y * guide.width + x;
                    let prior = weights[index] as f32 / 255.;
                    let rgb = guide.without_bright_impulse(x, y, guide.color(index), brightest, 10.);
                    let mut estimate = prior;
                    for (model, factor) in models.into_iter().zip(influence) {
                        if let Some(model) = model {
                            estimate += factor * model.adjustment(rgb, prior);
                        }
                    }
                    weights[index] = (255. * estimate).round().clamp(0., 255.) as u8;
                }
            }
        }
    }
    Some(())
}

fn disjoint(guide: *const u8, guide_len: usize, weights: *mut u8, len: usize) -> bool {
    let guide_start = guide as usize;
    let weights_start = weights as usize;
    match (
        guide_start.checked_add(guide_len),
        weights_start.checked_add(len),
    ) {
        (Some(guide_end), Some(weights_end)) => {
            guide_end <= weights_start || weights_end <= guide_start
        }
        _ => false,
    }
}

/// Refines a projected 8-bit sky weight buffer in place using oriented,
/// independent BGRA8 or little-endian RGBA16 photo data.
///
/// # Safety
/// Both pointers must reference live, initialized storage of the given lengths.
/// The weights buffer must be writable and exclusive for the call.
#[no_mangle]
pub unsafe extern "C" fn tc_refine_sky_v25(
    guide: *const u8,
    guide_len: usize,
    w: usize,
    h: usize,
    weights: *mut u8,
    len: usize,
    scale: f32,
) -> i32 {
    if guide.is_null()
        || weights.is_null()
        || !(1..=65535).contains(&w)
        || !(1..=65535).contains(&h)
        || !(1.0..=64.0).contains(&scale)
        || w.checked_mul(h) != Some(len)
        || len > MAX_PIXELS
        || !disjoint(guide, guide_len, weights, len)
    {
        return 0;
    }
    let stride = if guide_len == len * 4 {
        4
    } else if guide_len == len * 8 {
        8
    } else {
        return 0;
    };

    let guide = Guide {
        bytes: unsafe { std::slice::from_raw_parts(guide, guide_len) },
        width: w,
        height: h,
        stride,
    };
    let weights = unsafe { std::slice::from_raw_parts_mut(weights, len) };
    i32::from(refine(&guide, weights, scale).is_some())
}

#[cfg(test)]
mod tests {
    use super::tc_refine_sky_v25;

    const WIDTH: usize = 112;
    const HEIGHT: usize = 80;
    const HORIZON: usize = 41;
    const SKY: [u8; 3] = [31, 35, 46];
    const GROUND: [u8; 3] = [12, 15, 17];

    fn scene(color: impl Fn(usize, usize) -> [u8; 3], wide: bool) -> Vec<u8> {
        let mut pixels = Vec::new();
        for y in 0..HEIGHT {
            for x in 0..WIDTH {
                let [r, g, b] = color(x, y);
                if wide {
                    for v in [r, g, b, 255] {
                        pixels.extend_from_slice(&(v as u16 * 257).to_le_bytes());
                    }
                } else {
                    pixels.extend_from_slice(&[b, g, r, 255]);
                }
            }
        }
        pixels
    }

    fn coarse_weights() -> Vec<u8> {
        (0..WIDTH * HEIGHT)
            .map(|i| match (i / WIDTH) as isize - HORIZON as isize {
                ..=-4 => 255,
                -3..=3 => (127 - 32 * ((i / WIDTH) as isize - HORIZON as isize)) as u8,
                _ => 0,
            })
            .collect()
    }

    fn refine(guide: &[u8], weights: &mut [u8], scale: f32) -> i32 {
        unsafe {
            tc_refine_sky_v25(
                guide.as_ptr(),
                guide.len(),
                WIDTH,
                HEIGHT,
                weights.as_mut_ptr(),
                weights.len(),
                scale,
            )
        }
    }

    fn error(weights: &[u8], ground: impl Fn(usize, usize) -> bool) -> u32 {
        weights
            .iter()
            .enumerate()
            .map(|(i, &weight)| {
                let expected: u8 = if ground(i % WIDTH, i / WIDTH) { 0 } else { 255 };
                u32::from(expected.abs_diff(weight))
            })
            .sum()
    }

    #[test]
    fn refines_a_dark_ridge_and_preserves_points_of_light_and_remote_weights() {
        let ground = |x: usize, y: usize| y >= HORIZON + 2 - (x / 8) % 4;
        let star = (50, HORIZON - 2);
        let guide = scene(
            |x, y| {
                if (x, y) == star || (x, y) == (90, 10) {
                    [250, 220, 185]
                } else if ground(x, y) {
                    GROUND
                } else {
                    SKY
                }
            },
            true,
        );
        let original = coarse_weights();
        let mut weights = original.clone();

        assert_eq!(refine(&guide, &mut weights, 4.), 1);
        assert!(error(&weights, ground) * 5 < error(&original, ground));
        assert!(original[star.1 * WIDTH + star.0] < 200);
        assert!(weights[star.1 * WIDTH + star.0] >= 245);
        assert_eq!(&weights[..20 * WIDTH], &original[..20 * WIDTH]);
        assert_eq!(&weights[65 * WIDTH..], &original[65 * WIDTH..]);
    }

    #[test]
    fn recovers_thin_branches_tower_spire_and_a_hole_in_the_roofline() {
        let ground = |x: usize, y: usize| {
            y >= HORIZON
                || (x == 21 && (HORIZON - 7..HORIZON).contains(&y))
                || ((16..=26).contains(&x) && y == HORIZON - 6 + x.abs_diff(21) / 2)
                || ((59..=74).contains(&x)
                    && y >= HORIZON - 5
                    && !((63..=65).contains(&x) && y <= HORIZON + 1))
                || (x == 70 && (HORIZON - 9..HORIZON - 5).contains(&y))
        };
        let color = |x, y| if ground(x, y) { GROUND } else { SKY };
        let mut weights = coarse_weights();
        let original = weights.clone();
        assert_eq!(refine(&scene(color, false), &mut weights, 4.), 1);
        assert!(error(&weights, ground) * 4 < error(&original, ground));
        assert!(weights[(HORIZON - 6) * WIDTH + 17] > 230);
        assert!(weights[(HORIZON - 4) * WIDTH + 17] < 45);
        assert!(weights[(HORIZON - 8) * WIDTH + 70] < 45);
        assert!(weights[(HORIZON - 2) * WIDTH + 64] > 230);

        let mut wide_weights = coarse_weights();
        assert_eq!(refine(&scene(color, true), &mut wide_weights, 4.), 1);
        assert_eq!(weights, wide_weights);
    }

    #[test]
    fn restores_coverage_from_a_hard_mask_and_retains_mixed_edges() {
        let guide = scene(
            |_, y| match y {
                ..=40 => SKY,
                41 => [26, 30, 39],
                42 => [17, 20, 24],
                _ => GROUND,
            },
            true,
        );
        let mut weights: Vec<_> = (0..WIDTH * HEIGHT)
            .map(|i| if i / WIDTH < HORIZON { 255 } else { 0 })
            .collect();
        assert_eq!(refine(&guide, &mut weights, 4.), 1);
        assert!((165..=210).contains(&weights[HORIZON * WIDTH + WIDTH / 2]));
        assert!((45..=90).contains(&weights[(HORIZON + 1) * WIDTH + WIDTH / 2]));
    }

    #[test]
    fn keeps_low_confidence_and_uniform_masks_unchanged() {
        let flat = scene(|x, y| [30 + ((x + y) % 2) as u8, 33, 37], false);
        let mut weights = coarse_weights();
        let original = weights.clone();
        assert_eq!(refine(&flat, &mut weights, 1.), 1);
        assert_eq!(weights, original);

        let textured = scene(|_, y| if y < HORIZON { SKY } else { GROUND }, false);
        weights.fill(255);
        assert_eq!(refine(&textured, &mut weights, 1.), 1);
        assert!(weights.iter().all(|&weight| weight == 255));
    }

    #[test]
    fn refuses_invalid_input_without_writing() {
        let guide = scene(|_, _| SKY, false);
        let original = coarse_weights();
        let mut weights = original.clone();
        assert_eq!(refine(&guide[..guide.len() - 1], &mut weights, 2.), 0);
        assert_eq!(refine(&guide, &mut weights, f32::NAN), 0);
        assert_eq!(refine(&guide, &mut weights, 0.9), 0);
        assert_eq!(refine(&guide, &mut weights, 64.1), 0);
        unsafe {
            assert_eq!(
                tc_refine_sky_v25(
                    std::ptr::null(),
                    guide.len(),
                    WIDTH,
                    HEIGHT,
                    weights.as_mut_ptr(),
                    weights.len(),
                    1.,
                ),
                0
            );
            assert_eq!(
                tc_refine_sky_v25(
                    guide.as_ptr(),
                    guide.len(),
                    usize::MAX,
                    HEIGHT,
                    weights.as_mut_ptr(),
                    weights.len(),
                    1.,
                ),
                0
            );
            let mut alias = guide.clone();
            let ptr = alias.as_mut_ptr();
            assert_eq!(
                tc_refine_sky_v25(ptr, alias.len(), WIDTH, HEIGHT, ptr.add(1), weights.len(), 1.),
                0
            );
            assert_eq!(alias, guide);
        }
        assert_eq!(weights, original);
    }
}

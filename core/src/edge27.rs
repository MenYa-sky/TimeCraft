//! Refine a projected mask against one neutral original. Callers freeze the
//! result and resample it for playback and renders at every resolution.

use super::edge25::{local_appearance, Anchors, Appearance, Color, Guide};

const MAX_PIXELS: usize = 105_000_000;

#[derive(Clone, Copy)]
enum Selection {
    Sky,
    Brush,
    Light { low: f32, high: f32, soft: f32 },
    Chroma { target: Color, tolerance: f32, soft: f32 },
}

fn smoothstep(t: f32) -> f32 {
    let t = t.clamp(0., 1.);
    t * t * (3. - 2. * t)
}

// Same Rec.709 range metric as mask25, with a neutral RGB16 source.
fn luma_chroma([r, g, b]: Color) -> Color {
    let y = 0.2126 * r + 0.7152 * g + 0.0722 * b;
    [y, (b - y) / 1.8556, (r - y) / 1.5748]
}

fn fade(outside: f32, soft: f32) -> f32 {
    if outside <= 0. {
        1.
    } else if soft == 0. {
        0.
    } else {
        smoothstep(1. - outside / soft)
    }
}

impl Selection {
    fn anchors(self) -> Option<Anchors> {
        match self {
            Self::Sky => Some(Anchors::Sky),
            Self::Brush => Some(Anchors::Brush),
            _ => None,
        }
    }

    fn range(self, rgb: Color) -> f32 {
        let [y, cb, cr] = luma_chroma(rgb.map(|value| value / 255.));
        match self {
            Self::Light { low, high, soft } => fade((low - y).max(y - high), soft),
            Self::Chroma { target: [ty, tcb, tcr], tolerance, soft } => {
                let d2 = ((0.6 * (y - ty).powi(2) + 0.2 * ((cb - tcb).powi(2) + (cr - tcr).powi(2)))
                    / 0.6409124)
                    .min(1.);
                if d2 <= tolerance * tolerance {
                    1.
                } else if soft == 0. || d2 >= (tolerance + soft).powi(2) {
                    0.
                } else {
                    fade(d2.sqrt() - tolerance, soft)
                }
            }
            _ => unreachable!(),
        }
    }
}

#[derive(Clone, Copy)]
struct Bounds {
    low: u8,
    high: u8,
}

impl Bounds {
    const EMPTY: Self = Self { low: 255, high: 0 };

    fn include(&mut self, value: u8) {
        self.low = self.low.min(value);
        self.high = self.high.max(value);
    }

    fn span(self) -> f32 {
        f32::from(self.high - self.low) / 255.
    }
}

fn filled<T: Clone>(len: usize, value: T) -> Option<Vec<T>> {
    let mut result = Vec::new();
    result.try_reserve_exact(len).ok()?;
    result.resize(len, value);
    Some(result)
}

fn active_tiles(
    matte: &[u8],
    w: usize,
    h: usize,
    step: usize,
) -> Option<Vec<bool>> {
    let cols = w.div_ceil(step);
    let rows = h.div_ceil(step);
    let mut bounds = filled(cols * rows, Bounds::EMPTY)?;
    for (y, row) in matte.chunks_exact(w).enumerate() {
        for (x, pixels) in row.chunks(step).enumerate() {
            let extent = &mut bounds[(y / step) * cols + x];
            for &value in pixels {
                extent.include(value);
            }
        }
    }
    let mut active = filled(cols * rows, false)?;
    for y in 0..rows {
        for x in 0..cols {
            let mut neighborhood = Bounds::EMPTY;
            for row in y.saturating_sub(1)..=(y + 1).min(rows - 1) {
                for col in x.saturating_sub(1)..=(x + 1).min(cols - 1) {
                    let tile = bounds[row * cols + col];
                    neighborhood.include(tile.low);
                    neighborhood.include(tile.high);
                }
            }
            active[y * cols + x] = neighborhood.high - neighborhood.low >= 10;
        }
    }
    Some(active)
}

fn models(
    guide: &Guide<'_>,
    matte: &[u8],
    active: &[bool],
    step: usize,
    anchors: Anchors,
) -> Option<Vec<Option<Appearance>>> {
    let cols = guide.width.div_ceil(step);
    let rows = guide.height.div_ceil(step);
    let mut result = filled((cols + 1) * (rows + 1), None)?;
    for y in 0..=rows {
        for x in 0..=cols {
            let used = (y.saturating_sub(1)..=y.min(rows - 1)).any(|row| {
                (x.saturating_sub(1)..=x.min(cols - 1)).any(|col| active[row * cols + col])
            });
            if used {
                result[y * (cols + 1) + x] = local_appearance(
                    guide,
                    matte,
                    (x * step).min(guide.width - 1),
                    (y * step).min(guide.height - 1),
                    step / 2,
                    anchors,
                );
            }
        }
    }
    Some(result)
}

struct Strip<'a> {
    prior: &'a [u8],
    top: usize,
    width: usize,
    height: usize,
}

impl Strip<'_> {
    fn extent(&self, x: usize, y: usize, radius: usize, center: u8) -> Bounds {
        let left = x.saturating_sub(radius);
        let right = (x + radius).min(self.width - 1);
        let top = (y.saturating_sub(radius) - self.top) * self.width;
        let row = (y - self.top) * self.width;
        let bottom = ((y + radius).min(self.height - 1) - self.top) * self.width;
        let mut bounds = Bounds { low: center, high: center };
        for index in [
            top + left, top + x, top + right, row + left, row + right,
            bottom + left, bottom + x, bottom + right,
        ] {
            bounds.include(self.prior[index]);
        }
        bounds
    }
}

fn appearance_adjustment(
    colors: [Option<Appearance>; 4],
    guide: &Guide<'_>,
    x: usize,
    y: usize,
    position: [f32; 2],
    prior: f32,
    brightest: Option<f32>,
) -> f32 {
    let [u, v] = position;
    let factors = [(1. - u) * (1. - v), u * (1. - v), (1. - u) * v, u * v];
    let rgb = guide.color(y * guide.width + x);
    let rgb = match brightest {
        Some(peak) => guide.without_bright_impulse(x, y, rgb, peak, 0.8),
        None => rgb,
    };
    let mut support = 0_f32;
    let mut delta = 0_f32;
    for (model, factor) in colors.into_iter().zip(factors) {
        if let Some(model) = model {
            support += factor;
            delta += factor * model.adjustment(rgb, prior);
        }
    }
    // A contaminated anchor window can drop out on the displaced side
    // of a ridge. Normalize the remaining reliable evidence, but do not
    // extrapolate from a corner with negligible spatial support.
    if brightest.is_some() { delta / support.max(0.5) } else { delta }
}

fn refine(guide: &Guide<'_>, matte: &mut [u8], scale: f32, selection: Selection) -> Option<()> {
    let (w, h) = (guide.width, guide.height);
    let sky = matches!(selection, Selection::Sky);
    let radius = ((if sky { 4. } else { 2. }) * scale).ceil().clamp(3., 96.) as usize;
    let step = (if sky { radius } else { 2 * radius }).max(16);
    let cols = w.div_ceil(step);
    let rows = h.div_ceil(step);
    let active = active_tiles(matte, w, h, step)?;
    if !active.iter().any(|&tile| tile) {
        return Some(());
    }
    let appearance = match selection.anchors() {
        Some(anchors) => models(guide, matte, &active, step, anchors)?,
        None => Vec::new(),
    };

    // Keep the unedited prior across tile boundaries with a rolling strip.
    // Memory for the stencil is bounded by the image width and band radius.
    let mut saved = filled((step + 2 * radius).min(h) * w, 0u8)?;
    let mut saved_top = 0;
    let mut saved_bottom = 0;
    for ty in 0..rows {
        let y0 = ty * step;
        let y1 = (y0 + step).min(h);
        let top = y0.saturating_sub(radius);
        let bottom = (y1 + radius).min(h);
        saved.copy_within((top - saved_top) * w..(saved_bottom - saved_top) * w, 0);
        saved[(saved_bottom - top) * w..(bottom - top) * w]
            .copy_from_slice(&matte[saved_bottom * w..bottom * w]);
        saved_top = top;
        saved_bottom = bottom;
        let strip = Strip { prior: &saved, top, width: w, height: h };

        for tx in 0..cols {
            if !active[ty * cols + tx] {
                continue;
            }
            let colors = if appearance.is_empty() {
                [None; 4]
            } else {
                let offset = ty * (cols + 1) + tx;
                let colors = [
                    appearance[offset], appearance[offset + 1],
                    appearance[offset + cols + 1], appearance[offset + cols + 2],
                ];
                if colors.iter().all(Option::is_none) {
                    continue;
                }
                colors
            };
            let brightest = if matches!(selection, Selection::Sky) {
                colors.iter().flatten().map(|model| model.brightest).reduce(f32::max)
            } else {
                None
            };
            let x0 = tx * step;
            for y in y0..y1 {
                let v = (y - y0) as f32 / step as f32;
                for x in x0..(x0 + step).min(w) {
                    let index = y * w + x;
                    let weight = matte[index];
                    let outer = strip.extent(x, y, radius, weight);
                    // Tiny fluctuations within a broad soft range are often
                    // compression or sky grain. Only snap a supported contour.
                    let reach = match selection {
                        // A hard ridge may be displaced by several coarse pixels.
                        // Feather by distance to the actual prior transition,
                        // avoiding a second horizontal step at a fixed radius.
                        Selection::Sky => {
                            let mut influence = 0_f32;
                            for d in 1..=radius {
                                let contrast = strip.extent(x, y, d, weight).span();
                                if contrast <= 0.035 { continue; }
                                let distance = (radius + 1 - d) as f32 / radius as f32;
                                influence = influence.max(smoothstep(distance * 2.5)
                                    * smoothstep((contrast - 0.035) / 0.13));
                                if influence >= 1. { break; }
                            }
                            influence
                        }
                        Selection::Light { .. } | Selection::Chroma { .. } =>
                            smoothstep((outer.span() - 0.12) / 0.24),
                        _ => smoothstep((outer.span() - 0.035) / 0.13),
                    };
                    if reach == 0. {
                        continue;
                    }
                    let blend = if sky {
                        reach
                    } else {
                        let inner = strip.extent(x, y, radius.div_ceil(2), weight);
                        reach * (0.4 + 0.6 * smoothstep(inner.span() / 0.20))
                    };
                    let prior = f32::from(weight) / 255.;
                    let low = f32::from(outer.low) / 255.;
                    let high = f32::from(outer.high) / 255.;
                    let estimate = match selection {
                        Selection::Sky | Selection::Brush => {
                            let u = (x - x0) as f32 / step as f32;
                            let model_prior = if matches!(selection, Selection::Brush) {
                                (prior - low) / outer.span()
                            } else {
                                prior
                            };
                            let classification = appearance_adjustment(
                                colors, guide, x, y, [u, v], model_prior, brightest,
                            );
                            if matches!(selection, Selection::Brush) {
                                // Move the feather by at most its own two-pixel
                                // alpha change, keeping the painted flow and flat fill.
                                let small = strip.extent(x, y, 2, weight);
                                let positive = f32::from(small.high - weight) / 255.;
                                let negative = f32::from(weight - small.low) / 255.;
                                (classification * outer.span()).clamp(-negative, positive) + prior
                            } else {
                                (prior + classification).clamp(0., 1.)
                            }
                        }
                        _ => selection.range(guide.color(index)),
                    };
                    let estimate = if matches!(selection, Selection::Sky) {
                        estimate
                    } else {
                        estimate.clamp(low, high)
                    };
                    matte[index] = ((prior + (estimate - prior) * blend) * 255.).round() as u8;
                }
            }
        }
    }
    Some(())
}

fn disjoint(source: *const u8, source_len: usize, dest: *mut u8, dest_len: usize) -> bool {
    let s = source as usize;
    let d = dest as usize;
    match (s.checked_add(source_len), d.checked_add(dest_len)) {
        (Some(s_end), Some(d_end)) => s_end <= d || d_end <= s,
        _ => false,
    }
}

/// Refine a projected matte using same-orientation neutral RGB16LE. The
/// parameters are low, high, softness, red, green, blue and color tolerance.
/// # Safety
/// All pointers reference initialized storage of the specified lengths. The
/// matte must be exclusively writable for the duration of the call.
#[no_mangle]
pub unsafe extern "C" fn tc_refine_v27(
    rgb: *const u8, bytes: usize, w: usize, h: usize,
    matte: *mut u8, n: usize, scale: f32, kind: i32, params: *const f32, len: usize,
) -> i32 {
    if rgb.is_null() || matte.is_null() || params.is_null()
        || !(1..=65535).contains(&w) || !(1..=65535).contains(&h)
        || w.checked_mul(h) != Some(n) || n > MAX_PIXELS || n.checked_mul(6) != Some(bytes)
        || !(1.0..=128.0).contains(&scale) || len != 7
        || (params as usize) % std::mem::align_of::<f32>() != 0
        || !disjoint(rgb, bytes, matte, n)
        || !disjoint(params.cast(), 7 * std::mem::size_of::<f32>(), matte, n)
    {
        return 0;
    }
    let values: [f32; 7] = unsafe { params.cast::<[f32; 7]>().read() };
    let [low, high, soft, r, g, b, tolerance] = values;
    if !values.iter().all(|p| (0.0..=1.0).contains(p)) || low > high {
        return 0;
    }
    let selection = match kind {
        0 => Selection::Sky,
        3 => Selection::Brush,
        4 => Selection::Light { low, high, soft },
        5 => Selection::Chroma { target: luma_chroma([r, g, b]), tolerance, soft },
        _ => return 0,
    };
    let guide = Guide {
        bytes: unsafe { std::slice::from_raw_parts(rgb, bytes) },
        width: w,
        height: h,
        stride: 6,
    };
    let matte = unsafe { std::slice::from_raw_parts_mut(matte, n) };
    i32::from(refine(&guide, matte, scale, selection).is_some())
}


#[cfg(test)]
mod tests {
    use super::tc_refine_v27;

    const W: usize = 98;
    const H: usize = 72;
    const RIDGE: usize = 38;
    const DEFAULT: [f32; 7] = [0., 1., 0., 0., 0., 0., 0.];

    fn rgb16(sample: impl Fn(usize, usize) -> [u16; 3]) -> Vec<u8> {
        (0..W * H)
            .flat_map(|i| sample(i % W, i / W))
            .flat_map(u16::to_le_bytes)
            .collect()
    }

    fn projected(weight: impl Fn(usize) -> u8) -> Vec<u8> {
        (0..W * H).map(|i| weight(i / W)).collect()
    }

    fn call(rgb: &[u8], weights: &mut [u8], kind: i32, params: [f32; 7]) -> i32 {
        unsafe {
            tc_refine_v27(
                rgb.as_ptr(), rgb.len(), W, H, weights.as_mut_ptr(), weights.len(), 4.,
                kind, params.as_ptr(), params.len(),
            )
        }
    }

    fn error(matte: &[u8], expect: impl Fn(usize, usize) -> u8) -> u32 {
        matte.iter().enumerate().map(|(i, &a)| {
            u32::from(a.abs_diff(expect(i % W, i / W)))
        }).sum()
    }

    #[test]
    fn sky_recovers_dark_branches_and_a_spire_with_a_faint_star() {
        let ground = |x: usize, y: usize| {
            y >= RIDGE + (x / 18) % 3 - 1
                || (x == 30 && (RIDGE - 5..=RIDGE).contains(&y))
                || ((27..=33).contains(&x) && y == RIDGE - 4 + x.abs_diff(30) / 2)
                || ((61..=77).contains(&x) && y >= RIDGE - 3)
                || (x == 71 && (RIDGE - 6..RIDGE - 3).contains(&y))
        };
        let sky = [1980, 2220, 2780];
        let land = [1370, 1460, 1610];
        let star = (48, RIDGE - 2);
        let guide = rgb16(|x, y| {
            if (x, y) == star {
                [2180, 2600, 3420]
            } else if ground(x, y) {
                land
            } else {
                sky
            }
        });
        let prior = projected(|y| (128 + (RIDGE as i32 - y as i32) * 42).clamp(0, 255) as u8);
        let mut refined = prior.clone();
        assert_eq!(call(&guide, &mut refined, 0, DEFAULT), 1);
        let expected = |x, y| if ground(x, y) { 0 } else { 255 };
        assert!(error(&refined, expected) * 3 < error(&prior, expected));
        assert!(refined[(RIDGE - 4) * W + 30] < 50);
        assert!(refined[(RIDGE - 5) * W + 71] < 65);
        assert!(refined[star.1 * W + star.0] > 242);
        assert_eq!(&refined[..(RIDGE - 14) * W], &prior[..(RIDGE - 14) * W]);
        assert_eq!(&refined[(RIDGE + 14) * W..], &prior[(RIDGE + 14) * W..]);
        let mut repeated = prior;
        assert_eq!(call(&guide, &mut repeated, 0, DEFAULT), 1);
        assert_eq!(refined, repeated);
    }

    #[test]
    fn displaced_ridge_has_no_second_step_inside_the_recovery_band() {
        let guide=rgb16(|_, y| if y<RIDGE-8 { [11500;3] } else { [1700;3] });
        let mut matte=projected(|y| if y<RIDGE {255} else {0});
        assert_eq!(call(&guide,&mut matte,0,DEFAULT),1);
        for y in RIDGE-8..RIDGE {
            assert!(matte[y*W+48]<30,"ghost ridge {}, alpha {}",y,matte[y*W+48]);
        }
        assert!(matte[(RIDGE-9)*W+48]>240);
    }

    #[test]
    fn range_interprets_rgb16_only_around_existing_coverage() {
        let selected = |x, y| (y < RIDGE && !(x == 30 && y >= RIDGE - 3)) || (x == 65 && y < RIDGE + 3);
        let target = [32_000, 23_000, 20_000];
        let guide = rgb16(|x, y| {
            if (x, y) == (15, 10) || !selected(x, y) {
                [14_000, 12_000, 15_000]
            } else {
                target
            }
        });
        let prior = projected(|y| (128 + (RIDGE as i32 - y as i32) * 52).clamp(0, 255) as u8);
        let expected = |x, y| if selected(x, y) { 255 } else { 0 };
        for (kind, params) in [
            (4, [0.32, 0.42, 0.01, 0., 0., 0., 0.]),
            (5, [0., 1., 0.01, 32_000. / 65535., 23_000. / 65535., 20_000. / 65535., 0.015]),
        ] {
            let mut refined = prior.clone();
            assert_eq!(call(&guide, &mut refined, kind, params), 1);
            // The remote inconsistent color cannot cut a new hole in the mask.
            assert_eq!(refined[10 * W + 15], 255);
            assert_eq!(refined[(RIDGE + 25) * W + 65], 0);
            assert!(refined[(RIDGE - 2) * W + 30] < 35);
            assert!(refined[(RIDGE + 1) * W + 65] > 220);
            let band = (RIDGE - 5) * W..(RIDGE + 6) * W;
            let band_error = |matte: &[u8]| -> u32 {
                band.clone().map(|i| u32::from(matte[i].abs_diff(expected(i % W, i / W)))).sum()
            };
            assert!(band_error(&refined) * 3 < band_error(&prior));
        }
    }

    #[test]
    fn feathered_brush_can_move_with_color_without_hardening() {
        let prior = projected(|y| (80 + (RIDGE as i32 - y as i32) * 10).clamp(0, 160) as u8);
        let textured = rgb16(|_, y| if y < RIDGE + 2 { [24_000; 3] } else { [8_000; 3] });
        let mut refined = prior.clone();
        assert_eq!(call(&textured, &mut refined, 3, DEFAULT), 1);
        assert!(refined[(RIDGE + 1) * W + 40] >= prior[(RIDGE + 1) * W + 40] + 8);
        assert!(refined.iter().all(|&weight| weight <= 160));
        for y in 0..H {
            let index = y * W + 40;
            assert!(refined[index].abs_diff(prior[index]) <= 20);
            if (RIDGE - 5..RIDGE + 5).contains(&y) {
                assert!((0..160).contains(&refined[index]) && refined[index] > 0);
            }
        }
        assert_eq!(&refined[..20 * W], &prior[..20 * W]);
        let flat = rgb16(|_, _| [24_000; 3]);
        let mut unchanged = prior.clone();
        assert_eq!(call(&flat, &mut unchanged, 3, DEFAULT), 1);
        assert_eq!(unchanged, prior);
    }

    #[test]
    fn rejects_invalid_input_before_writing_and_preserves_uniform_mattes() {
        let guide = rgb16(|_, y| [if y < RIDGE { 20_000 } else { 10_000 }; 3]);
        let mut matte = vec![255; W * H];
        assert_eq!(call(&guide, &mut matte, 0, DEFAULT), 1);
        assert_eq!(call(&guide[..guide.len() - 1], &mut matte, 0, DEFAULT), 0);
        assert_eq!(call(&guide, &mut matte, 2, DEFAULT), 0);
        let mut params = DEFAULT;
        params[2] = f32::NAN;
        assert_eq!(call(&guide, &mut matte, 5, params), 0);
        assert!(matte.iter().all(|&weight| weight == 255));
    }
}

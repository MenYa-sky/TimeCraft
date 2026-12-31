use std::{mem, slice, sync::OnceLock, thread};

const VIDEO_WIDTH: usize = 3840;
const VIDEO_HEIGHT: usize = 2160;
const MAX_SOURCE_EDGE: usize = 65_535;
const MAX_SOURCE_PIXELS: usize = 105_000_000;
const CURVE_MAX: usize = u16::MAX as usize;

type Rgb = [f32; 3];
type Yuv = [f32; 3];

struct TransferCurves {
    srgb_to_linear: Vec<f32>,
    linear_to_bt709: Vec<f32>,
}

fn transfer_curves() -> &'static TransferCurves {
    static CURVES: OnceLock<TransferCurves> = OnceLock::new();
    CURVES.get_or_init(|| {
        let levels = (0..=CURVE_MAX).map(|i| i as f32 / CURVE_MAX as f32);
        TransferCurves {
            srgb_to_linear: levels
                .clone()
                .map(|value| {
                    if value <= 0.04045 {
                        value / 12.92
                    } else {
                        ((value + 0.055) / 1.055).powf(2.4)
                    }
                })
                .collect(),
            linear_to_bt709: levels
                .map(|value| {
                    if value < 0.018 {
                        4.5 * value
                    } else {
                        1.099 * value.powf(0.45) - 0.099
                    }
                })
                .collect(),
        }
    })
}

fn bt709_pixel(linear: Rgb, curve: &[f32]) -> Yuv {
    let [r, g, b] = linear.map(|channel| {
        let position = channel.clamp(0.0, 1.0) * CURVE_MAX as f32;
        let index = (position as usize).min(CURVE_MAX - 1);
        let fraction = position - index as f32;
        curve[index] + (curve[index + 1] - curve[index]) * fraction
    });
    let y = 0.2126 * r + 0.7152 * g + 0.0722 * b;
    [y, (b - y) / 1.8556, (r - y) / 1.5748]
}

#[derive(Clone, Copy)]
struct Tap {
    pixel: usize,
    weight: f32,
}

/// Each destination coordinate covers a consecutive range of the shared taps.
/// Empty ranges correspond to black bars. Partial edge coverage blends with black.
struct Axis {
    starts: Vec<usize>,
    taps: Vec<Tap>,
}

impl Axis {
    fn new(source: usize, target: usize, scale: f64) -> Self {
        let offset = (target as f64 - source as f64 * scale) * 0.5;
        let mut starts = Vec::with_capacity(target + 1);
        let mut taps = Vec::new();
        for dst in 0..target {
            starts.push(taps.len());
            let start = ((dst as f64 - offset) / scale).max(0.0);
            let end = (((dst + 1) as f64 - offset) / scale).min(source as f64);
            if end <= start {
                continue;
            }
            if scale < 1.0 {
                for pixel in start.floor() as usize..end.ceil() as usize {
                    let overlap = end.min((pixel + 1) as f64) - start.max(pixel as f64);
                    taps.push(Tap {
                        pixel,
                        weight: (overlap * scale) as f32,
                    });
                }
            } else {
                let center = ((start + end) * 0.5 - 0.5).clamp(0.0, (source - 1) as f64);
                let pixel = center.floor() as usize;
                let fraction = center - pixel as f64;
                let coverage = ((end - start) * scale).min(1.0);
                taps.push(Tap {
                    pixel,
                    weight: ((1.0 - fraction) * coverage) as f32,
                });
                if fraction > 0.0 {
                    taps.push(Tap {
                        pixel: pixel + 1,
                        weight: (fraction * coverage) as f32,
                    });
                }
            }
        }
        starts.push(taps.len());
        Self { starts, taps }
    }

    fn at(&self, dst: usize) -> &[Tap] {
        &self.taps[self.starts[dst]..self.starts[dst + 1]]
    }
}

fn add_weighted(sum: &mut Rgb, rgb: Rgb, weight: f32) {
    sum[0] += rgb[0] * weight;
    sum[1] += rgb[1] * weight;
    sum[2] += rgb[2] * weight;
}

struct Resampler<'a> {
    input: &'a [[u16; 3]],
    source_width: usize,
    horizontal: &'a Axis,
    vertical: &'a Axis,
    source_curve: &'a [f32],
    last_source_y: Option<usize>,
    horizontal_row: Vec<Rgb>,
}

impl Resampler<'_> {
    fn row(&mut self, y: usize, result: &mut [Rgb]) {
        result.fill([0.0; 3]);
        for tap in self.vertical.at(y) {
            if self.last_source_y != Some(tap.pixel) {
                let first = tap.pixel * self.source_width;
                let source = &self.input[first..first + self.source_width];
                for (x, target) in self.horizontal_row.iter_mut().enumerate() {
                    let mut sum = [0.0; 3];
                    for column in self.horizontal.at(x) {
                        let rgb = source[column.pixel]
                            .map(|channel| self.source_curve[u16::from_le(channel) as usize]);
                        add_weighted(&mut sum, rgb, column.weight);
                    }
                    *target = sum;
                }
                self.last_source_y = Some(tap.pixel);
            }
            for (target, &horizontal) in result.iter_mut().zip(&self.horizontal_row) {
                add_weighted(target, horizontal, tap.weight);
            }
        }
    }
}

#[derive(Clone, Copy)]
enum Depth {
    Eight,
    Ten,
}

impl Depth {
    fn bytes_per_sample(self) -> usize {
        match self {
            Self::Eight => 1,
            Self::Ten => 2,
        }
    }

    fn write(self, plane: &mut [u8], index: usize, x: usize, y: usize, value: f32, chroma: bool) {
        let (scale, offset) = if chroma { (224.0, 128.0) } else { (219.0, 16.0) };
        let code = value * scale + offset;
        match self {
            Self::Eight => {
                // Keep the dither fixed in output coordinates throughout the sequence.
                const BAYER: [[u8; 4]; 4] =
                    [[0, 8, 2, 10], [12, 4, 14, 6], [3, 11, 1, 9], [15, 7, 13, 5]];
                let threshold = (f32::from(BAYER[y % 4][x % 4]) + 0.5) / 16.0;
                plane[index] = (code + threshold) as u8;
            }
            Self::Ten => {
                let code = (code * 4.0).round() as u16;
                let start = index * 2;
                plane[start..start + 2].copy_from_slice(&code.to_le_bytes());
            }
        }
    }
}

fn convert(
    input: &[[u16; 3]],
    source: (usize, usize),
    target: (usize, usize),
    fill: bool,
    depth: Depth,
    output: &mut [u8],
) {
    // Leave cores for RAW processing and the encoder. Small frames do not
    // benefit from starting workers.
    let workers = if target.0 * target.1 >= 1920 * 1080 {
        thread::available_parallelism().map_or(1, |count| count.get().min(4))
    } else {
        1
    };
    convert_with_workers(input, source, target, fill, depth, output, workers);
}

fn convert_with_workers(
    input: &[[u16; 3]],
    source: (usize, usize),
    target: (usize, usize),
    fill: bool,
    depth: Depth,
    output: &mut [u8],
    workers: usize,
) {
    let (sw, sh) = source;
    let (width, height) = target;
    let scale_x = width as f64 / sw as f64;
    let scale_y = height as f64 / sh as f64;
    let scale = if fill {
        scale_x.max(scale_y)
    } else {
        scale_x.min(scale_y)
    };
    let curves = transfer_curves();
    let horizontal = Axis::new(sw, width, scale);
    let vertical = Axis::new(sh, height, scale);
    let stride = width * depth.bytes_per_sample();

    let (luma, chroma) = output.split_at_mut(stride * height);
    let (cb, cr) = chroma.split_at_mut(stride * height / 4);
    let render_band = |first_y: usize, luma: &mut [u8], cb: &mut [u8], cr: &mut [u8]| {
        let mut resampler = Resampler {
            input,
            source_width: sw,
            horizontal: &horizontal,
            vertical: &vertical,
            source_curve: &curves.srgb_to_linear,
            last_source_y: None,
            horizontal_row: vec![[0.0; 3]; width],
        };
        let mut top = vec![[0.0; 3]; width];
        let mut bottom = vec![[0.0; 3]; width];
        for y in (0..luma.len() / stride).step_by(2) {
            resampler.row(first_y + y, &mut top);
            resampler.row(first_y + y + 1, &mut bottom);
            for x in (0..width).step_by(2) {
                let mut u = 0.0;
                let mut v = 0.0;
                for (row_index, row) in [top.as_slice(), bottom.as_slice()].into_iter().enumerate() {
                    let py = y + row_index;
                    for (column, &rgb) in row[x..x + 2].iter().enumerate() {
                        let px = x + column;
                        let [luma_value, cb_value, cr_value] =
                            bt709_pixel(rgb, &curves.linear_to_bt709);
                        depth.write(luma, py * width + px, px, first_y + py, luma_value, false);
                        u += cb_value;
                        v += cr_value;
                    }
                }
                let cx = x / 2;
                let cy = y / 2;
                let index = cy * (width / 2) + cx;
                depth.write(cb, index, cx, first_y / 2 + cy, u * 0.25, true);
                depth.write(cr, index, cx, first_y / 2 + cy, v * 0.25, true);
            }
        }
    };

    if workers == 1 {
        render_band(0, luma, cb, cr);
        return;
    }

    // Each row pair owns its Y rows and one row of each chroma plane.
    // Dither coordinates stay relative to the whole frame.
    let rows_per_band = (height / 2).div_ceil(workers) * 2;
    let band_bytes = stride * rows_per_band;
    let mut bands = luma
        .chunks_mut(band_bytes)
        .zip(cb.chunks_mut(band_bytes / 4))
        .zip(cr.chunks_mut(band_bytes / 4))
        .enumerate();
    let (_, ((first_luma, first_cb), first_cr)) = bands.next().unwrap();
    thread::scope(|scope| {
        let render_band = &render_band;
        for (band, ((luma, cb), cr)) in bands {
            scope.spawn(move || render_band(band * rows_per_band, luma, cb, cr));
        }
        render_band(0, first_luma, first_cb, first_cr);
    });
}

/// Converts tightly packed sRGB RGB16-LE to planar 3840x2160 BT.709 YUV420.
/// Fill 0 preserves the full image with black bars and fill 1 center crops.
///
/// # Safety
///
/// Input and output must be live buffers of the stated byte lengths during this
/// call. Input must be initialized and aligned for u16, and output must be writable.
#[no_mangle]
pub unsafe extern "C" fn tc_video_v12(
    input: *const [u16; 3],
    bytes: usize,
    sw: usize,
    sh: usize,
    fill: i32,
    depth: i32,
    output: *mut u8,
    len: usize,
) -> i32 {
    let depth = match depth {
        8 => Depth::Eight,
        10 => Depth::Ten,
        _ => return 0,
    };
    if !(1..=MAX_SOURCE_EDGE).contains(&sw)
        || !(1..=MAX_SOURCE_EDGE).contains(&sh)
        || !matches!(fill, 0 | 1)
        || input.is_null()
        || (input as usize) % mem::align_of::<[u16; 3]>() != 0
        || output.is_null()
    {
        return 0;
    }
    let pixels = sw * sh;
    if pixels > MAX_SOURCE_PIXELS
        || bytes != pixels * mem::size_of::<[u16; 3]>()
        || len != VIDEO_WIDTH * VIDEO_HEIGHT * 3 / 2 * depth.bytes_per_sample()
    {
        return 0;
    }

    let input_start = input as usize;
    let output_start = output as usize;
    let (Some(input_end), Some(output_end)) =
        (input_start.checked_add(bytes), output_start.checked_add(len))
    else {
        return 0;
    };
    if input_start < output_end && output_start < input_end {
        return 0;
    }

    let input = unsafe { slice::from_raw_parts(input, pixels) };
    let output = unsafe { slice::from_raw_parts_mut(output, len) };
    convert(input, (sw, sh), (VIDEO_WIDTH, VIDEO_HEIGHT), fill == 1, depth, output);
    1
}

#[cfg(test)]
mod tests {
    use super::*;

    const BLACK: [u16; 3] = [0; 3];
    const WHITE: [u16; 3] = [u16::MAX; 3];
    const RED: [u16; 3] = [u16::MAX, 0, 0];
    const BLUE: [u16; 3] = [0, 0, u16::MAX];

    fn frame(
        input: &[[u16; 3]],
        source: (usize, usize),
        target: (usize, usize),
        fill: bool,
        depth: Depth,
    ) -> Vec<u16> {
        let mut output = vec![0; target.0 * target.1 * 3 / 2 * depth.bytes_per_sample()];
        convert(input, source, target, fill, depth, &mut output);
        match depth {
            Depth::Eight => output.into_iter().map(u16::from).collect(),
            Depth::Ten => output
                .chunks_exact(2)
                .map(|bytes| u16::from_le_bytes([bytes[0], bytes[1]]))
                .collect(),
        }
    }

    #[test]
    fn rejects_invalid_ffi_arguments_before_reading_buffers() {
        let input = std::ptr::NonNull::<[u16; 3]>::dangling().as_ptr();
        let output = 4096usize as *mut u8;
        let output_len = 12_441_600;
        for (source, bytes, sw, sh, fill, depth, target, len) in [
            (std::ptr::null_mut(), 6, 1, 1, 0, 8, output, output_len),
            (input, 6, 1, 1, 0, 8, std::ptr::null_mut(), output_len),
            (1usize as *mut [u16; 3], 6, 1, 1, 0, 8, output, output_len),
            (input, 6, 1, 1, 0, 8, input.cast(), output_len),
            (input, 6, 0, 1, 0, 8, output, output_len),
            (input, 6, 65_536, 1, 0, 8, output, output_len),
            (input, 630_600_000, 10_000, 10_510, 0, 8, output, output_len),
            (input, 5, 1, 1, 0, 8, output, output_len),
            (input, 6, 1, 1, 2, 8, output, output_len),
            (input, 6, 1, 1, 0, 12, output, output_len),
            (input, 6, 1, 1, 0, 10, output, output_len),
        ] {
            assert_eq!(unsafe { tc_video_v12(source, bytes, sw, sh, fill, depth, target, len) }, 0);
        }
    }

    #[test]
    fn limited_range_neutral_gray_and_ten_bit_byte_order() {
        let gray = [32_768_u16.to_le(); 3];
        let input = [BLACK, gray, WHITE, gray];
        let codes = frame(&input, (2, 2), (2, 2), false, Depth::Ten);
        assert_eq!(codes, [64, 458, 940, 458, 512, 512]);
        let mut bytes = [0; 12];
        convert(&input, (2, 2), (2, 2), false, Depth::Ten, &mut bytes);
        assert_eq!(&bytes[4..8], &[0xac, 0x03, 0xca, 0x01]);
        let codes = frame(&input, (2, 2), (2, 2), false, Depth::Eight);
        assert_eq!(codes, [16, 115, 235, 114, 128, 128]);
    }

    #[test]
    fn bt709_chroma_is_centered_in_separate_cb_and_cr_planes() {
        let input = [RED, RED, BLUE, BLUE, RED, RED, BLUE, BLUE];
        let codes = frame(&input, (4, 2), (4, 2), false, Depth::Ten);
        assert_eq!(codes, [250, 250, 127, 127, 250, 250, 127, 127, 409, 960, 960, 471]);
        let mixed = frame(&[RED, RED, BLUE, BLUE], (2, 2), (2, 2), false, Depth::Ten);
        assert_eq!(&mixed[4..], &[685, 715]);
    }

    #[test]
    fn fit_preserves_aspect_and_fill_crops_the_center() {
        let source = [BLACK, WHITE, WHITE, BLACK, BLACK, WHITE, WHITE, BLACK];
        let fitted = frame(&source, (4, 2), (4, 4), false, Depth::Ten);
        assert_eq!(
            &fitted[..16],
            &[64, 64, 64, 64, 64, 940, 940, 64, 64, 940, 940, 64, 64, 64, 64, 64]
        );
        assert_eq!(
            frame(&source, (4, 2), (2, 2), true, Depth::Ten),
            [940, 940, 940, 940, 512, 512]
        );
    }

    #[test]
    fn row_bands_match_serial_bytes() {
        let target = (18, 20); // Four uneven bands, with a cut at y=6.
        for source in [(53, 35), (7, 13), (1, 71), (59, 1), (19, 19), (1, 1)] {
            let input: Vec<[u16; 3]> = (0..source.0 * source.1)
                .map(|i: usize| {
                    [i * 32749, i * 10937 + 32768, i * 5839 + 53119]
                        .map(|sample| (sample as u16).to_le())
                })
                .collect();
            for fill in [false, true] {
                for depth in [Depth::Eight, Depth::Ten] {
                    let len = target.0 * target.1 * 3 / 2 * depth.bytes_per_sample();
                    let mut serial = vec![0; len];
                    let mut parallel = vec![255; len];
                    convert_with_workers(&input, source, target, fill, depth, &mut serial, 1);
                    convert_with_workers(&input, source, target, fill, depth, &mut parallel, 4);
                    assert!(serial == parallel, "source={source:?}, fill={fill}, len={len}");
                }
            }
        }
    }

    #[test]
    fn downsample_box_and_upsample_bilinear_in_linear_light() {
        let source = [BLACK, WHITE].repeat(8);
        let reduced = frame(&source, (4, 4), (2, 2), false, Depth::Ten);
        assert_eq!(&reduced[..4], &[682, 682, 682, 682]);
        let enlarged = frame(&[BLACK, WHITE], (2, 1), (4, 2), false, Depth::Ten);
        assert_eq!(&enlarged[..4], &[64, 493, 823, 940]);
        assert_eq!(&enlarged[..4], &enlarged[4..8]);
    }
}

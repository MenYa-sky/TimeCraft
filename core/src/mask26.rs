//! Frozen timelapse mask endpoints, brush corrections, and coverage rasterization.
use std::mem::size_of;
use super::{mask24, Guide};
use super::super::{disjoint_guide, master::{axis, sample_value}};

const MAX_EDGE: usize = 1280;
const MAX_FULL_ENDPOINT_BYTES: usize = 768_000_000;

#[derive(Clone, Copy)]
pub(in super::super) struct CoverageInput {
    pub maps: *const u8,
    pub len: usize,
    pub w: usize,
    pub h: usize,
    pub mix: *const f32,
    pub nmix: usize,
}

impl CoverageInput {
    pub(in super::super) fn disjoint(self, out: *mut u8, bytes: usize) -> bool {
        self.nmix.checked_mul(size_of::<f32>()).is_some_and(|mix_bytes| {
            (self.len == 0 || disjoint_guide(self.maps, self.len, out, bytes))
                && (mix_bytes == 0 || disjoint_guide(self.mix.cast(), mix_bytes, out, bytes))
        })
    }

    pub(super) unsafe fn read<'a>(
        self, count: usize, target_w: usize, target_h: usize, full_size: bool,
    ) -> Option<impl Iterator<Item = Coverage<'a>>> {
        let Self { maps, len, w, h, mix, nmix } = self;
        let valid_grid = if full_size {
            w == target_w && h == target_h && len <= MAX_FULL_ENDPOINT_BYTES
        } else {
            (1..=MAX_EDGE).contains(&w) && (1..=MAX_EDGE).contains(&h)
        };
        let (planes, blends): (&[u8], &[f32]) = if count == 0 {
            let empty_grid = if full_size {
                w == 0 && h == 0 && maps.is_null() && mix.is_null()
            } else {
                valid_grid || (w == 0 && h == 0)
            };
            if len != 0 || nmix != 0 || !empty_grid {
                return None;
            }
            (&[], &[])
        } else {
            if !valid_grid || maps.is_null() || mix.is_null() || !mix.is_aligned()
                || (2 * w * h).checked_mul(count) != Some(len) || nmix != count
            {
                return None;
            }
            (std::slice::from_raw_parts(maps, len), std::slice::from_raw_parts(mix, nmix))
        };
        let pixels = w * h;
        Some(planes.chunks_exact((2 * pixels).max(1)).zip(blends.iter().copied()).map(
            move |(endpoints, mix)| {
                let (left, right) = endpoints.split_at(pixels);
                Coverage { left, right, mix, w, h, target_w, target_h, full_size }
            },
        ))
    }
}

pub(super) struct Coverage<'a> {
    left: &'a [u8],
    right: &'a [u8],
    pub(super) mix: f32,
    w: usize,
    h: usize,
    target_w: usize,
    target_h: usize,
    full_size: bool,
}

impl Coverage<'_> {
    fn sample(&self, plane: &[u8], x: usize, y: usize) -> f32 {
        if self.full_size {
            return f32::from(plane[y * self.w + x]);
        }
        let u = axis(x, self.w, self.target_w);
        let v = axis(y, self.h, self.target_h);
        sample_value(plane, self.w, u, v, true)
    }

    pub(super) fn weight(&self, x: usize, y: usize) -> f32 {
        let sample = |plane| self.sample(plane, x, y);
        if self.mix == 0. {
            return sample(self.left) / 255.;
        }
        if self.mix == 1. {
            return sample(self.right) / 255.;
        }
        let left = sample(self.left);
        (left + self.mix * (sample(self.right) - left)) / 255.
    }

    // The two planes give the additive floor and the multiplier for the
    // shape's current coverage, before creative opacity or stack feathering.
    pub(super) fn correct(&self, x: usize, y: usize, weight: f32) -> f32 {
        let (add, keep) = if self.w == self.target_w && self.h == self.target_h {
            let i = y * self.w + x;
            (f32::from(self.left[i]), f32::from(self.right[i]))
        } else {
            (self.sample(self.left, x, y), self.sample(self.right, x, y))
        };
        (add / 255.).max(weight * (keep / 255.))
    }
}

#[derive(Default)]
pub(in super::super) struct LegacyGradients<'a> {
    pairs: [Option<Coverage<'a>>; 2],
}

impl<'a> LegacyGradients<'a> {
    pub(super) fn from_pairs(pairs: impl Iterator<Item = Coverage<'a>>) -> Option<Self> {
        let mut result = Self::default();
        for pair in pairs {
            let layer = match pair.mix {
                -2. if !result.has(0) && !result.has(1) => 0,
                -4. if !result.has(1) => 1,
                _ => return None,
            };
            result.pairs[layer] = Some(pair);
        }
        Some(result)
    }

    pub(in super::super) unsafe fn read_selected(
        input: CoverageInput, w: usize, h: usize, layer: usize,
    ) -> Option<Self> {
        if input.nmix > 1 {
            return None;
        }
        let gradients = Self::from_pairs(input.read(input.nmix, w, h, true)?)?;
        (input.nmix == 0 || gradients.has(layer)).then_some(gradients)
    }

    pub(in super::super) fn has(&self, layer: usize) -> bool {
        self.pairs[layer].is_some()
    }

    pub(in super::super) fn any(&self) -> bool {
        self.has(0) || self.has(1)
    }

    pub(in super::super) fn weight(&self, layer: usize, x: usize, y: usize, original: f32) -> f32 {
        self.pairs[layer].as_ref().map_or(original, |pair| pair.correct(x, y, original))
    }
}

/// Apply one V25 brush, luminance, color, or edge-aware brush operation.
/// # Safety
/// The caller pins a neutral BGRA8 guide, one packed operation, and a
/// distinct initialized coverage byte per pixel for the synchronous call.
#[no_mangle]
pub unsafe extern "C" fn tc_coverage_v26(
    guide: *const u8, bytes: usize, w: usize, h: usize, ops: *const f32, len: usize,
    plane: *mut u8, n: usize,
) -> i32 {
    if !(1..=MAX_EDGE).contains(&w) || !(1..=MAX_EDGE).contains(&h) || bytes != 4 * w * h
        || n != w * h || plane.is_null() || !disjoint_guide(guide, bytes, plane, n)
    {
        return 0;
    }
    let Some(guide) = Guide::read(guide, bytes, w, h) else { return 0 };
    let Some(op) = mask24::read_coverage(ops, len, w, h) else { return 0 };
    for (y, row) in std::slice::from_raw_parts_mut(plane, n).chunks_exact_mut(w).enumerate() {
        for (x, value) in row.iter_mut().enumerate() {
            let current = f32::from(*value) / 255.;
            *value = (op.apply(current, x, y, Some(guide)) * 255.).round() as u8;
        }
    }
    1
}

#[cfg(test)]
mod tests {
    use super::*;
    use super::super::{RecordVersion, Tracks};

    #[test]
    fn guided_operations_match_v25_before_track_opacity() {
        let (w, h) = (16, 8);
        let guide: Vec<_> = (0..w * h).map(|i| {
            if i % w == 8 { [8_u8, 8, 8, 255] } else { [77, 62, 47, 255] }
        }).collect();
        let luma = [3., 1., 4., 0.2, 0.3, 0., 0., 0., 0., 1., 0.];
        let erase_color = [3., 2., 5., 47. / 255., 62. / 255., 77. / 255., 0.,
            0., 0., 0.5, 0.];
        let brush = [3., 1., 3., 0., 0., 0.25, 1., 0., 0.5, 1., 1., 0.5, 0.5];
        let edge = [3., 3., 6., 47. / 255., 62. / 255., 0.5, 77. / 255., 0.15,
            0.25, 1., 2., 5.5 / 16., 0.5, 12.5 / 16., 0.5];
        let operations = [&luma[..], &erase_color, &brush, &edge];
        let mut records = [[0.; 78]; 4];
        let record = super::super::super::tests::advanced_record;
        for row in &mut records[..3] {
            row[..56].copy_from_slice(&record(0., 0.));
        }
        records[3][..56].copy_from_slice(&record(0., 3.));
        let mut plane = vec![0; w * h];
        let raster = |buffer: &mut [u8], operation: &[f32], bytes| unsafe {
            tc_coverage_v26(guide.as_ptr().cast(), bytes, w, h, operation.as_ptr(), operation.len(),
                buffer.as_mut_ptr(), buffer.len())
        };
        let mut stream = Vec::new();
        for op in operations {
            assert_eq!(raster(&mut plane, op, guide.len() * 4), 1);
            stream.extend_from_slice(op);
            let tracks = unsafe {
                Tracks::decode_photo_mask(records.as_ptr().cast(), records.len(), w, h,
                    (stream.as_ptr(), stream.len()), Some((guide.as_ptr().cast(), guide.len() * 4)))
            }.unwrap();
            for (i, &coverage) in plane.iter().enumerate() {
                let expected = (tracks.overlay(3, i % w, i / w, None).0 * 2. * 255.).round() as u8;
                assert!(coverage.abs_diff(expected) <= 1);
            }
        }
        assert!(plane[4 * w + 5] > 0);
        assert_eq!(plane[4 * w + 10], 0);
        let unchanged = plane.clone();
        assert_eq!(raster(&mut plane, &luma[..10], guide.len() * 4), 0);
        assert_eq!(raster(&mut plane, &[luma, luma].concat(), guide.len() * 4), 0);
        assert_eq!(raster(&mut plane, &luma, guide.len() * 8), 0);
        assert_eq!(plane, unchanged);
        assert!(unsafe {
            Tracks::decode(records.as_ptr().cast(), records.len(), w, h, RecordVersion::V22)
        }.is_none());
        let mut alias = guide.clone();
        let ptr = alias.as_mut_ptr().cast::<u8>();
        assert_eq!(unsafe {
            tc_coverage_v26(ptr, guide.len() * 4, w, h, luma.as_ptr(), luma.len(), ptr, w * h)
        }, 0);
    }
}

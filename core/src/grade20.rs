//! Ordered color adjustments in linear BGR, with display-space curves and HSL.
use std::sync::OnceLock;
#[path = "grade21.rs"]
mod grade21;
use grade21::Controls;
pub(super) use grade21::DetailMap;
#[path = "grade22.rs"]
mod grade22;
pub(super) use grade22::Neighborhood;
#[path = "mask24.rs"]
mod mask24;
#[path = "mask25.rs"]
mod mask25;
#[path = "mask26.rs"]
mod mask26;
use mask25::Guide;
pub(super) use mask26::{CoverageInput, LegacyGradients};

#[derive(Clone, Copy)]
pub(super) enum RecordVersion {
    V20,
    V21,
    V22,
    V23Photo,
    V24,
    V26,
    V27,
}

const STRIDE: usize = 56;
pub(super) const MAX_TRACKS: usize = 35;
const PROJECTION_RECORD: f32 = -38.;

impl RecordVersion {
    pub(super) fn stride(self) -> usize {
        STRIDE + match self {
            Self::V20 => 0,
            Self::V21 => grade21::EXTRA,
            _ => grade21::EXTRA + grade22::EXTRA,
        }
    }

    fn supports_projection(self) -> bool {
        !matches!(self, Self::V23Photo | Self::V24)
    }
}
const IDENTITY: [f32; 5] = [0., 0.25, 0.5, 0.75, 1.];
const HUES: [f32; 8] = [0., 30., 60., 120., 180., 240., 270., 315.];

#[derive(Clone, Copy)]
pub(super) enum Layer {
    Global,
    Sky,
    Ground,
}

enum Shape {
    Full,
    Empty,
    Linear { center: [f32; 2], normal: [f32; 2] },
    Radial {
        center: [f32; 2],
        axes: [[f32; 2]; 2],
        feather: f32,
    },
}

const MIN_PROJECTION_DENOMINATOR: f64 = 0.001;

struct MaskTransform([f64; 8]);

impl MaskTransform {
    fn decode(values: &[f32], affine: bool) -> Option<Self> {
        let matrix = std::array::from_fn(|i| f64::from(values[i]));
        if matrix.iter().any(|x| !x.is_finite()) || (affine && matrix[6..] != [0., 0.]) {
            return None;
        }
        let [a, b, c, d, e, f, g, h] = matrix;
        let terms = [a * (e - f * h), b * (f * g - d), c * (d * h - e * g)];
        let scale: f64 = terms.iter().map(|x| x.abs()).sum();
        if terms.iter().sum::<f64>().abs() <= 16. * f64::EPSILON * scale {
            return None;
        }
        Some(Self(matrix))
    }

    fn map(&self, [x, y]: [f64; 2]) -> Option<[f64; 2]> {
        let [a, b, c, d, e, f, g, h] = self.0;
        let denominator = g * x + h * y + 1.;
        if denominator <= MIN_PROJECTION_DENOMINATOR {
            return None;
        }
        let inv = denominator.recip();
        let point = [(a * x + b * y + c) * inv, (d * x + e * y + f) * inv];
        point.iter().all(|coord| coord.abs() <= 1_000_000.).then_some(point)
    }
}

struct LensProjection {
    k: f64,
    inverse_aspect: f64,
    before: MaskTransform,
    after: MaskTransform,
}

impl LensProjection {
    fn decode(record: &[f32]) -> Option<Self> {
        if !(-2.6..0.).contains(&record[10]) || !(0.5..=3.).contains(&record[11])
            || record[28..].iter().any(|&x| x != 0.)
        {
            return None;
        }
        Some(Self {
            k: f64::from(record[10]),
            inverse_aspect: f64::from(record[11]).recip(),
            before: MaskTransform::decode(&record[12..20], true)?,
            after: MaskTransform::decode(&record[20..28], true)?,
        })
    }

    fn radius_squared(&self, x: f64, y: f64) -> f64 {
        x * x + (y * self.inverse_aspect).powi(2)
    }

    fn to_virtual(&self, input: [f64; 2]) -> Option<[f64; 2]> {
        let [x, y] = self.before.map(input)?.map(|coord| coord - 0.5);
        let denominator = 1. + self.k * self.radius_squared(x, y);
        if denominator <= MIN_PROJECTION_DENOMINATOR {
            return None;
        }
        Some([0.5 + x / denominator, 0.5 + y / denominator])
    }

    fn from_virtual(&self, input: [f64; 2]) -> Option<[f64; 2]> {
        let [x, y] = input.map(|coord| coord - 0.5);
        let scale = 2. / (1. + (1. - 4. * self.k * self.radius_squared(x, y)).sqrt());
        self.after.map([0.5 + x * scale, 0.5 + y * scale])
    }
}

// Coefficients map a normalized output pixel center to the reference frame.
struct GradientProjection {
    inverse: MaskTransform,
    lens: Option<LensProjection>,
    frame: [f64; 2],
    step: [f64; 2],
}

impl GradientProjection {
    fn decode(record: &[f32], w: usize, h: usize) -> Option<Self> {
        if w == 0 || h == 0 {
            return None;
        }
        let inverse = MaskTransform::decode(&record[2..10], false)?;
        let lens = if record[10] == 0. {
            if record[11..].iter().any(|&x| x != 0.) {
                return None;
            }
            // A positive denominator at all corners rules out poles inside
            // the frame when the homography works directly in image space.
            for corner in [[0., 0.], [1., 0.], [0., 1.], [1., 1.]] {
                inverse.map(corner)?;
            }
            None
        } else {
            Some(LensProjection::decode(record)?)
        };
        let frame = [w as f64, h as f64];
        Some(Self { inverse, lens, frame, step: frame.map(f64::recip) })
    }

    fn pixel(&self, x: usize, y: usize) -> Option<[f32; 2]> {
        let input = [(x as f64 + 0.5) * self.step[0], (y as f64 + 0.5) * self.step[1]];
        let [u, v] = match &self.lens {
            Some(lens) => lens.from_virtual(self.inverse.map(lens.to_virtual(input)?)?)?,
            None => self.inverse.map(input)?,
        };
        Some([(u * self.frame[0]) as f32, (v * self.frame[1]) as f32])
    }
}

fn smoothstep(t: f32) -> f32 {
    let t = t.clamp(0., 1.);
    t * t * (3. - 2. * t)
}

impl Shape {
    fn new(v: &[f32], w: usize, h: usize) -> Self {
        match v[1] {
            0. => return Self::Full,
            3. => return Self::Empty,
            _ => {}
        }
        let (w, h) = (w as f32, h as f32);
        let center = [v[2] * w, v[3] * h];
        let (sin, cos) = v[6].to_radians().sin_cos();
        let ry = v[5] * h;
        if matches!(v[1], 1. | 4.) {
            let transition = 2. * ry * v[7];
            return Self::Linear {
                center,
                normal: [-sin / transition, cos / transition],
            };
        }
        let rx = v[4] * w;
        Self::Radial {
            center,
            axes: [[cos / rx, sin / rx], [-sin / ry, cos / ry]],
            feather: v[7],
        }
    }

    fn weight(&self, x: f32, y: f32) -> f32 {
        match *self {
            Self::Full => 1.,
            Self::Empty => 0.,
            Self::Linear { center: [cx, cy], normal: [nx, ny] } => {
                smoothstep(0.5 - ((x - cx) * nx + (y - cy) * ny))
            }
            Self::Radial { center: [cx, cy], axes: [[ax, ay], [bx, by]], feather } => {
                let (dx, dy) = (x - cx, y - cy);
                let u = dx * ax + dy * ay;
                let v = dx * bx + dy * by;
                let radius_squared = u * u + v * v;
                let inner = 1. - feather;
                if radius_squared <= inner * inner {
                    1.
                } else if radius_squared >= 1. {
                    0.
                } else {
                    smoothstep((1. - radius_squared.sqrt()) / feather)
                }
            }
        }
    }
}

fn valid_mask_geometry(v: &[f32], min_rx: f32) -> bool {
    v[2..4].iter().all(|p| (0. ..=1.).contains(p))
        && (min_rx..=2.).contains(&v[4])
        && (0.01..=2.).contains(&v[5])
        && (-180. ..=180.).contains(&v[6])
        && (0.01..=1.).contains(&v[7])
        && (0. ..=1.).contains(&v[8])
}

struct Curve {
    points: [f32; 5],
    tangents: [f32; 5],
}

impl Curve {
    fn new(points: &[f32]) -> Option<Self> {
        if points == IDENTITY {
            return None;
        }
        let points: [f32; 5] = points.try_into().expect("five curve points");
        let slope: [f32; 4] = std::array::from_fn(|i| points[i + 1] - points[i]);
        // A harmonic tangent for adjacent secants preserves each segment's
        // local bounds. At a peak or valley the tangent is horizontal.
        let tangents = std::array::from_fn(|i| match i {
            0 => slope[0],
            4 => slope[3],
            _ if slope[i - 1] * slope[i] <= 0. => 0.,
            _ => 2. * slope[i - 1] * slope[i] / (slope[i - 1] + slope[i]),
        });
        Some(Self { points, tangents })
    }

    fn sample(&self, x: f32) -> f32 {
        let x = x.clamp(0., 1.) * 4.;
        let i = (x as usize).min(3);
        let t = x - i as f32;
        let a = self.points[i];
        let b = self.points[i + 1];
        let gap = b - a;
        let (m, n) = (self.tangents[i], self.tangents[i + 1]);
        (a + t * (m + t * (3. * gap - 2. * m - n + t * (m + n - 2. * gap))))
            .clamp(a.min(b), a.max(b))
    }

    fn linear(&self, x: f32) -> f32 {
        // Retain raw highlight headroom and signed values outside the
        // editable interval.
        display_to_linear(self.sample(linear_to_display(x))) + (x - x.clamp(0., 1.))
    }
}

const TRANSFER_STEPS: usize = 16384;

fn interpolate_transfer(table: &[f32], x: f32) -> f32 {
    let x = x.clamp(0., 1.) * TRANSFER_STEPS as f32;
    let i = (x as usize).min(TRANSFER_STEPS - 1);
    table[i] + (x - i as f32) * (table[i + 1] - table[i])
}

fn linear_to_display(x: f32) -> f32 {
    static TABLE: OnceLock<Vec<f32>> = OnceLock::new();
    let table = TABLE.get_or_init(|| {
        (0..=TRANSFER_STEPS)
            .map(|i| crate::encoded(i as f32 / TRANSFER_STEPS as f32) / 255.)
            .collect()
    });
    interpolate_transfer(table, x)
}

fn display_to_linear(x: f32) -> f32 {
    static TABLE: OnceLock<Vec<f32>> = OnceLock::new();
    let table = TABLE.get_or_init(|| {
        (0..=TRANSFER_STEPS)
            .map(|i| {
                let s = i as f32 / TRANSFER_STEPS as f32;
                if s <= 0.04045 { s / 12.92 } else { ((s + 0.055) / 1.055).powf(2.4) }
            })
            .collect()
    });
    interpolate_transfer(table, x)
}

struct HueAdjustments {
    bands: [[f32; 3]; 8],
}

impl HueAdjustments {
    fn sample(&self, hue: f32) -> [f32; 3] {
        let right = HUES.partition_point(|&anchor| anchor <= hue);
        let a = right - 1;
        let b = right % HUES.len();
        let next = if b == 0 { 360. } else { HUES[b] };
        let t = smoothstep((hue - HUES[a]) / (next - HUES[a]));
        std::array::from_fn(|i| self.bands[a][i] + t * (self.bands[b][i] - self.bands[a][i]))
    }

    fn apply(&self, input: [f32; 3]) -> [f32; 3] {
        if input.iter().any(|c| !c.is_finite()) {
            return input;
        }
        let scale = input[0].max(input[1]).max(input[2]).max(1.);
        let [b, g, r] = input.map(|c| linear_to_display(c / scale));
        let max = r.max(g).max(b);
        let min = r.min(g).min(b);
        let chroma = max - min;
        if chroma <= 1e-6 {
            return input;
        }
        let light = (max + min) * 0.5;
        let mut hue = if max == r {
            (g - b) / chroma
        } else if max == g {
            (b - r) / chroma + 2.
        } else {
            (r - g) / chroma + 4.
        };
        hue = (hue * 60.).rem_euclid(360.).min(360.);
        let adjustment = self.sample(hue);
        if adjustment == [0.; 3] {
            return input;
        }
        // Taper color-selective changes at low chroma so gray and
        // very dark pixels do not pick up the hue of decoder noise.
        let strength = smoothstep(chroma / 0.04);
        let [dh, ds, dl] = adjustment.map(|v| v * strength);
        if [dh, ds, dl] == [0.; 3] {
            return input;
        }
        let range = 1. - (2. * light - 1.).abs();
        let saturation = (chroma / range.max(chroma)).min(1.);
        let saturation = (saturation * (1. + ds)).clamp(0., 1.);
        let light = light + dl * if dl < 0. { light } else { 1. - light };
        let hue = ((hue + dh).rem_euclid(360.) / 60.).min(6.);
        let c = (1. - (2. * light - 1.).abs()) * saturation;
        let k = c * (1. - (hue % 2. - 1.).abs());
        let m = light - c * 0.5;
        let bgr = match hue as u8 {
            0 => [0., k, c],
            1 => [0., c, k],
            2 => [k, c, 0.],
            3 => [c, k, 0.],
            4 => [c, 0., k],
            _ => [k, 0., c],
        };
        std::array::from_fn(|i| scale * display_to_linear(bgr[i] + m) + input[i].min(0.))
    }
}

struct Edit<'a> {
    parent: Layer,
    shape: Shape,
    projection: Option<GradientProjection>,
    operations: Vec<mask24::Operation>,
    coverage: Option<mask26::Coverage<'a>>,
    corrected_shape: bool,
    inverted: bool,
    opacity: f32,
    gain: [f32; 3],
    saturation: f32,
    curves: [Option<Curve>; 4],
    hsl: Option<HueAdjustments>,
    controls: Option<Controls>,
    fine: Option<grade22::Controls>,
}

pub(super) fn luma([b, g, r]: [f32; 3]) -> f32 {
    0.0722 * b + 0.7152 * g + 0.2126 * r
}

impl Edit<'_> {
    fn has_coverage(&self) -> bool {
        self.coverage.is_some() || self.inverted || !matches!(self.shape, Shape::Empty)
            || self.operations.iter().any(mask24::Operation::adds_coverage)
    }

    fn weight(&self, x: usize, y: usize, guide: Option<Guide<'_>>) -> f32 {
        if self.opacity == 0. {
            return 0.;
        }
        let shape = || {
            let point = match &self.projection {
                Some(map) => map.pixel(x, y),
                None => Some([x as f32 + 0.5, y as f32 + 0.5]),
            };
            point.map_or(0., |[px, py]| self.shape.weight(px, py))
        };
        let mut weight = match &self.coverage {
            Some(coverage) if self.corrected_shape => coverage.correct(x, y, shape()),
            Some(coverage) => coverage.weight(x, y),
            None => shape(),
        };
        for op in &self.operations {
            weight = op.apply(weight, x, y, guide);
        }
        self.opacity * if self.inverted { 1. - weight } else { weight }
    }

    fn neutral(&self) -> bool {
        self.opacity == 0.
            || (self.gain == [1.; 3] && self.saturation == 1.
                && self.curves.iter().all(Option::is_none) && self.hsl.is_none()
                && self.controls.is_none() && self.fine.is_none())
    }

    fn apply(&self, input: [f32; 3], weight: f32, detail: f32, fine: Option<grade22::Features>,
        remaining: &mut [f32; 2]) -> [f32; 3] {
        let corrected = self.fine.as_ref().map_or(input, |controls| controls.apply_layer(input, fine, weight, remaining));
        let mut rgb = std::array::from_fn(|i| corrected[i] * self.gain[i]);
        if self.saturation != 1. {
            let gray = luma(rgb);
            rgb = rgb.map(|c| gray + (c - gray) * self.saturation);
        }
        if let Some(curve) = &self.curves[0] {
            let y = luma(rgb);
            let adjusted = curve.linear(y);
            if adjusted < y && y > 0. {
                rgb = rgb.map(|c| c * (adjusted / y));
            } else {
                rgb = rgb.map(|c| c + (adjusted - y));
            }
        }
        for (c, curve) in rgb.iter_mut().zip(self.curves[1..].iter().rev()) {
            if let Some(curve) = curve {
                *c = curve.linear(*c);
            }
        }
        if let Some(hsl) = &self.hsl {
            rgb = hsl.apply(rgb);
        }
        if let Some(controls) = &self.controls {
            rgb = controls.apply(rgb, detail);
        }
        if weight == 1. {
            rgb
        } else {
            std::array::from_fn(|i| input[i] + weight * (rgb[i] - input[i]))
        }
    }
}

pub(super) struct Tracks<'a> {
    edits: Vec<Edit<'a>>,
    active: [Vec<usize>; 3],
    guide: Option<Guide<'a>>,
    legacy: LegacyGradients<'a>,
}

impl<'a> Tracks<'a> {
    /// Read one tightly packed, caller-owned float buffer and validate it before rendering.
    pub(super) unsafe fn decode(
        data: *const f32, count: usize, w: usize, h: usize, version: RecordVersion,
    ) -> Option<Self> {
        let max_count = if version.supports_projection() { 2 * MAX_TRACKS } else { MAX_TRACKS };
        if data.is_null() || !data.is_aligned() || !(1..=max_count).contains(&count) {
            return None;
        }
        let mut tracks = Self {
            edits: Vec::with_capacity(count.min(MAX_TRACKS)), active: Default::default(),
            guide: None, legacy: LegacyGradients::default(),
        };
        let stride = version.stride();
        let mut found_projection = false;
        for (i, record) in std::slice::from_raw_parts(data, count * stride).chunks_exact(stride).enumerate() {
            if record[0] == PROJECTION_RECORD {
                if !version.supports_projection() {
                    return None;
                }
                found_projection = true;
                let index = record[1] as usize;
                if record[1] != index as f32 {
                    return None;
                }
                let edit = tracks.edits.get_mut(index)?;
                if edit.projection.is_some() || !matches!(edit.shape, Shape::Linear { .. } | Shape::Radial { .. }) {
                    return None;
                }
                edit.projection = Some(GradientProjection::decode(record, w, h)?);
                continue;
            }
            if found_projection || i >= MAX_TRACKS {
                return None;
            }
            let (v, extra) = record.split_at(STRIDE);
            // A group can rotate its gradient centre outside the visible
            // frame. Only tagged render records have expanded spatial bounds.
            let animated = matches!(v[0], 10. | 11. | 12.) && !matches!(version, RecordVersion::V24)
                && matches!(v[1], 1. | 2. | 4. | 5.);
            let parent = match if animated { v[0] - 10. } else { v[0] } {
                0. => Layer::Global,
                1. => Layer::Sky,
                2. => Layer::Ground,
                _ => return None,
            };
            let brush = (matches!(version, RecordVersion::V24) && i >= 3
                || matches!(version, RecordVersion::V26 | RecordVersion::V27)) && v[1] == 3.;
            let corrected_shape = matches!(version, RecordVersion::V27) && matches!(v[1], 4. | 5.);
            let valid_geometry = if animated {
                v[2..4].iter().all(|p| (-1_000_000. ..=1_000_000.).contains(p))
                    && v[4..6].iter().all(|r| (0.00099..=16.).contains(r))
                    && (-180. ..=180.).contains(&v[6])
                    && (0.01..=1.).contains(&v[7])
                    && (0. ..=1.).contains(&v[8])
            } else {
                valid_mask_geometry(v, if brush { 0.0001 } else { 0.01 })
            };
            if !(brush || corrected_shape || matches!(v[1], 0. | 1. | 2.))
                || !valid_geometry
                || !(-3. ..=3.).contains(&v[9])
                || v[10..12].iter().any(|p| !(-1. ..=1.).contains(p))
                || v[12..32].iter().any(|p| !(0. ..=1.).contains(p))
                || v[32..].chunks_exact(3).any(|c| {
                    !(-60. ..=60.).contains(&c[0]) || c[1..].iter().any(|p| !(-1. ..=1.).contains(p))
                })
            {
                return None;
            }
            let warmth = 0.45 * v[10];
            let edit = Edit {
                parent,
                shape: Shape::new(v, w, h),
                projection: None,
                operations: Vec::new(),
                coverage: None,
                corrected_shape,
                inverted: false,
                opacity: v[8],
                gain: [(v[9] - warmth).exp2(), v[9].exp2(), (v[9] + warmth).exp2()],
                saturation: 1. + v[11],
                curves: std::array::from_fn(|i| Curve::new(&v[12 + i * 5..17 + i * 5])),
                hsl: v[32..].iter().any(|&x| x != 0.).then(|| HueAdjustments {
                    bands: std::array::from_fn(|i| std::array::from_fn(|j| v[32 + i * 3 + j])),
                }),
                controls: if extra.is_empty() { None } else { Controls::decode(&extra[..grade21::EXTRA])? },
                fine: if stride > STRIDE + grade21::EXTRA {
                    grade22::Controls::decode(&extra[grade21::EXTRA..])?
                } else {
                    None
                },
            };
            tracks.edits.push(edit);
        }
        if !matches!(version, RecordVersion::V24 | RecordVersion::V26 | RecordVersion::V27) {
            tracks.index_active();
        }
        Some(tracks)
    }

    pub(super) unsafe fn decode_frozen(
        data: *const f32, count: usize, w: usize, h: usize, input: CoverageInput,
    ) -> Option<Self> {
        Self::decode_coverage(data, count, w, h, input, false, RecordVersion::V26)
    }

    pub(super) unsafe fn decode_corrected(
        data: *const f32, count: usize, w: usize, h: usize, input: CoverageInput, full_size: bool,
    ) -> Option<Self> {
        Self::decode_coverage(data, count, w, h, input, full_size, RecordVersion::V27)
    }

    unsafe fn decode_coverage(
        data: *const f32, count: usize, w: usize, h: usize, input: CoverageInput, full_size: bool,
        version: RecordVersion,
    ) -> Option<Self> {
        if !(1..=65535).contains(&w) || !(1..=65535).contains(&h) || w * h > 105_000_000 {
            return None;
        }
        let mut tracks = Self::decode(data, count, w, h, version)?;
        let mapped = |edit: &Edit<'_>| edit.corrected_shape || matches!(edit.shape, Shape::Empty);
        let count = tracks.edits.iter().filter(|edit| mapped(edit)).count();
        let legacy_count = if matches!(version, RecordVersion::V27) { 2 } else { 0 };
        if !(count..=count + legacy_count).contains(&input.nmix) {
            return None;
        }
        let mut pairs = input.read(input.nmix, w, h, full_size)?;
        for edit in tracks.edits.iter_mut().filter(|edit| mapped(edit)) {
            let coverage = pairs.next()?;
            if edit.corrected_shape {
                if coverage.mix != 0. {
                    return None;
                }
            } else if !(0. ..=1.).contains(&coverage.mix) {
                return None;
            }
            edit.coverage = Some(coverage);
        }
        tracks.legacy = LegacyGradients::from_pairs(pairs)?;
        tracks.index_active();
        Some(tracks)
    }

    pub(super) fn len(&self) -> usize {
        self.edits.len()
    }

    pub(super) fn legacy(&self) -> &LegacyGradients<'a> {
        &self.legacy
    }

    pub(super) unsafe fn decode_photo(
        data: *const f32, count: usize, w: usize, h: usize, ops: *const f32, len: usize,
    ) -> Option<Self> {
        Self::decode_photo_mask(data, count, w, h, (ops, len), None)
    }

    /// A present guide must remain readable for the lifetime of the returned tracks.
    pub(super) unsafe fn decode_photo_mask(
        data: *const f32, count: usize, w: usize, h: usize, (ops, len): (*const f32, usize),
        guide: Option<(*const u8, usize)>,
    ) -> Option<Self> {
        if !(1..=65535).contains(&w) || !(1..=65535).contains(&h) || w * h > 105_000_000 {
            return None;
        }
        let mut tracks = Self::decode(data, count, w, h, RecordVersion::V24)?;
        if let Some((ptr, len)) = guide {
            tracks.guide = Some(Guide::read(ptr, len, w, h)?);
        }
        mask24::read(ops, len, &mut tracks.edits, w, h, tracks.guide.is_some())?;
        tracks.index_active();
        Some(tracks)
    }

    fn index_active(&mut self) {
        for (i, edit) in self.edits.iter().enumerate() {
            if !edit.neutral() && edit.has_coverage() {
                match edit.parent {
                    Layer::Global => self.active.iter_mut().for_each(|list| list.push(i)),
                    parent => self.active[parent as usize].push(i),
                }
            }
        }
    }

    pub(super) fn active(&self, separate: bool) -> bool {
        if separate {
            !self.active[Layer::Sky as usize].is_empty() || !self.active[Layer::Ground as usize].is_empty()
        } else {
            !self.active[Layer::Global as usize].is_empty()
        }
    }

    pub(super) fn details(
        &self, w: usize, h: usize, separate: bool,
        source: impl Fn(usize) -> [f32; 3], sky: impl Fn(usize, usize) -> f32,
    ) -> Option<DetailMap> {
        let mut enabled = [false; 3];
        for edit in &self.edits {
            if edit.opacity > 0. && edit.has_coverage() && (separate || matches!(edit.parent, Layer::Global))
                && edit.controls.as_ref().is_some_and(|c| c.clarity != 0.)
            {
                enabled[edit.parent as usize] = true;
            }
        }
        enabled.contains(&true).then(|| DetailMap::new(w, h, enabled, source, sky))
    }

    pub(super) fn has_neighborhood(&self, separate: bool) -> bool {
        self.edits.iter().any(|edit| edit.opacity > 0. && edit.has_coverage()
            && (separate || matches!(edit.parent, Layer::Global))
            && edit.fine.as_ref().is_some_and(|c| c.spatial()))
    }

    // Only speculate on a neighborhood when a full-area edit will consume it.
    // Small brushes, tracks and the stellar kernel stay demand-driven.
    pub(super) fn dense_layers(&self) -> [bool; 3] {
        self.active.each_ref().map(|list| list.iter().any(|&i| {
            let edit = &self.edits[i];
            matches!(edit.shape, Shape::Full) && edit.coverage.is_none()
                && !edit.inverted && edit.operations.is_empty() && edit.projection.is_none()
                && edit.fine.as_ref().is_some_and(|c| c.spatial() && !c.stellar())
        }))
    }

    pub(super) fn apply(
        &self, mut rgb: [f32; 3], layer: Layer, x: usize, y: usize,
        spatial: Option<(&DetailMap, [f32; 3])>,
        neighborhood: Option<(&Neighborhood<'_>, [f32; 3])>,
    ) -> [f32; 3] {
        let mut detail = [None; 3];
        let mut fine = [[None; 2]; 3];
        let mut remaining = [1.; 2];
        for &i in &self.active[layer as usize] {
            let edit = &self.edits[i];
            let weight = edit.weight(x, y, self.guide);
            if weight > 0. {
                let local = match spatial {
                    Some((map, source)) if edit.controls.as_ref().is_some_and(|c| c.clarity != 0.) => {
                        *detail[edit.parent as usize].get_or_insert_with(|| {
                            map.sample(edit.parent, x, y, luma(source))
                        })
                    }
                    _ => 0.,
                };
                let pixel_detail = match (neighborhood, edit.fine.as_ref()) {
                    (Some((field, source)), Some(controls)) if controls.spatial() => {
                        let stellar = controls.stellar();
                        *fine[edit.parent as usize][usize::from(stellar)].get_or_insert_with(|| {
                            if stellar {
                                field.sample_stellar(edit.parent, x, y, source)
                            } else {
                                field.sample(edit.parent, x, y, source)
                            }
                        })
                    }
                    _ => None,
                };
                rgb = edit.apply(rgb, weight, local, pixel_detail, &mut remaining);
            }
        }
        rgb
    }

    pub(super) fn selection(&self, i: usize, x: usize, y: usize, sky: Option<f32>) -> f32 {
        let edit = &self.edits[i];
        let parent = match edit.parent {
            Layer::Global => 1.,
            Layer::Sky => sky.unwrap_or(0.),
            Layer::Ground => sky.map_or(0., |t| 1. - t),
        };
        parent * edit.weight(x, y, self.guide)
    }

    pub(super) fn overlay(&self, i: usize, x: usize, y: usize, sky: Option<f32>) -> (f32, [f32; 3]) {
        let edit = &self.edits[i];
        let (parent, tint) = match edit.parent {
            Layer::Global => (1., [105., 205., 230.]),
            Layer::Sky => (sky.unwrap_or(0.), [85., 171., 255.]),
            Layer::Ground => (sky.map_or(0., |t| 1. - t), [187., 203., 62.]),
        };
        // Frozen selections remain visible at a zero-opacity adjustment key.
        // Geometry and its brush corrections share the same animated opacity.
        let weight = match &edit.coverage {
            Some(map) if !edit.corrected_shape => map.weight(x, y),
            _ => edit.weight(x, y, self.guide),
        };
        (0.5 * weight * parent, tint)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    use super::super::tests::advanced_record as record;

    #[test]
    fn perspective_maps_radial_pixel_centers_at_each_render_size() {
        let data = record(1., 2.);
        let mut projection = [0.; 56];
        projection[..10].copy_from_slice(&[-38., 0., 1., 0., -0.125, 0., 1., 0., 0.25, 0.]);
        let records = [data, projection];
        let decode = |w, h| unsafe {
            Tracks::decode(records.as_ptr().cast(), records.len(), w, h, RecordVersion::V20).unwrap()
        };
        let preview = decode(8, 4);
        let master = decode(24, 12);
        let original = unsafe { Tracks::decode(data.as_ptr(), 1, 8, 4, RecordVersion::V20).unwrap() };
        let mut changed = false;
        for y in 0..4 {
            for x in 0..8 {
                let u = (x as f32 + 0.5) / 8.;
                let v = (y as f32 + 0.5) / 4.;
                let den = 1. + 0.25 * u;
                let expected = 0.6 * original.edits[0].shape.weight(
                    8. * (u - 0.125) / den, 4. * v / den);
                let actual = preview.selection(0, x, y, Some(0.6));
                assert!((actual - expected).abs() < 1e-6);
                assert!((master.selection(0, 3 * x + 1, 3 * y + 1, Some(0.6)) - actual).abs() < 1e-6);
                changed |= (actual - original.selection(0, x, y, Some(0.6))).abs() > 0.1;
            }
        }
        assert!(changed);
    }

    #[test]
    fn distorted_projection_composes_affine_adjustments_and_clips_poles() {
        let mut payload = [0.; 56];
        payload[..10].copy_from_slice(&[-38., 0., 1., 0., 0.0625, 0., 1., 0.125, 0., 0.]);
        payload[10] = -2.;
        payload[11] = 2.;
        payload[12..20].copy_from_slice(&[1., 0., 0.125, 0., 1., 0.125, 0., 0.]);
        payload[20..28].copy_from_slice(&[1., 0., -0.0625, 0., 1., 0.25, 0., 0.]);
        let map = GradientProjection::decode(&payload, 4, 2).unwrap();

        // Pixel (2, 0) maps through the input affine to (0.75, 0.375),
        // then translates in virtual space before the inverse radial map.
        let factor = 1. / (1. - 2. * (0.25_f64.powi(2) + 0.0625_f64.powi(2)));
        let x = 0.25 * factor + 0.0625;
        let y = -0.125 * factor + 0.125;
        let inv = 2. / (1. + (1. + 8. * (x * x + y * y / 4.)).sqrt());
        let [px, py] = map.pixel(2, 0).unwrap();
        assert!((f64::from(px) - (0.4375 + x * inv) * 4.).abs() < 1e-6);
        assert!((f64::from(py) - (0.75 + y * inv) * 2.).abs() < 1e-6);

        for (index, value) in [(10, -2.61), (10, f32::NAN), (11, 0.49),
            (12, 0.), (19, 0.1), (20, f32::INFINITY), (28, 1.)]
        {
            let mut invalid = payload;
            invalid[index] = value;
            assert!(GradientProjection::decode(&invalid, 4, 2).is_none());
        }

        payload[..10].copy_from_slice(&[-38., 0., 1., 0., 0., 0., 1., 0., 0., 0.]);
        payload[10] = -2.6;
        payload[11] = 0.5;
        let identity = [1., 0., 0., 0., 1., 0., 0., 0.];
        payload[12..20].copy_from_slice(&identity);
        payload[20..28].copy_from_slice(&identity);
        let records = [record(0., 1.), payload];
        let tracks = unsafe { Tracks::decode(records.as_ptr().cast(), 2, 4, 4, RecordVersion::V20) }.unwrap();
        assert_eq!(tracks.selection(0, 0, 0, None), 0.);
        assert_eq!(tracks.selection(0, 1, 1, None), 1.);
    }

    #[test]
    fn projection_records_validate_track_indices_order_payload_and_photo_exclusion() {
        let mut original = [0.; 78];
        original[..56].copy_from_slice(&record(1., 1.));
        let mut extension = [0.; 78];
        extension[..10].copy_from_slice(&[-38., 0., 1., 0., 0., 0., 1., 0., 0., 0.]);
        let decode = |records: &[[f32; 78]], version| unsafe {
            Tracks::decode(records.as_ptr().cast(), records.len(), 8, 4, version).map(|tracks| tracks.len())
        };
        assert_eq!(decode(&[original, extension], RecordVersion::V22), Some(1));
        assert_eq!(decode(&[original, extension], RecordVersion::V23Photo), None);
        assert_eq!(decode(&[original, extension], RecordVersion::V24), None);
        for invalid in [[original, extension, extension], [original, extension, original]] {
            assert_eq!(decode(&invalid, RecordVersion::V22), None);
        }
        let mut full = original;
        full[1] = 0.;
        assert_eq!(decode(&[full, extension], RecordVersion::V22), None);
        for (index, value) in [(1, -1.), (1, 0.5), (1, 1.), (1, f32::NAN),
            (2, f32::INFINITY), (2, 0.), (8, -1.1), (77, 1.)]
        {
            let mut invalid = extension;
            invalid[index] = value;
            assert_eq!(decode(&[original, invalid], RecordVersion::V22), None);
        }
        let mut all = [original; 2 * MAX_TRACKS];
        for (i, row) in all[MAX_TRACKS..].iter_mut().enumerate() {
            *row = extension;
            row[1] = i as f32;
        }
        assert_eq!(decode(&all, RecordVersion::V22), Some(MAX_TRACKS));
        assert_eq!(decode(&[original; MAX_TRACKS + 1], RecordVersion::V22), None);
        assert_eq!(decode(&[original; 2 * MAX_TRACKS + 1], RecordVersion::V22), None);
    }

    #[test]
    fn offscreen_group_gradients_keep_parent_and_validate_render_bounds() {
        let mut data = record(11., 2.);
        data[2] = -0.1;
        data[4] = 3.;
        data[5] = 0.001;
        let decode = |v: &[f32]| unsafe {
            Tracks::decode(v.as_ptr(), 1, 64, 32, RecordVersion::V20).is_some()
        };
        assert!(decode(&data));
        data[0] = 1.;
        assert!(!decode(&data));
        data[0] = 11.;
        data[2] = f32::NAN;
        assert!(!decode(&data));
        data[2] = 1.;
        data[5] = 0.;
        assert!(!decode(&data));
    }

    #[test]
    fn photo_brush_combines_ordered_coverage_before_track_opacity_and_parent() {
        let mut records = [[0.; 78]; 4];
        for data in &mut records[..3] {
            data[..56].copy_from_slice(&record(0., 0.));
        }
        records[3][..56].copy_from_slice(&record(1., 3.));
        records[3][8] = 0.5;
        records[3][9] = 1.;
        let mut ops = vec![3., 1., 3., 0., 0., 0.25, 0., 0., 0.5, 0.8, 4.,
            4.5 / 32., 8.5 / 16., 20.5 / 32., 8.5 / 16.,
            4.5 / 32., 8.5 / 16., 20.5 / 32., 8.5 / 16.];
        let at = ops.len();
        ops.extend([3., 2., 1., 0.5, 8.5 / 16., 0.25, 0.5, 0., 0.5, 0.5, 0.]);
        let first_two = ops.len();
        ops.extend([3., 3., 1., 0.5, 8.5 / 16., 0.25, 0.5, 0., 0.5, 0.8, 0.]);
        let decode = |ops: &[f32]| unsafe {
            Tracks::decode_photo(records.as_ptr().cast(), 4, 32, 16, ops.as_ptr(), ops.len())
        };
        assert!(!decode(&[]).unwrap().active(true));
        let brush = decode(&ops[..at]).unwrap();
        assert!((brush.edits[3].weight(8, 8, None) - 0.4).abs() < 1e-6);
        assert!((brush.edits[3].weight(8, 11, None) - 0.2).abs() < 1e-6);
        assert_eq!(brush.edits[3].weight(8, 12, None), 0.);
        assert!((decode(&ops[..first_two]).unwrap().edits[3].weight(8, 8, None) - 0.3).abs() < 1e-6);
        let edited = decode(&ops).unwrap();
        assert!((edited.edits[3].weight(8, 8, None) - 0.12).abs() < 1e-6);
        assert!((edited.overlay(3, 8, 8, Some(0.25)).0 - 0.015).abs() < 1e-6);
        assert!((edited.selection(3, 8, 8, Some(0.25)) - 0.03).abs() < 1e-6);
        assert_eq!(edited.selection(3, 8, 8, Some(0.)), 0.);
        let rgb = [0.1; 3];
        assert_eq!(edited.apply(rgb, Layer::Ground, 8, 8, None, None), rgb);
        assert_eq!(edited.apply(rgb, Layer::Sky, 8, 12, None, None), rgb);
        assert!(edited.apply(rgb, Layer::Sky, 8, 8, None, None)[0] > rgb[0]);
        for (index, value) in [(0, 2.), (0, 4.), (1, 1.5), (5, f32::NAN), (10, 4.5), (12, 1.01)] {
            let mut bad = ops.clone();
            bad[index] = value;
            assert!(decode(&bad).is_none());
        }
        assert!(decode(&ops[..ops.len() - 1]).is_none());
        assert!(unsafe { Tracks::decode(records.as_ptr().cast(), 4, 32, 16, RecordVersion::V22) }.is_none());
    }

    #[test]
    fn guided_brush_blocks_a_ridge_and_validates_the_extended_stream() {
        let size = 16;
        let mut records = [[0.; 78]; MAX_TRACKS];
        for data in &mut records[..3] {
            data[..56].copy_from_slice(&record(0., 0.));
        }
        for data in &mut records[3..] {
            data[..56].copy_from_slice(&record(0., 3.));
            data[9] = 1.;
        }
        let mut guide = [[77_u8, 62, 47, 255]; 16 * 16];
        for row in guide.chunks_exact_mut(size) {
            row[7] = [8, 8, 8, 255];
        }
        let edge = [3., 1., 6., 47. / 255., 62. / 255., 0.5, 77. / 255., 0.15,
            0.25, 1., 1., 2.5 / 16., 8.5 / 16.];
        let decode = |ops: &[f32]| unsafe {
            Tracks::decode_photo_mask(records.as_ptr().cast(), records.len(), size, size,
                (ops.as_ptr(), ops.len()), Some((guide.as_ptr().cast(), guide.len() * 4)))
        };
        let brush = decode(&edge).unwrap();
        let mut edits = decode(&[]).unwrap();
        let many = [3., 2., 6., 0., 0., 0.1, 0., 0.2, 0.25, 0.01, 2., 0., 0., 1., 1.].repeat(512);
        assert!(unsafe { mask24::read(many.as_ptr(),many.len(),&mut edits.edits,8280,5512,true) }.is_none());
        assert_eq!(brush.edits[3].weight(5, 8, brush.guide), 1.);
        assert_eq!(brush.edits[3].weight(9, 8, brush.guide), 0.);
        assert_eq!(brush.edits[3].weight(15, 8, brush.guide), 0.);
        assert!(unsafe { Tracks::decode_photo(records.as_ptr().cast(), records.len(), size, size,
            edge.as_ptr(), edge.len()) }.is_none());
        for (index, value) in [(3, f32::NAN), (6, -0.01), (7, 1.01), (10, 0.)] {
            let mut invalid = edge;
            invalid[index] = value;
            assert!(decode(&invalid).is_none());
        }

        let invert = [3., 1., 7., 0., 0., 0., 0., 0., 0., 1., 0.];
        let inverted = decode(&invert).unwrap();
        assert!(inverted.active(false));
        assert_eq!(inverted.edits[3].weight(0, 0, inverted.guide), 1.);
        assert!(decode(&[invert, invert].concat()).is_none());
        assert!(decode(&[&invert[..], &edge[..]].concat()).is_none());
        let range = [3., 1., 4., 0., 1., 0., 0., 0., 0., 1., 0.];
        let mut full = range.repeat(512);
        for track in 3..MAX_TRACKS {
            let mut entry = invert;
            entry[0] = track as f32;
            full.extend(entry);
        }
        assert!(decode(&full).is_some());
        let mut extra = range.repeat(513);
        extra.extend_from_slice(&full[512 * range.len()..]);
        assert!(decode(&extra).is_none());
    }

    #[test]
    fn overlapping_noise_reduction_does_not_invert_the_source_residual() {
        let source = |i: usize| {
            let n = if (i / 17 + i % 17) % 2 == 0 { 0.0007 } else { -0.0007 };
            [0.022 + 1.5 * n, 0.022 + n, 0.022 + n * 0.5]
        };
        let field = Neighborhood::new(17, 17, &source, &|_, _| 1.);
        let input = source(8 * 17 + 8);
        let render = |levels: &[(f32, f32)]| {
            let mut records = [[0.; 78]; 3];
            for (i, &(lum, color)) in levels.iter().enumerate() {
                records[i][..56].copy_from_slice(&record(if i == 0 { 0. } else { 1. }, if i == 2 { 2. } else { 0. }));
                records[i][76] = lum;
                records[i][77] = color;
            }
            let tracks = unsafe { Tracks::decode(records.as_ptr().cast(), levels.len(), 17, 17, RecordVersion::V22) }.unwrap();
            tracks.apply(input, Layer::Sky, 8, 8, None, Some((&field, input)))
        };
        let once = render(&[(1., 1.)]);
        assert_ne!(once, input);
        assert_eq!(once, render(&[(1., 1.); 3]));
        // Color strength is relative to the current grade, which the first
        // luminance edit has changed. A third pass must still be a no-op.
        let split = render(&[(1., 0.), (0., 1.)]);
        assert!((split[0] - split[2]).abs() < (input[0] - input[2]).abs());
        assert_eq!(split, render(&[(1., 0.), (0., 1.), (1., 1.)]));
        let partial = render(&[(0.5, 0.5); 2]);
        assert!(luma(once) < luma(partial) && luma(partial) < luma(input));
    }

    #[test]
    fn opt_in_stellar_records_skip_neutral_work_and_cache_both_algorithms() {
        use std::sync::atomic::{AtomicUsize, Ordering};
        let calls = AtomicUsize::new(0);
        let source = |i: usize| {
            calls.fetch_add(1, Ordering::Relaxed);
            let light = 0.021 + ((i * 19 % 11) as f32 - 5.) * 0.0004;
            [light + (i % 5) as f32 * 0.0002, light, light]
        };
        let field = Neighborhood::new(17, 17, &source, &|_, _| 1.);
        let input = source(8 * 17 + 8);
        let decode = |records: &[[f32; 78]]| unsafe {
            Tracks::decode(records.as_ptr().cast(), records.len(), 17, 17, RecordVersion::V22).unwrap()
        };
        let edit = |parent: f32, luma: f32, chroma: f32| {
            let mut data = [0.; 78];
            data[..56].copy_from_slice(&record(parent, 0.));
            data[76] = luma;
            data[77] = chroma;
            data
        };
        let neutral = [edit(1., 2., 0.)];
        let tracks = decode(&neutral);
        assert!(!tracks.active(true) && !tracks.has_neighborhood(true));
        calls.store(0, Ordering::Relaxed);
        assert_eq!(tracks.apply(input, Layer::Sky, 8, 8, None, Some((&field, input))), input);
        assert_eq!(calls.load(Ordering::Relaxed), 0);

        let ordered = [edit(0., 0.35, 0.2), edit(1., 2.65, 0.4), edit(1., 0.6, 0.4), edit(1., 2.2, 0.2)];
        let tracks = decode(&ordered);
        let old_global = field.sample(Layer::Global, 8, 8, input);
        let old_sky = field.sample(Layer::Sky, 8, 8, input);
        let star_sky = field.sample_stellar(Layer::Sky, 8, 8, input);
        let mut remaining = [1.; 2];
        let mut expected = input;
        for (record, features) in ordered.iter().zip([old_global, star_sky, old_sky, star_sky]) {
            let controls = grade22::Controls::decode(&record[72..]).unwrap().unwrap();
            expected = controls.apply_layer(expected, features, 1., &mut remaining);
        }
        calls.store(0, Ordering::Relaxed);
        let actual = tracks.apply(input, Layer::Sky, 8, 8, None, Some((&field, input)));
        assert_eq!(actual, expected);
        assert_eq!(calls.load(Ordering::Relaxed), 56);
        let ground = tracks.apply(input, Layer::Ground, 8, 8, None, Some((&field, input)));
        let legacy = decode(&ordered[..1]);
        calls.store(0, Ordering::Relaxed);
        assert_eq!(ground, legacy.apply(input, Layer::Sky, 8, 8, None, Some((&field, input))));
        assert_eq!(calls.load(Ordering::Relaxed), 16);
        assert_ne!(actual, ground);

        let mut invalid = neutral;
        for strength in [1.01, 1.99, 3.01, f32::NAN] {
            invalid[0][76] = strength;
            assert!(unsafe {
                Tracks::decode(invalid.as_ptr().cast(), 1, 17, 17, RecordVersion::V22)
            }.is_none());
        }
    }

    #[test]
    fn stellar_v27_preview_and_linear_master_use_the_same_detail_processing() {
        use super::super::{linear_table, master::tc_master_v27, tc_preview_v27, Grade};
        use std::ptr::null;

        let (w, h) = (36_usize, 24_usize);
        let source: Vec<_> = (0..w * h).map(|i| {
            let x = i % w;
            let y = i / w;
            let baseline = if y < 14 { 43 } else { 98 };
            let variance = (i * 19 % 11) as u8;
            let star = if x.abs_diff(12) + y.abs_diff(6) <= 1 { 11 } else { 0 };
            [baseline + variance + star + 2, baseline + variance + star,
                baseline + variance + star - 2, 177]
        }).collect();
        let sky: Vec<u8> = (0..w * h).map(|i| match i / w {
            0..=11 => 255,
            12..=13 => 128,
            _ => 0,
        }).collect();
        let raw: Vec<_> = source.iter().map(|&[b, g, r, _]| {
            [r, g, b].map(|c| linear_table()[usize::from(c)])
        }).collect();
        let settings = [Grade { width: 1., center: 0.5, ..Default::default() }; 5];
        let mut data = [0.; 78];
        data[..56].copy_from_slice(&record(1., 0.));
        data[75..].copy_from_slice(&[0.4, 2.75, 0.8]);
        let mut preview = source.clone();
        let mut master = vec![[0_u16; 3]; w * h];
        assert_eq!(unsafe {
            tc_preview_v27(preview.as_mut_ptr(), preview.len() * 4, w, h, settings.as_ptr(),
                0., 0., sky.as_ptr(), sky.len(), null(), 0, 0., 0, data.as_ptr(), 1,
                null(), 0, 0, 0, null(), 0)
        }, 1);
        assert_eq!(unsafe {
            tc_master_v27(raw.as_ptr(), null(), raw.len() * 12, w, h, settings.as_ptr(),
                0., 0., sky.as_ptr(), sky.len(), w, h, 0, null(), 0, 0,
                master.as_mut_ptr(), master.len() * 6, data.as_ptr(), 1,
                null(), 0, 0, 0, null(), 0)
        }, 1);
        assert_ne!(preview[..12 * w], source[..12 * w]);
        assert_eq!(preview[14 * w..], source[14 * w..]);
        for (proxy, rgb16) in preview.into_iter().zip(master) {
            assert_eq!(proxy[3], 177);
            for (actual, full) in proxy.into_iter().take(3).zip(rgb16.into_iter().rev()) {
                let rounded = ((u32::from(full) + 128) / 257) as u16;
                assert!(u16::from(actual).abs_diff(rounded) <= 1);
            }
        }
    }

    #[test]
    fn nonmonotonic_curves_follow_knots_and_respect_segment_bounds() {
        let y = [0.1, 0.9, 0.01, 0.8, 0.4];
        let curve = Curve::new(&y).unwrap();
        for i in 0..4 {
            let a = y[i];
            let b = y[i + 1];
            assert!((curve.sample(i as f32 / 4.) - a).abs() < 1e-6);
            for j in 1..32 {
                let value = curve.sample((i as f32 + j as f32 / 32.) / 4.);
                assert!((a.min(b)..=a.max(b)).contains(&value));
            }
        }
        assert!((curve.sample(1.) - y[4]).abs() < 1e-6);
    }

    #[test]
    fn masks_rotate_in_square_pixels_and_keep_independent_feather() {
        let mut v = record(0., 1.);
        let line = Shape::new(&v, 400, 200);
        assert_eq!(line.weight(200., 75.), 1.);
        assert_eq!(line.weight(200., 125.), 0.);
        v[6] = 90.;
        let line = Shape::new(&v, 400, 200);
        assert_eq!(line.weight(175., 100.), 0.);
        assert_eq!(line.weight(225., 100.), 1.);
        assert!((line.weight(200., 100.) - 0.5).abs() < 1e-6);
        v[1] = 2.;
        let ellipse = Shape::new(&v, 400, 200);
        assert_eq!(ellipse.weight(200., 145.), 1.);
        assert_eq!(ellipse.weight(255., 100.), 0.);
        assert!((ellipse.weight(237.5, 100.) - 0.5).abs() < 1e-6);
    }

    #[test]
    fn hsl_blends_through_red_and_keeps_dark_neutral_rgb() {
        let mut hsl = HueAdjustments { bands: [[0.; 3]; 8] };
        hsl.bands[0] = [40., 0.4, 0.2];
        let left = hsl.sample(359.999);
        let right = hsl.sample(0.001);
        assert!((left[0] - right[0]).abs() < 1e-4);
        for neutral in [0., 0.00002, 0.5, 1., 1.5] {
            assert_eq!(hsl.apply([neutral; 3]), [neutral; 3]);
        }
        let red = hsl.apply([0.01, 0.01, 0.3]);
        assert!(red[2] > red[1] && red[1] > red[0]);
    }

    #[test]
    fn records_follow_order_and_global_records_participate_in_each_parent() {
        let mut global = record(0., 0.);
        global[9] = 1.;
        let mut sky = record(1., 0.);
        sky[19] = 0.3;
        let sample = [0.04, 0.15, 0.23];
        let input = [sky, global];
        let tracks = unsafe { Tracks::decode(input.as_ptr().cast(), 2, 1, 1, RecordVersion::V20) }.unwrap();
        assert_eq!(tracks.apply(sample, Layer::Ground, 0, 0, None, None), sample.map(|c| c * 2.));
        let result = tracks.apply(sample, Layer::Sky, 0, 0, None, None);
        assert_eq!(result[..2], [0.08, 0.3]);
        assert_ne!(result[2], sample[2] * 2.);
        let swapped = [global, sky];
        let tracks = unsafe { Tracks::decode(swapped.as_ptr().cast(), 2, 1, 1, RecordVersion::V20) }.unwrap();
        assert_ne!(tracks.apply(sample, Layer::Sky, 0, 0, None, None), result);
    }
}

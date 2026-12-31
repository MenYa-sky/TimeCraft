//! Photo-only mask operation stream and exact, bounded-memory brush sampling.
use super::mask25::{self, Color, Guide};
use super::{smoothstep, valid_mask_geometry, Edit, Shape};

const HEADER: usize = 11;
const MAX_OPERATIONS: usize = 512;
const MAX_INVERSIONS: usize = 32;
const MAX_POINTS: usize = 65536;

#[derive(Clone, Copy)]
enum Combine {
    Add,
    Subtract,
    Intersect,
}

enum Geometry {
    Gradient(Shape),
    Brush(Brush),
    Luminance { lo: f32, hi: f32, soft: f32 },
    Color { target: Color, tolerance: f32, soft: f32, bin: Option<[u8; 3]> },
    EdgeBrush { brush: Brush, target: Color, tolerance: f32 },
}

// An optional transform samples the original neutral guide in source
// coordinates. The parent sky / ground matte still belongs to the destination.
struct RangeMap {
    center: Point,
    origin: Point,
    cosine: f32,
    sine: f32,
    width: usize,
    height: usize,
}

impl RangeMap {
    fn sample(&self, point: Point, weight: impl Fn(usize, usize) -> f32) -> f32 {
        let dx = point[0] - self.center[0];
        let dy = point[1] - self.center[1];
        let u = self.origin[0] + dx * self.cosine + dy * self.sine;
        let v = self.origin[1] - dx * self.sine + dy * self.cosine;
        let (x, y) = (u.floor() as isize, v.floor() as isize);
        let (tx, ty) = (u - x as f32, v - y as f32);
        let get = |i: isize, j: isize| {
            if (i as usize) < self.width && (j as usize) < self.height {
                weight(i as usize, j as usize)
            } else { 0. }
        };
        let row = |j| get(x, j) * (1. - tx) + get(x + 1, j) * tx;
        row(y) * (1. - ty) + row(y + 1) * ty
    }
}

pub(super) struct Operation {
    mapping: Option<RangeMap>,
    combine: Combine,
    geometry: Geometry,
    opacity: f32,
}

impl Operation {
    pub(super) fn adds_coverage(&self) -> bool {
        self.opacity > 0. && matches!(self.combine, Combine::Add)
    }

    pub(super) fn apply(
        &self, current: f32, x: usize, y: usize, guide: Option<Guide<'_>>,
    ) -> f32 {
        // These are absorbing values for the respective operations.
        if match self.combine {
            Combine::Add => current == 1.,
            _ => current == 0.,
        } {
            return current;
        }
        let point = [x as f32 + 0.5, y as f32 + 0.5];
        let weight = self.opacity * match &self.geometry {
            Geometry::Gradient(shape) => shape.weight(point[0], point[1]),
            Geometry::Brush(brush) => brush.weight(point),
            Geometry::Luminance { lo, hi, soft } => guide.map_or(0., |g| {
                let weight = |i, j| mask25::luminance(g.color(i, j), *lo, *hi, *soft);
                match &self.mapping { Some(m) => m.sample(point, weight), None => weight(x, y) }
            }),
            Geometry::Color { target, tolerance, soft, bin } => guide.map_or(0., |g| {
                let weight = |i, j| g.range(i, j, *target, *tolerance, *soft, *bin);
                match &self.mapping { Some(m) => m.sample(point, weight), None => weight(x, y) }
            }),
            Geometry::EdgeBrush { brush, target, tolerance } => guide.map_or(0., |g| {
                brush.edge_weight(point, g, *target, *tolerance)
            }),
        };
        match self.combine {
            Combine::Add => current.max(weight),
            Combine::Subtract => current * (1. - weight),
            Combine::Intersect => current * weight,
        }
    }
}

pub(super) unsafe fn read(
    ops: *const f32, len: usize, edits: &mut [Edit<'_>], w: usize, h: usize, guided: bool,
) -> Option<()> {
    if len == 0 {
        return Some(());
    }
    let max_headers = MAX_OPERATIONS + if guided { MAX_INVERSIONS } else { 0 };
    if ops.is_null() || len > (HEADER + 4) * max_headers + 2 * MAX_POINTS {
        return None;
    }
    let mut data = std::slice::from_raw_parts(ops, len);
    // Check aggregate connectivity storage before any lazy bitmaps are built.
    let mut edge_bytes = 0usize;
    let mut operations = 0;
    let mut points = 0;
    while !data.is_empty() {
        let &[track, op, kind, x, y, rx, ry, angle, feather, opacity, n_points] =
            data.first_chunk::<HEADER>()?;
        if !track.is_finite() || track.fract() != 0. || track < 3. {
            return None;
        }
        let edit = edits.get_mut(track as usize)?;
        if matches!(edit.shape, Shape::Full) || edit.inverted {
            return None;
        }
        if guided && kind == 7. {
            if op != 1. || opacity != 1. || [x, y, rx, ry, angle, feather, n_points] != [0.; 7] {
                return None;
            }
            edit.inverted = true;
            data = &data[HEADER..];
            continue;
        }
        operations += 1;
        if operations > MAX_OPERATIONS {
            return None;
        }
        let (operation, rest) = parse_operation(data, w, h, guided, &mut points, &mut edge_bytes)?;
        // An intersection with zero opacity still clears the accumulated mask.
        if operation.opacity > 0. || matches!(operation.combine, Combine::Intersect) {
            edit.operations.push(operation);
        }
        data = rest;
    }
    Some(())
}

pub(super) unsafe fn read_coverage(
    ops: *const f32, len: usize, w: usize, h: usize,
) -> Option<Operation> {
    if ops.is_null() || !ops.is_aligned() || !(HEADER..=HEADER + 2 * MAX_POINTS).contains(&len) {
        return None;
    }
    let data = std::slice::from_raw_parts(ops, len);
    if data[0] != 3. || !matches!(data[2], 3. | 4. | 5. | 6.) {
        return None;
    }
    let (operation, rest) = parse_operation(data, w, h, true, &mut 0, &mut 0)?;
    rest.is_empty().then_some(operation)
}

fn parse_operation<'a>(
    data: &'a [f32], w: usize, h: usize, guided: bool, points: &mut usize, edge_bytes: &mut usize,
) -> Option<(Operation, &'a [f32])> {
    let &[_, op, kind, x, y, rx, ry, angle, feather, opacity, n_points] =
        data.first_chunk::<HEADER>()?;
    if !(0. ..=MAX_POINTS as f32).contains(&n_points) || n_points.fract() != 0.
        || !(0. ..=1.).contains(&opacity)
    {
        return None;
    }
    // Types 8/9 append four map values to a luminance/color header.
    let mapped = guided && matches!(kind, 8. | 9.);
    let kind = if mapped { kind - 4. } else { kind };
    let soft_min = if guided && matches!(kind, 4. | 5.) { 0. } else { 0.01 };
    if !(soft_min..=1.).contains(&feather) {
        return None;
    }
    let combine = match op {
        1. => Combine::Add,
        2. => Combine::Subtract,
        3. => Combine::Intersect,
        _ => return None,
    };
    let n_points = n_points as usize;
    *points += n_points;
    if *points > MAX_POINTS {
        return None;
    }
    let end = HEADER + n_points * 2;
    let xy = data.get(HEADER..end)?;
    let geometry = match kind {
        1. | 2. if n_points == 0 => {
            let record = [0., kind, x, y, rx, ry, angle, feather, opacity];
            if !valid_mask_geometry(&record, 0.01) {
                return None;
            }
            Geometry::Gradient(Shape::new(&record, w, h))
        }
        3. if n_points != 0 => {
            if !(0.0001..=0.5).contains(&rx) || [x, y, ry, angle].iter().any(|v| !v.is_finite())
                || xy.iter().any(|v| !(0. ..=1.).contains(v))
            {
                return None;
            }
            Geometry::Brush(Brush::new(xy, rx, feather, w, h))
        }
        4. if guided && n_points == 0 && (0. ..=1.).contains(&x)
            && (x..=1.).contains(&y) && [rx, ry, angle] == [0.; 3] =>
        {
            Geometry::Luminance { lo: x, hi: y, soft: feather }
        }
        5. if guided && n_points == 0 && angle == 0.
            && [x, y, rx, ry].iter().all(|v| (0. ..=1.).contains(v)) =>
        {
            let rgb = [x,y,rx];
            let bin = (ry < 0.002 && rgb.iter().all(|v| (v*255.).fract()==0.))
                .then(|| rgb.map(|v| (v*255.) as u8));
            Geometry::Color { target: Color::new(rgb), tolerance: ry, soft: feather, bin }
        }
        6. if guided && n_points != 0 && (0.0001..=0.5).contains(&rx)
            && [x, y, ry, angle].iter().chain(xy).all(|v| (0. ..=1.).contains(v)) =>
        {
            let brush = Brush::new(xy, rx, feather, w, h);
            let b = brush.nodes[0].bounds;
            let extent = |axis: usize, size: usize| {
                ((b.high[axis]+brush.radius).ceil() as usize).min(size)
                    - ((b.low[axis]-brush.radius) as usize).min(size-1)
            };
            *edge_bytes += (extent(0,w)*extent(1,h)).div_ceil(64)*8;
            if *edge_bytes > 512*1024*1024 { return None; }
            Geometry::EdgeBrush {
                brush,
                target: Color::new([x, y, ry]),
                tolerance: angle,
            }
        }
        _ => return None,
    };
    let mut rest = &data[end..];
    let mapping = if mapped {
        let &[cx, cy, scale, degrees] = rest.first_chunk::<4>()?;
        if !(-8. ..=9.).contains(&cx) || !(-8. ..=9.).contains(&cy)
            || !(0.01..=100.).contains(&scale) || !(-180. ..=180.).contains(&degrees)
        {
            return None;
        }
        rest = &rest[4..];
        let (sine, cosine) = degrees.to_radians().sin_cos();
        Some(RangeMap {
            center: [cx * w as f32, cy * h as f32],
            origin: [(w as f32 - 1.) * 0.5, (h as f32 - 1.) * 0.5],
            cosine: cosine / scale, sine: sine / scale, width: w, height: h,
        })
    } else { None };
    Some((Operation { combine, geometry, opacity, mapping }, rest))
}

type Point = [f32; 2];

#[derive(Clone, Copy)]
struct Bounds {
    low: Point,
    high: Point,
}

impl Bounds {
    fn merge(self, other: Self) -> Self {
        Self {
            low: std::array::from_fn(|i| self.low[i].min(other.low[i])),
            high: std::array::from_fn(|i| self.high[i].max(other.high[i])),
        }
    }

    fn distance_squared(self, [x, y]: Point) -> f32 {
        let dx = (self.low[0] - x).max(x - self.high[0]).max(0.);
        let dy = (self.low[1] - y).max(y - self.high[1]).max(0.);
        dx * dx + dy * dy
    }
}

struct Segment {
    start: Point,
    end: Point,
    delta: Point,
    inv_length_squared: f32,
}

impl Segment {
    fn new(mut start: Point, mut end: Point) -> Self {
        // The same segment traversed in either direction yields one capsule.
        if end < start {
            std::mem::swap(&mut start, &mut end);
        }
        let delta = [end[0] - start[0], end[1] - start[1]];
        let length_squared = delta[0] * delta[0] + delta[1] * delta[1];
        let inv_length_squared = if length_squared >= f32::MIN_POSITIVE {
            length_squared.recip()
        } else {
            0.
        };
        Self { start, end, delta, inv_length_squared }
    }

    fn bounds(&self) -> Bounds {
        Bounds {
            low: std::array::from_fn(|i| self.start[i].min(self.end[i])),
            high: std::array::from_fn(|i| self.start[i].max(self.end[i])),
        }
    }

    fn projection(&self, point: Point) -> f32 {
        let [dx, dy] = [point[0] - self.start[0], point[1] - self.start[1]];
        (dx * self.delta[0] + dy * self.delta[1]) * self.inv_length_squared
    }

    fn distance_squared(&self, point: Point) -> f32 {
        let [dx, dy] = [point[0] - self.start[0], point[1] - self.start[1]];
        let [vx, vy] = self.delta;
        let t = self.projection(point);
        if t <= 0. {
            dx * dx + dy * dy
        } else if t >= 1. {
            let dx = point[0] - self.end[0];
            let dy = point[1] - self.end[1];
            dx * dx + dy * dy
        } else {
            let dx = dx - t * vx;
            let dy = dy - t * vy;
            dx * dx + dy * dy
        }
    }
}

enum Children {
    Branch { left: usize, right: usize },
    Leaf { offset: usize, len: usize },
}

struct Node {
    bounds: Bounds,
    children: Children,
}

struct Brush {
    segments: Vec<Segment>,
    nodes: Vec<Node>,
    radius: f32,
    inner_squared: f32,
    feather: f32,
    first: Point,
    region: std::sync::OnceLock<mask25::Region>,
}

impl Brush {
    fn new(xy: &[f32], relative_radius: f32, feather: f32, w: usize, h: usize) -> Self {
        let radius = relative_radius * w.min(h) as f32;
        let inner = radius * (1. - feather);
        let mut points = xy.chunks_exact(2).map(|p| [p[0] * w as f32, p[1] * h as f32]);
        let first = points.next().expect("validated nonempty stroke");
        let mut previous = first;
        let mut segments: Vec<_> = points.filter_map(|point| {
            (point != previous).then(|| Segment::new(std::mem::replace(&mut previous, point), point))
        }).collect();
        if segments.is_empty() {
            segments.push(Segment::new(previous, previous));
        } else if segments.len() > 1 {
            let key = |segment: &Segment| [segment.start, segment.end];
            segments.sort_unstable_by(|a, b| key(a).partial_cmp(&key(b)).expect("finite endpoints"));
            segments.dedup_by(|a, b| key(a) == key(b));
        }
        let mut nodes = Vec::new();
        Self::build(&mut nodes, &mut segments, 0);
        Self { segments, nodes, radius, inner_squared: inner * inner, feather, first, region: Default::default() }
    }

    // Balanced AABB tree, split on the longest axis. Each segment is stored
    // once regardless of brush radius, image size or distance between points.
    fn build(nodes: &mut Vec<Node>, segments: &mut [Segment], offset: usize) -> usize {
        const LEAF: usize = 8;
        let bounds = segments.iter().map(Segment::bounds).reduce(Bounds::merge).unwrap();
        let len = segments.len();
        let index = nodes.len();
        nodes.push(Node { bounds, children: Children::Leaf { offset, len } });
        if len > LEAF {
            let axis = usize::from(bounds.high[1] - bounds.low[1] > bounds.high[0] - bounds.low[0]);
            let middle = len / 2;
            let midpoint = |s: &Segment| s.start[axis] + s.end[axis];
            segments.select_nth_unstable_by(middle, |a, b| midpoint(a).total_cmp(&midpoint(b)));
            let (left, right) = segments.split_at_mut(middle);
            let left = Self::build(nodes, left, offset);
            let right = Self::build(nodes, right, offset + middle);
            nodes[index].children = Children::Branch { left, right };
        }
        index
    }

    fn nearest<const LIMITED: bool>(
        &self, index: usize, point: Point, stop: f32, mut best: (f32, usize), budget: &mut usize,
    ) -> (f32, usize) {
        if LIMITED && *budget == 0 {
            return best;
        }
        if LIMITED {
            *budget -= 1;
        }
        match self.nodes[index].children {
            Children::Leaf { offset, len } => {
                for i in offset..offset + len {
                    let distance = self.segments[i].distance_squared(point);
                    if distance < best.0 {
                        best = (distance, i);
                    }
                    if best.0 <= stop {
                        break;
                    }
                }
            }
            Children::Branch { left, right } => {
                let a = self.nodes[left].bounds.distance_squared(point);
                let b = self.nodes[right].bounds.distance_squared(point);
                let (first, second, near, far) = if a <= b {
                    (left, right, a, b)
                } else {
                    (right, left, b, a)
                };
                if near < best.0 {
                    best = self.nearest::<LIMITED>(first, point, stop, best, budget);
                    if best.0 > stop && far < best.0 {
                        best = self.nearest::<LIMITED>(second, point, stop, best, budget);
                    }
                }
            }
        }
        best
    }

    fn weight(&self, point: Point) -> f32 {
        let r2 = self.radius * self.radius;
        if self.nodes[0].bounds.distance_squared(point) >= r2 {
            return 0.;
        }
        let (best, _) = self.nearest::<false>(0, point, self.inner_squared, (r2, 0), &mut 0);
        self.radial_weight(best, r2)
    }

    fn edge_weight(&self, point: Point, guide: Guide<'_>, target: Color, tolerance: f32) -> f32 {
        let r2 = self.radius * self.radius;
        if self.nodes[0].bounds.distance_squared(point) >= r2 {
            return 0.;
        }
        // Most queries visit only the local path. Bound work even for
        // unusually tangled strokes whose segment bounds overlap heavily.
        let mut budget = 128;
        let (best, _) = self.nearest::<true>(0, point, self.inner_squared, (r2, 0), &mut budget);
        let weight = self.radial_weight(best, r2);
        if weight == 0. { return 0.; }
        let region = self.region.get_or_init(|| {
            let b = self.nodes[0].bounds;
            mask25::Region::grow(guide,target,tolerance,b.low.map(|v| v-self.radius),
                b.high.map(|v| v+self.radius),self.first,|p| {
                    let mut budget = 128;
                    self.nearest::<true>(0,p,self.inner_squared,(r2,0),&mut budget).0 < r2
                })
        });
        weight * region.weight(guide,point[0] as usize,point[1] as usize,target,tolerance)
    }

    fn radial_weight(&self, best: f32, r2: f32) -> f32 {
        if best <= self.inner_squared {
            1.
        } else if best >= r2 {
            0.
        } else {
            smoothstep((1. - best.sqrt() / self.radius) / self.feather)
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn range_transform_moves_the_neutral_guide_and_clips_outside() {
        let mut data = [3.,1.,8.,0.8,1.,0.,0.,0.,0.,1.,0.,0.75,0.5,1.,0.];
        let parse = |a: &[f32]| parse_operation(a, 4, 1, true, &mut 0, &mut 0).map(|p| p.0);
        let mut guide = [0_u8; 16];
        guide[..3].fill(255);
        let g = unsafe { Guide::read(guide.as_ptr(), 16, 4, 1) };
        let op = parse(&data).unwrap();
        assert_eq!(op.apply(0., 0, 0, g), 0.);
        assert_eq!(op.apply(0., 1, 0, g), 1.);
        assert!(parse(&data[..14]).is_none());
        data[13] = 0.;
        assert!(parse(&data).is_none());
    }

    #[test]
    fn brush_index_matches_segment_search_and_keeps_pixel_roundness() {
        let samples: Vec<_> = (0..40)
            .flat_map(|i| [i as f32 / 39., if i % 2 == 0 { 0.38 } else { 0.62 }])
            .collect();
        let brush = Brush::new(&samples, 0.1, 0.75, 80, 40);
        assert!(brush.nodes.len() > 1);
        for y in 0..40 {
            for x in 0..80 {
                let p = [x as f32 + 0.5, y as f32 + 0.5];
                let distance = brush.segments.iter().map(|s| s.distance_squared(p))
                    .fold(f32::INFINITY, f32::min).sqrt();
                let exact = smoothstep((1. - distance / brush.radius) / brush.feather);
                assert!((brush.weight(p) - exact).abs() < 1e-6);
            }
        }
        let dot = Brush::new(&[0.5, 0.5], 0.25, 0.5, 80, 40);
        assert_eq!(dot.weight([40., 20.]), 1.);
        assert_eq!(dot.weight([47.5, 20.]), 0.5);
        assert_eq!(dot.weight([40., 27.5]), 0.5);
        assert_eq!(dot.weight([50., 20.]), 0.);
        let repeated = Brush::new(&[0.5; 12], 0.25, 0.5, 80, 40);
        assert_eq!(repeated.weight([47.5, 20.]), 0.5);
    }
}

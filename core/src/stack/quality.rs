//! Reference-guided stack weights and the transition at the fixed horizon.
use super::{Image, Rgb, Sum};

pub(super) const MAX_SKY_CODE: u32 = 193;

/// Higher codes attenuate neighbors with larger independent registration
/// errors in native pixels. Preserve a quarter weight at the quality limit.
pub(super) fn sky_code(p95: f64) -> u32 {
    let excess = (p95 - 0.35).max(0.) / 0.55;
    let loss = (1. - (1. + excess * excess).recip()).min(0.75);
    1 + (loss * 256.).round() as u32
}

/// The integer part counts valid taps. At most 30 sky taps can contribute;
/// summing their binary fractions cannot carry into the next integer.
pub(super) fn sky_weights(code: u32) -> (f32, f32) {
    let deficit = (code.min(MAX_SKY_CODE) - 1) as f32;
    (1. - deficit / 256., 1. + deficit / 8192.)
}

pub(super) fn sky_weight(coverage: f32) -> f32 {
    let count = coverage.floor();
    count - (coverage - count) * 32.
}

fn smoothstep(value: f32) -> f32 {
    let t = value.clamp(0., 1.);
    t * t * (3. - 2. * t)
}

/// Measure distance to the boundary of the pixel mask. Each column has a
/// horizontal edge and shares a vertical segment with its next column.
pub(super) struct Seam {
    edges: Vec<f32>,
    top: f32,
    bottom: f32,
    outside: f32,
    feather: f32,
}

impl Seam {
    pub(super) fn new(line: &[f32], h: usize, feather: i32) -> Self {
        let edges: Vec<_> = if feather == 0 || line.iter().all(|&y| y <= 0.)
            || line.iter().all(|&y| y > h as f32 - 1.)
        {
            vec![]
        } else {
            line.iter().map(|y| y.ceil().clamp(0., h as f32) - 0.5).collect()
        };
        let (top, bottom) = edges.iter().fold((f32::INFINITY, f32::NEG_INFINITY),
            |(lo, hi), &y| (lo.min(y), hi.max(y)));
        Self { edges, top, bottom, outside: h as f32 - 0.5, feather: feather as f32 }
    }

    pub(super) fn scan(&self) -> Scan<'_> {
        Scan { seam: self, hull: Vec::new(), site: 0, y: 0., active: false }
    }
}

struct Site {
    x: f32,
    dy_squared: f32,
    first_x: f32,
}

pub(super) struct Scan<'a> {
    seam: &'a Seam,
    hull: Vec<Site>,
    site: usize,
    y: f32,
    active: bool,
}

impl Scan<'_> {
    pub(super) fn row(&mut self, y: usize) {
        let Seam { edges, top, bottom, feather, .. } = self.seam;
        self.y = y as f32;
        self.site = 0;
        self.hull.clear();

        let limit = feather + 0.5;
        self.active = self.y > top - limit && self.y < bottom + limit;
        if !self.active || top == bottom {
            return;
        }

        // On this row a vertical segment at X has squared distance
        // (x - X)^2 + dy^2. Ordered X positions give an ordered lower
        // envelope. Each intersecting segment enters and leaves it at most
        // once, bounding time per row and scratch space by image width.
        for (i, edge) in edges.windows(2).enumerate() {
            let (a, b) = (edge[0], edge[1]);
            if a == b {
                continue;
            }
            let dy = (a.min(b) - self.y).max(self.y - a.max(b)).max(0.);
            if dy >= limit {
                continue;
            }
            let x = i as f32 + 0.5;
            let dy_squared = dy * dy;
            let mut first_x = f32::NEG_INFINITY;
            while let Some(previous) = self.hull.last() {
                first_x = (x + previous.x) * 0.5
                    + (dy_squared - previous.dy_squared) / (2. * (x - previous.x));
                if first_x > previous.first_x {
                    break;
                }
                self.hull.pop();
                first_x = f32::NEG_INFINITY;
            }
            self.hull.push(Site { x, dy_squared, first_x });
        }
    }

    /// Call in increasing column order. A different column's horizontal
    /// edge can only be closer through the end of its horizontal run,
    /// which is already part of the vertical segment there.
    pub(super) fn strength(&mut self, column: usize) -> f32 {
        if !self.active {
            return 1.;
        }
        let x = column as f32;
        let feather = self.seam.feather;
        let limit = feather + 0.5;
        let edge = self.seam.edges[column];
        let dy = if edge > -0.5 && edge < self.seam.outside { (edge - self.y).abs() } else { limit };
        if dy <= 0.5 {
            return 0.;
        }
        while self.hull.get(self.site + 1).is_some_and(|site| site.first_x <= x) {
            self.site += 1;
        }
        let distance = if let Some(site) = self.hull.get(self.site) {
            let dx = x - site.x;
            (dx * dx + site.dy_squared).min(dy * dy).sqrt()
        } else {
            dy
        };
        smoothstep((distance - 0.5) / feather)
    }
}

pub(super) fn delta(base: Rgb, sum: Sum, weight: f32) -> Rgb {
    let scale = (1. + weight).recip();
    std::array::from_fn(|k| (sum[k] - weight * base[k]) * scale)
}

fn percentile(samples: &mut [f32], numerator: usize, denominator: usize) -> f32 {
    if samples.is_empty() {
        return 0.;
    }
    let index = (samples.len() - 1) * numerator / denominator;
    *samples.select_nth_unstable_by(index, f32::total_cmp).1
}

fn level(center: f32, change: f32) -> f32 {
    (center + change.max(0.)).max(0.00005)
}

fn excursion(a: Rgb, b: Rgb) -> f32 {
    (0..3).map(|k| {
        // Compare the channels independently and scale by the approximate
        // signal-dependent noise, with a floor for very dark channels.
        (a[k] - b[k]).abs() / a[k].max(b[k]).max(0.001).sqrt()
    }).fold(0., f32::max)
}

pub(super) fn ground_coverage(sum: Sum, sample: Rgb) -> f32 {
    let count = sum[3].floor();
    if count == 0. {
        return 1.;
    }
    let prior = std::array::from_fn(|k| sum[k] / count);
    let peak = excursion(sample, prior).min(0.9375);
    let quantized = (peak * 1024. + 0.5).floor() / 1024.;
    count + 1. + (sum[3] - count).max(quantized)
}

// At a sharp boundary blanket fallback to the center makes a conspicuous
// noisy band. Estimate a separate noise floor on each side, using spatial
// differences of the temporal residual so a coherent displacement cannot
// raise its own threshold. Fade only the part unsupported by that estimate.
pub(super) struct SeamNoise([f32; 2]);

impl SeamNoise {
    pub(super) fn new(center: &Image, sums: &[Sum], line: &[f32], feather: i32) -> Self {
        let mut noise = [Vec::new(), Vec::new()];
        if feather > 0 {
            let sx = (center.w / 256).max(3);
            let sy = (center.h / 192).max(2);
            for (row, y) in (0..center.h).step_by(sy).enumerate() {
                for x in (row % sx..center.w.saturating_sub(2)).step_by(sx) {
                    let sky = (y as f32) < line[x];
                    if sky != ((y as f32) < line[x + 2]) {
                        continue;
                    }
                    let i = y * center.w + x;
                    if sums[i][3] < 1. || sums[i+2][3] < 1. {
                        continue;
                    }
                    let change = |j: usize| {
                        let count = sums[j][3];
                        let weight = if sky { sky_weight(count) } else { count.floor() };
                        delta(center.rgb[j], sums[j], weight)
                    };
                    let (a, b) = (change(i), change(i+2));
                    let difference = (0..3).map(|k| (a[k]-b[k]).abs()).fold(0., f32::max);
                    noise[sky as usize].push(difference);
                }
            }
        }
        Self(noise.each_mut().map(|samples| 0.00001 + 2.4 * percentile(samples, 1, 2)))
    }

    pub(super) fn supported(&self, sky: bool, change: Rgb, transition: f32) -> f32 {
        if transition >= 1. {
            return 1.;
        }
        let magnitude = change.into_iter().map(f32::abs).fold(0., f32::max);
        let disagreement = smoothstep(magnitude / self.0[sky as usize] - 1.);
        1. - (1. - transition) * disagreement
    }
}

pub(super) struct GroundMotion {
    noise_floor: f32,
    illumination: Rgb,
    temporal_limit: f32,
    center_strength: f32,
}

impl GroundMotion {
    pub(super) fn new(center: &Image, sums: &[Sum], line: &[f32]) -> Self {
        // Small spatial differences of the stack residual measure sensor
        // noise while attenuating coherent motion and changes in illumination.
        let mut differences = Vec::new();
        let mut temporal = Vec::new();
        let mut center_changes = Vec::new();
        let mut illumination = [vec![], vec![], vec![]];
        let sx = (center.w / 256).max(5);
        let sy = (center.h / 192).max(3);
        for (row, y) in (0..center.h).step_by(sy).enumerate() {
            for x in (row % sx..center.w.saturating_sub(2)).step_by(sx) {
                if (y as f32) < line[x].max(line[x + 2]) {
                    continue;
                }
                let i = y * center.w + x;
                let j = i + 2;
                let n = sums[i][3].floor();
                let m = sums[j][3].floor();
                if n == 0. || m == 0. {
                    continue;
                }
                let a = delta(center.rgb[i], sums[i], n);
                let b = delta(center.rgb[j], sums[j], m);
                let difference = (0..3).map(|k| (a[k] - b[k]).abs()).fold(0., f32::max);
                differences.push(difference);
                temporal.push(sums[i][3] - n);
                center_changes.push(excursion(center.rgb[i], std::array::from_fn(|k| center.rgb[i][k] + a[k])));
                for (k, samples) in illumination.iter_mut().enumerate() {
                    samples.push(a[k] / level(center.rgb[i][k], a[k]));
                }
            }
        }

        let illumination = illumination.each_mut().map(|samples| percentile(samples, 1, 2));
        let common_shift = illumination.into_iter().map(f32::abs).fold(0., f32::max);
        let typical_center_change = percentile(&mut center_changes, 1, 2);
        let typical_neighbor_peak = percentile(&mut temporal, 1, 2);
        // A strong center exposure that disagrees with otherwise stable
        // neighbors may be a real flash. Keep it visible across the frame.
        let center_strength = if typical_center_change > 2. * typical_neighbor_peak + 0.01 {
            1. - smoothstep((common_shift - 0.10) / 0.10)
        } else {
            1.
        };
        Self {
            noise_floor: 0.00001 + 2.5 * percentile(&mut differences, 1, 2),
            illumination,
            temporal_limit: 0.025 + 1.5 * percentile(&mut temporal, 4, 5),
            center_strength,
        }
    }

    pub(super) fn strength(&self, center: Rgb, change: Rgb, peak: f32) -> f32 {
        let excess = (0..3).map(|k| {
            let signal = level(center[k], change[k]);
            let residual = (change[k] - self.illumination[k] * signal).abs();
            let threshold = self.noise_floor + 0.08 * signal;
            (residual - threshold) / threshold
        }).fold(0., f32::max);
        let temporal_excess = (peak - self.temporal_limit) / self.temporal_limit;
        self.center_strength * (1. - smoothstep(excess.max(temporal_excess)))
    }
}

// Compare fixed ground BEFORE proxy reduction so both resolutions select the
// same exposures. Pixel-wise robust weights alone fail when several neighbours
// contain the same dim, coloured illumination. A small moving headlight must
// not disable stacking of an entire landscape, hence the area requirement.
pub(super) struct GroundLight(Vec<(Rgb,u32)>);

impl GroundLight {
    pub(super) fn measure(image: &Image, line: &[f32]) -> Self {
        let (w,h)=(image.w,image.h);
        let mut tiles=vec![([0.;3],0u32);16*12];
        let step=(w.max(h)/540).max(1);
        for (row,y) in (0..h).step_by(step).enumerate() {
            for x in (row%step..w).step_by(step) {
                if (y as f32)<line[x]+1. {continue;}
                let cell=&mut tiles[(y*12/h)*16+x*16/w];
                let sample=image.rgb[y*w+x];
                for (sum,v) in cell.0.iter_mut().zip(sample) {
                    // Bound hot pixels and specular highlights without
                    // clipping the noise to zero in deep shadows.
                    *sum+=v.clamp(-0.02,0.08);
                }
                cell.1+=1;
            }
        }
        for (rgb,n) in &mut tiles {
            if *n>0{for c in rgb{*c/=*n as f32;}}
        }
        Self(tiles)
    }

    pub(super) fn compatible(&self, other: &Self) -> bool {
        let (mut changed,mut valid)=(0,0);
        for ((a,n),(b,_)) in self.0.iter().zip(&other.0) {
            if *n<30{continue;}
            valid+=1;
            let lo=a.iter().zip(b).map(|(&x,&y)|x.min(y)).sum::<f32>()/3.;
            let high=a.iter().chain(b).copied().fold(0.,f32::max);
            let d:Rgb=std::array::from_fn(|k|a[k]-b[k]);
            let color=d.into_iter().fold(f32::NEG_INFINITY,f32::max)
                -d.into_iter().fold(f32::INFINITY,f32::min);
            let common=(d[0]+d[1]+d[2]).abs()/3.;
            let tolerance=0.00085+0.005/(*n as f32).sqrt();
            if color>tolerance+0.095*high ||
                (lo<0.009 && common>tolerance+0.35*high) {
                changed+=1;
            }
        }
        changed<2 || changed*12<valid
    }
}

#[cfg(test)]
mod illumination_tests {
    use super::*;
    #[test]
    fn separate_dim_area_lights_without_rejecting_sensor_noise_or_one_moving_spot(){
        let (w,h)=(320,240);
        let line=[150.;320];
        let measure=|step:usize,amplitude:Rgb,one:bool|{
            let image=Image{w,h,rgb:(0..w*h).map(|i|{
                let mut a=[0.003+if (i+step)%2==1{0.0012}else{-0.0012};3];
                if i/w>200&&(!one||(i%w<6&&i/w<210))||i/w<140 {
                    for k in 0..3{a[k]+=amplitude[k];}
                }
                a
            }).collect()};
            GroundLight::measure(&image,&line)
        };
        let dark=measure(0,[0.;3],false);
        let lit=measure(1,[0.004,0.,0.],false);
        assert!(!dark.compatible(&lit) && !lit.compatible(&dark));
        assert!(dark.compatible(&measure(1,[0.0005,0.,0.],false)));
        assert!(dark.compatible(&measure(1,[1.,0.1,0.1],true)));
        assert!(!dark.compatible(&measure(1,[0.007;3],false)));
        assert!(lit.compatible(&measure(0,[0.0041,0.,0.],false)));
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn steep_and_jagged_edges_follow_the_exact_mask_distance() {
        let mut cliff = [280.; 128];
        cliff[..64].fill(80.);
        let seam = Seam::new(&cliff, 360, 45);
        let mut scan = seam.scan();
        scan.row(140);
        let strengths: Vec<_> = (0..128).map(|x| scan.strength(x)).collect();
        assert_eq!(strengths[63], 0.);
        assert_eq!(strengths[64], 0.);
        for x in 18..63 {
            let expected = smoothstep((63 - x) as f32 / 45.);
            assert!((strengths[x] - expected).abs() < 1e-7);
            assert_eq!(strengths[x], strengths[127 - x]);
        }
        assert!(strengths[55] - strengths[56] < 0.03);

        let h = 67;
        let mut line: Vec<_> = (0..70).map(|x| ((x * x + 5 * x) % 64) as f32 + 0.25).collect();
        line[15..20].fill(0.);
        line[41..51].fill(h as f32);
        let edges: Vec<_> = line.iter().map(|v| v.ceil() - 0.5).collect();
        for feather in [1, 6, 19, 500] {
            let seam = Seam::new(&line, h, feather);
            let mut scan = seam.scan();
            for y in 0..h {
                scan.row(y);
                for x in 0..line.len() {
                    let (px, py) = (x as f32, y as f32);
                    let mut distance = f32::INFINITY;
                    for (i, &edge) in edges.iter().enumerate() {
                        if edge > -0.5 && edge < h as f32 - 0.5 {
                            let dx = (px - i as f32).abs() - 0.5;
                            distance = distance.min(dx.max(0.).hypot(py - edge));
                        }
                        if let Some(&next) = edges.get(i + 1) {
                            let dx = px - i as f32 - 0.5;
                            let dy = (edge.min(next) - py).max(py - edge.max(next)).max(0.);
                            if edge != next {
                                distance = distance.min(dx.hypot(dy));
                            }
                        }
                    }
                    let expected = smoothstep((distance - 0.5) / feather as f32);
                    assert!((scan.strength(x) - expected).abs() < 1e-6, "{x} {y} {feather}");
                }
            }
        }
        for (edge,y) in [(0.,0),(32.,31)] {
            let seam = Seam::new(&[edge; 16], 32, 8);
            let mut scan = seam.scan();
            scan.row(y);
            assert_eq!(scan.strength(3), 1.);
        }
    }
}

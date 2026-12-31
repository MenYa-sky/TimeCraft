//! Confirmed meteor tracks in source-frame coordinates.
use super::invalid;
use std::{collections::HashMap, io, str::SplitAsciiWhitespace};

#[derive(Default)]
pub(super) struct Protection(HashMap<usize, Vec<Track>>);

impl Protection {
    pub(super) fn parse(
        fields: &mut SplitAsciiWhitespace<'_>,
        count: usize,
        raw_width: usize,
        raw_height: usize,
        scale: usize,
    ) -> io::Result<Self> {
        if fields.clone().next() != Some("M19") {
            return Ok(Self::default());
        }
        fields.next();
        let malformed = || invalid("流星保护轨迹无效");
        let tracks = fields
            .next()
            .and_then(|v| v.parse::<usize>().ok())
            .filter(|&n| n <= 100_000)
            .ok_or_else(malformed)?;
        if !matches!(scale, 1 | 4) {
            return Err(invalid("批量输入尺寸无效"));
        }
        let mut result = Self::default();
        for _ in 0..tracks {
            let index = fields
                .next()
                .and_then(|v| v.parse::<usize>().ok())
                .filter(|&i| i < count)
                .ok_or_else(malformed)?;
            let mut number = || fields.next().and_then(|v| v.parse::<f32>().ok());
            let mut coord = || number().filter(|v| (0.0..=1.0).contains(v)).ok_or_else(malformed);
            let start = [coord()?, coord()?];
            let end = [coord()?, coord()?];
            let radius = number().filter(|&v| v > 0.0 && v <= 0.05).ok_or_else(malformed)?;
            let width = raw_width as f32 / scale as f32;
            let height = raw_height as f32 / scale as f32;
            let pixel = |[x, y]: [f32; 2]| [x * width - 0.5, y * height - 0.5];
            // A reduced sample averages a block of native pixels. Include the
            // support of that block so a narrow trace cannot leak in via its edge.
            let support = std::f32::consts::FRAC_1_SQRT_2 * (scale - 1) as f32 / scale as f32;
            result.0.entry(index).or_default().push(Track::new(
                pixel(start), pixel(end), radius * height + support,
            ));
        }
        Ok(result)
    }

    pub(super) fn at(&self, index: usize) -> &[Track] {
        self.0.get(&index).map_or(&[], Vec::as_slice)
    }
}

pub(super) struct Track {
    start: [f32; 2],
    delta: [f32; 2],
    inverse_length_squared: f32,
    radius: f32,
    bounds: [f32; 4],
}

impl Track {
    fn new(start: [f32; 2], end: [f32; 2], radius: f32) -> Self {
        let delta = [end[0] - start[0], end[1] - start[1]];
        let length_squared = delta[0] * delta[0] + delta[1] * delta[1];
        Self {
            start,
            delta,
            inverse_length_squared: if length_squared >= f32::MIN_POSITIVE {
                length_squared.recip()
            } else {
                0.0
            },
            radius: radius.max(f32::MIN_POSITIVE),
            bounds: [
                start[0].min(end[0]) - radius,
                start[1].min(end[1]) - radius,
                start[0].max(end[0]) + radius,
                start[1].max(end[1]) + radius,
            ],
        }
    }

    fn distance_squared(&self, x: usize, y: usize) -> f32 {
        let (x, y) = (x as f32, y as f32);
        let [left, top, right, bottom] = self.bounds;
        if x < left || x > right || y < top || y > bottom {
            return f32::INFINITY;
        }
        let dx = x - self.start[0];
        let dy = y - self.start[1];
        let t = ((dx * self.delta[0] + dy * self.delta[1]) * self.inverse_length_squared)
            .clamp(0.0, 1.0);
        let u = dx - t * self.delta[0];
        let v = dy - t * self.delta[1];
        u * u + v * v
    }
}

pub(super) fn excluded(tracks: &[Track], x: usize, y: usize) -> bool {
    tracks.iter().any(|track| track.distance_squared(x, y) <= track.radius * track.radius)
}

// One bit per source pixel. Rasterize only the track bounds with the CPU
// predicate, including endpoints and the circular cap of a zero-length line.
pub(super) fn exclusion_bits(tracks: &[Track], w: usize, h: usize) -> Vec<u32> {
    let mut bits=vec![0; (w*h).div_ceil(32)];
    for track in tracks {
        let [left,top,right,bottom]=track.bounds;
        for y in top.ceil() as usize..(bottom.floor() as usize+1).min(h) {
            for x in left.ceil() as usize..(right.floor() as usize+1).min(w) {
                if track.distance_squared(x,y)<=track.radius*track.radius {
                    let i=y*w+x;
                    bits[i/32]|=1<<(i%32);
                }
            }
        }
    }
    bits
}

pub(super) fn opacity(tracks: &[Track], x: usize, y: usize) -> f32 {
    tracks.iter().fold(0.0_f32, |alpha, track| {
        let distance = track.distance_squared(x, y).sqrt();
        let t = ((track.radius - distance) / (track.radius * 0.35)).clamp(0.0, 1.0);
        alpha.max(t * t * (3.0 - 2.0 * t))
    })
}

#[cfg(test)]
#[test]
fn source_bits_match_exclusion_at_edges_overlaps_and_word_boundaries(){
    let (w,h)=(97,45);
    let tracks=[Track::new([0.,0.],[96.,44.],2.5),
        Track::new([31.,20.],[31.,20.],1.),
        Track::new([90.,0.],[0.,44.],4.1)];
    let mask=exclusion_bits(&tracks,w,h);
    for i in 0..w*h{
        assert_eq!(mask[i/32]>>(i%32)&1!=0,excluded(&tracks,i%w,i/w));
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn optional_tracks_preserve_boundaries_and_are_indexed_by_source() {
        let mut legacy = "64 63 62".split_ascii_whitespace();
        assert!(Protection::parse(&mut legacy, 11, 192, 128, 1).unwrap().at(5).is_empty());
        assert_eq!(legacy.next(), Some("64"));
        let mut command = "M19 2 5 0.25 0.25 0.75 0.25 0.02 5 0 0 1 1 0.01 64".split_ascii_whitespace();
        let tracks = Protection::parse(&mut command, 11, 192, 128, 1).unwrap();
        assert!(tracks.at(4).is_empty());
        assert_eq!(tracks.at(5).len(), 2);
        assert_eq!(command.next(), Some("64"));
    }

    #[test]
    fn malformed_tracks_are_rejected() {
        for command in [
            "M19", "M19 100001", "M19 1 11 0 0 1 1 0.01", "M19 1 0 0 0 1 1 0",
            "M19 1 0 0 0 1 1 0.051", "M19 1 0 NaN 0 1 1 0.01",
            "M19 1 0 0 0 1 1 inf", "M19 1 0 0 0 -0.1 1 0.01", "M19 1 0 0 0 1 1",
        ] {
            assert!(Protection::parse(&mut command.split_ascii_whitespace(), 11, 128, 128, 1).is_err(), "{command}");
        }
    }

    #[test]
    fn masks_follow_native_coordinates_and_feather_the_center() {
        let command = "M19 1 1 0.1 0.25 0.7 0.25 0.04";
        let native = Protection::parse(&mut command.split_ascii_whitespace(), 5, 193, 129, 1).unwrap();
        let proxy = Protection::parse(&mut command.split_ascii_whitespace(), 5, 193, 129, 4).unwrap();
        assert_eq!(opacity(native.at(1), 80, 32), 1.0);
        let edge = opacity(native.at(1), 80, 36);
        assert!(edge > 0.0 && edge < 1.0);
        assert_eq!(opacity(native.at(1), 80, 39), 0.0);
        assert_eq!(opacity(proxy.at(1), 20, 8), 1.0);
        assert!(!excluded(proxy.at(1), 20, 11));
    }
}

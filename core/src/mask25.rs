//! Neutral-guide luminance, color and edge-aware brush weights.
use super::smoothstep;

#[derive(Clone, Copy)]
pub(super) struct Guide<'a> {
    data: &'a [u8],
    w: usize,
    h: usize,
    stride: usize,
}

impl<'a> Guide<'a> {
    /// The caller keeps the exact-sized guide readable throughout rendering.
    pub(super) unsafe fn read(ptr: *const u8, len: usize, w: usize, h: usize) -> Option<Self> {
        let pixels = w.checked_mul(h)?;
        if ptr.is_null() || pixels == 0 || len > isize::MAX as usize {
            return None;
        }
        let stride = if pixels.checked_mul(4) == Some(len) {
            4
        } else if pixels.checked_mul(8) == Some(len) {
            8
        } else {
            return None;
        };
        Some(Self { data: std::slice::from_raw_parts(ptr, len), w, h, stride })
    }

    pub(super) fn color(self, x: usize, y: usize) -> Color {
        Color::new(self.rgb(x,y))
    }

    fn rgb(self, x: usize, y: usize) -> [f32;3] {
        let offset = (y * self.w + x) * self.stride;
        if self.stride == 4 {
            [2, 1, 0].map(|i| f32::from(self.data[offset + i]) / 255.)
        } else {
            [0, 2, 4].map(|i| {
                f32::from(u16::from_le_bytes([self.data[offset + i], self.data[offset + i + 1]]))
                    / 65535.
            })
        }
    }

    pub(super) fn range(self, x: usize, y: usize, target: Color, tolerance: f32, soft: f32, bin: Option<[u8;3]>) -> f32 {
        let rgb = self.rgb(x,y);
        if let Some(key) = bin {
            // A fast-preview pick denotes a bin, not an exact 16-bit value.
            if rgb.map(|c| (c*255.).round() as u8) == key { return 1.; }
        }
        Color::new(rgb).weight(target, tolerance, soft)
    }

}

#[derive(Clone, Copy)]
pub(super) struct Color {
    pub(super) y: f32,
    cb: f32,
    cr: f32,
}

impl Color {
    pub(super) fn new([r, g, b]: [f32; 3]) -> Self {
        let y = 0.2126 * r + 0.7152 * g + 0.0722 * b;
        Self { y, cb: (b - y) / 1.8556, cr: (r - y) / 1.5748 }
    }

    pub(super) fn weight(self, other: Self, tolerance: f32, soft: f32) -> f32 {
        let dy = self.y - other.y;
        let dcb = self.cb - other.cb;
        let dcr = self.cr - other.cr;
        // Normalize weighted Rec.709 luma and chroma to the RGB cube's
        // diameter (the distance from blue to yellow).
        let d2 = ((0.6 * dy * dy + 0.2 * (dcb * dcb + dcr * dcr)) / 0.6409124).min(1.);
        if d2 <= tolerance * tolerance {
            1.
        } else if soft == 0. || d2 >= (tolerance + soft).powi(2) {
            0.
        } else {
            fade(d2.sqrt() - tolerance, soft)
        }
    }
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

pub(super) fn luminance(sample: Color, lo: f32, hi: f32, soft: f32) -> f32 {
    fade((lo - sample.y).max(sample.y - hi), soft)
}

// Follow connected pixels within the stroke. A bright isolated star
// leaves a small hole, never a long shadow on its far side. Four-connected
// steps keep even a diagonal, one-pixel ridge intact.
pub(super) struct Region {
    x0: usize, y0: usize, width: usize, height: usize,
    bits: Vec<u64>,
}

impl Region {
    fn contains(&self, i: usize) -> bool {
        self.bits[i/64] & (1u64 << (i%64)) != 0
    }

    pub(super) fn weight(&self, guide: Guide<'_>, x: usize, y: usize, target: Color, tolerance: f32) -> f32 {
        if x < self.x0 || y < self.y0 || x >= self.x0+self.width || y >= self.y0+self.height ||
            !self.contains((y-self.y0)*self.width+x-self.x0) {
            return 0.;
        }
        guide.color(x,y).weight(target,tolerance,0.025+tolerance*0.12)
    }

    pub(super) fn grow(guide: Guide<'_>, target: Color, tolerance: f32,
        low: [f32;2], high: [f32;2], first: [f32;2], inside: impl Fn([f32;2])->bool) -> Self {
        let x0 = (low[0] as usize).min(guide.w-1);
        let y0 = (low[1] as usize).min(guide.h-1);
        let width = (high[0].ceil() as usize).min(guide.w)-x0;
        let height = (high[1].ceil() as usize).min(guide.h)-y0;
        let mut region = Self { x0,y0,width,height,bits:vec![0; (width*height).div_ceil(64)] };
        let mut queue = std::collections::VecDeque::new();
        let soft = 0.025 + tolerance * 0.12;
        let jump = 0.035 + 0.20 * tolerance;
        let visit = |r: &mut Self, q: &mut std::collections::VecDeque<u32>, i: usize, prev: Option<f32>| {
            if r.contains(i) { return; }
            let x = x0+i%width;
            let y = y0+i/width;
            let c = guide.color(x,y);
            if prev.is_some_and(|v| (v-c.y).abs() > jump) ||
                c.weight(target,tolerance,soft)==0. || !inside([x as f32+0.5,y as f32+0.5]) { return; }
            r.bits[i/64] |= 1u64 << (i%64);
            q.push_back(i as u32);
        };
        // The fast guide's seed may project onto an isolated bright pixel
        // at native scale. Only search its immediate neighborhood.
        let sx = (first[0] as usize).min(guide.w-1);
        let sy = (first[1] as usize).min(guide.h-1);
        'seed: for radius in 0..=2 {
            for y in sy.saturating_sub(radius).max(y0)..=(sy+radius).min(y0+height-1) {
                for x in sx.saturating_sub(radius).max(x0)..=(sx+radius).min(x0+width-1) {
                    visit(&mut region,&mut queue,(y-y0)*width+x-x0,None);
                    if !queue.is_empty() { break 'seed; }
                }
            }
        }
        while let Some(pos) = queue.pop_front() {
            let i = pos as usize;
            let x = i%width;
            let y = i/width;
            let prev = Some(guide.color(x+x0,y+y0).y);
            if x>0 { visit(&mut region,&mut queue,i-1,prev); }
            if x+1<width { visit(&mut region,&mut queue,i+1,prev); }
            if y>0 { visit(&mut region,&mut queue,i-width,prev); }
            if y+1<height { visit(&mut region,&mut queue,i+width,prev); }
        }
        region
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn neutral_guide_depths_and_luma_range() {
        let bgra = [23, 81, 200, 0];
        let rgba: Vec<_> = [200_u16, 81, 23, 29].into_iter()
            .flat_map(|v| (v * 257).to_le_bytes()).collect();
        let low = unsafe { Guide::read(bgra.as_ptr(), bgra.len(), 1, 1) }.unwrap().color(0, 0);
        let high = unsafe { Guide::read(rgba.as_ptr(), rgba.len(), 1, 1) }.unwrap().color(0, 0);
        let y = (0.2126 * 200. + 0.7152 * 81. + 0.0722 * 23.) / 255.;
        assert!((low.y - y).abs() < 1e-6);
        assert_eq!(low.weight(high, 0., 0.), 1.);
        assert_eq!(luminance(low, low.y, 1., 0.), 1.);
        assert_eq!(luminance(low, 0.55, 1., 0.), 0.);
        assert!((luminance(low, low.y + 0.05, 1., 0.1) - 0.5).abs() < 1e-6);
        assert!(unsafe { Guide::read(rgba.as_ptr(), rgba.len() - 1, 1, 1) }.is_none());
        assert!(unsafe { Guide::read(std::ptr::null(), 4, 1, 1) }.is_none());
    }

    #[test]
    fn zero_tolerance_preview_pick_includes_its_16_bit_bin_only() {
        let color = Color::new([128./255.;3]);
        for v in [32767_u16,32768,32776,33024,33025] {
            let values = [v,v,v,65535];
            let g = unsafe { Guide::read(values.as_ptr().cast(), 8,1,1) }.unwrap();
            assert_eq!(g.range(0,0,color,0.,0.,Some([128;3])),if (32768..=33024).contains(&v) {1.} else {0.});
        }
    }

    #[test]
    fn color_opponents_separate_hue_and_increase_coverage_with_tolerance() {
        let target = Color::new([1., 0., 0.]);
        let same_luma = Color::new([0., 0.2126 / 0.7152, 0.]);
        assert!((target.y - same_luma.y).abs() < 1e-6);
        assert_eq!(target.weight(same_luma, 0.1, 0.02), 0.);
        assert_eq!(target.weight(same_luma, 0.5, 0.), 1.);
        assert_eq!(target.weight(target, 0., 0.), 1.);
        let transition = target.weight(same_luma, 0.33, 0.2);
        assert!(transition > 0. && transition < 1.);
    }

    #[test]
    fn connected_sky_flows_around_stars_but_stops_at_thin_branches() {
        for x in 1..48 {
            let mut pixels = [[88_u8, 86, 82, 255]; 49*9];
            for y in 0..9 { pixels[y*49+x] = [8,8,8,255]; }
            pixels[4*49+15] = [255;4];
            let guide = unsafe { Guide::read(pixels.as_ptr().cast(), pixels.len()*4,49,9) }.unwrap();
            let target = guide.color(0,0);
            let region = Region::grow(guide,target,0.15,[0.,0.],[49.,9.],[0.5,4.5],|_|true);
            assert!(!region.contains(4*49+48));
            assert!(!region.contains(4*49+15));
            assert_eq!(region.contains(4*49+16), x>16);
        }
    }
}

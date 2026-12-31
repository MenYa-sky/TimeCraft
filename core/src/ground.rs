//! Independent tripod check on the skyline and terrain. Estimate offsets in separate
//! image bands. Do not apply the sky transform to a fixed foreground.
use crate::stack::Image;
use crate::stars::luma;
use crate::{invalid,io};

const N:usize=64;
const STEP:usize=4;
const SIDE:usize=N*STEP;
const MARGIN:usize=14;

fn patch(im:&Image,x:usize,y:usize)->(Vec<f64>,f64){
    let mut p=Vec::with_capacity(N*N);
    for j in 0..N{
        for i in 0..N{
            let mut v=0.;
            for row in y+j*STEP..y+(j+1)*STEP{
                let start=x+i*STEP;
                for &sample in &im.row(row)[start..start+STEP]{v+=luma(sample) as f64;}
            }
            p.push(v);
        }
    }
    let mean=p.iter().sum::<f64>()/p.len() as f64;
    let mut s=0.;
    for a in &mut p{*a-=mean;s+= *a * *a;}
    let scale=s.sqrt().max(1e-12);
    for a in &mut p{*a/=scale;}
    (p,scale)
}
struct Tile {x:usize,y:usize,p:Vec<f64>}
impl Tile{
    fn correlate(&self,im:&Image,dx:isize,dy:isize)->f64{
        let (p,_)=patch(im,self.x.wrapping_add_signed(dx),self.y.wrapping_add_signed(dy));
        self.p.iter().zip(p).map(|(a,b)|a*b).sum()
    }
}
pub struct Tripod(Vec<Tile>);
impl Tripod{
    pub fn new(im:&Image,line:&[f32])->Self{
        let mut tiles=Vec::new();
        if im.w<SIDE+2*MARGIN||im.h<SIDE+2*MARGIN{return Self(tiles)}
        for zone in 0..6{
            let mut best=None;
            let mut max=0.;
            for x in ((zone*im.w/6).max(MARGIN)..((zone+1)*im.w/6).min(im.w-SIDE-MARGIN)).step_by(SIDE/2){
                // Include the outline as high-contrast terrain detail. Leave
                // at least the lower 3/4 of the patch below the skyline.
                let edge=line[x-MARGIN..x+SIDE+MARGIN].iter().copied().fold(0f32,f32::max) as usize;
                let start=edge.saturating_sub(SIDE/4).max(MARGIN);
                for y in (start..im.h-SIDE-MARGIN).step_by(SIDE){
                    let (p,v)=patch(im,x,y);
                    if v>max{max=v;best=Some(Tile{x,y,p});}
                }
            }
            if let Some(tile)=best{tiles.push(tile)}
        }
        Self(tiles)
    }
    pub fn check(&self,im:&Image)->io::Result<(usize,f64)>{
        let mut offsets=Vec::new();
        for t in &self.0{
            let (mut corr,mut x,mut y)=(-1.,0,0);
            for j in (-12..=12).step_by(3){for i in (-12..=12).step_by(3){
                let v=t.correlate(im,i,j);
                if v>corr{corr=v;x=i;y=j;}
            }}
            if corr<0.35{continue}
            let (cx,cy)=(x,y);
            for j in cy-2..=cy+2{for i in cx-2..=cx+2{
                let v=t.correlate(im,i,j);
                if v>corr{corr=v;x=i;y=j;}
            }}
            offsets.push((x,y));
        }
        let count=offsets.len();
        if count<3{return Ok((count,-1.))}
        // Sensor noise may move the correlation maximum of an individual
        // dark patch. Detect coherent movement, not absolute local error.
        let median_axis=|mut v:Vec<isize>|{
            v.sort_unstable();
            (v[count/2]+v[(count-1)/2]) as f64/2.
        };
        let mx=median_axis(offsets.iter().map(|p|p.0).collect());
        let my=median_axis(offsets.iter().map(|p|p.1).collect());
        let median=mx.hypot(my);
        if median>=2.{return Err(invalid(&format!("地景位移约 {median:.1} px，请检查机位")))}
        Ok((count,median))
    }
}
// Pool the silhouette across the width of the frame. A single patch on a
// smooth slope has almost no information along the tangent. Solve for the
// common shift only, clipping stars and bright passing objects.
const RIDGE_STEP: usize = 4;
const RIDGE_SAMPLES: usize = 24;
const SEARCH_MARGIN: usize = 15; // 12 px coarse search, then 3 px fine search.
const PATCH_SIDE: usize = 6;
const PATCH_HALF: usize = PATCH_SIDE / 2;
const BLOCK_WIDTH: usize = 16;

pub struct Outline {
    columns: Vec<Column>,
    cap: f32,
    fallback: Tripod,
}

struct Column {
    x: usize,
    first_y: usize,
    reference: [f64; RIDGE_SAMPLES],
}

fn average(im: &Image, x: usize, y: usize, limit: f32) -> f32 {
    let mut sum = 0.;
    for j in y - PATCH_HALF..y + PATCH_HALF {
        for &p in &im.row(j)[x - PATCH_HALF..x + PATCH_HALF] {
            sum += luma(p).min(limit);
        }
    }
    sum / (PATCH_SIDE * PATCH_SIDE) as f32
}

// Cache the overlapping patch means in short blocks along the ridge. Each
// mean takes the same 36 additions, in row-major order, as average(). Doing
// those additions on neighbouring means together makes the loop vectorizable.
struct Block {
    first_y: usize,
    height: usize,
    means: Vec<f32>,
}

impl Block {
    fn new(im: &Image, x: usize, first_y: usize, end_y: usize, cap: f32) -> Self {
        let height = end_y - first_y;
        let width = BLOCK_WIDTH.min(im.w - PATCH_HALF - x + 1);
        let stride = width + PATCH_SIDE - 1;
        let mut luminance = Vec::with_capacity(stride * (height + PATCH_SIDE - 1));
        for y in first_y - PATCH_HALF..end_y + PATCH_HALF - 1 {
            let start_x = x - PATCH_HALF;
            luminance.extend(im.row(y)[start_x..start_x + stride].iter().map(|&p| luma(p).min(cap * 3.)));
        }

        let mut means = vec![0.; width * height];
        for y in 0..height {
            let mut sum = [0.; BLOCK_WIDTH];
            for dy in 0..PATCH_SIDE {
                let row = (y + dy) * stride;
                for dx in 0..PATCH_SIDE {
                    for (total, value) in sum[..width].iter_mut().zip(&luminance[row + dx..row + dx + width]) {
                        *total += value;
                    }
                }
            }
            for (i, total) in sum[..width].iter().enumerate() {
                means[i * height + y] = (total / (PATCH_SIDE * PATCH_SIDE) as f32).min(cap);
            }
        }
        Self { first_y, height, means }
    }
}

struct RidgeAverages<'a> {
    im: &'a Image,
    cap: f32,
    blocks: Vec<Option<Block>>,
}

impl<'a> RidgeAverages<'a> {
    const FIRST_X: usize = 20 - SEARCH_MARGIN;

    fn new(outline: &Outline, im: &'a Image) -> Self {
        let mut spans: Vec<Option<(usize, usize)>> = vec![None; im.w.div_ceil(BLOCK_WIDTH)];
        for column in &outline.columns {
            let left = (column.x - SEARCH_MARGIN - Self::FIRST_X) / BLOCK_WIDTH;
            let right = (column.x + SEARCH_MARGIN - Self::FIRST_X) / BLOCK_WIDTH;
            let top = column.first_y - SEARCH_MARGIN;
            let bottom = column.first_y + (RIDGE_SAMPLES - 1) * RIDGE_STEP + SEARCH_MARGIN + 1;
            for span in &mut spans[left..=right] {
                *span = Some(span.map_or((top, bottom), |(a, b)| (a.min(top), b.max(bottom))));
            }
        }
        let blocks = spans.into_iter().enumerate().map(|(i, span)| {
            // A sharp vertical discontinuity could otherwise cache a large
            // rectangle of unused means. Read the samples directly there.
            let (a, b) = span.filter(|(a, b)| b - a <= 384)?;
            Some(Block::new(im, Self::FIRST_X + i * BLOCK_WIDTH, a, b, outline.cap))
        }).collect();
        Self { im, cap: outline.cap, blocks }
    }

    fn column(&self, origin: &Column, dx: isize, dy: isize) -> [f32; RIDGE_SAMPLES] {
        let x = origin.x.wrapping_add_signed(dx);
        let y = origin.first_y.wrapping_add_signed(dy);
        let i = x - Self::FIRST_X;
        match &self.blocks[i / BLOCK_WIDTH] {
            Some(block) => {
                let index = i % BLOCK_WIDTH * block.height + y - block.first_y;
                std::array::from_fn(|j| block.means[index + j * RIDGE_STEP])
            }
            None => std::array::from_fn(|j| average(self.im, x, y + j * RIDGE_STEP, self.cap * 3.).min(self.cap)),
        }
    }
}

impl Outline {
    pub fn new(im: &Image, line: &[f32]) -> Self {
        let mut columns = vec![];
        let mut levels = vec![];
        for x in (20..im.w-20).step_by(RIDGE_STEP) {
            let y = line[x] as usize;
            if y < 68 || y + 68 >= im.h { continue }
            let first_y = y - 48;
            for j in 0..RIDGE_SAMPLES {
                levels.push(average(im, x, first_y + j * RIDGE_STEP, f32::INFINITY));
            }
            columns.push(Column { x, first_y, reference: [0.; RIDGE_SAMPLES] });
        }
        levels.sort_unstable_by(f32::total_cmp);
        let cap = levels.get(levels.len()*9/10).copied().unwrap_or_default()*1.25;
        // Clip before averaging too: one hot sensor pixel can otherwise
        // dominate all samples covering it and falsely anchor the tripod.
        for column in &mut columns {
            column.reference = std::array::from_fn(|j| {
                average(im, column.x, column.first_y + j * RIDGE_STEP, cap * 3.).min(cap) as f64
            });
        }
        Self { columns, cap, fallback: Tripod::new(im, line) }
    }
    // Retain the pooled test for weak skies. If it reports a shift, compare
    // the 24 vertical samples in each column independently. Light domes and
    // clouds can change horizontal contrast without moving the silhouette.
    fn stationary(&self, averages: &RidgeAverages<'_>) -> Option<f64> {
        let score = |dx: isize, dy: isize| {
            let mut sum = 0.;
            for column in &self.columns {
                let (mut a,mut b,mut aa,mut bb,mut ab)=(0.,0.,0.,0.,0.);
                for (&u, z) in column.reference.iter().zip(averages.column(column, dx, dy)) {
                    let z = z as f64;
                    a+=u;b+=z;aa+=u*u;bb+=z*z;ab+=u*z;
                }
                // Flat columns contribute zero, never an automatic match.
                let n = RIDGE_SAMPLES as f64;
                let norm=((n*aa-a*a).max(0.)*(n*bb-b*b).max(0.)).sqrt();
                if norm>1e-12{sum+=(n*ab-a*b)/norm;}
            }
            sum/self.columns.len() as f64
        };
        // Require a strong, unambiguous match inside the original threshold.
        // Also challenge it at large offsets, not just at the nearest pixels.
        let (mut best,mut shift,mut other)=(-1.,0.,-1.0_f64);
        for dy in -1..=1{for dx in -1..=1{
            let value=score(dx,dy);
            if value>best{best=value;shift=(dx as f64).hypot(dy as f64);}
        }}
        if best<0.90{return None}
        for (radius,step) in [(3,1),(12,4)]{
            for dy in (-radius..=radius).step_by(step){for dx in (-radius..=radius).step_by(step){
                if dx*dx+dy*dy<4{continue}
                other=other.max(score(dx,dy));
                if other+0.0001>=best{return None}
            }}
        }
        Some(shift)
    }
    pub fn check(&self, im: &Image) -> io::Result<(usize,f64)> {
        if self.columns.len()*RIDGE_SAMPLES<4096||self.cap<1e-5{return self.fallback.check(im)}
        let averages = RidgeAverages::new(self, im);
        let score = |dx: isize, dy: isize| {
            let (mut a,mut b,mut aa,mut bb,mut ab)=(0.,0.,0.,0.,0.);
            for column in &self.columns {
                for (&u, z) in column.reference.iter().zip(averages.column(column, dx, dy)) {
                    let z = z as f64;
                    a+=u;b+=z;aa+=u*u;bb+=z*z;ab+=u*z;
                }
            }
            let n = (self.columns.len()*RIDGE_SAMPLES) as f64;
            (ab*n-a*b)/((aa*n-a*a)*(bb*n-b*b)).sqrt().max(1e-12)
        };
        let (mut best,mut x,mut y)=(score(0,0),0,0);
        for (radius,step) in [(12,4),(3,1)]{
            let (cx,cy)=(x,y);
            for j in (cy-radius..=cy+radius).step_by(step){for i in (cx-radius..=cx+radius).step_by(step){
                let v=score(i,j);
                if v>best{best=v;x=i;y=j;}
            }}
        }
        if best<0.55{return self.fallback.check(im)}
        let shift=(x as f64).hypot(y as f64);
        if shift>=2.{
            if let Some(local)=self.stationary(&averages){return Ok((self.columns.len(),local))}
            return Err(invalid(&format!("山脊位移约 {shift:.1} px，请检查机位")))
        }
        Ok((self.columns.len(),shift))
    }
}

#[cfg(test)]
mod tests{
    use super::*;
    #[test]
    fn ridge_patch_cache_keeps_the_original_sum_and_clipping() {
        let (w,h)=(257,800);
        let line: Vec<_> = (0..w).map(|x| if x < w/2 { 95.+(x%11) as f32 } else { 661.+(x%5) as f32 }).collect();
        let frame = Image { w, h, rgb: (0..w*h).map(|i| {
            let a = ((i*541 + (i/w)*751)%1291) as f32 / 12000.;
            if i%19 == 0 { [0.99, a, a] } else { [a*0.31, a+0.001, a*1.75] }
        }).collect() };
        let outline = Outline::new(&frame, &line);
        let averages = RidgeAverages::new(&outline, &frame);
        assert!(averages.blocks.iter().any(Option::is_some));
        assert!(averages.blocks[7].is_none(), "step in the ridge uses direct sampling");
        for column in &outline.columns {
            for dy in (-15..=15).step_by(3) {
                for dx in -15..=15 {
                    let x = column.x.wrapping_add_signed(dx);
                    let y = column.first_y.wrapping_add_signed(dy);
                    let cached = averages.column(column,dx,dy);
                    for (i, mean) in cached.into_iter().enumerate() {
                        let direct = average(&frame, x, y+i*RIDGE_STEP, outline.cap*3.).min(outline.cap);
                        assert_eq!(mean.to_bits(),direct.to_bits(), "x={x} y={y} i={i}");
                    }
                }
            }
        }
    }


    #[test]
    fn an_outline_with_dark_slopes_constrains_both_axes(){
        let line:Vec<_>=(0..1024).map(|x|160.+(x as f32*0.023).sin()*32.).collect();
        let image=|dx:usize,dy:usize|Image{w:1024,h:320,rgb:(0..1024*320).map(|i|{
            let y=(i/1024+dy) as f32;
            let mut value=if y<line[(i%1024+dx)%1024]{0.017}else{0.0006};
            if i%2341==0{value=0.85;}
            [value;3]
        }).collect()};
        let frame=image(0,0);
        let outline=Outline::new(&frame,&line);
        assert_eq!(outline.check(&frame).unwrap().1,0.);
        assert!(outline.check(&image(2,0)).is_err());
        assert!(outline.check(&image(0,2)).is_err());
        assert!(outline.check(&image(5,0)).is_err());
        assert!(outline.check(&image(0,4)).is_err());
    }
    #[test]
    fn drifting_light_is_not_a_moving_ridge(){
        let line:Vec<_>=(0..1024).map(|x|160.+(x as f32*0.027).sin()*10.).collect();
        let image=|offset:f32,motion:usize|Image{w:1024,h:320,rgb:(0..1024*320).map(|i|{
            let x=i%1024;
            let light=0.014+0.008*((x as f32+offset)*0.046).sin();
            let v=if (i/1024) as f32>=line[(x+motion)%1024]{0.001}else{light};
            [v;3]
        }).collect()};
        let outline=Outline::new(&image(0.,0),&line);
        let changed=image(4.,0);
        assert_eq!(outline.stationary(&RidgeAverages::new(&outline,&changed)),Some(0.));
        assert_eq!(outline.check(&changed).unwrap().1,0.);
        assert!(outline.check(&image(4.,3)).is_err());
        let flat=vec![160.;1024];
        let im=Image{w:1024,h:320,rgb:(0..1024*320).map(|i|[if i/1024<160{0.01}else{0.};3]).collect()};
        let outline=Outline::new(&im,&flat);
        assert!(outline.stationary(&RidgeAverages::new(&outline,&im)).is_none());
    }
    #[test]
    fn reject_moved_foreground(){
        fn image(d:usize)->Image{
            Image{w:1920,h:512,rgb:(0..1920*512).map(|i|{
                let (x,y)=((i%1920+d)/12,(i/1920)/11);
                [((x*x+31*y*y+3*x*y)%107) as f32;3]
            }).collect()}
        }
        let im=image(0);
        let tripod=Tripod::new(&im,&[180.;1920]);
        assert_eq!(tripod.check(&im).unwrap(),(6,0.));
        assert!(tripod.check(&image(6)).is_err());
    }
}

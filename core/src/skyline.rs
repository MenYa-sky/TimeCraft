//! Fixed tripod: infer ONE boundary from several ungraded display frames.
//! Input is frame-major BGRA. Refine a coarse skyline into a 2D matte.
fn estimate(frames:&[[u8;4]],w:usize,h:usize)->(Vec<u8>,bool){
    let n=w*h;
    let count=frames.len()/n;
    // Symmetric normalized contrast: consistent edges survive changes in
    // exposure. Use a median so moving clouds, lights and boats don't vote
    // as permanent contours. Each frame votes at the same coordinates.
    let luminance:Vec<f32>=frames.iter().map(|p|
        0.2126*p[2] as f32+0.7152*p[1] as f32+0.0722*p[0] as f32).collect();
    let edge=|a:usize,b:usize|{
        let mut values=[0.;5];
        for (k,v) in values[..count].iter_mut().enumerate(){
            let (u,t)=(luminance[k*n+a],luminance[k*n+b]);
            *v=(u-t)/(32.+u.min(t));
        }
        values[..count].sort_unstable_by(f32::total_cmp);
        values[count/2]
    };
    let lo=(h/24).max(4);
    let hi=(h-h/16).min(h-4);
    let mut back=vec![0u16;n];
    let mut prev=vec![0f32;h];
    let mut next=prev.clone();
    let mut vertical=prev.clone();
    let mut peak=prev.clone();
    let mut parent=vec![0u16;h];
    let mut support=vec![false;n];
    for x in 0..w{
        // Two sweeps evaluate arbitrary vertical transitions in O(h).
        // A tall jump is cheap only along a persistent vertical contour.
        for y in lo..hi{
            let i=y*w+x;
            let l=x.saturating_sub(2);
            let r=(x+1).min(w-1);
            let fine=edge(i-x+x.saturating_sub(1),i).abs();
            let wide=edge(i-x+l,i-x+r).abs();
            vertical[y]=0.012+0.21*(1.-(fine*6.+wide*2.8).min(1.));
            peak[y]=prev[y];
            parent[y]=y as u16;
        }
        for y in lo+1..hi{
            let cost=peak[y-1]-vertical[y-1];
            if cost>peak[y]{peak[y]=cost;parent[y]=parent[y-1];}
        }
        for y in (lo..hi-1).rev(){
            let cost=peak[y+1]-vertical[y];
            if cost>peak[y]{peak[y]=cost;parent[y]=parent[y+1];}
        }
        let mut texture=0.;
        for y in lo..hi{
            let i=y*w+x;
            let narrow=edge(i-w,i);
            let wide=edge(i-3*w,i+2*w);
            let signed=0.7*narrow+0.3*wide;
            let contrast=(signed.abs()*4.).min(1.);
            // Sky usually has a brighter, smoother region above the edge.
            // Allow a reverse edge for backlit clouds and pale buildings.
            let reward=contrast*if signed>=0.{1.}else{0.62};
            let prior=(y as f32/h as f32-0.55).abs()*0.23;
            let mut best=peak[y]-0.14;
            let mut origin=parent[y];
            if prev[y]>=best{best=prev[y];origin=y as u16;}
            next[y]=best+reward+0.12*(narrow.abs()*4.).min(1.)-prior-texture;
            back[i]=origin;
            support[i]=contrast>0.27;
            texture+=0.042*((narrow.abs()-0.035)*8.).clamp(0.,1.);
            // A single high-ISO exposure has no temporal median. Accumulating
            // grain across hundreds of rows can outweigh even a sharp ridge.
            if count==1 { texture=texture.min(0.18); }
        }
        std::mem::swap(&mut prev,&mut next);
    }
    let mut y=(lo..hi).max_by(|&a,&b|prev[a].total_cmp(&prev[b])).unwrap();
    let mut line=vec![0;w];
    let mut hits=0;
    for x in (0..w).rev(){
        line[x]=y as i32;
        hits+=usize::from(support[y*w+x]);
        y=back[y*w+x] as usize;
    }
    let mut sky=vec![0u8;n];
    for x in 0..w{
        for y in 0..line[x] as usize{sky[y*w+x]=255;}
    }
    // Snap vertical sides independently on each row. This lets an overhang
    // be wider than its base and keeps the gaps between adjacent buildings.
    let radius=(w/110).clamp(3,12);
    for y in lo..hi{
        let row=y*w;
        for x in 1..w{
            let left=y<line[x-1] as usize;
            if left==(y<line[x] as usize){continue}
            let mut best=x;
            let mut score=0.075;
            for u in x.saturating_sub(radius).max(1)..=(x+radius).min(w-1){
                let a=edge(row+u-1,row+u);
                let b=edge(row+u.saturating_sub(2),row+(u+1).min(w-1));
                let dist=u.abs_diff(x) as f32;
                let cost=0.045*dist+0.004*dist*dist;
                let value=(0.65*a+0.35*b)*if left{1.}else{-1.};
                if value.min(0.65)-cost>score{score=value.min(0.65)-cost;best=u;}
            }
            // Don't let two boundaries cross within a narrow gap.
            let range=x.min(best)..x.max(best);
            if range.clone().all(|u|(y<line[u] as usize)==(left!=(best>x))){
                sky[row+range.start..row+range.end].fill(if left==(best>x){255}else{0});
            }
        }
    }
    // Grow narrow aerials upwards from a connected rooftop. Demand sustained
    // two-sided contrast in the same column, not a single dark sky pixel.
    let base=sky.clone();
    for x in 2..w-2{
        let top=(lo..hi).find(|&y|base[y*w+x]==0).unwrap_or(hi);
        let mut start=top;
        for y in (lo..top).rev(){
            let i=y*w+x;
            let supported=[2,4].iter().any(|&d|x>=d&&x+d<w&&
                edge(i-d,i)>0.065&&edge(i+d,i)>0.065);
            if !supported{break}
            start=y;
        }
        if top-start>=4{for y in start..top{sky[y*w+x]=0;}}
    }
    (sky,hits*3>=w)
}

/// # Safety
/// The caller owns a contiguous BGRA input and a separate writable matte of w*h bytes.
#[no_mangle]
pub unsafe extern "C" fn tc_skyline_v10(pixels:*const [u8;4],size:usize,w:usize,h:usize,count:usize,out:*mut u8)->i32{
    if pixels.is_null()||out.is_null()||!(1..=1280).contains(&w)||!(1..=1280).contains(&h)
        ||!matches!(count,3|5)||size!=4*w*h*count{return 0}
    if h<16||w<8{let m=std::slice::from_raw_parts_mut(out,w*h);m.fill(0);m[..w*(h/2)].fill(255);return 2}
    let (line,clear)=estimate(std::slice::from_raw_parts(pixels,w*h*count),w,h);
    std::ptr::copy_nonoverlapping(line.as_ptr(),out,w*h);
    if clear{1}else{2}
}

#[derive(Default)]
struct Region {
    count: usize,
    blue: usize,
    green: usize,
    textured: usize,
    light: f32,
}

fn photo_luma([b, g, r, _]: [u8; 4]) -> f32 {
    0.2126 * f32::from(r) + 0.7152 * f32::from(g) + 0.0722 * f32::from(b)
}

impl Region {
    fn add(&mut self, [b, g, r, _]: [u8; 4], light: f32, difference: f32) {
        self.count += 1;
        self.blue += usize::from(f32::from(b) - f32::from(r) > (f32::from(b) * 0.08).max(5.)
            && b.saturating_add(2) >= g);
        self.green += usize::from(g > r.max(b).saturating_add(7));
        self.textured += usize::from(difference > (8. + 0.12 * light));
        self.light += light;
    }

    fn fraction(&self, value: usize) -> f32 {
        value as f32 / self.count.max(1) as f32
    }

    fn mean(&self) -> f32 {
        self.light / self.count.max(1) as f32
    }
}

// A tall, slightly leaning tower can fall outside the vertical transition
// of a single-column skyline. Follow dark silhouettes upwards only where
// both flanks still have brighter sky and the base is connected to land.
fn recover_towers(matte: &mut [u8], filtered: &[[u8; 4]], w: usize, h: usize) {
    let radius = (w / 22).clamp(8, 60);
    let mut above = vec![0u8; w];
    for y in (0..h-1).rev() {
        let row = y*w;
        let next = row+w;
        above.copy_from_slice(&matte[row..next]);
        for x in 1..w-1 {
            if matte[row+x] == 0 || matte[next+x-1..=next+x+1].iter().all(|&v| v != 0) {
                continue;
            }
            let dark = filtered[row+x][0] as usize;
            let threshold = dark + (dark / 3).max(19);
            let sky = |u: usize| matte[row+u] == 255 && filtered[row+u][0] as usize >= threshold;
            if (x.saturating_sub(radius)..x).rev().any(sky) && (x+1..(x+radius+1).min(w)).any(sky) {
                above[x] = 0;
            }
        }
        matte[row..next].copy_from_slice(&above);
    }
}

/// Recover buildings that rise well outside the narrow matting band.
/// Only the automatic sequence prior is eligible. Follow connected dark
/// structures with brighter sky on both sides before original-size matting.
/// # Safety
/// Separate initialized RGB16LE and writable binary mask buffers.
#[no_mangle]
pub unsafe extern "C" fn tc_rooftops_v27(
    rgb: *const u8, bytes: usize, width: usize, height: usize,
    mask: *mut u8, n: usize, w: usize, h: usize, skip: usize,
) -> i32 {
    if rgb.is_null() || mask.is_null() || !(1..=65535).contains(&width)
        || !(1..=65535).contains(&height) || width * height > 105_000_000
        || bytes != width * height * 6 || !(1..=1280).contains(&w)
        || !(1..=1280).contains(&h) || n != w*h || w>width || h>height
        || (skip != 0 && (width.div_ceil(skip) != w || height.div_ceil(skip) != h))
        || (rgb as usize).checked_add(bytes).is_none()
        || (mask as usize).checked_add(n).is_none()
        || ((rgb as usize) < mask as usize + n && (mask as usize) < rgb as usize + bytes)
    {
        return 0;
    }
    if w<8 || h<16 {return 1;}
    let source=std::slice::from_raw_parts(rgb,bytes);
    let matte=std::slice::from_raw_parts_mut(mask,n);
    let mut gray=vec![[0u8;4];n];
    let position=|i:usize, size:usize, grid:usize| {
        if skip==0 { (2*i+1)*size/(2*grid) }
        else { (i*skip+(skip/2).min(size-1)).min(size-1) }
    };
    for y in 0..h {
        let row=position(y,height,h)*width;
        for x in 0..w {
            let i=6*(row+position(x,width,w));
            let l=photo_luma([source[i+5],source[i+3],source[i+1],255]);
            gray[y*w+x]=[l.round() as u8;4];
        }
    }
    // Median only for this coarse support test. The full-size pass reads
    // the untouched guide, including isolated faint stars and thin branches.
    let filtered=median_luma(&gray,w,h);
    recover_towers(matte,&filtered,w,h);
    1
}

fn median_luma(pixels: &[[u8; 4]], w: usize, h: usize) -> Vec<[u8;4]> {
    // Restrict spatial filtering to boundary detection. Never smooth the photo.
    let mut filtered = pixels.to_vec();
    for y in 1..h-1 {
        for x in 1..w-1 {
            let i = y*w+x;
            let mut values = [0u8; 9];
            for (r, row) in [i-w, i, i+w].into_iter().enumerate() {
                for c in 0..3 {
                    values[3*r+c] = photo_luma(pixels[row+c-1]).round() as u8;
                }
            }
            values.select_nth_unstable(4);
            filtered[i] = [values[4]; 4];
        }
    }
    filtered
}

fn photo_estimate(pixels: &[[u8; 4]], w: usize, h: usize) -> (Vec<u8>, bool) {
    if w < 8 || h < 16 {
        return (vec![0; w * h], false);
    }
    let filtered=median_luma(pixels,w,h);
    let (mut matte, clear) = estimate(&filtered, w, h);
    recover_towers(&mut matte, &filtered, w, h);
    let mut upper = Region::default();
    let mut lower = Region::default();
    for y in (0..h - 1).step_by(2) {
        for x in (0..w - 1).step_by(2) {
            let i = y * w + x;
            if matte[i + 1] != matte[i] || matte[i + w] != matte[i] {
                continue;
            }
            let light = photo_luma(pixels[i]);
            let difference = (light - photo_luma(pixels[i + 1])).abs()
                .max((light - photo_luma(pixels[i + w])).abs());
            let side = if matte[i] == 255 { &mut upper } else { &mut lower };
            side.add(pixels[i], light, difference);
        }
    }

    let upper_blue = upper.fraction(upper.blue);
    let lower_blue = lower.fraction(lower.blue);
    let upper_green = upper.fraction(upper.green);
    let top_texture = upper.fraction(upper.textured);
    let bottom_texture = lower.fraction(lower.textured);
    let blue_transition = upper_blue > 0.28 && upper_blue > lower_blue + 0.16;
    let sky_plausible = blue_transition
        || (upper_green < 0.12 && (upper.mean() > lower.mean() + 6.
            || bottom_texture > 0.04 + 1.8 * top_texture));

    // The sequence estimator always returns a skyline. In a single photo an
    // unsupported line should not silently split a flat surface, or an
    // unobstructed blue sky. The latter can also be water or a painted wall.
    if !clear && upper_blue > 0.72 && lower_blue > 0.72
        && top_texture.max(bottom_texture) < 0.035
    {
        matte.fill(255);
        return (matte, false);
    }
    if (!clear && !sky_plausible) || (upper_green > 0.50 && upper_blue < 0.12) {
        matte.fill(0);
        return (matte, false);
    }
    // Two featureless gray bands could just as well be a wall.
    let flat_division = !blue_transition && top_texture.max(bottom_texture) < 0.002
        && matte.chunks_exact(w).all(|row| row.iter().all(|&v| v == row[0]));
    (matte, clear && !flat_division && sky_plausible && top_texture < 0.16)
}

/// # Safety
/// The caller owns one contiguous BGRA8 frame and a distinct w*h byte output.
/// Return 1 for a supported skyline and 2 when the matte needs review.
#[no_mangle]
pub unsafe extern "C" fn tc_photo_sky_v23(
    pixels: *const [u8; 4], size: usize, w: usize, h: usize, out: *mut u8,
) -> i32 {
    if pixels.is_null() || out.is_null() || !(1..=1280).contains(&w)
        || !(1..=1280).contains(&h) || size != 4 * w * h
    {
        return 0;
    }
    let input = std::slice::from_raw_parts(pixels, w * h);
    let (matte, clear) = photo_estimate(input, w, h);
    std::ptr::copy_nonoverlapping(matte.as_ptr(), out, matte.len());
    if clear { 1 } else { 2 }
}

#[cfg(test)]
mod tests{
    use super::*;
    #[test]
    fn skyline_rejects_transient_edges_and_follows_towers(){
        let (w,h)=(180,140);
        let ridge=|x|if (66..80).contains(&x){27}else{90};
        let mut data=Vec::new();
        for k in 0..5{for y in 0..h{for x in 0..w{
            let l=if (k*9..k*9+6).contains(&y){220}else if y<ridge(x){120+k*10}else{32+k*2};
            data.push([l as u8;4]);
        }}}
        let (line,clear)=estimate(&data,w,h);
        assert!(clear);
        assert!((0..w*h).all(|i|(line[i]>0)==(i/w<ridge(i%w))));
    }
    #[test]
    fn blank_scene_requests_review(){
        assert!(!estimate(&vec![[80;4];3*80*60],80,60).1);
    }

    #[test]
    fn photo_sky_follows_day_and_dark_ridges() {
        let (w, h) = (96, 80);
        let ridge = |x: usize| if (36..51).contains(&x) { 25 } else { 51 };
        for (sky, ground) in [([201, 146, 84, 255], [49, 85, 49, 255]),
            ([35, 27, 23, 255], [7, 7, 8, 255])]
        {
            let pixels: Vec<_> = (0..w*h).map(|i| {
                if i / w < ridge(i % w) { sky } else { ground }
            }).collect();
            let (matte, clear) = photo_estimate(&pixels, w, h);
            assert!(clear);
            assert!(matte.iter().enumerate().all(|(i, &v)| {
                let y = i / w;
                let horizon = ridge(i % w);
                if y.abs_diff(horizon) <= 2 { true } else { (v == 255) == (y < horizon) }
            }));
        }
    }

    #[test]
    fn towers_require_sky_on_both_sides_and_a_connected_base() {
        let (w,h)=(400usize,160usize);
        let mut mask:Vec<_>=(0..w*h).map(|i| if i/w<140 {255} else {0}).collect();
        let mut filtered=vec![[120;4];w*h];
        for y in 30..140 {
            let left=110+y/12;
            filtered[y*w+left..y*w+left+12].fill([40;4]);
        }
        filtered[75*w+250..75*w+262].fill([40;4]);
        recover_towers(&mut mask, &filtered,w,h);
        assert_eq!(mask[35*w+115],0);
        assert_eq!(mask[35*w+109],255);
        assert_eq!(mask[75*w+255],255);
    }

    #[test]
    fn original_rooftop_recovery_requires_a_ground_connection() {
        let (w,h)=(240usize,90usize);
        let (sw,sh)=(w*3-1,h*3-2);
        let mut prior:Vec<_>=(0..w*h).map(|i|if i/w<60{255u8}else{0}).collect();
        let mut rgb=vec![140u8;6*sw*sh];
        for y in 15..60 {
            let x=85+y/10;
            for row in 3*y..3*y+3 {
                rgb[6*(row*sw+x*3)..6*(row*sw+x*3+18)].fill(30);
                if y<50 {rgb[6*(row*sw+360)..6*(row*sw+378)].fill(30);}
            }
        }
        let run=|mask:&mut [u8],skip|unsafe{
            tc_rooftops_v27(rgb.as_ptr(),rgb.len(),sw,sh,mask.as_mut_ptr(),mask.len(),w,h,skip)
        };
        assert_eq!(run(&mut prior,2),0);
        assert_eq!(run(&mut prior,3),1);
        assert_eq!(prior[20*w+89],0);
        assert_eq!(prior[20*w+122],255);
        assert_eq!(prior[20*w+84],255);
    }

    #[test]
    fn noisy_star_field_preserves_a_low_silhouette_and_gray_bands_need_review() {
        let (w, h) = (180usize, 440usize);
        let mut seed = 1u32;
        let ridge = |x: usize| 382 - x.abs_diff(90) / 2;
        let pixels: Vec<_> = (0..w*h).map(|i| {
            seed = seed.wrapping_mul(1664525).wrapping_add(1013904223);
            let l = if i/w >= ridge(i%w) { 4 } else if seed % 53 == 0 { 230 }
                else { 21+(seed>>28) as u8 };
            [l, l, l, 255]
        }).collect();
        let (mask, _) = photo_estimate(&pixels,w,h);
        assert!((0..w*h).filter(|&i| (mask[i] == 255) != (i/w < ridge(i%w))).count() < 2*w);
        let wall: Vec<_> = (0..w*h).map(|i| if i < w*h/2 {[220;4]} else {[52;4]}).collect();
        assert!(!photo_estimate(&wall,w,h).1);
    }

    #[test]
    fn flat_photos_and_small_inputs_do_not_invent_a_horizon() {
        let (w, h) = (64, 48);
        for (color, expected) in [([80, 80, 80, 255], 0), ([160, 116, 84, 255], 255),
            ([40, 90, 35, 255], 0)]
        {
            let (matte, clear) = photo_estimate(&vec![color; w * h], w, h);
            assert!(!clear);
            assert!(matte.iter().all(|&v| v == expected));
        }
        let (matte, clear) = photo_estimate(&[[255; 4]; 4 * 3], 4, 3);
        assert!(!clear && matte == [0; 12]);
    }
}

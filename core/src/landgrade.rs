//! Grade the two sides of one immutable matte in linear RGB. Alpha
//! composites the two complete grades, including the clipped gradients.
use super::{encoded, linear_table, ramp, threshold, Setting};
#[path="master.rs"]
mod master;
#[path="grade20.rs"]
mod grade20;
use grade20::{CoverageInput, Layer, LegacyGradients, Neighborhood, RecordVersion, Tracks};

#[repr(C)]
#[derive(Clone,Copy,Default)]
pub struct Grade{ev:f32,center:f32,width:f32,warmth:f32,saturation:f32}

#[derive(Clone,Copy)]
struct Transform{gain:[f32;3],sat:f32}
impl Transform{
    fn new(g:Grade,p:Grade,local:Grade,y:f32,sky:bool,correction:f32)->Self{
        Self::with_local_ev(g,p,local.ev*gradient_weight(local,y,sky),correction)
    }
    fn with_local_ev(g:Grade,p:Grade,local_ev:f32,correction:f32)->Self{
        let ev=(g.ev+correction)+p.ev+local_ev;
        let tint=(g.warmth+p.warmth)*0.45;
        Self{gain:[(ev-tint).exp2(),ev.exp2(),(ev+tint).exp2()],sat:(1.+g.saturation)*(1.+p.saturation)}
    }
    fn apply(self,mut rgb:[f32;3])->[f32;3]{
        for (v,g) in rgb.iter_mut().zip(self.gain){*v*=g;}
        if self.sat!=1.{
            let y=0.0722*rgb[0]+0.7152*rgb[1]+0.2126*rgb[2];
            for v in &mut rgb{*v=y+(*v-y)*self.sat;}
        }
        rgb
    }
    fn neutral(self)->bool{self.sat==1.&&self.gain==[1.;3]}
}

fn gradient_weight(local: Grade, y: f32, sky: bool) -> f32 {
    ramp(Setting { ev: local.ev, center: local.center, width: local.width }, y, sky)
}

fn side_transform(s: &[Grade], correction: [f32; 2], layer: usize, amount: f32, feather: f32) -> Transform {
    let j = 1 + 2 * layer;
    Transform::with_local_ev(s[0], s[j], (s[j + 1].ev * feather) * amount,
        super::feather_ev(correction, layer, feather))
}

fn grade(buf:&mut [[u8;4]],w:usize,matte:&[u8],s:&[Grade],overlay:i32,correction:[f32;2]){
    let table=super::encode_table();
    let lut=linear_table();
    let h=buf.len()/w;
    for (row,(pixels,alpha)) in buf.chunks_exact_mut(w).zip(matte.chunks_exact(w)).enumerate(){
        let y=(row as f32+0.5)/h as f32;
        let a=Transform::new(s[0],s[1],s[2],y,true,correction[0]);
        let b=Transform::new(s[0],s[3],s[4],y,false,correction[1]);
        let mask_view=if overlay==2||overlay==4{
            let m=s[overlay as usize];
            ramp(Setting{ev:m.ev,center:m.center,width:m.width},y,overlay==2)
        }else{1.};
        for (x,(p,&v)) in pixels.iter_mut().zip(alpha).enumerate(){
            let t=v as f32/255.;
            if (v>0&&!a.neutral())||(v<255&&!b.neutral()){
                let src=[lut[p[0] as usize],lut[p[1] as usize],lut[p[2] as usize]];
                let out=match v{
                    0=>b.apply(src),
                    255=>a.apply(src),
                    _=>{
                        let (sky,ground)=(a.apply(src),b.apply(src));
                        std::array::from_fn(|i|ground[i]+t*(sky[i]-ground[i]))
                    }
                };
                let dither=(v>0&&correction[0]!=0.)||(v<255&&correction[1]!=0.);
                let bias=if dither{threshold(x,row)}else{0.5};
                for i in 0..3{
                    p[i]=(super::encode_gain(table,out[i],dither&&correction[0]!=correction[1])+bias) as u8;
                }
            }
            if overlay!=0{
                let (weight,tint)=if overlay<=2{(t,[85.,171.,255.])}else{(1.-t,[187.,203.,62.])};
                for i in 0..3{p[i]=(p[i] as f32+(tint[i]-p[i] as f32)*(0.5*weight*mask_view)).round() as u8;}
            }
        }
    }
}

/// # Safety
/// The caller pins disjoint BGRA, one weight per pixel, and five grade records.
#[no_mangle]
pub unsafe extern "C" fn tc_landgrade_v10(pixels:*mut [u8;4],size:usize,w:usize,h:usize,
    mask:*const u8,len:usize,settings:*const Grade,overlay:i32,comp:f32)->i32{
    tc_landgrade_v18(pixels,size,w,h,mask,len,settings,overlay,comp,comp)
}

/// # Safety
/// Same pinned buffers as `tc_landgrade_v10`.
#[no_mangle]
pub unsafe extern "C" fn tc_landgrade_v18(pixels:*mut [u8;4],size:usize,w:usize,h:usize,
    mask:*const u8,len:usize,settings:*const Grade,overlay:i32,sky_ev:f32,ground_ev:f32)->i32{
    let correction=[sky_ev,ground_ev];
    if pixels.is_null()||mask.is_null()||settings.is_null()||!(1..=1280).contains(&w)||!(1..=1280).contains(&h)
        ||size!=w*h*4||len!=w*h||!(0..=4).contains(&overlay)||correction.iter().any(|v|!(-0.5..=0.5).contains(v)){return 0}
    let s=std::slice::from_raw_parts(settings,5);
    if s.iter().any(|v|!(-3.0..=3.0).contains(&v.ev)||!(0.0..=1.0).contains(&v.center)||
        !(0.05..=2.0).contains(&v.width)||!(-1.0..=1.0).contains(&v.warmth)||!(-1.0..=1.0).contains(&v.saturation)){return 0}
    grade(std::slice::from_raw_parts_mut(pixels,w*h),w,std::slice::from_raw_parts(mask,len),s,overlay,correction);
    1
}

fn valid_grades(grades: &[Grade], min_width: f32) -> bool {
    grades.iter().all(|v| {
        (-3. ..=3.).contains(&v.ev) && (0. ..=1.).contains(&v.center)
            && (min_width..=2.).contains(&v.width) && (-1. ..=1.).contains(&v.warmth)
            && (-1. ..=1.).contains(&v.saturation)
    })
}

#[derive(Clone, Copy)]
enum PreviewMatte<'a> {
    Single,
    Soft(&'a [u8]),
    Ridge(&'a [f32], f32),
    Refined(&'a [u8], &'a [f32], f32),
}

impl PreviewMatte<'_> {
    fn sample(self, x: usize, y: usize, w: usize) -> (Option<f32>, f32) {
        match self {
            Self::Single => (None, 1.),
            Self::Soft(mask) => (Some(mask[y * w + x] as f32 / 255.), 1.),
            Self::Refined(mask, line, feather) => {
                let d = (line[x] - (y as f32 + 0.5)).abs();
                let t = if feather > 0. { (d / feather).min(1.) } else { 1. };
                (Some(mask[y * w + x] as f32 / 255.), t * t * (3. - 2. * t))
            }
            Self::Ridge(line, feather) => {
                let d = line[x] - (y as f32 + 0.5);
                let t = if feather > 0. { (d.abs() / feather).min(1.) } else { 1. };
                (Some(if d > 0. { 1. } else { 0. }), t * t * (3. - 2. * t))
            }
        }
    }
}

#[derive(Clone, Copy)]
enum MaskView {
    Legacy,
    Red,
    Coverage,
    Color,
}

impl MaskView {
    fn decode(value: usize) -> Option<(Self, usize)> {
        let mode = match value / 100 {
            0 => Self::Legacy,
            1 => Self::Red,
            2 => Self::Coverage,
            3 => Self::Color,
            _ => return None,
        };
        Some((mode, value % 100))
    }

    fn paint(self, pixel: &mut [u8; 4], coverage: f32) {
        match self {
            Self::Legacy => unreachable!(),
            Self::Red if coverage > 0. => tint_pixel(pixel, [0., 0., 255.], 0.5 * coverage),
            Self::Coverage => pixel[..3].fill((255. * coverage).round() as u8),
            Self::Color if coverage < 1. => {
                let lut = linear_table();
                let bgr = [lut[pixel[0] as usize], lut[pixel[1] as usize], lut[pixel[2] as usize]];
                let gray = grade20::luma(bgr);
                let table = super::encode_table();
                for (output, channel) in pixel.iter_mut().zip(bgr) {
                    let linear = gray + coverage * (channel - gray);
                    *output = (super::encode_gain(table, linear, true) + 0.5) as u8;
                }
            }
            _ => {}
        }
    }
}

fn tint_pixel(pixel: &mut [u8; 4], tint: [f32; 3], weight: f32) {
    if weight > 0. {
        for (channel, target) in pixel.iter_mut().zip(tint) {
            let value = f32::from(*channel);
            *channel = (value + (target - value) * weight).round() as u8;
        }
    }
}

// Independent scanlines, always using full-image coordinates (matte, dither and shape).
// Limit concurrency even if the editor is decoding several proxies simultaneously.
fn grade_rows<T: Send>(dst: &mut [T], w: usize, parallel: bool, render: impl Fn(usize, &mut [T]) + Sync) {
    let workers = if parallel && dst.len() >= 256_000 {
        std::thread::available_parallelism().map_or(1, |n| n.get()).min(8)
    } else { 1 };
    let h = dst.len() / w;
    let rows = h.div_ceil(workers);
    let run = |start: usize, block: &mut [T]| {
        for (offset, row) in block.chunks_exact_mut(w).enumerate() {
            render(start + offset, row);
        }
    };
    if rows == h { return run(0, dst); }
    // A sky-only denoise pass costs much more than landscape exposure.
    // Distribute bands across the frame; never split or reorder a pixel's edits.
    let band = rows.div_ceil(8).max(16).min(rows);
    let mut jobs = (0..workers).map(|_| Vec::with_capacity(8)).collect::<Vec<_>>();
    for (i, block) in dst.chunks_mut(band * w).enumerate() {
        jobs[i % workers].push((i * band, block));
    }
    std::thread::scope(|scope| {
        let mut jobs = jobs.into_iter();
        let first = jobs.next().unwrap();
        for bands in jobs {
            let run = &run;
            scope.spawn(move || for (start, block) in bands { run(start, block); });
        }
        for (start, block) in first { run(start, block); }
    });
}

struct PhotoMask {
    operations: (*const f32, usize),
    guide: Option<(*const u8, usize)>,
}

fn disjoint_guide(guide: *const u8, len: usize, out: *mut u8, out_bytes: usize) -> bool {
    let g = guide as usize;
    let d = out as usize;
    match (g.checked_add(len), d.checked_add(out_bytes)) {
        (Some(guide_end), Some(out_end)) => guide_end <= d || out_end <= g,
        _ => false,
    }
}

/// Show a mask on an already graded display buffer. The hundreds digit of
/// `selected` chooses the inspection mode and the remainder selects the track.
/// # Safety
/// Caller provides nonoverlapping BGRA, one matte byte per pixel and count
/// validated-size V22 records for the duration of the call.
#[no_mangle]
pub unsafe extern "C" fn tc_photo_overlay_v23(
    pixels: *mut [u8; 4], bytes: usize, w: usize, h: usize, mask: *const u8, len: usize,
    data: *const f32, count: usize, selected: usize,
) -> i32 {
    photo_overlay(pixels, bytes, w, h, mask, len, data, count, selected, None)
}

/// # Safety
/// Same pinned buffers as V23, plus `ops_len` floats holding the mask operations.
#[no_mangle]
pub unsafe extern "C" fn tc_photo_overlay_v24(
    pixels: *mut [u8; 4], bytes: usize, w: usize, h: usize, mask: *const u8, len: usize,
    data: *const f32, count: usize, selected: usize, ops: *const f32, ops_len: usize,
) -> i32 {
    photo_overlay(pixels, bytes, w, h, mask, len, data, count, selected,
        Some(PhotoMask { operations: (ops, ops_len), guide: None }))
}

/// # Safety
/// Same pinned buffers as V24. The immutable guide is a separate neutral
/// sRGB image of identical dimensions, in BGRA8 or little-endian RGBA16.
#[no_mangle]
pub unsafe extern "C" fn tc_photo_overlay_v25(
    pixels: *mut [u8; 4], bytes: usize, w: usize, h: usize, mask: *const u8, len: usize,
    data: *const f32, count: usize, selected: usize, ops: *const f32, ops_len: usize,
    guide: *const u8, guide_len: usize,
) -> i32 {
    if !disjoint_guide(guide, guide_len, pixels.cast(), bytes) {
        return 0;
    }
    photo_overlay(pixels, bytes, w, h, mask, len, data, count, selected,
        Some(PhotoMask { operations: (ops, ops_len), guide: Some((guide, guide_len)) }))
}

unsafe fn photo_overlay(
    pixels: *mut [u8; 4], bytes: usize, w: usize, h: usize, mask: *const u8, len: usize,
    data: *const f32, count: usize, selected: usize, photo: Option<PhotoMask>,
) -> i32 {
    let Some((view, selected)) = MaskView::decode(selected) else { return 0 };
    if pixels.is_null() || mask.is_null() || !(1..=65535).contains(&w) || !(1..=65535).contains(&h)
        || w*h > 105_000_000 || bytes != w*h*4 || len != w*h || selected >= count {
        return 0;
    }
    let tracks = match photo {
        Some(mask) => Tracks::decode_photo_mask(data, count, w, h, mask.operations, mask.guide),
        None => Tracks::decode(data, count, w, h, RecordVersion::V23Photo),
    };
    let Some(tracks) = tracks else { return 0 };
    let dst = std::slice::from_raw_parts_mut(pixels, w*h);
    let sky = std::slice::from_raw_parts(mask, len);
    grade_rows(dst, w, true, |y, row| {
        for (x, p) in row.iter_mut().enumerate() {
            let alpha = Some(sky[y * w + x] as f32 / 255.);
            match view {
                MaskView::Legacy => {
                    let (weight, tint) = tracks.overlay(selected, x, y, alpha);
                    tint_pixel(p, tint, weight);
                }
                _ => view.paint(p, tracks.selection(selected, x, y, alpha)),
            }
        }
    });
    1
}

fn preview(
    pixels: &mut [[u8; 4]], w: usize, s: &[Grade], correction: [f32; 2],
    matte: PreviewMatte<'_>, tracks: &Tracks<'_>, overlay: i32,
) {
    // Reuse the V18 paths whenever V20 has no visible adjustment. Preserve
    // their quantization and exact outputs for existing neutral recipes.
    let legacy = tracks.legacy();
    if overlay <= 4 && !legacy.any() && !tracks.active(!matches!(matte, PreviewMatte::Single)) {
        match matte {
            PreviewMatte::Single if s[0].ev == 0. && s[0].warmth == 0.
                && s[0].saturation == 0. && correction[0] == 0. => return,
            PreviewMatte::Soft(mask) => {
                grade(pixels, w, mask, s, overlay, correction);
                return;
            }
            PreviewMatte::Ridge(line, feather)
                if [s[0], s[1], s[3]].iter().all(|v| v.warmth == 0. && v.saturation == 0.) =>
            {
                let settings: [Setting; 5] = std::array::from_fn(|i| Setting {
                    ev: s[i].ev, center: s[i].center, width: s[i].width,
                });
                super::render(pixels, line, feather, &settings, overlay, correction);
                return;
            }
            _ => {}
        }
    }

    let input = linear_table();
    let output = super::encode_table();
    let h = pixels.len() / w;
    let separate = !matches!(matte, PreviewMatte::Single);
    let matte_at = |x: usize, y: usize| match matte {
        PreviewMatte::Single => 1.,
        PreviewMatte::Soft(mask) | PreviewMatte::Refined(mask, ..) => mask[y * w + x] as f32 / 255.,
        PreviewMatte::Ridge(line, _) => f32::from(u8::from(line[x] > y as f32 + 0.5)),
    };
    let decode = |[b, g, r, _]: [u8; 4]| [input[b as usize], input[g as usize], input[r as usize]];
    let details = tracks.details(w, h, separate, |i| decode(pixels[i]), matte_at);

    // Preview writes in place. Read neighbors from the original BGRA even
    // when different scanline workers process the same region simultaneously.
    let frozen = tracks.has_neighborhood(separate).then(|| pixels.to_vec());
    let lookup = |i| decode(frozen.as_ref().unwrap()[i]);
    let neighborhood = frozen.as_ref().map(|_| Neighborhood::new(w, h, &lookup, &matte_at));
    let global = Transform::new(s[0], Grade::default(), Grade { width: 1., ..Grade::default() },
        0.5, true, correction[0]);
    grade_rows(pixels, w, true, |y, row| {
        let pos = (y as f32 + 0.5) / h as f32;
        let gradients = [gradient_weight(s[2], pos, true), gradient_weight(s[4], pos, false)];
        let unfeathered = [side_transform(s, correction, 0, gradients[0], 1.),
            side_transform(s, correction, 1, gradients[1], 1.)];

        for (x, p) in row.iter_mut().enumerate() {
            let (alpha, ridge_weight) = matte.sample(x, y, w);
            let dither = alpha.map_or(correction[0] != 0., |t| {
                (t > 0. && correction[0] != 0.) || (t < 1. && correction[1] != 0.)
            });
            let src = decode(*p);
            let spatial = details.as_ref().map(|map| (map, src));
            let fine = neighborhood.as_ref().map(|field| (field, src));
            let tune = |rgb, layer| tracks.apply(rgb, layer, x, y, spatial, fine);
            let grade = |t: Transform| if t.neutral() { src } else { t.apply(src) };
            let side = |layer: usize| {
                if ridge_weight == 1. && !legacy.has(layer) {
                    unfeathered[layer]
                } else {
                    let amount = legacy.weight(layer, x, y, gradients[layer]);
                    side_transform(s, correction, layer, amount, ridge_weight)
                }
            };
            let (base, rgb) = match alpha {
                None => {
                    let base = grade(global);
                    (base, tune(base, Layer::Global))
                }
                Some(0.) => {
                    let base = grade(side(1));
                    (base, tune(base, Layer::Ground))
                }
                Some(1.) => {
                    let base = grade(side(0));
                    (base, tune(base, Layer::Sky))
                }
                Some(t) => {
                    let (u, l) = (grade(side(0)), grade(side(1)));
                    let (up, low) = (tune(u, Layer::Sky), tune(l, Layer::Ground));
                    let mix = |a: [f32; 3], b: [f32; 3]| std::array::from_fn(|i| b[i] + t * (a[i] - b[i]));
                    (mix(u, l), mix(up, low))
                }
            };
            if rgb != src {
                let bias = if dither { threshold(x, y) } else { 0.5 };
                let fine = rgb != base || (dither && correction[0] != correction[1]);
                for i in 0..3 {
                    if rgb[i] != src[i] {
                        p[i] = (super::encode_gain(output, rgb[i], fine) + bias) as u8;
                    }
                }
            }
            let (weight, tint) = if overlay >= 5 {
                tracks.overlay(overlay as usize - 5, x, y, alpha)
            } else if let Some(t) = alpha.filter(|_| overlay != 0) {
                let (parent, tint) = if overlay <= 2 { (t, [85., 171., 255.]) }
                    else { (1. - t, [187., 203., 62.]) };
                let opacity = if matches!(matte, PreviewMatte::Ridge(..)) { 0.46 } else { 0.5 };
                let (gradient, feather) = if matches!(overlay, 2 | 4) {
                    let layer = usize::from(overlay == 4);
                    (legacy.weight(layer, x, y, gradients[layer]), ridge_weight)
                } else { (1., 1.) };
                (opacity * parent * gradient * feather, tint)
            } else {
                (0., [0.; 3])
            };
            tint_pixel(p, tint, weight);
        }
    });
}

fn inspect_preview(
    pixels: &mut [[u8; 4]], w: usize, s: &[Grade], matte: PreviewMatte<'_>,
    tracks: &Tracks<'_>, selected: usize, view: MaskView,
) {
    let h = pixels.len() / w;
    let legacy = tracks.legacy();
    grade_rows(pixels, w, true, |y, row| {
        let pos = (y as f32 + 0.5) / h as f32;
        let gradient = match selected {
            2 => gradient_weight(s[2], pos, true),
            4 => gradient_weight(s[4], pos, false),
            _ => 1.,
        };
        for (x, p) in row.iter_mut().enumerate() {
            let (alpha, feather) = matte.sample(x, y, w);
            let coverage = match selected {
                5.. => tracks.selection(selected - 5, x, y, alpha),
                _ => alpha.map_or(0., |sky| match selected {
                    1 => sky,
                    2 => sky * legacy.weight(0, x, y, gradient) * feather,
                    3 => 1. - sky,
                    4 => (1. - sky) * legacy.weight(1, x, y, gradient) * feather,
                    _ => unreachable!(),
                }),
            };
            view.paint(p, coverage);
        }
    });
}

/// The hundreds digit of `overlay` chooses the inspection mode. The remainder
/// selects the original overlay, where zero denotes the normal preview.
/// # Safety
/// The caller pins disjoint BGRA, five Grade values, `count * 56` float
/// values, and optionally either one matte byte per pixel or one ridge
/// height per column. All buffers remain valid during this synchronous call.
/// In timelapse, count includes trailing inverse projection records of the
/// same stride, tagged -38 with the real track index and projection payload.
#[no_mangle]
pub unsafe extern "C" fn tc_preview_v20(
    pixels: *mut [u8; 4], bytes: usize, w: usize, h: usize, settings: *const Grade,
    sky_ev: f32, ground_ev: f32, mask: *const u8, len: usize, ridge: *const f32,
    cols: usize, feather: f32, overlay: i32, data: *const f32, count: usize,
) -> i32 {
    preview_version(pixels, bytes, w, h, settings, [sky_ev, ground_ev], mask,
        len, ridge, cols, feather, overlay, data, count, RecordVersion::V20, None, None)
}

/// # Safety
/// Same pinned buffers as V20, with precisely 72 floats per track.
#[no_mangle]
pub unsafe extern "C" fn tc_preview_v21(
    pixels: *mut [u8; 4], bytes: usize, w: usize, h: usize, settings: *const Grade,
    sky_ev: f32, ground_ev: f32, mask: *const u8, len: usize, ridge: *const f32,
    cols: usize, feather: f32, overlay: i32, data: *const f32, count: usize,
) -> i32 {
    preview_version(pixels, bytes, w, h, settings, [sky_ev, ground_ev], mask,
        len, ridge, cols, feather, overlay, data, count, RecordVersion::V21, None, None)
}

/// # Safety
/// Same pinned buffers as V20, with precisely 78 floats per track.
#[no_mangle]
pub unsafe extern "C" fn tc_preview_v22(
    pixels: *mut [u8; 4], bytes: usize, w: usize, h: usize, settings: *const Grade,
    sky_ev: f32, ground_ev: f32, mask: *const u8, len: usize, ridge: *const f32,
    cols: usize, feather: f32, overlay: i32, data: *const f32, count: usize,
) -> i32 {
    preview_version(pixels, bytes, w, h, settings, [sky_ev, ground_ev], mask,
        len, ridge, cols, feather, overlay, data, count, RecordVersion::V22, None, None)
}

/// # Safety
/// Same pinned buffers as V22, with two frozen coverage planes per kind-3
/// track in record order and one interpolation factor per pair. The planes
/// and factors must remain readable and disjoint from writable BGRA.
#[no_mangle]
pub unsafe extern "C" fn tc_preview_v26(
    pixels: *mut [u8; 4], bytes: usize, w: usize, h: usize, settings: *const Grade,
    sky_ev: f32, ground_ev: f32, mask: *const u8, len: usize, ridge: *const f32,
    cols: usize, feather: f32, overlay: i32, data: *const f32, count: usize,
    maps: *const u8, maps_len: usize, mw26: usize, mh26: usize, mix: *const f32, nmix: usize,
) -> i32 {
    let input = CoverageInput { maps, len: maps_len, w: mw26, h: mh26, mix, nmix };
    if !input.disjoint(pixels.cast(), bytes) {
        return 0;
    }
    preview_version(pixels, bytes, w, h, settings, [sky_ev, ground_ev], mask,
        len, ridge, cols, feather, overlay, data, count, RecordVersion::V26, None, Some((input, false)))
}

/// # Safety
/// Same buffers as V26. A full proxy matte may additionally carry the
/// original stack ridge for gradient and differential EV attenuation.
/// Kinds 4 and 5 add fixed correction planes to moving geometric masks.
/// Optional trailing pairs with mix -2 and -4 correct the sky and ground gradients.
#[no_mangle]
pub unsafe extern "C" fn tc_preview_v27(
    pixels: *mut [u8; 4], bytes: usize, w: usize, h: usize, settings: *const Grade,
    sky_ev: f32, ground_ev: f32, mask: *const u8, len: usize, ridge: *const f32,
    cols: usize, feather: f32, overlay: i32, data: *const f32, count: usize,
    maps: *const u8, maps_len: usize, mw: usize, mh: usize, mix: *const f32, nmix: usize,
) -> i32 {
    let input = CoverageInput { maps, len: maps_len, w: mw, h: mh, mix, nmix };
    if len == 0 || !input.disjoint(pixels.cast(), bytes)
        || !disjoint_guide(mask, len, pixels.cast(), bytes) {
        return 0;
    }
    preview_version(pixels, bytes, w, h, settings, [sky_ev, ground_ev], mask,
        len, ridge, cols, feather, overlay, data, count, RecordVersion::V26, None, Some((input, true)))
}

/// # Safety
/// Same pinned buffers as V22, plus `ops_len` floats holding the mask operations.
#[no_mangle]
pub unsafe extern "C" fn tc_preview_v24(
    pixels: *mut [u8; 4], bytes: usize, w: usize, h: usize, settings: *const Grade,
    sky_ev: f32, ground_ev: f32, mask: *const u8, len: usize, ridge: *const f32,
    cols: usize, feather: f32, overlay: i32, data: *const f32, count: usize,
    ops: *const f32, ops_len: usize,
) -> i32 {
    preview_version(pixels, bytes, w, h, settings, [sky_ev, ground_ev], mask,
        len, ridge, cols, feather, overlay, data, count, RecordVersion::V24,
        Some(PhotoMask { operations: (ops, ops_len), guide: None }), None)
}

/// # Safety
/// Same pinned buffers as V24. The immutable guide is a separate neutral
/// sRGB image of identical dimensions, in BGRA8 or little-endian RGBA16.
#[no_mangle]
pub unsafe extern "C" fn tc_preview_v25(
    pixels: *mut [u8; 4], bytes: usize, w: usize, h: usize, settings: *const Grade,
    sky_ev: f32, ground_ev: f32, mask: *const u8, len: usize, ridge: *const f32,
    cols: usize, feather: f32, overlay: i32, data: *const f32, count: usize,
    ops: *const f32, ops_len: usize, guide: *const u8, guide_len: usize,
) -> i32 {
    if !disjoint_guide(guide, guide_len, pixels.cast(), bytes) {
        return 0;
    }
    preview_version(pixels, bytes, w, h, settings, [sky_ev, ground_ev], mask,
        len, ridge, cols, feather, overlay, data, count, RecordVersion::V24,
        Some(PhotoMask { operations: (ops, ops_len), guide: Some((guide, guide_len)) }), None)
}

unsafe fn preview_version(
    pixels: *mut [u8; 4], bytes: usize, w: usize, h: usize, settings: *const Grade,
    correction: [f32; 2], mask: *const u8, len: usize, ridge: *const f32,
    cols: usize, feather: f32, overlay: i32, data: *const f32, count: usize, version: RecordVersion,
    photo: Option<PhotoMask>, frozen: Option<(CoverageInput, bool)>,
) -> i32 {
    let Some((view, selected)) = usize::try_from(overlay).ok().and_then(MaskView::decode) else { return 0 };
    if pixels.is_null() || settings.is_null() || !(1..=16384).contains(&w) || !(1..=16384).contains(&h)
        || w * h > 105_000_000 || bytes != w * h * 4 || (len != 0 && cols != 0 && !matches!(frozen, Some((_, true))))
        || (!matches!(view, MaskView::Legacy) && (selected == 0 || photo.is_some()))
        || selected > 4 + grade20::MAX_TRACKS
        || (selected >= 5 && selected - 5 >= count)
        || correction.iter().any(|v| !(-0.5..=0.5).contains(v))
    {
        return 0;
    }
    let matte = if len != 0 {
        if mask.is_null() || len != w * h {
            return 0;
        }
        let weights = std::slice::from_raw_parts(mask, len);
        if cols == 0 {
            PreviewMatte::Soft(weights)
        } else {
            if ridge.is_null() || cols != w || !feather.is_finite() || feather < 0. {
                return 0;
            }
            let line = std::slice::from_raw_parts(ridge, w);
            if line.iter().any(|v| !(0. ..=h as f32).contains(v)) { return 0; }
            PreviewMatte::Refined(weights, line, feather)
        }
    } else if cols != 0 {
        if ridge.is_null() || cols != w || !feather.is_finite() || feather < 0. {
            return 0;
        }
        let line = std::slice::from_raw_parts(ridge, w);
        if line.iter().any(|v| !(0. ..=h as f32).contains(v)) {
            return 0;
        }
        PreviewMatte::Ridge(line, feather)
    } else {
        PreviewMatte::Single
    };
    let settings = std::slice::from_raw_parts(settings, 5);
    let min_width = if matches!(matte, PreviewMatte::Ridge(..)) { 0.01 } else { 0.05 };
    if !valid_grades(settings, min_width) {
        return 0;
    }
    let tracks = match (photo, frozen) {
        (Some(mask), _) => Tracks::decode_photo_mask(data, count, w, h, mask.operations, mask.guide),
        (_, Some((input, true))) => Tracks::decode_corrected(data, count, w, h, input, false),
        (_, Some((input, false))) => Tracks::decode_frozen(data, count, w, h, input),
        (None, None) => Tracks::decode(data, count, w, h, version),
    };
    let Some(tracks) = tracks else { return 0 };
    if selected >= 5 && selected - 5 >= tracks.len() {
        return 0;
    }
    let pixels = std::slice::from_raw_parts_mut(pixels, w * h);
    match view {
        MaskView::Legacy => preview(pixels, w, settings, correction, matte, &tracks, selected as i32),
        _ => {
            // Overlay and selective color use the normally graded preview.
            if !matches!(view, MaskView::Coverage) {
                preview(pixels, w, settings, correction, matte, &tracks, 0);
            }
            inspect_preview(pixels, w, settings, matte, &tracks, selected, view);
        }
    }
    1
}

#[cfg(test)]
mod tests{
    use super::*;
    const BASE:Grade=Grade{ev:0.,center:0.5,width:2.,warmth:0.,saturation:0.};
    #[test]
    fn crossing_gradients_and_color_stay_within_the_parent(){
        let mask=[0,255,0,255,0,255];
        let base=[[50,80,130,255];6];
        for layer in 1..5{
            let mut settings=[BASE;5];
            settings[layer]=Grade{ev:1.,..BASE};
            let mut p=base;
            grade(&mut p,3,&mask,&settings,0,[0.;2]);
            for i in 0..6{assert_eq!(base[i]!=p[i],(mask[i]==255)==(layer<=2));}
        }
        for s in [Grade{warmth:0.5,..BASE},Grade{saturation:-1.,..BASE}]{
            let mut p=base;
            grade(&mut p,3,&mask,&[BASE,s,BASE,BASE,BASE],0,[0.;2]);
            assert_ne!(p[1],base[1]);assert_eq!(p[0],base[0]);
        }
    }
    #[test]
    fn equal_grades_do_not_leave_a_seam_or_change_on_replay(){
        let mask=[0,30,115,198,255];
        let a=Grade{ev:0.3,saturation:0.6,warmth:-0.2,..BASE};
        let render=|s:&[Grade]|{
            let mut p=[[100,140,200,255];5];
            grade(&mut p,5,&mask,s,0,[0.12;2]);p
        };
        assert_eq!(render(&[BASE,a,BASE,a,BASE]),render(&[a,BASE,BASE,BASE,BASE]));
    }

    #[test]
    fn soft_matte_correction_only_dithers_contributing_pixels() {
        let w=192;
        let mask:Vec<_>=(0..w).map(|i|[0,127,255][i%3]).collect();
        let mut settings=[BASE;5];
        settings[0].ev=0.23;
        settings[1].warmth=0.13;
        settings[3].warmth=-0.12;
        let original=vec![[75,88,99,170];w];
        let apply=|sky,ground|{
            let mut pixels=original.clone();
            let result=unsafe{tc_landgrade_v18(pixels.as_mut_ptr(),w*4,w,1,mask.as_ptr(),
                w,settings.as_ptr(),0,sky,ground)};
            (result,pixels)
        };
        let (ok,neutral)=apply(0.,0.);
        assert_eq!(ok,1);
        for (sky,ground,pure_unaffected) in [(0.005,0.,0),(0.,-0.005,255)] {
            let (ok,pixels)=apply(sky,ground);
            assert_eq!(ok,1);
            assert_eq!((ok,pixels.clone()),apply(sky,ground));
            let mut mixed_changed=false;
            for (i,pixel) in pixels.iter().enumerate() {
                if mask[i]==pure_unaffected {
                    assert_eq!(*pixel,neutral[i]);
                } else if mask[i]==127 {
                    mixed_changed|=*pixel!=neutral[i];
                }
                assert_eq!(pixel[3],170);
            }
            assert!(mixed_changed);
        }
        let mut legacy=original.clone();
        assert_eq!(unsafe{tc_landgrade_v10(legacy.as_mut_ptr(),w*4,w,1,mask.as_ptr(),
            w,settings.as_ptr(),0,0.25)},1);
        assert_eq!(apply(0.25,0.25),(1,legacy));
        assert_eq!(apply(-0.51,0.),(0,original.clone()));
        assert_eq!(apply(0.,f32::INFINITY),(0,original));
    }

    pub(super) fn advanced_record(parent: f32, kind: f32) -> [f32; 56] {
        let mut track = [0.; 56];
        track[..9].copy_from_slice(&[parent, kind, 0.5, 0.5, 0.25, 0.25, 0., 0.5, 1.]);
        for curve in track[12..32].chunks_exact_mut(5) {
            curve.copy_from_slice(&[0., 0.25, 0.5, 0.75, 1.]);
        }
        track
    }

    #[test]
    fn neutral_v20_keeps_legacy_proxy_with_both_parent_types() {
        use std::ptr::null;
        let w = 16;
        let h = 3;
        let source = [[16, 40, 100, 201]; 48];
        let mask = std::array::from_fn::<_, 48, _>(|i| [0, 77, 255][i % 3]);
        let line = [2.; 16];
        let track = advanced_record(0., 1.);
        let mut values = [BASE; 5];
        values[0].ev = 0.15;
        values[2].ev = 0.3;
        for overlay in 0..=4 {
            let bytes = w * h * 4;
            let settings = values.map(|s| Setting { ev: s.ev, center: s.center, width: s.width });
            let (mut old, mut current) = (source, source);
            unsafe {
                assert_eq!(tc_landgrade_v18(old.as_mut_ptr(), bytes, w, h, mask.as_ptr(), mask.len(),
                    values.as_ptr(), overlay, 0.006, -0.02), 1);
                assert_eq!(tc_preview_v20(current.as_mut_ptr(), bytes, w, h, values.as_ptr(), 0.006,
                    -0.02, mask.as_ptr(), mask.len(), null(), 0, 0., overlay, track.as_ptr(), 1), 1);
                assert_eq!(current, old);
                old = source;
                current = source;
                assert_eq!(crate::tc_timeline_v18(old.as_mut_ptr(), bytes, w, h, line.as_ptr(), 1.8,
                    settings.as_ptr(), overlay, 0.006, -0.02), 1);
                assert_eq!(tc_preview_v20(current.as_mut_ptr(), bytes, w, h, values.as_ptr(), 0.006,
                    -0.02, null(), 0, line.as_ptr(), line.len(), 1.8, overlay, track.as_ptr(), 1), 1);
                assert_eq!(current, old);
            }
        }
    }

    #[test]
    fn preview_overlays_parent_weight_and_rejects_malformed_records_before_writes() {
        use std::ptr::null;
        let (w, h) = (4, 1);
        let source = [[56, 56, 56, 237]; 4];
        let mask = [0, 127, 255, 0];
        let values = [BASE; 5];
        let mut track = advanced_record(1., 0.);
        let render = |overlay, track: &[f32; 56], count, len| {
            let mut pixels = source;
            let result = unsafe {
                tc_preview_v20(pixels.as_mut_ptr(), 16, w, h, values.as_ptr(), 0., 0., mask.as_ptr(),
                    len, null(), 0, 0., overlay, track.as_ptr(), count)
            };
            (result, pixels)
        };
        let (ok, overlay) = render(5, &track, 1, mask.len());
        assert_eq!(ok, 1);
        assert_eq!((overlay[0], overlay[3]), (source[0], source[3]));
        assert!(overlay[2][2] > overlay[1][2] && overlay[1][2] > source[1][2]);
        track[9] = 1.;
        let (ok, tuned) = render(0, &track, 1, mask.len());
        assert_eq!(ok, 1);
        assert_eq!(render(0, &track, 1, mask.len()), (ok, tuned));
        assert_eq!((tuned[0], tuned[3]), (source[0], source[3]));
        assert!(tuned[2][2] > tuned[1][2] && tuned[1][2] > source[1][2]);
        assert!(tuned.iter().all(|p| p[3] == 237));
        assert_eq!(render(6, &track, 1, mask.len()), (0, source));
        assert_eq!(render(0, &track, 0, mask.len()), (0, source));
        assert_eq!(render(0, &track, 1, mask.len() - 1), (0, source));
        track[10] = f32::NAN;
        assert_eq!(render(0, &track, 1, mask.len()), (0, source));
    }

    #[test]
    fn photo_inspection_preserves_alpha_and_uses_soft_parent_coverage() {
        let source = [[32, 80, 160, 197]; 3];
        let alpha = [0, 128, 255];
        let mut record = [0.; 78];
        record[..56].copy_from_slice(&advanced_record(1., 0.));
        let show = |selected| {
            let mut pixels = source;
            let ok = unsafe {
                tc_photo_overlay_v23(pixels.as_mut_ptr(), 12, 3, 1, alpha.as_ptr(), alpha.len(),
                    record.as_ptr(), 1, selected)
            };
            (ok, pixels)
        };

        let (ok, red) = show(100);
        assert_eq!(ok, 1);
        assert_eq!(red[0], source[0]);
        assert_eq!(red[2], [16, 40, 208, 197]);
        assert!(red[0][2] < red[1][2] && red[1][2] < red[2][2]);
        assert_eq!(show(200), (1, [[0, 0, 0, 197], [128, 128, 128, 197], [255, 255, 255, 197]]));

        let (ok, color) = show(300);
        assert_eq!(ok, 1);
        let gray = color[0][0];
        assert_eq!(color[0], [gray, gray, gray, 197]);
        let lut = linear_table();
        let light = 0.0722 * lut[32] + 0.7152 * lut[80] + 0.2126 * lut[160];
        assert!(gray.abs_diff(encoded(light).round() as u8) <= 1);
        assert!(gray < color[1][2] && color[1][2] < source[1][2]);
        assert_eq!(color[2], source[2]);
        assert_eq!(show(0).1[2], [59, 126, 208, 197]);
        for invalid in [1, 201, 299, 400, usize::MAX] {
            assert_eq!(show(invalid), (0, source));
        }
    }

    #[test]
    fn preview_inspection_survives_neutral_fast_paths_and_keeps_ridge_feathering() {
        let source = [[32, 80, 160, 197]; 4];
        let alpha = [0u8, 128, 255, 255];
        let ridge = [0., 0.75, 1., 1.];
        let mut settings = [BASE; 5];
        settings[0].ev = 0.137;
        let track = advanced_record(0., 0.);
        let show = |selected, soft, has_ridge| {
            let mut pixels = source;
            let ok = unsafe {
                tc_preview_v20(pixels.as_mut_ptr(), 16, 4, 1, settings.as_ptr(), 0.006, -0.02,
                    alpha.as_ptr(), if soft { alpha.len() } else { 0 },
                    ridge.as_ptr(), if has_ridge { ridge.len() } else { 0 }, 1.,
                    selected, track.as_ptr(), 1)
            };
            (ok, pixels)
        };
        let mono = |weights: [u8; 4]| (1, weights.map(|a| [a, a, a, 197]));
        assert_eq!(show(201, true, false), mono(alpha));
        assert_eq!(show(202, true, false), mono([0, 64, 128, 128]));
        assert_eq!(show(203, true, false), mono([255, 127, 0, 0]));
        assert_eq!(show(204, true, false), mono([128, 63, 0, 0]));
        assert_eq!(show(202, false, true), mono([0, 20, 64, 64]));
        assert_eq!(show(205, false, false), mono([255; 4]));
        assert_eq!(show(301, true, false).1[2..], show(0, true, false).1[2..]);
        assert_eq!(show(301, false, true).1[1..], show(0, false, true).1[1..]);
        for invalid in [-1, 100, 206, 399, 401] {
            assert_eq!(show(invalid, true, false), (0, source));
        }
    }

    #[test]
    fn preview_inspection_uses_frozen_opacity_and_the_refined_parent() {
        let source = [[32, 80, 160, 197]; 4];
        let settings = [BASE; 5];
        let matte = [255u8, 128, 64, 0];
        let ridge = [1., 0.75, 0.25, 0.];
        let mix = [0.5];
        let planes = [255u8, 255, 255, 255, 0, 255, 0, 255];
        let show = |overlay, opacity| {
            let mut out = source;
            let mut record = [0.; 78];
            record[..56].copy_from_slice(&advanced_record(1., 3.));
            record[8] = opacity;
            let ok = unsafe {
                tc_preview_v27(out.as_mut_ptr(), 16, 4, 1, settings.as_ptr(), 0., 0.,
                    matte.as_ptr(), matte.len(), ridge.as_ptr(), ridge.len(), 1., overlay,
                    record.as_ptr(), 1, planes.as_ptr(), planes.len(), 4, 1, mix.as_ptr(), mix.len())
            };
            (ok, out)
        };
        let mono = |weights: [u8; 4]| (1, weights.map(|a| [a, a, a, 197]));
        assert_eq!(show(201, 0.5), mono(matte));
        assert_eq!(show(205, 0.5), mono([64, 64, 16, 0]));
        assert_eq!(show(205, 0.), mono([0; 4]));
        assert_eq!(show(5, 0.), show(5, 0.5));
        assert_ne!(show(5, 0.), (1, source));
        assert_eq!(show(0, 0.5), (1, source));
    }

    #[test]
    fn parallel_scanlines_preserve_coordinates_and_partial_last_chunk() {
        let mut rows = vec![0usize; 851 * 401];
        grade_rows(&mut rows, 851, true, |y, row| row.fill(y));
        assert!(rows.iter().enumerate().all(|(i, &value)| value == i / 851));
    }

    #[test]
    fn large_single_preview_uses_only_global_records() {
        use std::ptr::null;
        let mut pixels = vec![[33, 55, 77, 99]; 16_384];
        let mut tracks = [advanced_record(2., 0.), advanced_record(0., 0.)];
        tracks[0][9] = -3.;
        tracks[1][9] = 1.;
        let width = pixels.len();
        let ok = unsafe {
            tc_preview_v20(pixels.as_mut_ptr(), width * 4, width, 1, [BASE; 5].as_ptr(), 0., 0.,
                null(), 0, null(), 0, 0., 0, tracks.as_ptr().cast(), tracks.len())
        };
        assert_eq!(ok, 1);
        assert!(pixels.iter().all(|p| p[0] > 33 && p[1] > 55 && p[2] > 77 && p[3] == 99));
    }
}

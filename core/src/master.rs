//! High precision rendering. The same five interpolated settings and
//! frozen compensation are used for every pixel of the original frame.
use super::*;
use std::{mem::size_of, sync::OnceLock};

fn decode16(v:u16)->f32{
    static TABLE:OnceLock<Vec<f32>>=OnceLock::new();
    TABLE.get_or_init(||(0..=65535).map(|v|{
        let x=v as f32/65535.;
        if x<=0.04045{x/12.92}else{((x+0.055)/1.055).powf(2.4)}
    }).collect())[v as usize]
}
fn encode16(x:f32)->u16{
    static TABLE:OnceLock<Vec<f32>>=OnceLock::new();
    let lut=TABLE.get_or_init(||(0..=65536).map(|i|encoded(i as f32/65536.)*257.).collect());
    let x=x.clamp(0.,1.)*65536.;
    let i=(x as usize).min(65535);
    (lut[i]+(x-i as f32)*(lut[i+1]-lut[i])).round() as u16
}
pub(super) fn axis(i:usize,source:usize,target:usize)->(usize,usize,f32){
    let u=((i as f32+0.5)*source as f32/target as f32-0.5).clamp(0.,(source-1) as f32);
    (u as usize,(u as usize+1).min(source-1),u.fract())
}
pub(super) fn sample_value(m:&[u8],w:usize,x:(usize,usize,f32),y:(usize,usize,f32),soft:bool)->f32{
    if !soft{return m[(if y.2<0.5{y.0}else{y.1})*w+if x.2<0.5{x.0}else{x.1}] as f32}
    let row=|v:usize|m[v*w+x.0] as f32*(1.-x.2)+m[v*w+x.1] as f32*x.2;
    row(y.0)*(1.-y.2)+row(y.1)*y.2
}

#[cfg(test)]
fn sample(m:&[u8],w:usize,x:(usize,usize,f32),y:(usize,usize,f32),soft:bool)->f32{
    sample_value(m,w,x,y,soft)/255.
}

/// # Safety
/// Input and output contain respectively sw*sh RGBA16 and w*h BGRA8
/// pixels, aligned, disjoint and valid until the call returns.
#[no_mangle]
pub unsafe extern "C" fn tc_reduce_tiff_v11(input:*const [u16;4],bytes:usize,sw:usize,sh:usize,
    dst:*mut [u8;4],len:usize,w:usize,h:usize)->i32{
    reduce_tiff(input,bytes,sw,sh,dst,len,w,h,false)
}

/// Reference comparison rejects every partially transparent sampling bin.
/// # Safety
/// Same disjoint, aligned RGBA16 source and BGRA8 destination as v11.
#[no_mangle]
pub unsafe extern "C" fn tc_reduce_reference_v61(input:*const [u16;4],bytes:usize,sw:usize,sh:usize,
    dst:*mut [u8;4],len:usize,w:usize,h:usize)->i32{
    reduce_tiff(input,bytes,sw,sh,dst,len,w,h,true)
}

unsafe fn reduce_tiff(input:*const [u16;4],bytes:usize,sw:usize,sh:usize,
    dst:*mut [u8;4],len:usize,w:usize,h:usize,reference:bool)->i32{
    if input.is_null()||dst.is_null()||sw>65535||sh>65535||sw*sh>105_000_000||bytes!=8*sw*sh||
        !(1..=sw.min(2048)).contains(&w)||!(1..=sh.min(2048)).contains(&h)||len!=4*w*h{return 0}
    let src=std::slice::from_raw_parts(input,sw*sh);
    let out=std::slice::from_raw_parts_mut(dst,w*h);
    let bounds=|a:usize,b:usize|(0..=b).map(|i|((i*a) as f64/b as f64).round_ties_even() as usize).collect::<Vec<_>>();
    let xs=bounds(sw,w);
    let ys=bounds(sh,h);
    for (y,row) in out.chunks_exact_mut(w).enumerate(){
        for (x,pixel) in row.iter_mut().enumerate(){
            let mut sum=[0f64;3];
            let mut valid=true;
            for v in ys[y]..ys[y+1]{
                for p in &src[v*sw+xs[x]..v*sw+xs[x+1]]{
                    if reference && p[3]!=65535{valid=false;}
                    for c in 0..3{sum[c]+=decode16(p[c]) as f64;}
                }
            }
            let count=(ys[y+1]-ys[y])*(xs[x+1]-xs[x]);
            let byte=|v:f64|encoded((v/count as f64) as f32).round() as u8;
            *pixel=if valid{[byte(sum[2]),byte(sum[1]),byte(sum[0]),255]}else{[0;4]};
        }
    }
    1
}

/// # Safety
/// The caller holds one valid input (mapped linear RGB32F or RGBA16),
/// five settings, the matte or native ridge, and a distinct RGB16 output.
#[no_mangle]
pub unsafe extern "C" fn tc_master_v11(raw:*const [f32;3],rgba:*const [u16;4],input_bytes:usize,
    w:usize,h:usize,s:*const Grade,comp:f32,mask:*const u8,len:usize,mw:usize,mh:usize,soft:i32,
    ridge:*const i32,cols:usize,feather:i32,out:*mut [u16;3],out_bytes:usize)->i32{
    tc_master_v18(raw,rgba,input_bytes,w,h,s,comp,comp,mask,len,mw,mh,soft,
        ridge,cols,feather,out,out_bytes)
}

/// # Safety
/// Same pinned buffers as `tc_master_v11`.
#[no_mangle]
pub unsafe extern "C" fn tc_master_v18(raw:*const [f32;3],rgba:*const [u16;4],input_bytes:usize,
    w:usize,h:usize,s:*const Grade,sky_ev:f32,ground_ev:f32,mask:*const u8,len:usize,mw:usize,mh:usize,soft:i32,
    ridge:*const i32,cols:usize,feather:i32,out:*mut [u16;3],out_bytes:usize)->i32{
    render_master(raw, rgba, input_bytes, w, h, s, [sky_ev, ground_ev],
        mask, len, mw, mh, soft, ridge, cols, feather, out, out_bytes, None, MasterMatte::Timelapse)
}

/// # Safety
/// Same buffers as `tc_master_v18`, plus `count * 56` packed floats.
/// A frame without a matte or ridge uses only the global adjustments.
/// In timelapse, count includes trailing inverse projection records of the
/// same stride, tagged -38 with the real track index and projection payload.
#[no_mangle]
pub unsafe extern "C" fn tc_master_v20(
    raw: *const [f32; 3], rgba: *const [u16; 4], input_bytes: usize, w: usize, h: usize,
    s: *const Grade, sky_ev: f32, ground_ev: f32, mask: *const u8, len: usize,
    mw: usize, mh: usize, soft: i32, ridge: *const i32, cols: usize, feather: i32,
    out: *mut [u16; 3], out_bytes: usize, data: *const f32, count: usize,
) -> i32 {
    let Some(tracks) = Tracks::decode(data, count, w, h, RecordVersion::V20) else { return 0 };
    render_master(raw, rgba, input_bytes, w, h, s, [sky_ev, ground_ev],
        mask, len, mw, mh, soft, ridge, cols, feather, out, out_bytes, Some(&tracks), MasterMatte::Timelapse)
}

/// # Safety
/// Same pinned buffers as V20, with precisely 72 floats per track.
#[no_mangle]
pub unsafe extern "C" fn tc_master_v21(
    raw: *const [f32; 3], rgba: *const [u16; 4], input_bytes: usize, w: usize, h: usize,
    s: *const Grade, sky_ev: f32, ground_ev: f32, mask: *const u8, len: usize,
    mw: usize, mh: usize, soft: i32, ridge: *const i32, cols: usize, feather: i32,
    out: *mut [u16; 3], out_bytes: usize, data: *const f32, count: usize,
) -> i32 {
    let Some(tracks) = Tracks::decode(data, count, w, h, RecordVersion::V21) else { return 0 };
    render_master(raw, rgba, input_bytes, w, h, s, [sky_ev, ground_ev],
        mask, len, mw, mh, soft, ridge, cols, feather, out, out_bytes, Some(&tracks), MasterMatte::Timelapse)
}

/// # Safety
/// Same pinned buffers as V20, with precisely 78 floats per track.
#[no_mangle]
pub unsafe extern "C" fn tc_master_v22(
    raw: *const [f32; 3], rgba: *const [u16; 4], input_bytes: usize, w: usize, h: usize,
    s: *const Grade, sky_ev: f32, ground_ev: f32, mask: *const u8, len: usize,
    mw: usize, mh: usize, soft: i32, ridge: *const i32, cols: usize, feather: i32,
    out: *mut [u16; 3], out_bytes: usize, data: *const f32, count: usize,
) -> i32 {
    let Some(tracks) = Tracks::decode(data, count, w, h, RecordVersion::V22) else { return 0 };
    render_master(raw, rgba, input_bytes, w, h, s, [sky_ev, ground_ev],
        mask, len, mw, mh, soft, ridge, cols, feather, out, out_bytes, Some(&tracks), MasterMatte::Timelapse)
}

/// # Safety
/// Same pinned buffers as V22, with two disjoint coverage input planes per
/// frozen mask track and one interpolation factor per pair.
#[no_mangle]
pub unsafe extern "C" fn tc_master_v26(
    raw: *const [f32; 3], rgba: *const [u16; 4], input_bytes: usize, w: usize, h: usize,
    s: *const Grade, sky_ev: f32, ground_ev: f32, mask: *const u8, len: usize,
    mw: usize, mh: usize, soft: i32, ridge: *const i32, cols: usize, feather: i32,
    out: *mut [u16; 3], out_bytes: usize, data: *const f32, count: usize,
    maps: *const u8, maps_len: usize, mw26: usize, mh26: usize, mix: *const f32, nmix: usize,
) -> i32 {
    let input = CoverageInput { maps, len: maps_len, w: mw26, h: mh26, mix, nmix };
    if !input.disjoint(out.cast(), out_bytes) {
        return 0;
    }
    let Some(tracks) = Tracks::decode_frozen(data, count, w, h, input) else { return 0 };
    render_master(raw, rgba, input_bytes, w, h, s, [sky_ev, ground_ev],
        mask, len, mw, mh, soft, ridge, cols, feather, out, out_bytes, Some(&tracks), MasterMatte::Timelapse)
}

/// # Safety
/// Same pinned, disjoint output and input buffers as V26. Sky weights and
/// coverage planes contain one byte per output pixel in its orientation.
/// As in V27 preview, kinds 4 and 5 correct geometry and trailing pairs with
/// mix -2 and -4 correct the sky and ground gradients. The optional ridge
/// retains stack EV feathering. With no pairs, pass null maps and mix and zeros
/// for their dimensions and lengths.
#[no_mangle]
pub unsafe extern "C" fn tc_master_v27(
    raw: *const [f32; 3], rgba: *const [u16; 4], input_bytes: usize, w: usize, h: usize,
    s: *const Grade, sky_ev: f32, ground_ev: f32, mask: *const u8, len: usize,
    mw: usize, mh: usize, _soft: i32, ridge: *const i32, cols: usize, feather: i32,
    out: *mut [u16; 3], out_bytes: usize, data: *const f32, count: usize,
    maps: *const u8, maps_len: usize, grid_w: usize, grid_h: usize, mix: *const f32, nmix: usize,
) -> i32 {
    if !valid_master_extent(w, h) || mask.is_null() || mw != w || mh != h
        || len != w * h || (cols == 0) != ridge.is_null()
        || !disjoint_guide(mask, len, out.cast(), out_bytes)
    {
        return 0;
    }
    let input = CoverageInput { maps, len: maps_len, w: grid_w, h: grid_h, mix, nmix };
    if !input.disjoint(out.cast(), out_bytes) {
        return 0;
    }
    let Some(tracks) = Tracks::decode_corrected(data, count, w, h, input, true) else { return 0 };
    render_master(raw, rgba, input_bytes, w, h, s, [sky_ev, ground_ev],
        mask, len, mw, mh, 0, ridge, cols, feather, out, out_bytes, Some(&tracks), MasterMatte::FullFrame)
}

/// # Safety
/// Same pinned buffers as V22, plus `ops_len` floats holding the mask operations.
/// The photo matte can also be provided as one byte per output pixel.
#[no_mangle]
pub unsafe extern "C" fn tc_master_v24(
    raw: *const [f32; 3], rgba: *const [u16; 4], input_bytes: usize, w: usize, h: usize,
    s: *const Grade, sky_ev: f32, ground_ev: f32, mask: *const u8, len: usize,
    mw: usize, mh: usize, soft: i32, ridge: *const i32, cols: usize, feather: i32,
    out: *mut [u16; 3], out_bytes: usize, data: *const f32, count: usize,
    ops: *const f32, ops_len: usize,
) -> i32 {
    let Some(tracks) = Tracks::decode_photo(data, count, w, h, ops, ops_len) else { return 0 };
    render_master(raw, rgba, input_bytes, w, h, s, [sky_ev, ground_ev],
        mask, len, mw, mh, soft, ridge, cols, feather, out, out_bytes, Some(&tracks), MasterMatte::Photo)
}

/// # Safety
/// Same pinned buffers as V24. The immutable guide is a neutral sRGB
/// image of identical dimensions, in BGRA8 or little-endian RGBA16.
/// The guide and the writable master output must be disjoint.
#[no_mangle]
pub unsafe extern "C" fn tc_master_v25(
    raw: *const [f32; 3], rgba: *const [u16; 4], input_bytes: usize, w: usize, h: usize,
    s: *const Grade, sky_ev: f32, ground_ev: f32, mask: *const u8, len: usize,
    mw: usize, mh: usize, soft: i32, ridge: *const i32, cols: usize, feather: i32,
    out: *mut [u16; 3], out_bytes: usize, data: *const f32, count: usize,
    ops: *const f32, ops_len: usize, guide: *const u8, guide_len: usize,
) -> i32 {
    if !disjoint_guide(guide, guide_len, out.cast(), out_bytes) {
        return 0;
    }
    let Some(tracks) = Tracks::decode_photo_mask(
        data, count, w, h, (ops, ops_len), Some((guide, guide_len)),
    ) else { return 0 };
    render_master(raw, rgba, input_bytes, w, h, s, [sky_ev, ground_ev],
        mask, len, mw, mh, soft, ridge, cols, feather, out, out_bytes, Some(&tracks), MasterMatte::Photo)
}

#[derive(PartialEq)]
enum MasterMatte {
    Timelapse,
    Photo,
    FullFrame,
}

fn valid_master_extent(w: usize, h: usize) -> bool {
    (1..=65535).contains(&w) && (1..=65535).contains(&h) && w * h <= 105_000_000
}

struct MasterProjection<'a> {
    matte: &'a [u8],
    boundary: &'a [i32],
    xs: Vec<(usize, usize, f32)>,
    width: usize,
    mask_width: usize,
    mask_height: usize,
    extent_height: usize,
    soft: bool,
    full_matte: bool,
    photo: bool,
}

impl<'a> MasterProjection<'a> {
    // Callers validate the frame extent and hold the input planes for 'a.
    unsafe fn new(
        w: usize, h: usize, native: bool, mask: *const u8, len: usize, mw: usize, mh: usize,
        soft: i32, ridge: *const i32, cols: usize, feather: i32, mode: MasterMatte, single: bool,
    ) -> Option<Self> {
        let landscape = len != 0;
        let full_matte = mode != MasterMatte::Timelapse && landscape && mw == w && mh == h;
        let matte = if landscape {
            if mask.is_null() || mw == 0 || mh == 0 || (!full_matte && (mw > 1280 || mh > 1280))
                || len != mw * mh || (cols != 0 && mode != MasterMatte::FullFrame)
            {
                return None;
            }
            std::slice::from_raw_parts(mask, len)
        } else { &[] };
        let boundary = if (!landscape && !single) || (mode == MasterMatte::FullFrame && cols != 0) {
            if ridge.is_null() || !ridge.is_aligned() || cols != w || !(0..=500).contains(&feather) {
                return None;
            }
            let line = std::slice::from_raw_parts(ridge, w);
            if line.iter().any(|v| *v < 0 || *v > h as i32) {
                return None;
            }
            line
        } else { &[] };

        // Native NEF proxies use integer skip blocks including the partial
        // last block. Oriented TIFF proxies span the exact image extent.
        let step = if landscape && native && mode == MasterMatte::Timelapse {
            w.max(h).div_ceil(1280)
        } else { 1 };
        let (extent_w, extent_h) = if step > 1 { (mw * step, mh * step) } else { (w, h) };
        if extent_w < w || extent_h < h {
            return None;
        }
        let xs = if landscape && !full_matte {
            (0..w).map(|x| axis(x, mw, extent_w)).collect()
        } else { Vec::new() };
        Some(Self {
            matte, boundary, xs, width: w, mask_width: mw, mask_height: mh,
            extent_height: extent_h, soft: soft != 0, full_matte, photo: mode == MasterMatte::Photo,
        })
    }

    fn row(&self, y: usize) -> (usize, usize, f32) {
        if self.xs.is_empty() { (0, 0, 0.) } else { axis(y, self.mask_height, self.extent_height) }
    }

    fn sky(&self, x: usize, y: usize, vertical: (usize, usize, f32)) -> f32 {
        if self.full_matte {
            self.matte[y * self.width + x] as f32 / 255.
        } else if !self.matte.is_empty() {
            let value = sample_value(self.matte, self.mask_width, self.xs[x], vertical, self.soft);
            // The single-photo display and overlay share the projected byte matte.
            let value = if self.photo { value.round_ties_even() } else { value };
            value / 255.
        } else {
            f32::from(u8::from(self.boundary.is_empty() || self.ridge_distance(x, y) > 0.))
        }
    }

    fn ridge_distance(&self, x: usize, y: usize) -> f32 {
        self.boundary[x] as f32 - (y as f32 + 0.5)
    }
}

type CancelMask = extern "C" fn() -> i32;

/// Render one inspection plane on the same grid and with the same local
/// selection math as the master. Output excludes the display tint opacity.
/// Overlay 5 uses one already selected packed grade record and can include
/// its inverse projection record. For version 10, overlays 2 and 4 accept
/// just the selected old gradient's correction pair.
/// # Safety
/// The caller pins each specified input buffer and a separate output for the
/// duration of the call. The optional cancellation function must be safe to
/// call on any worker thread and return nonzero when cancellation is requested.
#[no_mangle]
pub unsafe extern "C" fn tc_proof_mask_v28(
    w: usize, h: usize, native: i32, version: i32, overlay: i32,
    settings: *const Grade, nsettings: usize, mask: *const u8, len: usize,
    mw: usize, mh: usize, soft: i32, ridge: *const i32, cols: usize, feather: i32,
    data: *const f32, ndata: usize, maps: *const u8, maps_len: usize,
    grid_w: usize, grid_h: usize, mix: *const f32, nmix: usize,
    out: *mut u8, out_bytes: usize, cancel: Option<CancelMask>,
) -> i32 {
    if !valid_master_extent(w, h) || !(0..=1).contains(&native) || !(1..=10).contains(&version)
        || !(1..=5).contains(&overlay) || !(0..=1).contains(&soft)
        || out.is_null() || out_bytes != w * h || (cols == 0) != ridge.is_null()
        || settings.is_null() || !settings.is_aligned() || nsettings != 5
    {
        return 0;
    }
    if len != 0 && !disjoint_guide(mask, len, out, out_bytes) {
        return 0;
    }
    if cols != 0 && (cols != w || !disjoint_guide(ridge.cast(), cols * size_of::<i32>(), out, out_bytes)) {
        return 0;
    }
    if !disjoint_guide(settings.cast(), nsettings * size_of::<Grade>(), out, out_bytes) {
        return 0;
    }
    let settings = std::slice::from_raw_parts(settings, nsettings);
    if !valid_grades(settings, 0.05) || (version == 10 && (len != w * h || mw != w || mh != h)) {
        return 0;
    }
    let mode = if version == 10 { MasterMatte::FullFrame } else { MasterMatte::Timelapse };
    let Some(projection) = MasterProjection::new(
        w, h, native != 0, mask, len, mw, mh, soft, ridge, cols, feather, mode, false,
    ) else { return 0 };
    let input = CoverageInput { maps, len: maps_len, w: grid_w, h: grid_h, mix, nmix };
    let tracks = if overlay == 5 {
        let record = match version {
            6 => RecordVersion::V20,
            7 => RecordVersion::V21,
            8 => RecordVersion::V22,
            9 => RecordVersion::V26,
            10 => RecordVersion::V27,
            _ => return 0,
        };
        let stride = record.stride();
        if (ndata != stride && ndata != 2 * stride)
            || !disjoint_guide(data.cast(), ndata * size_of::<f32>(), out, out_bytes)
            || !input.disjoint(out, out_bytes)
        {
            return 0;
        }
        let count = ndata / stride;
        let decoded = match version {
            9 => Tracks::decode_frozen(data, count, w, h, input),
            10 => Tracks::decode_corrected(data, count, w, h, input, true)
                .filter(|tracks| !tracks.legacy().any()),
            _ => Tracks::decode(data, count, w, h, record),
        };
        let Some(track) = decoded.filter(|tracks| tracks.len() == 1) else { return 0 };
        Some(track)
    } else {
        None
    };
    let gradient = matches!(overlay, 2 | 4);
    let sky = overlay <= 2;
    let layer = usize::from(!sky);
    let legacy = if version == 10 && gradient {
        if ndata != 0 || !input.disjoint(out, out_bytes) {
            return 0;
        }
        let Some(legacy) = LegacyGradients::read_selected(input, w, h, layer) else { return 0 };
        legacy
    } else {
        LegacyGradients::default()
    };
    let stopped = || cancel.is_some_and(|f| f() != 0);
    if stopped() {
        return 0;
    }
    let pixels = std::slice::from_raw_parts_mut(out, out_bytes);
    grade_rows(pixels, w, true, |y, row| {
        if stopped() {
            return;
        }
        let vertical = projection.row(y);
        let amount = if gradient {
            gradient_weight(settings[overlay as usize], (y as f32 + 0.5) / h as f32, sky)
        } else { 1. };
        for (x, pixel) in row.iter_mut().enumerate() {
            let alpha = projection.sky(x, y, vertical);
            let coverage = if let Some(track) = &tracks {
                track.overlay(0, x, y, Some(alpha)).0 * 2.
            } else {
                let parent = if sky { alpha } else { 1. - alpha };
                let weight = if gradient && feather > 0 && !projection.boundary.is_empty() {
                    let t = (projection.ridge_distance(x, y).abs() / feather as f32).min(1.);
                    t * t * (3. - 2. * t)
                } else { 1. };
                parent * legacy.weight(layer, x, y, amount) * weight
            };
            *pixel = (255. * coverage).round() as u8;
        }
    });
    i32::from(!stopped())
}

#[path="wide63.rs"]
mod wide63;

unsafe fn render_master(
    raw: *const [f32; 3], rgba: *const [u16; 4], input_bytes: usize, w: usize, h: usize,
    s: *const Grade, correction: [f32; 2], mask: *const u8, len: usize,
    mw: usize, mh: usize, soft: i32, ridge: *const i32, cols: usize, feather: i32,
    out: *mut [u16; 3], out_bytes: usize, tracks: Option<&Tracks<'_>>, mode: MasterMatte,
) -> i32 {
    render_rgb(raw,rgba,input_bytes,w,h,s,correction,mask,len,mw,mh,soft,ridge,cols,feather,
        out,out_bytes,tracks,mode,None,|rgb,_,_,_| [encode16(rgb[2]),encode16(rgb[1]),encode16(rgb[0])])
}

unsafe fn render_rgb<T: Send>(
    raw: *const [f32; 3], rgba: *const [u16; 4], input_bytes: usize, w: usize, h: usize,
    s: *const Grade, correction: [f32; 2], mask: *const u8, len: usize,
    mw: usize, mh: usize, soft: i32, ridge: *const i32, cols: usize, feather: i32,
    out: *mut T, out_bytes: usize, tracks: Option<&Tracks<'_>>, mode: MasterMatte,
    wide: Option<&wide63::Wide>,
    publish: impl Fn([f32;3],[f32;3],usize,&[[u16;4]])->T+Sync,
) -> i32 {
    let native=!raw.is_null();
    if !valid_master_extent(w,h)||
        input_bytes!=w*h*if native{12}else{8}||(!native&&rgba.is_null())||
        out.is_null()||out_bytes!=w*h*size_of::<T>()||s.is_null()||correction.iter().any(|v|!(-0.5..=0.5).contains(v)){return 0}
    let settings=std::slice::from_raw_parts(s,5);
    if settings.iter().any(|v|!(-3.0..=3.0).contains(&v.ev)||!(0.0..=1.0).contains(&v.center)||
        !(0.05..=2.0).contains(&v.width)||!(-1.0..=1.0).contains(&v.warmth)||!(-1.0..=1.0).contains(&v.saturation)){return 0}
    let single = tracks.is_some() && len == 0 && cols == 0;
    let legacy = tracks.map(Tracks::legacy);
    let tracks = tracks.filter(|v| v.active(!single));
    let Some(projection) = MasterProjection::new(
        w, h, native, mask, len, mw, mh, soft, ridge, cols, feather, mode, single,
    ) else { return 0 };
    let boundary = projection.boundary;
    let landscape = !projection.matte.is_empty();
    let dst=std::slice::from_raw_parts_mut(out,w*h);
    let global = Transform::new(settings[0], Grade::default(),
        Grade { width: 1., ..Grade::default() }, 0.5, true, correction[0]);
    let raw = if native { std::slice::from_raw_parts(raw, w*h) } else { &[] };
    let rgba = if native { &[] } else { std::slice::from_raw_parts(rgba, w*h) };
    let source = |i: usize| {
        // Transform takes linear BGR, unlike both full-resolution inputs.
        if native {
            let [r, g, b] = raw[i];
            [b, g, r]
        } else {
            if let Some(profile)=wide { return profile.source(rgba[i]); }
            let [r, g, b, _] = rgba[i];
            [decode16(b), decode16(g), decode16(r)]
        }
    };
    let matte_at = |x, y| projection.sky(x, y, projection.row(y));
    let details = tracks.and_then(|tracks| tracks.details(w, h, !single, source, matte_at));
    let neighborhood = tracks.filter(|tracks| tracks.has_neighborhood(!single))
        .map(|_| Neighborhood::new(w, h, &source, &matte_at));
    let dense = tracks.filter(|_| native && !landscape && neighborhood.is_some()
        && Neighborhood::supports_blocks()).map(Tracks::dense_layers).filter(|s| s.contains(&true));
    grade_rows(dst, w, w*h>=1_000_000 || tracks.is_some() || legacy.is_some_and(LegacyGradients::any), |y, row| {
        let mut neighborhood = neighborhood.clone();
        let pos=(y as f32+0.5)/h as f32;
        let v=projection.row(y);
        let gradients = [gradient_weight(settings[2], pos, true), gradient_weight(settings[4], pos, false)];
        let unfeathered = [side_transform(settings, correction, 0, gradients[0], 1.),
            side_transform(settings, correction, 1, gradients[1], 1.)];
        for (x,pixel) in row.iter_mut().enumerate(){
            if let Some(layers) = dense {
                if x % 8 == 0 {
                    if let Some(field) = &mut neighborhood {
                        field.prepare_block(raw, boundary, layers, x, y);
                    }
                }
            }
            let side = |layer: usize, weight| {
                if weight == 1. && !legacy.is_some_and(|v| v.has(layer)) {
                    unfeathered[layer]
                } else {
                    let amount = legacy.map_or(gradients[layer], |v| v.weight(layer, x, y, gradients[layer]));
                    side_transform(settings, correction, layer, amount, weight)
                }
            };
            let src = source(y * w + x);
            let spatial = details.as_ref().map(|map| (map, src));
            let fine = neighborhood.as_ref().map(|field| (field, src));
            let tune = |grade: Transform, layer| {
                let rgb = grade.apply(src);
                tracks.map_or(rgb, |v| v.apply(rgb, layer, x, y, spatial, fine))
            };
            let rgb = if single {
                tune(global, Layer::Global)
            } else if landscape {
                let t = projection.sky(x, y, v);
                let weight = if !boundary.is_empty() && feather > 0 {
                    let f = (projection.ridge_distance(x, y).abs() / feather as f32).min(1.);
                    f * f * (3. - 2. * f)
                } else { 1. };
                if t == 0. {
                    tune(side(1, weight), Layer::Ground)
                } else if t == 1. {
                    tune(side(0, weight), Layer::Sky)
                } else {
                    let (u, l) = (tune(side(0, weight), Layer::Sky), tune(side(1, weight), Layer::Ground));
                    std::array::from_fn(|k| l[k] + t * (u[k] - l[k]))
                }
            } else {
                // Feather the local gradient and differential compensation only.
                let d = boundary[x] as f32 - (y as f32 + 0.5);
                let (index, layer) = if d > 0. { (0, Layer::Sky) } else { (1, Layer::Ground) };
                let weight = if d.abs() < feather as f32 {
                    let t = d.abs() / feather as f32;
                    t * t * (3. - 2. * t)
                } else {
                    1.
                };
                tune(side(index, weight), layer)
            };
            *pixel=publish(rgb,src,y*w+x,rgba);
        }
    });
    1
}

#[cfg(test)]
mod tests{
    use super::*;
    #[test]
    fn proof_mask_preserves_raw_skip_tiff_extent_and_stack_gradient() {
        use std::ptr::null;
        let w = 1281;
        let mut coarse = [0u8; 641];
        coarse[640] = 255;
        let grades = [Grade { width: 0.6, center: 0.5, ..Grade::default() }; 5];
        let mut out = [77u8; 1281];
        let project = |native, out: &mut [u8]| unsafe {
            tc_proof_mask_v28(w, 1, native, 3, 1, grades.as_ptr(), grades.len(),
                coarse.as_ptr(), coarse.len(), 641, 1, 0, null(), 0, 0,
                null(), 0, null(), 0, 0, 0, null(), 0, out.as_mut_ptr(), out.len(), None)
        };
        assert_eq!(project(1, &mut out), 1);
        assert_eq!(&out[1279..], &[0, 255]);
        assert_eq!(project(0, &mut out), 1);
        assert_eq!(&out[1279..], &[255, 255]);
        assert_eq!(project(0, &mut out[..1280]), 0);

        let mut out = [0u8; 3];
        let line = [1i32];
        let stack = |overlay, feather, out: &mut [u8]| unsafe {
            tc_proof_mask_v28(1, 3, 0, 1, overlay, grades.as_ptr(), grades.len(),
                null(), 0, 0, 0, 0, line.as_ptr(), 1, feather,
                null(), 0, null(), 0, 0, 0, null(), 0, out.as_mut_ptr(), out.len(), None)
        };
        assert_eq!(stack(1, 2, &mut out), 1);
        assert_eq!(out, [255, 0, 0]);
        assert_eq!(stack(2, 2, &mut out), 1);
        assert_eq!(out, [40, 0, 0]);
        assert_eq!(stack(3, 2, &mut out), 1);
        assert_eq!(out, [0, 255, 255]);
        assert_eq!(stack(4, 2, &mut out), 1);
        assert_eq!(out, [0, 20, 215]);
        assert_eq!(stack(4, -1, &mut out), 0);
        assert_eq!(out, [0, 20, 215]);

        let refined_sky = [128u8, 32, 0];
        assert_eq!(unsafe {
            tc_proof_mask_v28(1, 3, 0, 10, 2, grades.as_ptr(), grades.len(),
                refined_sky.as_ptr(), refined_sky.len(), 1, 3, 0, line.as_ptr(), 1, 2,
                null(), 0, null(), 0, 0, 0, null(), 0, out.as_mut_ptr(), out.len(), None)
        }, 1);
        assert_eq!(out, [20, 3, 0]);
    }

    #[test]
    fn proof_mask_clips_local_coverage_and_rejects_invalid_buffers() {
        use std::ptr::null;
        let grades = [Grade { width: 1., center: 0.5, ..Grade::default() }; 5];
        let parent = [255, 128, 0, 64];
        let mut record = [0f32; 78];
        record[..56].copy_from_slice(&super::super::tests::advanced_record(1., 3.));
        record[8] = 0.; // Frozen selection stays visible when the adjustment is disabled.
        let maps = [50u8, 50, 50, 50, 150, 150, 150, 150];
        let mix = [0.5f32];
        let mut out = [79u8; 4];
        let render = |display: *const u8, record: &[f32], endpoint_count, cancel, out: &mut [u8]| unsafe {
            tc_proof_mask_v28(4, 1, 0, 10, 5, grades.as_ptr(), grades.len(),
                display, parent.len(), 4, 1, 0, null(), 0, 0, record.as_ptr(), record.len(),
                maps.as_ptr(), endpoint_count, 4, 1, mix.as_ptr(), mix.len(), out.as_mut_ptr(), out.len(), cancel)
        };
        assert_eq!(render(parent.as_ptr(), &record[..77], maps.len(), None, &mut out), 0);
        assert_eq!(render(parent.as_ptr(), &record, 7, None, &mut out), 0);
        let alias = out.as_mut_ptr();
        assert_eq!(render(alias, &record, maps.len(), None, &mut out), 0);
        extern "C" fn cancelled() -> i32 { 1 }
        assert_eq!(render(parent.as_ptr(), &record, maps.len(), Some(cancelled), &mut out), 0);
        assert_eq!(out, [79; 4]);
        assert_eq!(render(parent.as_ptr(), &record, maps.len(), None, &mut out), 1);
        assert_eq!(out, [100, 50, 0, 25]);

        let coarse = [255u8, 0];
        let endpoints = [0u8, 255, 255, 0];
        let mix = [0.25f32];
        assert_eq!(unsafe {
            tc_proof_mask_v28(4, 1, 0, 9, 5, grades.as_ptr(), grades.len(),
                coarse.as_ptr(), coarse.len(), 2, 1, 0, null(), 0, 0, record.as_ptr(),
                record.len(), endpoints.as_ptr(), endpoints.len(), 2, 1, mix.as_ptr(),
                mix.len(), out.as_mut_ptr(), out.len(), None)
        }, 1);
        assert_eq!(out, [64, 96, 0, 0]);

        record[1] = 0.;
        record[8] = 0.5;
        for (version, stride) in [(6, 56), (7, 72), (8, 78)] {
            assert_eq!(unsafe {
                tc_proof_mask_v28(4, 1, 0, version, 5, grades.as_ptr(), grades.len(),
                    parent.as_ptr(), parent.len(), 4, 1, 0, null(), 0, 0, record.as_ptr(),
                    stride, null(), 0, 0, 0, null(), 0, out.as_mut_ptr(), out.len(), None)
            }, 1);
            assert_eq!(out, [128, 64, 0, 32]);
        }
    }

    #[test]
    fn v24_photo_brush_agrees_in_preview_master_and_overlay() {
        use std::ptr::null;
        let (w, h) = (40, 24);
        let rgb = [65, 92, 109, 237];
        let source = vec![rgb; w * h];
        let raw = vec![[rgb[2], rgb[1], rgb[0]].map(|c| linear_table()[c as usize]); w * h];
        let settings = [Grade { width: 1., center: 0.5, ..Default::default() }; 5];
        let low_matte = [255, 161, 0, 179, 75, 0];
        let full_matte: Vec<_> = (0..w*h).map(|i| {
            sample_value(&low_matte, 3, axis(i % w, 3, w), axis(i / w, 2, h), true)
                .round_ties_even() as u8
        }).collect();
        let mut records = [[0.; 78]; 4];
        for (i, data) in records.iter_mut().enumerate() {
            let (layer, kind) = if i == 3 { (1., 3.) } else { (i as f32, 0.) };
            data[..56].copy_from_slice(&super::super::tests::advanced_record(layer, kind));
        }
        records[3][9] = 1.;
        let ops = [3., 1., 3., 0., 0., 0.25, 0., 0., 0.7, 1., 1., 10.5 / 40., 6.5 / 24.];
        let preview = |overlay, len| {
            let mut out = source.clone();
            let ok = unsafe { tc_preview_v24(out.as_mut_ptr(), out.len()*4, w, h, settings.as_ptr(),
                0., 0., full_matte.as_ptr(), full_matte.len(), null(), 0, 0., overlay,
                records.as_ptr().cast(), 4, ops.as_ptr(), len) };
            (ok, out)
        };
        let original = |matte: &[u8], mw, mh, len| {
            let mut out = vec![[0; 3]; w*h];
            let ok = unsafe { tc_master_v24(raw.as_ptr(), null(), raw.len()*12, w, h,
                settings.as_ptr(), 0., 0., matte.as_ptr(), matte.len(), mw, mh, 1, null(), 0, 0,
                out.as_mut_ptr(), out.len()*6, records.as_ptr().cast(), 4, ops.as_ptr(), len) };
            (ok, out)
        };
        let (ok, proxy) = preview(0, ops.len());
        assert_eq!(ok, 1);
        let (ok, master) = original(&low_matte, 3, 2, ops.len());
        assert_eq!(ok, 1);
        assert_eq!(original(&full_matte, w, h, ops.len()), (1, master.clone()));
        let center = 6*w+10;
        assert_ne!(proxy[center], source[center]);
        assert_eq!(proxy[center + 6], source[center + 6]);
        for (p, high) in proxy.iter().zip(master) {
            assert_eq!(p[3], rgb[3]);
            for (p, high) in p.iter().take(3).zip(high.into_iter().rev()) {
                assert!(u16::from(*p).abs_diff(((u32::from(high) + 128) / 257) as u16) <= 1);
            }
        }
        let mut overlay = proxy.clone();
        let tint = |pixels: &mut [[u8; 4]], len| unsafe {
            tc_photo_overlay_v24(pixels.as_mut_ptr(), pixels.len()*4, w, h,
                full_matte.as_ptr(), full_matte.len(), records.as_ptr().cast(), 4, 3,
                ops.as_ptr(), len)
        };
        assert_eq!(tint(&mut overlay, ops.len() - 1), 0);
        assert_eq!(overlay, proxy);
        assert_eq!(tint(&mut overlay, ops.len()), 1);
        assert_ne!(overlay[center], proxy[center]);
        assert_eq!(overlay[center + 6], proxy[center + 6]);
        assert_eq!(preview(8, ops.len()), (1, overlay));
        assert_eq!(preview(0, ops.len() - 1), (0, source));
        assert_eq!(original(&low_matte, 3, 2, ops.len() - 1), (0, vec![[0; 3]; w*h]));
    }


    #[test]
    fn v26_frozen_coverage_matches_preview_master_and_parent() {
        use std::ptr::null;
        let (w, h) = (4, 3);
        let settings = [Grade { width: 1., center: 0.5, ..Grade::default() }; 5];
        let source = [[56_u8, 88, 119, 237]; 12];
        let raw = [[119, 88, 56].map(|v| linear_table()[v]); 12];
        let matte = [255, 255, 255, 255, 192, 192, 192, 192, 0, 0, 0, 0];
        let mut records = [[0.; 78]; 3];
        let record = super::super::tests::advanced_record;
        records[0][..56].copy_from_slice(&record(1., 3.));
        records[0][8] = 0.5;
        records[0][9] = 1.;
        records[1][..56].copy_from_slice(&record(0., 0.));
        records[1][9] = 0.25;
        records[2][..56].copy_from_slice(&record(2., 3.));
        records[2][9] = 1.;
        let maps = [0, 255, 128, 128, 255, 0, 0, 255];
        let preview = |overlay, maps: &[u8], mix: &[f32]| {
            let mut out = source;
            let ok = unsafe {
                tc_preview_v26(out.as_mut_ptr(), out.len() * 4, w, h, settings.as_ptr(),
                    0.1, -0.1, matte.as_ptr(), matte.len(), null(), 0, 0., overlay,
                    records.as_ptr().cast(), records.len(), maps.as_ptr(), maps.len(),
                    2, 1, mix.as_ptr(), mix.len())
            };
            (ok, out)
        };
        let mix = [0.25_f32, 1.];
        let (ok, frame) = preview(0, &maps, &mix);
        assert_eq!(ok, 1);
        assert_eq!(preview(0, &maps, &mix), (1, frame));
        assert_eq!(preview(0, &maps[..7], &mix), (0, source));
        assert_eq!(preview(0, &maps, &[f32::NAN, 1.]), (0, source));
        assert_eq!(preview(0, &maps, &mix[..1]), (0, source));
        assert!(frame[0][0] < frame[3][0]);
        assert!(frame[8][0] < frame[11][0]);
        let (ok, overlay) = preview(5, &maps, &mix);
        assert_eq!(ok, 1);
        assert_ne!(frame[0], overlay[0]);
        assert_eq!(frame[8..], overlay[8..]);

        let mut master = [[0_u16; 3]; 12];
        assert_eq!(unsafe {
            tc_master_v26(raw.as_ptr(), null(), raw.len() * 12, w, h, settings.as_ptr(),
                0.1, -0.1, matte.as_ptr(), matte.len(), w, h, 1, null(), 0, 0,
                master.as_mut_ptr(), master.len() * 6, records.as_ptr().cast(), records.len(),
                maps.as_ptr(), maps.len(), 2, 1, mix.as_ptr(), mix.len())
        }, 1);
        for (quick, full) in frame.iter().zip(master) {
            assert_eq!(quick[3], 237);
            for (quick, full) in quick.iter().zip(full.into_iter().rev()) {
                assert!(u16::from(*quick).abs_diff(((u32::from(full) + 128) / 257) as u16) <= 1);
            }
        }

        let tracks = unsafe { Tracks::decode_frozen(records.as_ptr().cast(), records.len(), w, h,
            CoverageInput { maps: maps.as_ptr(), len: maps.len(), w: 2, h: 1,
                mix: mix.as_ptr(), nmix: mix.len() }) }.unwrap();
        let endpoint = 0.75 * 0.25 + 0.25 * (128. / 255.);
        assert!((tracks.overlay(0, 1, 1, Some(1.)).0 - endpoint * 0.5).abs() < 1e-6);
    }

    #[test]
    fn v27_full_frame_matte_and_frozen_tracks_match_area_reduced_preview() {
        use std::ptr::null;
        let (w, h) = (1282, 3);
        let proxy_w = w / 2;
        let image: Vec<_> = (0..w * h).map(|i| {
            let x = i % w / 2;
            let y = i / w;
            [50_u8 + (x % 5) as u8, 72 + y as u8, 100 + (x % 9) as u8, 255]
        }).collect();
        let raw: Vec<_> = image.iter().map(|b| [b[2], b[1], b[0]]
            .map(|v| linear_table()[v as usize])).collect();
        let rgba: Vec<_> = image.iter().map(|b| [b[2], b[1], b[0], b[3]]
            .map(|v| u16::from(v) * 257)).collect();
        let matte: Vec<_> = (0..w * h).map(|i| [255, 0, 140][(i % w / 2 + i / w) % 3]).collect();
        let maps: Vec<_> = (0..2 * w * h).map(|i| {
            let (x, y, end) = (i % w / 2, i / w % h, i / (w * h));
            [0, 255, 95][(x + 2 * y + end) % 3]
        }).collect();
        // Each two-pixel area is constant in color and in both kinds of coverage.
        let mut proxy: Vec<_> = image.iter().step_by(2).copied().collect();
        let proxy_matte: Vec<_> = matte.iter().step_by(2).copied().collect();
        let proxy_maps: Vec<_> = maps.iter().step_by(2).copied().collect();
        let mut settings = [Grade { width: 1., center: 0.5, ..Grade::default() }; 5];
        settings[3].ev = -0.3;
        let mut records = [[0.; 78]; 1];
        records[0][..56].copy_from_slice(&super::super::tests::advanced_record(1., 3.));
        records[0][9] = 0.8;
        let mix = [0.3_f32];
        let ridge = vec![2_i32; w];
        let line = vec![2_f32; proxy_w];
        settings[2].ev = 0.55;
        settings[4].ev = -0.35;
        assert_eq!(unsafe {
            tc_preview_v27(proxy.as_mut_ptr(), proxy.len() * 4, proxy_w, h, settings.as_ptr(),
                0.1, -0.15, proxy_matte.as_ptr(), proxy_matte.len(), line.as_ptr(), proxy_w, 2., 0,
                records.as_ptr().cast(), records.len(), proxy_maps.as_ptr(), proxy_maps.len(),
                proxy_w, h, mix.as_ptr(), mix.len())
        }, 1);
        let original = |raw: *const [f32; 3], rgba: *const [u16; 4], stride, matte: &[u8]| {
            let mut out = vec![[0_u16; 3]; w * h];
            let ok = unsafe {
                tc_master_v27(raw, rgba, w * h * stride, w, h, settings.as_ptr(), 0.1, -0.15,
                    matte.as_ptr(), matte.len(), w, h, 0, ridge.as_ptr(), w, 2,
                    out.as_mut_ptr(), out.len() * 6, records.as_ptr().cast(), records.len(),
                    maps.as_ptr(), maps.len(), w, h, mix.as_ptr(), mix.len())
            };
            assert_eq!(ok, 1);
            out
        };
        let reference = original(raw.as_ptr(), null(), 12, &matte);
        let tiff = original(null(), rgba.as_ptr(), 8, &matte);
        for (i, (&full, from_tiff)) in reference.iter().zip(tiff).enumerate() {
            let quick = proxy[i / 2];
            for c in 0..3 {
                let byte = ((u32::from(full[c]) + 128) / 257) as u8;
                assert!(quick[2 - c].abs_diff(byte) <= 1);
                assert!(from_tiff[c].abs_diff(full[c]) <= 1);
            }
        }

        let mut changed = matte.clone();
        // A single off-axis pure-ground spot is retained even above a 1280-pixel edge.
        let i = w + 9;
        changed[i] = 0;
        assert_ne!(matte[i], 0);
        let updated = original(raw.as_ptr(), null(), 12, &changed);
        assert_ne!(reference[i], updated[i]);
        assert_eq!(reference[..i], updated[..i]);
        assert_eq!(reference[i + 1..], updated[i + 1..]);
    }

    #[test]
    fn projected_gradient_agrees_in_preview_master_and_proof_with_fixed_corrections() {
        use std::ptr::null;
        let (w, h) = (4, 2);
        let source = [[90_u8, 90, 90, 255]; 8];
        let linear = linear_table()[90];
        let raw = [[linear; 3]; 8];
        let matte = [255, 128, 255, 0, 255, 255, 128, 255];
        let settings = [Grade { width: 1., center: 0.5, ..Grade::default() }; 5];
        let mut records = [[0_f32; 78]; 2];
        records[0][..56].copy_from_slice(&super::super::tests::advanced_record(1., 4.));
        records[0][8] = 0.5;
        records[0][9] = 1.;
        records[1][..10].copy_from_slice(&[-38., 0., 1., 0., 0., 0., 1., 0.125, 1., 0.]);
        let mut maps = [0_u8; 16];
        maps[4] = 204;
        maps[9..].fill(255);
        let mix = [0.];
        let proof = |packed: &[[f32; 78]], out: &mut [u8; 8]| unsafe {
            tc_proof_mask_v28(w, h, 1, 10, 5, settings.as_ptr(), settings.len(),
                matte.as_ptr(), matte.len(), w, h, 0, null(), 0, 0,
                packed.as_ptr().cast(), packed.len() * 78,
                maps.as_ptr(), maps.len(), w, h, mix.as_ptr(), mix.len(), out.as_mut_ptr(), out.len(), None)
        };
        let preview = |pixels: &mut [[u8; 4]; 8], overlay| unsafe {
            tc_preview_v27(pixels.as_mut_ptr(), pixels.len() * 4, w, h, settings.as_ptr(),
                0., 0., matte.as_ptr(), matte.len(), null(), 0, 0., overlay,
                records.as_ptr().cast(), records.len(), maps.as_ptr(), maps.len(),
                w, h, mix.as_ptr(), mix.len())
        };
        let mut selected = [0; 8];
        assert_eq!(proof(&records, &mut selected), 1);
        let mut proxy = source;
        assert_eq!(preview(&mut proxy, 206), 0);
        assert_eq!(proxy, source);
        assert_eq!(preview(&mut proxy, 205), 1);
        for (pixel, mask) in proxy.iter().zip(selected) {
            assert_eq!(*pixel, [mask, mask, mask, 255]);
        }
        proxy = source;
        assert_eq!(preview(&mut proxy, 0), 1);
        let mut rgb16 = [[0; 3]; 8];
        assert_eq!(unsafe {
            tc_master_v27(raw.as_ptr(), null(), raw.len() * 12, w, h, settings.as_ptr(),
                0., 0., matte.as_ptr(), matte.len(), w, h, 0, null(), 0, 0,
                rgb16.as_mut_ptr(), rgb16.len() * 6, records.as_ptr().cast(), records.len(),
                maps.as_ptr(), maps.len(), w, h, mix.as_ptr(), mix.len())
        }, 1);
        for i in 0..8 {
            let x = (i % w) as f32 + 0.5;
            let y = (i / w) as f32 + 0.5;
            let reference_y = (y / h as f32 + 0.125) / (1. + x / w as f32);
            let t = (0.5 - (reference_y - 0.5) / 0.25).clamp(0., 1.);
            let geometry = t * t * (3. - 2. * t);
            let corrected = (f32::from(maps[i]) / 255.).max(geometry * (f32::from(maps[8 + i]) / 255.));
            let weight = 0.5 * corrected * (f32::from(matte[i]) / 255.);
            assert_eq!(selected[i], (255. * weight).round() as u8);
            assert!(rgb16[i][0].abs_diff(encode16(linear * (1. + weight))) <= 1);
            assert!(proxy[i][0].abs_diff(((u32::from(rgb16[i][0]) + 128) / 257) as u8) <= 1);
        }
        let mut extra = records[0];
        extra[1] = 1.;
        let valid = selected;
        assert_eq!(proof(&[records[0], extra], &mut selected), 0);
        assert_eq!(selected, valid);
    }

    #[test]
    fn v27_corrects_moving_geometry_with_frozen_pairs_in_track_order() {
        use std::ptr::null;
        let (w, h) = (4, 2);
        let source = [[90_u8, 90, 90, 255]; 8];
        let linear = linear_table()[90];
        let raw = [[linear; 3]; 8];
        let matte = [255, 128, 255, 0, 255, 255, 128, 255];
        let settings = [Grade { width: 1., center: 0.5, ..Grade::default() }; 5];
        let mut records = [[0_f32; 78]; 2];
        let record = super::super::tests::advanced_record;
        records[0][..56].copy_from_slice(&record(0., 3.));
        records[1][..56].copy_from_slice(&record(1., 4.));
        records[1][8] = 0.5;
        records[1][9] = 1.;
        let mut maps = [0_u8; 32];
        maps[8..16].fill(120);
        maps[16 + 4] = 204; // Add where the moving shape has no coverage.
        maps[24..].fill(255);
        maps[24] = 0; // Erase a geometrically selected point.
        let mix = [0.5, 0.];
        let proof = |track: &[f32; 78], map: &[u8], mix: &[f32; 1], out: &mut [u8; 8]| unsafe {
            tc_proof_mask_v28(w, h, 1, 10, 5, settings.as_ptr(), settings.len(),
                matte.as_ptr(), matte.len(), w, h, 0, null(), 0, 0, track.as_ptr(),
                track.len(), map.as_ptr(), map.len(), w, h, mix.as_ptr(), mix.len(),
                out.as_mut_ptr(), out.len(), None)
        };
        let master = |records: &[[f32; 78]; 2], out: &mut [[u16; 3]; 8]| unsafe {
            tc_master_v27(raw.as_ptr(), null(), raw.len() * 12, w, h, settings.as_ptr(),
                0., 0., matte.as_ptr(), matte.len(), w, h, 0, null(), 0, 0,
                out.as_mut_ptr(), out.len() * 6, records.as_ptr().cast(), records.len(),
                maps.as_ptr(), maps.len(), w, h, mix.as_ptr(), mix.len())
        };
        let mut selected = [0; 8];
        assert_eq!(proof(&records[0], &maps[..16], &[0.5], &mut selected), 1);
        assert_eq!(selected, [60; 8]);
        assert_eq!(proof(&records[1], &maps[16..], &[0.], &mut selected), 1);
        assert_eq!(selected, [0, 64, 128, 0, 102, 0, 0, 0]);
        assert_eq!(proof(&records[1], &maps[16..], &[0.25], &mut selected), 0);
        assert_eq!(proof(&records[1], &maps[16..31], &[0.], &mut selected), 0);
        assert_eq!(selected, [0, 64, 128, 0, 102, 0, 0, 0]);

        let preview = |pixels: &mut [[u8; 4]; 8], overlay| unsafe {
            tc_preview_v27(pixels.as_mut_ptr(), pixels.len() * 4, w, h, settings.as_ptr(),
                0., 0., matte.as_ptr(), matte.len(), null(), 0, 0., overlay,
                records.as_ptr().cast(), records.len(), maps.as_ptr(), maps.len(),
                w, h, mix.as_ptr(), mix.len())
        };
        let mut rgb16 = [[0; 3]; 8];
        assert_eq!(master(&records, &mut rgb16), 1);
        let mut proxy = source;
        assert_eq!(preview(&mut proxy, 0), 1);
        let mut overlay = source;
        assert_eq!(preview(&mut overlay, 6), 1);
        let coverage = [0., 0.5 * (128. / 255.), 0.5, 0., 0.5 * (204. / 255.), 0., 0., 0.];
        for (i, weight) in coverage.into_iter().enumerate() {
            assert!(rgb16[i][0].abs_diff(encode16(linear * (1. + weight))) <= 1);
            for c in 0..3 {
                let byte = ((u32::from(rgb16[i][c]) + 128) / 257) as u8;
                assert!(proxy[i][2 - c].abs_diff(byte) <= 1);
                let tint = [85., 171., 255.][c];
                let base = f32::from(proxy[i][c]);
                let tinted = (base + (tint - base) * 0.5 * weight).round() as u8;
                assert!(overlay[i][c].abs_diff(tinted) <= 1);
            }
        }
        assert_eq!(unsafe {
            tc_preview_v26(proxy.as_mut_ptr(), proxy.len() * 4, w, h, settings.as_ptr(),
                0., 0., matte.as_ptr(), matte.len(), null(), 0, 0., 0,
                records.as_ptr().cast(), records.len(), maps.as_ptr(), maps.len(),
                w, h, mix.as_ptr(), mix.len())
        }, 0);

        // Animate the same corrected linear shape so the top row disappears.
        records[1][3] = 0.;
        assert_eq!(proof(&records[1], &maps[16..], &[0.], &mut selected), 1);
        assert_eq!(selected, [0, 0, 0, 0, 102, 0, 0, 0]);
        // Switch to a small moving ellipse and then move just its center.
        records[1][1] = 5.;
        records[1][2] = 0.375;
        records[1][3] = 0.25;
        records[1][4] = 0.2;
        records[1][5] = 0.2;
        assert_eq!(proof(&records[1], &maps[16..], &[0.], &mut selected), 1);
        assert_eq!(selected, [0, 64, 0, 0, 102, 0, 0, 0]);
        records[1][2] = 0.625;
        assert_eq!(proof(&records[1], &maps[16..], &[0.], &mut selected), 1);
        assert_eq!(selected, [0, 0, 128, 0, 102, 0, 0, 0]);
    }

    #[test]
    fn v27_corrects_old_gradients_before_ridge_feather_and_keeps_deflicker() {
        use std::ptr::null;
        let (w, h) = (2, 2);
        let linear = linear_table()[90];
        let raw = [[linear; 3]; 4];
        let matte = [255, 0, 255, 0];
        let ridge = [1, 1];
        let line = [1., 1.];
        let mut settings = [Grade { width: 1., center: 0.5, ..Grade::default() }; 5];
        settings[2].ev = 1.;
        settings[4].ev = -1.;
        let mut record = [0_f32; 78];
        record[..56].copy_from_slice(&super::super::tests::advanced_record(0., 0.));
        let maps = [0_u8, 0, 255, 0, 0, 0, 255, 255, 0, 255, 0, 0, 0, 128, 0, 128];
        let mix = [-2., -4.];
        let master = |data: &[f32], planes: &[u8], factors: &[f32], out: &mut [[u16; 3]; 4]| unsafe {
            tc_master_v27(raw.as_ptr(), null(), raw.len() * 12, w, h, settings.as_ptr(), 0.2, -0.15,
                matte.as_ptr(), matte.len(), w, h, 0, ridge.as_ptr(), w, 1, out.as_mut_ptr(),
                out.len() * 6, data.as_ptr(), data.len() / 78, planes.as_ptr(), planes.len(),
                w, h, factors.as_ptr(), factors.len())
        };
        let mut rgb16 = [[0; 3]; 4];
        assert_eq!(master(&[], &maps, &mix, &mut rgb16), 0);
        assert_eq!(master(&record, &maps[..15], &mix, &mut rgb16), 0);
        assert_eq!(master(&record, &maps, &[-4., -2.], &mut rgb16), 0);
        assert_eq!(master(&record, &maps, &[-2., -2.], &mut rgb16), 0);
        assert_eq!(rgb16, [[0; 3]; 4]);
        assert_eq!(master(&record, &maps[8..], &mix[1..], &mut rgb16), 1);
        assert_eq!(rgb16[0], [encode16(linear * 0.475_f32.exp2()); 3]);
        let ground_only = rgb16;
        assert_eq!(master(&record, &maps[..8], &mix[..1], &mut rgb16), 1);
        let sky_only = rgb16;
        assert_eq!(master(&record, &maps, &mix, &mut rgb16), 1);
        assert_eq!(rgb16[0], sky_only[0]);
        assert_eq!(rgb16[1], ground_only[1]);
        assert_eq!(rgb16[2], sky_only[2]);
        assert_eq!(rgb16[3], ground_only[3]);
        let expected_ev: [f32; 4] = [0.1, -0.575, 0.6, -0.075 - 0.5 * 0.75 * (128. / 255.)];
        for (pixel, ev) in rgb16.iter().zip(expected_ev) {
            assert!(pixel[0].abs_diff(encode16(linear * ev.exp2())) <= 1);
        }

        let mut proxy = [[90_u8, 90, 90, 255]; 4];
        assert_eq!(unsafe {
            tc_preview_v27(proxy.as_mut_ptr(), proxy.len() * 4, w, h, settings.as_ptr(),
                0.2, -0.15, matte.as_ptr(), matte.len(), line.as_ptr(), w, 1., 0,
                record.as_ptr(), 1, maps.as_ptr(), maps.len(), w, h, mix.as_ptr(), mix.len())
        }, 1);
        for (pixel, full) in proxy.iter().zip(rgb16) {
            assert!(pixel[0].abs_diff(((u32::from(full[0]) + 128) / 257) as u8) <= 1);
        }

        let proof = |overlay, planes: &[u8], factors: &[f32], out: &mut [u8; 4]| unsafe {
            tc_proof_mask_v28(w, h, 0, 10, overlay, settings.as_ptr(), settings.len(),
                matte.as_ptr(), matte.len(), w, h, 0, ridge.as_ptr(), w, 1, null(), 0,
                planes.as_ptr(), planes.len(), w, h, factors.as_ptr(), factors.len(),
                out.as_mut_ptr(), out.len(), None)
        };
        let mut selected = [0; 4];
        assert_eq!(proof(2, &maps[..8], &mix[..1], &mut selected), 1);
        assert_eq!(selected, [0, 0, 128, 0]);
        assert_eq!(proof(4, &maps[8..], &mix[1..], &mut selected), 1);
        assert_eq!(selected, [0, 128, 0, 48]);
        assert_eq!(proof(4, &maps[..8], &mix[..1], &mut selected), 0);
        assert_eq!(proof(4, &maps, &mix, &mut selected), 0);
        assert_eq!(selected, [0, 128, 0, 48]);

        let neutral = [Grade { width: 1., center: 0.5, ..Grade::default() }; 5];
        let mut shown = [[90_u8, 90, 90, 255]; 4];
        assert_eq!(unsafe {
            tc_preview_v27(shown.as_mut_ptr(), shown.len() * 4, w, h, neutral.as_ptr(),
                0., 0., matte.as_ptr(), matte.len(), line.as_ptr(), w, 1., 4,
                record.as_ptr(), 1, maps.as_ptr(), maps.len(), w, h, mix.as_ptr(), mix.len())
        }, 1);
        for (pixel, alpha) in shown.iter().zip(selected) {
            let tint = [187., 203., 62.];
            for c in 0..3 {
                let expected = (90. + (tint[c] - 90.) * f32::from(alpha) / 510.).round() as u8;
                assert!(pixel[c].abs_diff(expected) <= 1);
            }
        }
    }

    #[test]
    fn v27_rejects_invalid_full_frame_inputs_before_writing() {
        use std::ptr::null;
        let (w, h) = (4, 2);
        let raw = [[0.2, 0.3, 0.4]; 8];
        let matte = [0_u8; 8];
        let settings = [Grade { width: 1., center: 0.5, ..Grade::default() }; 5];
        let mut records = [[0.; 78]; 1];
        let record = super::super::tests::advanced_record;
        records[0][..56].copy_from_slice(&record(0., 0.));
        let empty = CoverageInput { maps: null(), len: 0, w: 0, h: 0, mix: null(), nmix: 0 };
        let mut output = [[123_u16; 3]; 8];
        let run = |out: &mut [[u16; 3]; 8], matte_ptr, matte_len, mw, mh, ridge, cols,
            data: &[[f32; 78]], input: CoverageInput| unsafe {
            tc_master_v27(raw.as_ptr(), null(), raw.len() * 12, w, h, settings.as_ptr(),
                0., 0., matte_ptr, matte_len, mw, mh, 1, ridge, cols, 0,
                out.as_mut_ptr(), out.len() * 6, data.as_ptr().cast(), data.len(),
                input.maps, input.len, input.w, input.h, input.mix, input.nmix)
        };
        let check = |out: &mut [[u16; 3]; 8], data: &[[f32; 78]], input| {
            run(out, matte.as_ptr(), matte.len(), w, h, null(), 0, data, input)
        };
        assert_eq!(run(&mut output, null(), 8, w, h, null(), 0, &records, empty), 0);
        assert_eq!(run(&mut output, matte.as_ptr(), 7, w, h, null(), 0, &records, empty), 0);
        assert_eq!(run(&mut output, matte.as_ptr(), 8, h, w, null(), 0, &records, empty), 0);
        assert_eq!(run(&mut output, matte.as_ptr(), 8, w, h, null(), w, &records, empty), 0);
        let alias = output.as_mut_ptr().cast::<u8>();
        assert_eq!(run(&mut output, alias, 8, w, h, null(), 0, &records, empty), 0);
        assert_eq!(check(&mut output, &[], empty), 0);
        assert_eq!(check(&mut output, &records, CoverageInput { w, h, ..empty }), 0);

        let mut frozen = records;
        frozen[0][..56].copy_from_slice(&record(1., 3.));
        let maps = [100_u8; 16];
        let mix = [0.5_f32];
        let invalid_mix = [f32::NAN];
        let input = CoverageInput { maps: maps.as_ptr(), len: maps.len(), w, h,
            mix: mix.as_ptr(), nmix: mix.len() };
        assert_eq!(check(&mut output, &frozen, empty), 0);
        assert_eq!(check(&mut output, &frozen, CoverageInput { maps: alias, ..input }), 0);
        assert_eq!(check(&mut output, &frozen, CoverageInput { len: 15, ..input }), 0);
        assert_eq!(check(&mut output, &frozen, CoverageInput { w: h, h: w, ..input }), 0);
        assert_eq!(check(&mut output, &frozen, CoverageInput { nmix: 0, ..input }), 0);
        assert_eq!(check(&mut output, &frozen, CoverageInput { mix: invalid_mix.as_ptr(), ..input }), 0);
        assert_eq!(output, [[123; 3]; 8]);
        assert_eq!(check(&mut output, &records, empty), 1);
        assert_ne!(output, [[123; 3]; 8]);
    }

    #[test]
    fn v25_neutral_guide_composes_ranges_before_inversion_and_parent_clipping() {
        use std::ptr::null;
        let (w, h) = (5, 1);
        let source = [[80, 90, 100, 177]; 5];
        let guide = [[50_u8, 50, 50, 255], [128, 128, 128, 255], [36, 128, 180, 255],
            [240, 240, 240, 255], [50, 50, 50, 255]];
        let guide16: Vec<u8> = guide.iter().flat_map(|p| [p[2], p[1], p[0], p[3]])
            .flat_map(|c| (u16::from(c) * 257).to_le_bytes()).collect();
        let raw = [[100_usize, 90, 80].map(|c| linear_table()[c]); 5];
        let parent = [255, 255, 255, 128, 0];
        let settings = [Grade { width: 1., center: 0.5, ..Default::default() }; 5];
        let mut records = [[0.; 78]; 4];
        for (i, data) in records.iter_mut().enumerate() {
            let (layer, kind) = if i == 3 { (1., 3.) } else { (i as f32, 0.) };
            data[..56].copy_from_slice(&super::super::tests::advanced_record(layer, kind));
        }
        records[3][8] = 0.5;
        records[3][9] = 1.;
        let ops = [
            3., 1., 4., 0.40, 0.62, 0., 0., 0., 0., 1., 0.,
            3., 2., 5., 180. / 255., 128. / 255., 36. / 255., 0.03, 0., 0., 0.5, 0.,
            3., 1., 7., 0., 0., 0., 0., 0., 0., 1., 0.,
        ];
        let preview = |overlay, guide: *const u8, len| {
            let mut out = source;
            let ok = unsafe { tc_preview_v25(out.as_mut_ptr(), out.len()*4, w, h, settings.as_ptr(),
                0., 0., parent.as_ptr(), parent.len(), null(), 0, 0., overlay,
                records.as_ptr().cast(), 4, ops.as_ptr(), ops.len(), guide, len) };
            (ok, out)
        };
        let (ok, graded) = preview(0, guide.as_ptr().cast(), guide.len() * 4);
        assert_eq!(ok, 1);
        assert_eq!(preview(0, guide16.as_ptr(), guide16.len()), (1, graded));
        assert_eq!(preview(0, guide16.as_ptr(), guide16.len() - 1), (0, source));
        assert_eq!(preview(0, null(), guide16.len()), (0, source));
        assert!(graded[0][0] > graded[2][0]);
        assert!(graded[2][0] > source[2][0]);
        assert!(graded[3][0] > source[3][0]);
        assert_eq!(graded[1], source[1]);
        assert_eq!(graded[4], source[4]);

        let mut high = [[0_u16; 3]; 5];
        assert_eq!(unsafe { tc_master_v25(raw.as_ptr(), null(), raw.len()*12, w, h,
            settings.as_ptr(), 0., 0., parent.as_ptr(), parent.len(), w, h, 1, null(), 0, 0,
            high.as_mut_ptr(), high.len()*6, records.as_ptr().cast(), 4, ops.as_ptr(), ops.len(),
            guide16.as_ptr(), guide16.len()) }, 1);
        for (p, full) in graded.iter().zip(high) {
            assert_eq!(p[3], 177);
            for (p, full) in p.iter().take(3).zip(full.into_iter().rev()) {
                assert!(u16::from(*p).abs_diff(((u32::from(full) + 128) / 257) as u16) <= 1);
            }
        }

        let mut tint = graded;
        let alias = tint.as_mut_ptr().cast::<u8>();
        assert_eq!(unsafe { tc_photo_overlay_v25(tint.as_mut_ptr(), tint.len()*4, w, h,
            parent.as_ptr(), parent.len(), records.as_ptr().cast(), 4, 3, ops.as_ptr(), ops.len(),
            alias, tint.len() * 4) }, 0);
        assert_eq!(tint, graded);
        assert_eq!(unsafe { tc_photo_overlay_v25(tint.as_mut_ptr(), tint.len()*4, w, h,
            parent.as_ptr(), parent.len(), records.as_ptr().cast(), 4, 3, ops.as_ptr(), ops.len(),
            guide.as_ptr().cast(), guide.len() * 4) }, 1);
        assert_eq!(preview(8, guide16.as_ptr(), guide16.len()), (1, tint));
        assert_ne!(tint[0], graded[0]);
        assert_eq!(tint[1], graded[1]);
        assert_eq!(tint[4], graded[4]);
    }

    #[test]
    fn v21_proxy_and_original_share_the_extended_grade_and_respect_parent() {
        use std::ptr::null;
        let (w, h) = (256, 12);
        let input: Vec<_> = (0..w * h).map(|i| {
            if i % w < w / 2 { [65, 92, 109, 237] } else { [94, 115, 140, 237] }
        }).collect();
        let raw: Vec<_> = input.iter().map(|&[b, g, r, _]| {
            [r, g, b].map(|c| linear_table()[c as usize])
        }).collect();
        let matte: Vec<_> = (0..w * h).map(|i| match i / w {
            0..=4 => 255u8,
            5..=6 => 127,
            _ => 0,
        }).collect();
        let settings = [Grade { width: 1., center: 0.5, ..Default::default() }; 5];
        let mut old_tracks = [
            super::super::tests::advanced_record(0., 0.),
            super::super::tests::advanced_record(1., 0.),
        ];
        old_tracks[1][11] = 0.25;
        let mut tracks = [[0.; 72]; 2];
        for (extended, previous) in tracks.iter_mut().zip(old_tracks) {
            extended[..56].copy_from_slice(&previous);
        }
        let preview = |data: &[[f32; 72]]| {
            let mut out = input.clone();
            let result = unsafe { tc_preview_v21(out.as_mut_ptr(), out.len() * 4, w, h,
                settings.as_ptr(), 0., 0., matte.as_ptr(), matte.len(), null(), 0, 0., 0,
                data.as_ptr().cast(), data.len()) };
            (result, out)
        };
        let original = |data: &[[f32; 72]]| {
            let mut out = vec![[0u16; 3]; input.len()];
            let result = unsafe { tc_master_v21(raw.as_ptr(), null(), raw.len() * 12, w, h,
                settings.as_ptr(), 0., 0., matte.as_ptr(), matte.len(), w, h, 1, null(), 0, 0,
                out.as_mut_ptr(), out.len() * 6, data.as_ptr().cast(), data.len()) };
            (result, out)
        };
        let mut old_preview = input.clone();
        let mut old_original = vec![[0u16; 3]; input.len()];
        unsafe {
            assert_eq!(tc_preview_v20(old_preview.as_mut_ptr(), old_preview.len() * 4, w, h,
                settings.as_ptr(), 0., 0., matte.as_ptr(), matte.len(), null(), 0, 0., 0,
                old_tracks.as_ptr().cast(), 2), 1);
            assert_eq!(tc_master_v20(raw.as_ptr(), null(), raw.len() * 12, w, h, settings.as_ptr(),
                0., 0., matte.as_ptr(), matte.len(), w, h, 1, null(), 0, 0, old_original.as_mut_ptr(),
                old_original.len() * 6, old_tracks.as_ptr().cast(), 2), 1);
        }
        assert_eq!(preview(&tracks), (1, old_preview));
        assert_eq!(original(&tracks), (1, old_original));
        tracks[1][56] = 0.15; // Highlights
        tracks[1][61] = 0.7;  // Clarity
        tracks[1][62] = 0.1;  // Dehaze
        tracks[1][66] = 45.;  // Midtone hue
        tracks[1][67] = 0.2;  // Midtone saturation
        let (preview_ok, proxy) = preview(&tracks);
        let (master_ok, master) = original(&tracks);
        assert_eq!((preview_ok, master_ok), (1, 1));
        assert_ne!(proxy[0], input[0]);
        for (i, ([b, g, r, a], full)) in proxy.into_iter().zip(master).enumerate() {
            if matte[i] == 0 {
                assert_eq!([b, g, r, a], input[i]);
            }
            assert_eq!(a, input[i][3]);
            for (p, m) in [r, g, b].into_iter().zip(full) {
                assert!(u16::from(p).abs_diff(((u32::from(m) + 128) / 257) as u16) <= 1);
            }
        }
        for (index, value) in [(61, f32::NAN), (66, 360.01), (67, -0.01), (71, 1.01)] {
            let mut invalid = tracks;
            invalid[1][index] = value;
            assert_eq!(preview(&invalid), (0, input.clone()));
            assert_eq!(original(&invalid), (0, vec![[0; 3]; input.len()]));
        }
    }


    #[test]
    fn v22_neutral_retains_v21_and_active_preview_matches_master() {
        use std::ptr::null;
        let (w, h) = (40, 32);
        let bytes = w * h * 4;
        let settings = [Grade { width: 1., center: 0.5, ..Default::default() }; 5];
        let mask: Vec<u8> = (0..w * h).map(|i| if i % w < 20 { 255 } else { 0 }).collect();
        let pixels: Vec<_> = (0..w * h).map(|i| {
            let n = if (i / w + i % w) % 2 == 0 { 2 } else { 0 };
            let v = if i % w < 20 { 39 } else { 109 };
            [v + n + 1, v + n, v + 1, 255]
        }).collect::<Vec<[u8; 4]>>();
        let linear = linear_table();
        let raw: Vec<_> = pixels.iter().map(|p| [linear[p[2] as usize], linear[p[1] as usize],
            linear[p[0] as usize]]).collect();
        let mut track = [0.; 78];
        track[..56].copy_from_slice(&super::super::tests::advanced_record(1., 0.));
        track[57] = 0.10;
        let preview = |track: &[f32; 78]| {
            let mut out = pixels.clone();
            let ok = unsafe { super::tc_preview_v22(out.as_mut_ptr(), bytes, w, h, settings.as_ptr(),
                0., 0., mask.as_ptr(), mask.len(), null(), 0, 0., 0, track.as_ptr(), 1) };
            (ok, out)
        };
        let master = |track: &[f32; 78]| {
            let mut out = vec![[0u16; 3]; w * h];
            let ok = unsafe { tc_master_v22(raw.as_ptr(), null(), raw.len() * 12, w, h,
                settings.as_ptr(), 0., 0., mask.as_ptr(), mask.len(), w, h, 1, null(), 0, 0,
                out.as_mut_ptr(), out.len() * 6, track.as_ptr(), 1) };
            (ok, out)
        };
        let mut old = pixels.clone();
        let mut original = vec![[0u16; 3]; w * h];
        unsafe {
            assert_eq!(super::tc_preview_v21(old.as_mut_ptr(), bytes, w, h, settings.as_ptr(),
                0., 0., mask.as_ptr(), mask.len(), null(), 0, 0., 0, track.as_ptr(), 1), 1);
            assert_eq!(tc_master_v21(raw.as_ptr(), null(), raw.len() * 12, w, h,
                settings.as_ptr(), 0., 0., mask.as_ptr(), mask.len(), w, h, 1, null(), 0, 0,
                original.as_mut_ptr(), original.len() * 6, track.as_ptr(), 1), 1);
        }
        assert_eq!(preview(&track), (1, old.clone()));
        assert_eq!(master(&track), (1, original.clone()));
        track[72] = 0.17;
        track[73] = -0.12;
        track[76] = 0.87;
        track[77] = 0.92;
        let (proxy_ok, proxy) = preview(&track);
        let (raw_ok, raw) = master(&track);
        assert_eq!((proxy_ok, raw_ok), (1, 1));
        assert_ne!(proxy, old);
        assert_eq!(preview(&track), (1, proxy.clone()));
        for (i, (p, r)) in proxy.iter().zip(raw).enumerate() {
            if mask[i] == 0 {
                assert_eq!(*p, pixels[i]);
                assert_eq!(r, original[i]);
            }
            for channel in 0..3 {
                assert!((r[2 - channel] as f32 / 257. - p[channel] as f32).abs() < 1.1);
            }
        }
        let mut bad = track;
        bad[77] = -0.1;
        assert_eq!(preview(&bad), (0, pixels));
    }

    #[test]
    fn proxy_averages_linear_light_and_keeps_partial_edges(){
        let rgba=[[65535u16,0,0,0],[0;4],[0,0,65535,0]];
        let mut out=[[0u8;4];2];
        unsafe{
            assert_eq!(tc_reduce_tiff_v11(rgba.as_ptr(),24,3,1,out.as_mut_ptr(),8,2,1),1);
            assert_eq!(out,[[0,0,188,255],[255,0,0,255]]);
            assert_eq!(tc_reduce_tiff_v11(rgba.as_ptr(),23,3,1,out.as_mut_ptr(),8,2,1),0);
            // Reference TIFF comparisons use a 2048-wide input. Normal
            // timelapse proxies still request 1280 with identical sampling.
            let pixels=vec![[0u16,0,65535,65535];2049];
            let mut larger=vec![[0u8;4];2049];
            assert_eq!(tc_reduce_tiff_v11(pixels.as_ptr(),8*2049,2049,1,larger.as_mut_ptr(),4*2048,2048,1),1);
            assert_eq!(larger[2047],[255,0,0,255]);
            let alpha=[[65535u16;4],[0,0,0,65534],[65535;4],[65535;4]];
            assert_eq!(tc_reduce_reference_v61(alpha.as_ptr(),32,4,1,larger.as_mut_ptr(),8,2,1),1);
            assert_eq!(larger[0],[0;4]);
            assert_eq!(larger[1],[255;4]);
            assert_eq!(tc_reduce_tiff_v11(pixels.as_ptr(),8*2049,2049,1,larger.as_mut_ptr(),4*2049,2049,1),0);
        }
    }
    #[test]
    fn rgb16_neutral_preserves_every_code(){
        for i in 0..=65535u16{assert_eq!(encode16(decode16(i)),i);}
    }
    #[test]
    fn projected_mask_preserves_hard_edges_and_soft_centres(){
        let m=[0,255,255,0];
        for y in 0..6{for x in 0..6{
            let a=axis(x,2,6);let b=axis(y,2,6);
            assert_eq!(sample(&m,2,a,b,false),m[(y/3)*2+x/3] as f32/255.);
            if x%3==1&&y%3==1{assert_eq!(sample(&m,2,a,b,true),sample(&m,2,a,b,false));}
        }}
    }
    #[test]
    fn odd_sensor_extents_keep_the_last_partial_block(){
        for n in [8280usize,5512]{
            let scaled=n.div_ceil(7);
            for x in 0..n{
                let (l,r,t)=axis(x,scaled,scaled*7);
                assert_eq!(if t<0.5{l}else{r},x/7);
            }
        }
    }
    #[test]
    fn raw_headroom_color_order_and_compensation(){
        let raw=[[1.5f32,0.5,0.25];2];
        let mut out=[[0u16;3];2];
        let mut grades=[Grade{width:1.,..Default::default()};5];
        grades[1].ev=-0.75;
        let mask=[255,0];
        unsafe{assert_eq!(tc_master_v11(raw.as_ptr(),std::ptr::null(),24,2,1,grades.as_ptr(),-0.25,
            mask.as_ptr(),2,2,1,0,std::ptr::null(),0,0,out.as_mut_ptr(),12),1);}
        assert_eq!(out[0],[encode16(0.75),encode16(0.25),encode16(0.125)]);
        assert_eq!(out[1][0],65535);
    }

    #[test]
    fn independent_recalculation_matches_proxy_on_fixed_and_soft_masks() {
        let (w,h)=(3,4);
        let ridge=[1,2,3];
        let edge=[1.,2.,3.];
        let matte=[255,255,255,128,255,255,0,128,255,0,0,0];
        let source=[[33u8,27,21,255];12];
        let rgba=source.map(|[b,g,r,a]|[r,g,b,a].map(|v|u16::from(v)*257));
        let raw=source.map(|[b,g,r,_]|[r,g,b].map(|v|linear_table()[v as usize]));
        let mut settings=[Grade{width:1.,center:0.5,..Default::default()};5];
        settings[0].ev=3.;
        settings[1].ev=0.15;
        settings[2].ev=0.25;
        settings[3].ev=-0.35;
        settings[4].ev=0.2;
        let track=settings.map(|v|Setting{ev:v.ev,center:v.center,width:v.width});

        for landscape in [false,true] {
            let (mask,len,ridge_ptr,cols)=if landscape {
                (matte.as_ptr(),matte.len(),std::ptr::null(),0)
            } else {
                (std::ptr::null(),0,ridge.as_ptr(),w)
            };
            let recalculate=|sky,ground|{
                let mut out=[[0u16;3];12];
                let (raw_ptr,rgba_ptr,bytes)=if landscape {
                    (raw.as_ptr(),std::ptr::null(),w*h*12)
                } else {
                    (std::ptr::null(),rgba.as_ptr(),w*h*8)
                };
                let result=unsafe{tc_master_v18(raw_ptr,rgba_ptr,bytes,w,h,settings.as_ptr(),
                    sky,ground,mask,len,w,h,1,ridge_ptr,cols,2,out.as_mut_ptr(),w*h*6)};
                (result,out)
            };
            let (ok,out)=recalculate(0.5,-0.5);
            assert_eq!(ok,1);
            let (ok,neutral)=recalculate(0.,0.);
            assert_eq!(ok,1);
            assert!(out[0][0]>neutral[0][0]);
            assert!(out[11][0]<neutral[11][0]);
            assert_eq!(recalculate(0.5,0.).1[11],neutral[11]);
            assert_eq!(recalculate(0.,-0.5).1[0],neutral[0]);
            assert_eq!(recalculate(f32::NAN,0.),(0,[[0;3];12]));
            assert_eq!(recalculate(0.,-0.51),(0,[[0;3];12]));

            let mut proxy=source;
            let result=unsafe {
                if landscape {
                    super::super::tc_landgrade_v18(proxy.as_mut_ptr(),w*h*4,w,h,
                        mask,len,settings.as_ptr(),0,0.5,-0.5)
                } else {
                    crate::tc_timeline_v18(proxy.as_mut_ptr(),w*h*4,w,h,
                        edge.as_ptr(),2.,track.as_ptr(),0,0.5,-0.5)
                }
            };
            assert_eq!(result,1);
            for (preview,full) in proxy.iter().zip(out) {
                for (proxy_channel,full_channel) in preview.iter().take(3).zip(full.into_iter().rev()) {
                    let full_8bit=(f32::from(full_channel)/257.).round() as u8;
                    assert!(proxy_channel.abs_diff(full_8bit)<=1);
                }
            }
        }
        let mut legacy=[[0u16;3];12];
        let mut current=legacy;
        unsafe {
            assert_eq!(tc_master_v11(raw.as_ptr(),std::ptr::null(),w*h*12,w,h,settings.as_ptr(),
                0.25,matte.as_ptr(),matte.len(),w,h,1,std::ptr::null(),0,0,
                legacy.as_mut_ptr(),w*h*6),1);
            assert_eq!(tc_master_v18(raw.as_ptr(),std::ptr::null(),w*h*12,w,h,settings.as_ptr(),
                0.25,0.25,matte.as_ptr(),matte.len(),w,h,1,std::ptr::null(),0,0,
                current.as_mut_ptr(),w*h*6),1);
        }
        assert_eq!(legacy,current);
    }

    #[test]
    fn v20_preserves_legacy_master_and_mixes_adjustments_in_linear_light() {
        use std::ptr::null;
        let settings = [Grade { ev: 0., center: 0.5, width: 1., warmth: 0., saturation: 0. }; 5];
        let input = [[0.15, 0.08, 0.03]; 3];
        let mask = [0, 128, 255];
        let tracked = |tracks: &[[f32; 56]], len: usize, sky_ev: f32, ground_ev: f32| {
            let mut output = [[0; 3]; 3];
            let ok = unsafe {
                tc_master_v20(input.as_ptr(), null(), 36, 3, 1, settings.as_ptr(), sky_ev, ground_ev,
                    mask.as_ptr(), len, 3, 1, 1, null(), 0, 0, output.as_mut_ptr(), 18,
                    tracks.as_ptr().cast(), tracks.len())
            };
            assert_eq!(ok, 1);
            output
        };
        let neutral = super::super::tests::advanced_record(1., 0.);
        let mut baseline = [[0; 3]; 3];
        unsafe {
            assert_eq!(tc_master_v18(input.as_ptr(), null(), 36, 3, 1, settings.as_ptr(), 0.12, -0.09,
                mask.as_ptr(), 3, 3, 1, 1, null(), 0, 0, baseline.as_mut_ptr(), 18), 1);
        }
        assert_eq!(tracked(&[neutral], 3, 0.12, -0.09), baseline);
        let mut track = neutral;
        track[9] = 1.;
        let edited = tracked(&[track], 3, 0., 0.);
        assert_eq!(edited[0], input[0].map(encode16));
        assert_eq!(edited[1], input[0].map(|c| encode16(c + (128. / 255.) * c)));
        assert_eq!(edited[2], input[0].map(|c| encode16(c * 2.)));
        assert_eq!(tracked(&[track], 0, 0., 0.), [input[0].map(encode16); 3]);
    }
}

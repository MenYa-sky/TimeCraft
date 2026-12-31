//! Grading a display proxy is independent of the RAW engine. Decode sRGB
//! before applying exposure, then round once. Alpha is never touched.
use std::sync::OnceLock;
mod light;
mod skyline;
mod edge25;
mod edge27;
mod landgrade;
mod deflicker;
mod video;

/// # Safety
/// The viewer pins one BGRA image and a separate four-float result.
#[no_mangle]
pub unsafe extern "C" fn tc_meter_v9(pixels:*const [u8;4],size:usize,w:usize,h:usize,out:*mut f32)->i32{
    if pixels.is_null()||out.is_null()||w==0||h==0||w>16384||h>16384||size!=w*h*4{return 0}
    let pixels=std::slice::from_raw_parts(pixels,w*h);
    let lut=linear_table();
    let values=light::meter(w,h,|i|{
        let [b,g,r,_]=pixels[i];
        0.2126*lut[r as usize]+0.7152*lut[g as usize]+0.0722*lut[b as usize]
    });
    std::ptr::copy_nonoverlapping(values.as_ptr(),out,4);
    1
}

#[repr(C)]
#[derive(Clone,Copy)]
pub struct Setting { ev:f32, center:f32, width:f32 }

fn ramp(s:Setting,y:f32,sky:bool)->f32{
    let t=((y-s.center)/s.width+0.5).clamp(0.,1.);
    if sky {1.-t} else {t}
}
fn decode(v:u8)->f32{
    let x=v as f32/255.;
    if x<=0.04045{x/12.92}else{((x+0.055)/1.055).powf(2.4)}
}
fn encoded(x:f32)->f32{
    let y=if x<=0.0031308{12.92*x}else{1.055*x.powf(1./2.4)-0.055};
    255.*y
}
#[cfg(test)]
fn encode(x:f32)->u8{encoded(x).round() as u8}

fn linear_table()->&'static [f32;256]{
    static TABLE:OnceLock<[f32;256]>=OnceLock::new();
    TABLE.get_or_init(||std::array::from_fn(|n|decode(n as u8)))
}

// A sub-code-value gain would disappear on rounding. Distribute it
// spatially with a fixed threshold per pixel shared by all channels.
// The pattern must not change with frame number or playback order.
fn threshold(x:usize,y:usize)->f32{
    let mut v=((y<<16)|x) as u32;
    v=(v^(v>>16)).wrapping_mul(0x7feb352d);
    v=(v^(v>>15)).wrapping_mul(0x846ca68b);
    (v>>8) as f32*(1./16777216.)
}
// At dark sky/terrain levels, rounding to a whole 16-bit linear code
// before dithering can erase a sub-percent exposure correction.
fn encode_gain(table:&[f32],linear:f32,interpolate:bool)->f32{
    let v=(linear*65535.).clamp(0.,65535.);
    if !interpolate{return table[v.round() as usize]}
    let i=(v as usize).min(65534);
    table[i]+(v-i as f32)*(table[i+1]-table[i])
}

// Bring only the difference in automatic compensation back to a shared
// value at the ridge. Never brighten a protected or disabled side.
fn feather_ev(c:[f32;2],side:usize,weight:f32)->f32{
    if weight>=1.||c[0]==c[1]{return c[side]}
    let common=if c[0]*c[1]<=0.{0.}else if c[0].abs()<c[1].abs(){c[0]}else{c[1]};
    common+(c[side]-common)*weight
}

fn encode_table() -> &'static [f32] {
    static ENCODE: OnceLock<Vec<f32>> = OnceLock::new();
    ENCODE.get_or_init(|| (0..=65535).map(|n| encoded(n as f32 / 65535.)).collect())
}

fn render(pixels:&mut [[u8;4]],line:&[f32],feather:f32,settings:&[Setting],overlay:i32,correction:[f32;2]){
    let input=linear_table();
    let output=encode_table();
    let height=pixels.len()/line.len();
    let global=correction.map(|v|settings[0].ev+v);
    for (y,row) in pixels.chunks_exact_mut(line.len()).enumerate(){
        let pos=(y as f32+0.5)/height as f32;
        let gradient=[ramp(settings[2],pos,true),ramp(settings[4],pos,false)];
        let ev=[settings[1].ev+gradient[0]*settings[2].ev,settings[3].ev+gradient[1]*settings[4].ev];
        let gains:[f32;2]=std::array::from_fn(|i|(global[i]+ev[i]).exp2());
        for (x,(p,&edge)) in row.iter_mut().zip(line).enumerate(){
            let distance=edge-(y as f32+0.5);
            let layer=usize::from(distance<=0.);
            // Parent EV covers its full region. Feather only the extra
            // local correction, so equal base grades leave no dark seam.
            let t=if feather>0.{(distance.abs()/feather).min(1.)}else{1.};
            let weight=t*t*(3.-2.*t);
            let base=settings[1+2*layer].ev;
            let gain=if weight==1.{gains[layer]}else{
                (settings[0].ev+feather_ev(correction,layer,weight)+base+weight*(ev[layer]-base)).exp2()
            };
            if gain!=1.{
                let offset=if correction[layer]!=0.{threshold(x,y)}else{0.5};
                for c in &mut p[..3]{
                    let fine=correction[layer]!=0.&&correction[0]!=correction[1];
                    *c=(encode_gain(output,input[*c as usize]*gain,fine)+offset) as u8;
                }
            }
            if overlay>0 && (overlay-1)/2==layer as i32{
                let alpha=0.46*if overlay%2==0{weight*gradient[layer]}else{1.};
                let tint=if layer==0{[85.,171.,255.]}else{[187.,203.,62.]};
                for i in 0..3{p[i]=(p[i] as f32*(1.-alpha)+tint[i]*alpha).round() as u8;}
            }
        }
    }
}

/// # Safety
/// The synchronous WinUI caller pins a writable BGRA buffer, one mask
/// height per column, and five immutable settings in distinct arrays.
#[no_mangle]
pub unsafe extern "C" fn tc_timeline_v9(pixels:*mut [u8;4],size:usize,w:usize,h:usize,
    edge:*const f32,feather:f32,settings:*const Setting,overlay:i32,compensation:f32)->i32{
    tc_timeline_v18(pixels,size,w,h,edge,feather,settings,overlay,compensation,compensation)
}

/// # Safety
/// Same pinned buffers as `tc_timeline_v9`.
#[no_mangle]
pub unsafe extern "C" fn tc_timeline_v18(pixels:*mut [u8;4],size:usize,w:usize,h:usize,
    edge:*const f32,feather:f32,settings:*const Setting,overlay:i32,sky_ev:f32,ground_ev:f32)->i32{
    let correction=[sky_ev,ground_ev];
    if pixels.is_null()||edge.is_null()||settings.is_null()||w==0||h==0||
        w>16384||h>16384||size!=w*h*4||!feather.is_finite()||feather<0.||!(0..=4).contains(&overlay){return 0}
    let line=std::slice::from_raw_parts(edge,w);
    let track=std::slice::from_raw_parts(settings,5);
    if line.iter().any(|v|!(0.0..=h as f32).contains(v))||
        track.iter().any(|v|!(-3.0..=3.0).contains(&v.ev)||!(0.0..=1.0).contains(&v.center)||!(0.01..=2.0).contains(&v.width)){return 0}
    if correction.iter().any(|v|!(-0.5..=0.5).contains(v)){return 0}
    render(std::slice::from_raw_parts_mut(pixels,w*h),line,feather,track,overlay,correction);
    1
}

#[cfg(test)]
mod tests{
    use super::*;
    const BASE:Setting=Setting{ev:0.,center:0.5,width:1.};
    #[test]
    fn fractional_correction_survives_quantization_without_temporal_noise(){
        let correction=0.005f32;
        let apply=||{
            let mut p=vec![[75,75,75,255];256*256];
            render(&mut p,&[0.;256],0.,&[BASE;5],0,[correction;2]);
            p
        };
        let p=apply();
        assert_eq!(p,apply());
        let mean=p.iter().map(|c|c[0] as usize).sum::<usize>() as f32/p.len() as f32;
        assert!((mean-encoded(decode(75)*correction.exp2())).abs()<0.01);
    }
    #[test]
    fn neutral_and_global(){
        let mut pixels:Vec<_>=(0..=255).map(|n|[n,n,n,255]).collect();
        let original=pixels.clone();
        let mut s=[BASE;5];
        render(&mut pixels,&[128.],3.,&s,0,[0.;2]);
        assert_eq!(pixels,original);
        s[0].ev=1.;
        render(&mut pixels,&[128.],3.,&s,0,[0.;2]);
        for i in 0..256{assert!(pixels[i][0].abs_diff(encode(2.*decode(i as u8)))<=1);}
    }
    #[test]
    fn equal_layer_exposure_matches_global_across_the_ridge(){
        let mut global=[BASE;5];global[0].ev=1.;
        let mut both=[BASE;5];both[1].ev=1.;both[3].ev=1.;
        let mut a=[[80,60,40,255];48];
        let mut b=a;
        render(&mut a,&[2.,4.,6.],4.,&global,0,[0.;2]);
        render(&mut b,&[2.,4.,6.],4.,&both,0,[0.;2]);
        assert_eq!(a,b);
    }
    #[test]
    fn gradients_and_feather_stay_inside_parent(){
        for k in 1..=4{
            let mut s=[BASE;5];s[k].ev=2.;s[k].width=2.;
            for f in [0.,2.]{
                let mut pixels=[[64,55,33,255];24];
                render(&mut pixels,&[2.,4.,6.],f,&s,0,[0.;2]);
                for (i,p) in pixels.iter().enumerate(){
                    let sky=i/3<[2,4,6][i%3];
                    assert_eq!(p[0]>64,sky==(k<=2));
                    assert_eq!(p[3],255);
                }
            }
        }
    }

    #[test]
    fn ridge_tapers_the_difference_without_touching_a_protected_side(){
        for c in [[0.3,0.],[-0.4,0.],[0.3,-0.2],[0.3,0.1],[-0.3,-0.1]]{
            assert_eq!(feather_ev(c,0,0.),feather_ev(c,1,0.));
            assert_eq!(feather_ev(c,0,1.),c[0]);
            assert!(feather_ev(c,0,0.2).abs()<c[0].abs());
            if c[1]==0.{assert_eq!(feather_ev(c,1,0.5),0.);}
        }
        assert_eq!(feather_ev([0.2,0.2],0,0.2),0.2);
    }
    #[test]
    fn fixed_ridge_correction_and_dither_respect_each_side() {
        let (w,h)=(32,16);
        let line:[f32;32]=std::array::from_fn(|x| 5.+(x%6) as f32);
        let mut settings=[BASE;5];
        settings[0].ev=0.23;
        settings[2].ev=0.15;
        settings[4].ev=-0.12;
        let original=vec![[75,88,99,170];w*h];
        let apply=|sky,ground|{
            let mut pixels=original.clone();
            let result=unsafe{tc_timeline_v18(pixels.as_mut_ptr(),w*h*4,w,h,line.as_ptr(),
                4.,settings.as_ptr(),0,sky,ground)};
            (result,pixels)
        };
        let (ok,neutral)=apply(0.,0.);
        assert_eq!(ok,1);
        for layer in 0..2 {
            let mut correction=[0.;2];
            correction[layer]=0.005;
            let (ok,pixels)=apply(correction[0],correction[1]);
            assert_eq!(ok,1);
            assert_eq!((ok,pixels.clone()),apply(correction[0],correction[1]));
            let mut changed=0;
            for (i,pixel) in pixels.iter().enumerate() {
                let side=usize::from(i/w >= line[i%w] as usize);
                if side==layer {
                    changed+=usize::from(*pixel!=neutral[i]);
                } else {
                    assert_eq!(*pixel,neutral[i]);
                }
                assert_eq!(pixel[3],170);
            }
            assert!(changed>0);
        }
        let mut legacy=original.clone();
        assert_eq!(unsafe{tc_timeline_v9(legacy.as_mut_ptr(),w*h*4,w,h,line.as_ptr(),
            4.,settings.as_ptr(),0,-0.25)},1);
        assert_eq!(apply(-0.25,-0.25),(1,legacy));
        assert_eq!(apply(f32::NAN,0.),(0,original.clone()));
        assert_eq!(apply(0.,0.51),(0,original));
    }
}

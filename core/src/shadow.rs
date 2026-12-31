//! A gentle lift between sensor black and the midtones. Apply it *after*
//! temporal integration, never to data used for registration or clipping
//! decisions. The same scene-linear multiplier acts on all three channels.
use std::{env,io};

pub(crate) fn amount() -> io::Result<f32> {
    match env::var("TC_RAW_SHADOWS") {
        Err(env::VarError::NotPresent)=>Ok(0.),
        Ok(v)=>v.parse::<u8>().ok().filter(|n|*n<=100)
            .map(|n|n as f32/100.).ok_or_else(||super::invalid("暗部强度应在 0–100 之间")),
        _=>Err(super::invalid("暗部强度无效")),
    }
}

#[inline]
fn smooth(x:f32)->f32 {
    let t=x.clamp(0.,1.);
    t*t*(3.-2.*t)
}

#[inline]
fn lift(rgb:[f32;3],amount:f32,space:u8)->[f32;3]{
    let [r,g,b]=rgb;
    let y=match space{
        1=>0.29736*r+0.62736*g+0.07528*b,
        2=>0.28804*r+0.71187*g+0.00009*b,
        _=>0.2126*r+0.7152*g+0.0722*b,
    };
    // Keep the deepest noise floor, bright coloured points, highlights and
    // unclamped channels intact. A smooth slope avoids a hard dark edge.
    let peak=r.max(g).max(b);
    if y<=0.00025 || y>=0.30 || peak>=0.7 || amount==0. {return rgb}
    let toe=smooth((y-0.00025)/0.006);
    let rolloff=(1.-smooth((y-0.018)/0.282))*(1.-smooth(peak/0.70));
    let gain=1.+amount*0.86*toe*rolloff;
    rgb.map(|v|v*gain)
}

pub(crate) fn linear(pixels:&mut [[f32;3]])->io::Result<()> {
    let amount=amount()?;
    if amount!=0.{super::stack::bands(pixels,|_,pixel|*pixel=lift(*pixel,amount,0));}
    Ok(())
}

struct Lut{decode:Vec<f32>,encode:Vec<u16>,space:u8}
impl Lut {
    fn new(space:u8)->Self {
        let decode=(0..=65535).map(|i|{
            let v=i as f32/65535.;
            match space {
                1=>v.powf(563./256.),
                2 if v<1./32.=>v/16.,
                2=>v.powf(1.8),
                _ if v<0.04045=>v/12.92,
                _=>((v+0.055)/1.055).powf(2.4),
            }
        }).collect::<Vec<f32>>();
        let mut code=0;
        let encode=(0..=262144).map(|i|{
            let v=i as f32/262144.;
            while code<65535&&v>(decode[code]+decode[code+1])*0.5{code+=1;}
            code as u16
        }).collect();
        Self{decode,encode,space}
    }
    fn map(&self,input:[u16;3],amount:f32)->[u16;3]{
        let channels=input.map(|v|self.decode[v as usize]);
        let result=lift(channels,amount,self.space);
        if result==channels{return input;}
        result.map(|v|self.encode[(v.clamp(0.,1.)*262144.).round() as usize])
    }
}

pub(crate) fn photo(view:&mut super::View,count:usize,precise:bool)->io::Result<()>{
    let strength=amount()?;
    if strength==0.{return Ok(())}
    let target=if precise{env::var("TC_PHOTO_ICC").ok().and_then(|s|s.parse().ok()).unwrap_or(0)}else{0};
    static TABLES:[std::sync::OnceLock<Lut>;3]=[const { std::sync::OnceLock::new() };3];
    let lut=TABLES.get(target as usize).ok_or_else(||super::invalid("输出配置无效"))?
        .get_or_init(||Lut::new(target));
    // Caller has checked Output::valid_for against this mapping's capacity.
    // One process owns the view exclusively until the TC3 reply.
    if precise {
        let pixels=unsafe{std::slice::from_raw_parts_mut(view.0.cast::<[u16;4]>(),count)};
        super::stack::bands(pixels,|_,p|{
            let [r,g,b,_]=*p;
            p[..3].copy_from_slice(&lut.map([r,g,b],strength));
        });
    }else{
        let pixels=unsafe{std::slice::from_raw_parts_mut(view.0.cast::<[u8;4]>(),count)};
        super::stack::bands(pixels,|_,p|{
            let [b,g,r,_]=*p;
            let [rr,gg,bb]=lut.map([r,g,b].map(|v|v as u16*257),strength)
                .map(|v|((v as u32+128)/257)as u8);
            *p=[bb,gg,rr,p[3]];
        });
    }
    Ok(())
}

#[cfg(test)]
mod tests{
    use super::*;
    #[test]
    fn keeps_black_stars_and_colour_without_reversing_tones(){
        for space in 0..=2{
            let mut previous=-1.;
            for i in 0..=65535{
                let v=i as f32/65535.;
                let next=lift([v;3],1.,space)[0];
                assert!(next>=previous&&next>=v);
                previous=next;
            }
            // A late brake on saturated blue can otherwise reverse its ramp.
            for ray in [[0.,0.,1.],[0.14,0.04,1.],[1.,0.,0.],[0.,1.,0.]]{
                let mut before=[-1.;3];
                for i in 0..=8192{
                    let v=i as f32/8192.;
                    let after=lift(ray.map(|c|v*c),1.,space);
                    for c in 0..3{ assert!(after[c]>=before[c]&&after[c]<=1.); }
                    before=after;
                }
            }
            for input in [[0.;3],[0.0002;3],[0.9,0.03,0.01],[-0.01,0.,0.],[2.,1.1,0.9]]{
                assert_eq!(lift(input,1.,space),input);
            }
            let color=lift([0.08,0.04,0.02],1.,space);
            assert!(color[0]>0.11 && color[0]==2.*color[1] && color[1]==2.*color[2]);
        }
    }
    #[test]
    fn encoded_shadow_detail_agrees_with_linear_curve(){
        for space in 0..=2{
            let lut=Lut::new(space);
            for value in (0..=65535).step_by(113){
                let code=[value,value/2,value/3];
                let target=lift(code.map(|c|lut.decode[c as usize]),0.72,space);
                let output=lut.map(code,0.72);
                for (v,c) in target.iter().zip(output){assert!((v-lut.decode[c as usize]).abs()<0.00003);}
            }
        }
    }
}

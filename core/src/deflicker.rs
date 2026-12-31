//! Local linear regression in stops. A ramp (including either endpoint)
//! should pass through unchanged. A persistent step splits the window,
//! whereas an isolated flash is downweighted on the second pass.
#[path="layerlight.rs"]
mod layerlight;

fn estimate(samples:&[f32],start:usize,i:usize,end:usize,radius:usize)->f64{
    let mut a=0.;
    let mut b=0.;
    for pass in 0..2{
        let (mut sw,mut sx,mut sy,mut xx,mut xy)=(0.,0.,0.,0.,0.);
        for j in start..end{
            let x=j as f64-i as f64;
            let y=samples[j] as f64;
            let mut w=1.-x.abs()/(radius+1) as f64;
            if pass>0{w*=0.06/(y-a-b*x).abs().max(0.06);}
            sw+=w;sx+=w*x;sy+=w*y;xx+=w*x*x;xy+=w*x*y;
        }
        let det=sw*xx-sx*sx;
        if det<=1e-12{return samples[i] as f64}
        a=(sy*xx-xy*sx)/det;
        b=(xy*sw-sy*sx)/det;
    }
    a
}

fn correct(levels:&[f32],radius:usize,strength:f32,out:&mut [f32]){
    let mut start=0;
    for end in 1..=levels.len(){
        if end<levels.len(){
            let delta=levels[end]-levels[end-1];
            if end<2||end+1==levels.len()||delta.abs()<0.4
                ||(levels[end-2]-levels[end-1]).abs()>0.12
                ||(levels[end]-levels[end+1]).abs()>0.12{continue}
        }
        for i in start..end{
            let target=estimate(levels,start.max(i.saturating_sub(radius)),i,end.min(i+radius+1),radius);
            out[i]=((target-levels[i] as f64).clamp(-0.5,0.5) as f32)*strength;
        }
        start=end;
    }
}

/// # Safety
/// The caller pins two disjoint arrays of count floats for this call.
#[no_mangle]
pub unsafe extern "C" fn tc_compensation_v9(levels:*const f32,count:usize,radius:usize,strength:f32,out:*mut f32)->i32{
    if levels.is_null()||out.is_null()||!(3..=100000).contains(&count)||!(2..=30).contains(&radius)
        ||!(0.0..=1.0).contains(&strength){return 0}
    let levels=std::slice::from_raw_parts(levels,count);
    if levels.iter().any(|x|!(-16.0..=2.0).contains(x)){return 0}
    correct(levels,radius,strength,std::slice::from_raw_parts_mut(out,count));
    1
}

#[cfg(test)]
mod tests{
    use super::*;
    #[test]
    fn preserves_ramps_and_sustained_steps(){
        let mut samples:Vec<_>=(0..81).map(|x|-8.+x as f32*0.06).collect();
        for i in 45..samples.len(){samples[i]+=1.;}
        let mut out=vec![0.;81];
        correct(&samples,12,1.,&mut out);
        assert!(out.iter().all(|x|x.abs()<1e-5));
    }
    #[test]
    fn flicker_is_removed_without_flattening_dawn(){
        let ramp:Vec<_>=(0..120).map(|i|-7.+i as f32*0.025).collect();
        let samples:Vec<_>=ramp.iter().enumerate().map(|(i,v)|v+if i%2==0{0.12}else{-0.12}).collect();
        let mut result=vec![0.;120];
        correct(&samples,8,1.,&mut result);
        let error=(0..120).map(|i|(samples[i]+result[i]-ramp[i]).abs()).sum::<f32>()/120.;
        assert!(error<0.012,"{error}");
        correct(&samples,8,0.,&mut result);
        assert!(result.iter().all(|&v|v==0.));
    }
    #[test]
    fn ignores_single_flash_and_limits_extreme_correction(){
        let mut values=[-3.;25];values[12]=1.;
        let mut result=[0.;25];
        correct(&values,7,1.,&mut result);
        assert_eq!(result[12],-0.5);
        assert!(result[11].abs()<0.1);
    }
}

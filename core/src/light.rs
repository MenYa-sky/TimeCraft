//! Reference exposure is measured before artistic grades. Use fixed spatial
//! support: rejecting changing sets of dark pixels can itself create flicker.
pub fn meter(w:usize,h:usize,luma:impl Fn(usize)->f32)->[f32;4]{
    let mut samples:[Vec<f32>;4]=std::array::from_fn(|_|Vec::new());
    // Equal-area cells limit the influence of headlights and bright clouds.
    for j in 0..12{for i in 0..16{
        let mut sum=0f64;
        // Area averages avoid aliasing with periodic textures. On very
        // small images a narrow cell can share one pixel with its neighbour.
        let x0=i*w/16;
        let x1=((i+1)*w/16).max(x0+1);
        let y0=j*h/12;
        let y1=((j+1)*h/12).max(y0+1);
        for y in y0..y1{for x in x0..x1{
            sum+=luma(y*w+x).clamp(1./65536.,4.) as f64;
        }}
        let ev=(sum/((x1-x0)*(y1-y0)) as f64).log2() as f32;
        samples[0].push(ev);
        if (4..12).contains(&i)&&(3..9).contains(&j){samples[1].push(ev);}
        samples[if j<6{2}else{3}].push(ev);
    }}
    samples.map(|mut v|{
        v.sort_unstable_by(f32::total_cmp);
        let trim=v.len()/8;
        let center=&v[trim..v.len()-trim];
        (center.iter().map(|&x|x as f64).sum::<f64>()/center.len() as f64) as f32
    })
}

#[cfg(test)]
mod tests{
    use super::*;
    #[test]
    fn moving_repeating_texture_is_stable(){
        let stripes=|phase|meter(1280,192,|i|if (i+phase)%10<5{0.5}else{0.125});
        assert_eq!(stripes(0),stripes(1));
    }
    #[test]
    fn exposure_ratios_and_reference_zones(){
        let ev=meter(256,192,|i|if i<256*96{0.5}else{0.125});
        assert_eq!(ev,[-2.,-2.,-1.,-3.]);
        assert_eq!(meter(256,192,|i|if i<256{1.}else{0.25})[0],-2.);
        assert_eq!(meter(1,1,|_|0.),[-16.;4]);
    }
}

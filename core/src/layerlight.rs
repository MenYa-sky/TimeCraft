//! Measurements in fixed *mask* cells, never in the graded image. A narrow
//! transient is sought in the difference image, not in the exposure average.
use super::super::linear_table;
const COLS:usize=24;
const ROWS:usize=16;
const CELLS:usize=COLS*ROWS;

// Keep the two polarities separate. A line entering/leaving a sliding
// stack can appear on opposite sides of the frame being inspected.
fn streak(diff:&[i16],w:usize,h:usize,sign:i16)->bool {
    const R:i32=17;
    let margin=R as usize+4;
    if w<2*margin+1||h<2*margin+1{return false}
    let mut tested=0;
    for y in margin..h-margin{for x in margin..w-margin{
        let center=y*w+x;
        if diff[center]*sign<7{continue}
        // Avoid treating isolated stars and 8/16 px JPEG block edges as
        // streaks. Use a longer baseline for faint lines. Bright trails may
        // be shorter, but still need support on both sides of the seed.
        tested+=1;
        if tested>20000{return false}
        for vertical in [false,true]{
            let (along,step)=if vertical{(w,1)}else{(1,w)};
            if diff[center]*sign<diff[center-step]*sign||diff[center]*sign<diff[center+step]*sign{continue}
            for slope in -10..=10{
                let contrast=|j:i32|{
                    let k=(j*slope+5).div_euclid(10);
                    let i=(center as i32+along as i32*j+step as i32*k) as usize;
                    let peak=(diff[i]*sign).max(diff[i-step]*sign).max(diff[i+step]*sign);
                    let background=(diff[i-3*step]*sign).max(diff[i+3*step]*sign);
                    peak.min(peak-background+1)
                };
                if contrast(-6)<4||contrast(6)<4{continue}
                let mut faint=0;
                let mut bright=0;
                for j in 1..=R{
                    for side in [-j,j]{
                        let value=contrast(side);
                        if value>=4{faint+=1;}
                        if value>=7{bright+=1;}
                    }
                    if j==10&&bright>=16{return true}
                    if faint>=26{return true}
                    if j>=10&&faint+2*(R-j)<26{break}
                }
            }
        }
    }}
    false
}

fn measure(p:&[[u8;4]],old:Option<&[[u8;4]]>,mask:&[u8],w:usize,h:usize,out:&mut [f32]){
    let lut=linear_table();
    let mut diff=vec![0_i16;w*h];
    let code=|v:[u8;4]|(v[0] as i16+2*v[1] as i16+v[2] as i16)/4;
    for row in 0..ROWS{for col in 0..COLS{
        let x0=col*w/COLS;let x1=(col+1)*w/COLS;
        let y0=row*h/ROWS;let y1=(row+1)*h/ROWS;
        let mut sum=[0f64;2];let mut count=[0usize;2];
        for y in y0..y1{for i in y*w+x0..y*w+x1{
            let side=match mask[i]{255=>0,0=>1,_=>continue};
            let [b,g,r,_]=p[i];
            let v=0.2126*lut[r as usize]+0.7152*lut[g as usize]+0.0722*lut[b as usize];
            sum[side]+=v.max(1./65536.) as f64;
            count[side]+=1;
            if side==0{if let Some(prev)=old{diff[i]=code(p[i])-code(prev[i]);}}
        }}
        for side in 0..2{
            // A tiny sliver at the skyline must not have the same vote as a full cell.
            out[side*CELLS+row*COLS+col]=if count[side]>0&&count[side]*3>=(y1-y0)*(x1-x0){
                (sum[side]/count[side] as f64).log2() as f32
            }else{-20.};
        }
    }}
    for (i,sign) in [1,-1].into_iter().enumerate(){
        out[2*CELLS+i]=if old.is_some()&&streak(&diff,w,h,sign){1.}else{0.};
    }
}

/// # Safety
/// The caller pins one BGRA frame, optionally its predecessor of the same
/// dimensions, the byte matte and a distinct 770-float output buffer.
#[no_mangle]
pub unsafe extern "C" fn tc_meter_layers_v18(p:*const [u8;4],bytes:usize,prev:*const [u8;4],prev_bytes:usize,
    w:usize,h:usize,mask:*const u8,len:usize,out:*mut f32,n:usize)->i32{
    if !(1..=1280).contains(&w)||!(1..=1280).contains(&h)||bytes!=4*w*h||len!=w*h||n!=2*CELLS+2||
        p.is_null()||mask.is_null()||out.is_null()||prev_bytes!=if prev.is_null(){0}else{bytes}{return 0}
    let old=if prev.is_null(){None}else{Some(std::slice::from_raw_parts(prev,len))};
    measure(std::slice::from_raw_parts(p,len),old,std::slice::from_raw_parts(mask,len),w,h,std::slice::from_raw_parts_mut(out,n));
    1
}

#[cfg(test)]
mod tests{
    use super::*;
    #[test]
    fn diagonal_streak_and_dark_land_use_the_same_irregular_mask(){
        let w=240;let h=160;
        let mask:Vec<u8>=(0..w*h).map(|i|if i/w<90+i%w/6{255}else{0}).collect();
        let a:Vec<_>=mask.iter().map(|m|[if *m>0{64}else{8};4]).collect();
        let mut b=a.clone();
        let mut out=[0.;2*CELLS+2];
        for i in 0..55{b[(35+i/2)*w+30+i]=[200;4];}
        measure(&b,Some(&a),&mask,w,h,&mut out);
        assert_eq!(&out[2*CELLS..],&[1.,0.]);
        assert!(out[10*COLS+19]>-5.&&out[CELLS+10*COLS+19]==-20.);
        assert!(out[10*COLS]==-20.&&out[CELLS+10*COLS]< -8.);
        measure(&a,Some(&b),&mask,w,h,&mut out);
        assert_eq!(&out[2*CELLS..],&[0.,1.]);
        for i in 0..55{b[(35+i/2)*w+30+i]=a[(35+i/2)*w+30+i];b[145*w+i]=[200;4];}
        b[50*w+50]=[255;4];
        measure(&b,Some(&a),&mask,w,h,&mut out);
        assert_eq!(&out[2*CELLS..],&[0.,0.]);
    }
}

//! RGB16 input and output are in the selected ICC, while all grade paths
//! operate on the same unbounded linear BGR coordinates as the sRGB master.
//! Both profiles use ICC D50 colorants, so no extra D65 adaptation is needed.
use super::*;

type Matrix = [[f64; 3]; 3];
fn rows(cols: &[f64]) -> Matrix {
    std::array::from_fn(|r| std::array::from_fn(|c| cols[3*c+r]))
}
fn inverse(m: Matrix) -> Option<Matrix> {
    let [[a,b,c],[d,e,f],[g,h,i]]=m;
    let adj=[[e*i-h*f,c*h-b*i,b*f-e*c],
             [f*g-d*i,a*i-c*g,c*d-a*f],
             [d*h-e*g,b*g-a*h,a*e-b*d]];
    let det=a*adj[0][0]+b*adj[1][0]+c*adj[2][0];
    if !(0.001..=4.).contains(&det) { return None; }
    Some(adj.map(|v|v.map(|n|n/det)))
}
fn product(a:Matrix,b:Matrix)->[[f32;3];3] {
    a.map(|v|std::array::from_fn(|c| (v[0]*b[0][c]+v[1]*b[1][c]+v[2]*b[2][c]) as f32))
}
fn apply(m:&[[f32;3];3],v:[f32;3])->[f32;3] {
    m.map(|r|r[0]*v[0]+r[1]*v[1]+r[2]*v[2])
}

pub(super) struct Wide {
    input:[[f32;3];3],
    output:[[f32;3];3],
    adobe:bool,
    decode:Vec<f32>,
}
impl Wide {
    fn new(space:i32,xy:&[f64])->Option<Self>{
        if !matches!(space,1|2)||xy.len()!=18||xy.iter().any(|v|!(-1.0..=2.0).contains(v)){return None}
        let srgb=rows(xy);
        let target=rows(&xy[9..]);
        let input=product(inverse(srgb)?,target);
        let output=product(inverse(target)?,srgb);
        let adobe=space==1;
        let decode=(0..=65535).map(|v|{
            let x=v as f32/65535.;
            if adobe{x.powf(563./256.)}else if x<1./32.{x/16.}else{x.powf(1.8)}
        }).collect();
        Some(Self{input,output,adobe,decode})
    }
    pub(super) fn source(&self, p:[u16;4])->[f32;3]{
        let [r,g,b]=apply(&self.input,[p[0],p[1],p[2]].map(|v|self.decode[v as usize]));
        [b,g,r]
    }
    pub(super) fn finish(&self,[b,g,r]:[f32;3])->[u16;3]{
        apply(&self.output,[r,g,b]).map(|v|{
            let x=v.clamp(0.,1.);
            let y=if self.adobe{x.powf(256./563.)}else if x<1./512.{16.*x}else{x.powf(1./1.8)};
            (y*65535.).round() as u16
        })
    }
}

/// # Safety
/// Buffers must be readable for their stated lengths and disjoint from out.
/// rgba is 16-bit. out is RGB16, or aligned extended RGB float when
/// projection is 1. The guide remains
/// the neutral sRGB plate, never the wide export pixels. xy holds two sets of
/// nine colorants in rXYZ, gXYZ, bXYZ order (sRGB, then the target ICC).
#[no_mangle]
pub unsafe extern "C" fn tc_master_v63(
    rgba:*const [u16;4],input_bytes:usize,w:usize,h:usize,
    mask:*const u8,len:usize,mw:usize,mh:usize,soft:i32,
    out:*mut [u16;3],out_bytes:usize,data:*const f32,count:usize,
    ops:*const f32,ops_len:usize,guide:*const u8,guide_len:usize,
    space:i32,xy:*const f64,entries:usize,projection:i32,
)->i32{
    if !valid_master_extent(w,h)||xy.is_null()||entries!=18||
        !disjoint_guide(guide,guide_len,out.cast(),out_bytes){return 0}
    let Some(wide)=Wide::new(space,std::slice::from_raw_parts(xy,entries)) else{return 0};
    let Some(tracks)=Tracks::decode_photo_mask(data,count,w,h,(ops,ops_len),Some((guide,guide_len))) else{return 0};
    let neutral=[Grade{center:0.5,width:1.,..Grade::default()};5];
    match projection {
        // Use the same continuous sRGB code coordinates as the existing
        // Catmull-Rom lens projection, but keep negative and superwhite
        // values intact until all channel offsets and shading are applied.
        1 if (out as usize).is_multiple_of(std::mem::align_of::<f32>()) =>
            render_rgb(std::ptr::null(),rgba,input_bytes,w,h,neutral.as_ptr(),[0.,0.],
                mask,len,mw,mh,soft,std::ptr::null(),0,0,out.cast::<[f32;3]>(),out_bytes,
                Some(&tracks),MasterMatte::Photo,Some(&wide),|[b,g,r],_,_,_|[r,g,b].map(|v| {
                    if v.abs()<=0.0031308 {v*12.92}
                    else {(1.055*v.abs().powf(1./2.4)-0.055).copysign(v)}
                })),
        0=>render_rgb(std::ptr::null(),rgba,input_bytes,w,h,neutral.as_ptr(),[0.,0.],
            mask,len,mw,mh,soft,std::ptr::null(),0,0,out,out_bytes,Some(&tracks),MasterMatte::Photo,Some(&wide),
            |rgb,src,i,rgba| if rgb==src {
                let [r,g,b,_]=rgba[i];[r,g,b]
            } else {wide.finish(rgb)}),
        _=>0,
    }
}

#[cfg(test)] mod tests{
    use super::*;
    const D50:[f64;18]=[
        0.43607,0.22249,0.01392,0.38515,0.71687,0.09708,0.14307,0.06061,0.71410,
        0.79767,0.28804,0.,0.13519,0.71187,0.,0.03134,0.00009,0.82521,
    ];
    #[test]
    fn romm_green_headroom_and_proportional_exposure(){
        let transform=Wide::new(2,&D50).unwrap();
        let linear=transform.source([0,65535,0,65535]);
        assert!(linear[1]>1.1&&linear[2]< -0.1&&linear[0]<0.);
        let out=transform.finish(linear.map(|x|x*0.5));
        assert!((out[1] as i32-44590).abs()<5&&out[0]<=1&&out[2]<=1);
    }
    #[test]
    fn all_gray_codes_round_trip_and_invalid_matrices_fail(){
        for space in [1,2]{
            let transform=Wide::new(space,&D50).unwrap();
            for i in 0..=65535u16{
                assert_eq!(transform.finish(transform.source([i;4])),[i;3]);
            }
        }
        assert!(Wide::new(0,&D50).is_none()&&Wide::new(2,&[0.;18]).is_none()&&Wide::new(2,&[f64::NAN;18]).is_none());
    }
}

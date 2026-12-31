//! All coordinates are pixel centres in the oriented, full resolution reference.
use super::stack::{bands, Image, Rgb};
use super::{io,invalid};
use std::collections::HashMap;

pub fn luma(p:Rgb)->f32 {p[0]*0.2126+p[1]*0.7152+p[2]*0.0722}

pub struct Small { w:usize,h:usize,s:usize,p:Vec<f32> }
impl Small {
    pub fn from(im:&Image, scale:usize)->Self{
        let (w,h)=(im.w/scale,im.h/scale);
        let mut p=vec![0.;w*h];
        if w != 0 && h != 0 {
            let sample_row = |y: usize, p: &mut [f32]| {
                for row in y*scale..(y+1)*scale {
                    for (value, tile) in p.iter_mut().zip(im.row(row).chunks_exact(scale)) {
                        *value += tile.iter().copied().map(luma).sum::<f32>() / (scale*scale) as f32;
                    }
                }
            };
            if w*h >= 262_144 {
                let mut rows: Vec<_> = p.chunks_exact_mut(w).collect();
                bands(&mut rows, |y, row| sample_row(y, row));
            } else {
                for (y, row) in p.chunks_exact_mut(w).enumerate() {
                    sample_row(y, row);
                }
            }
        }
        Self{w,h,s:scale,p}
    }
    // Follow narrow edges for detail and reward a sustained drop across wider bands.
    // The wider evidence helps a faint skyline compete with thin clouds or noise.
    pub fn ridge(&self,width:usize)->Vec<f32>{
        let (w,h)=(self.w,self.h);
        let lo=(h/5).max(5);
        let hi=(h*9/10).min(h.saturating_sub(5));
        if lo>=hi{return vec![0.62*(h*self.s) as f32;width]}
        let band=(h/64).clamp(5,16);
        let mut back=vec![0usize;w*h];
        let mut cost=vec![0f32;h];
        let mut next=vec![0f32;h];
        let mut column_sum=vec![0f64;h+1];
        for x in 0..w {
            for y in 0..h {
                column_sum[y+1]=column_sum[y]+f64::from(self.p[y*w+x]);
            }
            for y in lo..hi {
                let mut best=f32::INFINITY;
                for j in (y-3).max(lo)..=(y+3).min(hi-1){
                    let c=cost[j]+0.066*y.abs_diff(j) as f32;
                    if c<best {best=c;back[x*h+y]=j;}
                }
                let a=self.p[(y-1)*w+x].min(self.p[(y-2)*w+x]);
                let b=self.p[y*w+x].max(self.p[(y+1)*w+x]);
                let c=self.p[(y-4)*w+x];
                let d=self.p[(y+3)*w+x];
                let edge=((a-b)*1.4+(c-d)*0.4)/(a.abs()+b.abs()+0.0001);
                let top=y.saturating_sub(band);
                let bottom=(y+band).min(h);
                // Skip the four central samples: a thin bright trail has a
                // strong local edge but very similar sky on both sides.
                let above=(column_sum[y-2]-column_sum[top])/(y-2-top) as f64;
                let below=(column_sum[bottom]-column_sum[y+2])/(bottom-y-2) as f64;
                let persistent=(above-below)/(above.abs()+below.abs()+0.0001);
                next[y]=best-edge.clamp(-0.3,0.6)-0.6*persistent.clamp(-0.3,0.3) as f32
                    +0.025*(y as f32/h as f32-0.62).abs();
            }
            std::mem::swap(&mut cost,&mut next);
        }
        let mut y=(lo..hi).min_by(|&a,&b|cost[a].total_cmp(&cost[b])).unwrap();
        let mut line=vec![0f32;w];
        for x in (0..w).rev(){line[x]=(y*self.s) as f32;y=back[x*h+y];}
        (0..width).map(|x|{
            let t=(x as f32/self.s as f32-0.5).clamp(0.,(w-1) as f32);
            let i=t as usize;
            line[i]+t.fract()*(line[(i+1).min(w-1)]-line[i])
        }).collect()
    }
}

#[derive(Clone,Copy)]
pub struct Star {pub x:f64,pub y:f64,pub flux:f64,pub radius:f64}
pub fn measure(im:&Image,x:f64,y:f64,r:i32)->Option<Star>{
    let (cx,cy)=(x.round() as i32,y.round() as i32);
    let edge=r+4;
    if cx<edge||cy<edge||cx+edge>=im.w as i32||cy+edge>=im.h as i32{return None}
    let mut ring=Vec::with_capacity(320);
    for j in -edge..=edge{
        let row=im.row((cy+j) as usize);
        for i in -edge..=edge{
            let d=i*i+j*j;
            if d>(r+1)*(r+1)&&d<=edge*edge{ring.push(luma(row[(cx+i) as usize]));}
        }
    }
    let mid = ring.len()/2;
    let (_, &mut bg, _) = ring.select_nth_unstable_by(mid, f32::total_cmp);
    let (mut flux,mut dx,mut dy,mut moment)=(0.,0.,0.,0.);
    for j in -r..=r{
        let row=im.row((cy+j) as usize);
        for i in -r..=r{
            let d=i*i+j*j;
            if d>r*r{continue}
            let v=(luma(row[(cx+i) as usize])-bg) as f64;
            flux+=v; dx+=v*i as f64;dy+=v*j as f64;moment+=v*d as f64;
        }
    }
    if flux<=0. {return None}
    dx/=flux;dy/=flux;
    let radius=(moment/flux-dx*dx-dy*dy).sqrt();
    if !radius.is_finite() || radius<0.9 || radius>r as f64*0.75 || dx.abs()+dy.abs()>r as f64{return None}
    Some(Star{x:cx as f64+dx,y:cy as f64+dy,flux,radius})
}
// Integrate the entire short trail with a tapered aperture. Hard edges
// at integer coordinates bias centroids when a star crosses a pixel.
fn refine(im:&Image,a:Star)->Option<Star>{
    let (cx,cy)=(a.x.round() as usize,a.y.round() as usize);
    if cx<16||cy<16||cx+16>=im.w||cy+16>=im.h{return None}
    let mut bg=Vec::new();
    for y in cy-15..=cy+15{for x in cx-15..=cx+15{
        if x.abs_diff(cx).pow(2)+y.abs_diff(cy).pow(2)>180{bg.push(luma(im.row(y)[x]));}
    }}
    let mid = bg.len()/2;
    let (_, &mut median, _) = bg.select_nth_unstable_by(mid, f32::total_cmp);
    let base = median as f64;
    let patch: [[f64;27];27] = std::array::from_fn(|dy| {
        let row = im.row(cy-13+dy);
        std::array::from_fn(|dx| luma(row[cx-13+dx]) as f64 - base)
    });
    let (mut u,mut v)=(a.x,a.y);
    for _ in 0..4{
        let (mut flux,mut dx,mut dy)=(0.,0.,0.);
        for (y,row) in patch.iter().enumerate() {
            let j = (cy-13+y) as f64-v;
            for (x,&pixel) in row.iter().enumerate() {
                let i = (cx-13+x) as f64-u;
                let weight=(1.-(i*i+j*j)/160.).max(0.).powi(2);
                let p=pixel*weight;
                flux+=p;dx+=p*i;dy+=p*j;
            }
        }
        if flux<=0.{return None}
        u+=dx/flux;v+=dy/flux;
    }
    if (u-a.x).hypot(v-a.y)>4.{return None}
    Some(Star{x:u,y:v,..a})
}
pub fn detect(im:&Image,line:&[f32])->Vec<Star>{
    let s=(im.w.max(im.h)/2400).clamp(2,4);
    let Small{w,h,p,..}=Small::from(im,s);
    let mut candidates=Vec::new();
    for y in 5..h-5 {for x in 5..w-5{
        if (y*s+25) as f32>=line[x*s]{continue}
        let k=y*w+x;
        let v=p[k];
        if v<=0. || v>0.99 || v<=p[k-1]||v<p[k+1]||v<=p[k-w]||v<p[k+w] {continue}
        if [k-w-1,k-w+1,k+w-1,k+w+1].iter().any(|&i|p[i]>=v){continue}
        let mut ring=[0f32;16];
        for (i,a) in ring.iter_mut().enumerate(){
            let (u,t)=match i/4 {0=>(i*2,0),1=>(8,i%4*2),2=>(8-i%4*2,8),_=>(0,8-i%4*2)};
            *a=p[(y+t-4)*w+x+u-4];
        }
        ring.sort_unstable_by(f32::total_cmp);
        let bg=ring[8];
        let peak=v-bg;
        let near=(p[k-1]+p[k+1]+p[k-w]+p[k+w])*0.25-bg;
        if peak>4.*(ring[13]-ring[2]).max(0.00005) && near>peak*0.11{
            candidates.push((peak+near,x,y));
        }
    }}
    candidates.sort_unstable_by(|a,b|b.0.total_cmp(&a.0));
    let mut stars:Vec<Star>=Vec::new();
    for (_,x,y) in candidates.into_iter().take(4500){
        let px=(x*s) as f64+(s-1) as f64/2.;
        let py=(y*s) as f64+(s-1) as f64/2.;
        if stars.iter().any(|a|(a.x-px).abs()<12.&&(a.y-py).abs()<12.){continue}
        if let Some(a)=measure(im,px,py,8).and_then(|a|measure(im,a.x,a.y,8)).and_then(|a|refine(im,a)){
            stars.push(a);
            if stars.len()==1300{break}
        }
    }
    stars
}

// Normalized projective fit: reference -> source, with the last coefficient 1.
fn fit(pairs:&[(Star,Star)],w:f64)->Option<[f64;8]>{
    let mut mat=[[0f64;9];8];
    for (a,b) in pairs{
        let (x,y,u,v)=(a.x/w,a.y/w,b.x/w,b.y/w);
        for row in [[x,y,1.,0.,0.,0.,-x*u,-y*u,u],[0.,0.,0.,x,y,1.,-x*v,-y*v,v]]{
            for i in 0..8{for j in 0..9{mat[i][j]+=row[i]*row[j];}}
        }
    }
    for k in 0..8{
        let j=(k..8).max_by(|&a,&b|mat[a][k].abs().total_cmp(&mat[b][k].abs()))?;
        mat.swap(k,j);
        let pivot=mat[k][k];
        if pivot.abs()<1e-10{return None}
        for v in &mut mat[k]{*v/=pivot;}
        for i in 0..8{
            if i==k{continue}
            let t=mat[i][k];
            for j in k..9{mat[i][j]-=t*mat[k][j];}
        }
    }
    let mut p=mat.map(|a|a[8]);
    p[2]*=w;p[5]*=w;p[6]/=w;p[7]/=w;
    Some(p)
}
pub const ID:[f64;8]=[1.,0.,0.,0.,1.,0.,0.,0.];
fn project(p:[f64;8],x:f64,y:f64)->(f64,f64){
    let z=1.+x*p[6]+y*p[7];
    ((x*p[0]+y*p[1]+p[2])/z,(x*p[3]+y*p[4]+p[5])/z)
}
// A perspective transform alone leaves coherent off-axis errors on very
// wide lenses. Fit a low-order displacement to training stars only, after
// the coarse match. Coordinates span [-1,1] in each image dimension.
fn basis(x:f64,y:f64,w:usize,h:usize)->[f64;10]{
    let x=(x+0.5)*2./w as f64-1.;
    let y=(y+0.5)*2./h as f64-1.;
    [1.,x,y,x*x,x*y,y*y,x*x*x,x*x*y,x*y*y,y*y*y]
}
fn correction(p:[f64;8],pairs:&[(Star,Star)],w:usize,h:usize)->Option<[f64;24]>{
    let mut mat=[[0.;12];10];
    for (a,b) in pairs{
        let row=basis(a.x,a.y,w,h);
        let (u,v)=project(p,a.x,a.y);
        for i in 0..10{
            for j in 0..10{mat[i][j]+=row[i]*row[j];}
            mat[i][10]+=row[i]*(b.x-u);
            mat[i][11]+=row[i]*(b.y-v);
        }
    }
    for k in 0..10{
        let j=(k..10).max_by(|&a,&b|mat[a][k].abs().total_cmp(&mat[b][k].abs()))?;
        mat.swap(k,j);
        let pivot=mat[k][k];
        if pivot.abs()<1e-6{return None}
        for v in &mut mat[k]{*v/=pivot;}
        for i in 0..10{
            if i==k{continue}
            let t=mat[i][k];
            for j in k..12{mat[i][j]-=t*mat[k][j];}
        }
    }
    let mut c=[0.;24];
    for i in 0..10{c[i]=mat[i][10];c[i+12]=mat[i][11];}
    Some(c)
}
pub struct Registration {pub curve:[f32;24],pub matrix:[f32;8],pub used:usize,pub held:usize,pub expected:usize,pub p50:f64,pub p95:f64}
// Keep recoverable sky quality failures distinct from movement, I/O and
// malformed input. A change to the user-facing message cannot change policy.
#[derive(Debug)]
struct SkyQuality(String);
impl std::fmt::Display for SkyQuality {
    fn fmt(&self,f:&mut std::fmt::Formatter<'_>)->std::fmt::Result{f.write_str(&self.0)}
}
impl std::error::Error for SkyQuality {}
pub(crate) fn sky_quality(message:&str)->io::Error{
    io::Error::new(io::ErrorKind::InvalidData,SkyQuality(message.to_owned()))
}
pub(crate) fn can_shorten(error:&io::Error)->bool{
    error.get_ref().is_some_and(|reason|reason.is::<SkyQuality>())
}

struct StarGrid<'a> {
    stars: &'a [Star],
    cells: HashMap<(i32, i32), Vec<usize>>,
}

impl<'a> StarGrid<'a> {
    fn cell(v: f64) -> i32 {
        (v / 16.).floor() as i32
    }

    fn new(stars: &'a [Star]) -> Self {
        let mut cells: HashMap<_, Vec<_>> = HashMap::new();
        for (i, star) in stars.iter().enumerate() {
            cells.entry((Self::cell(star.x), Self::cell(star.y))).or_default().push(i);
        }
        Self { stars, cells }
    }

    fn nearest(&self, x: f64, y: f64, flux: f64, radius: f64) -> Option<(f64, usize)> {
        if !x.is_finite() || !y.is_finite() { return None }
        let mut best = (f64::INFINITY, usize::MAX);
        for cy in Self::cell(y-radius)..=Self::cell(y+radius) {
            for cx in Self::cell(x-radius)..=Self::cell(x+radius) {
                if let Some(cell) = self.cells.get(&(cx,cy)) {
                    for &i in cell {
                        let star = &self.stars[i];
                        let d = (star.x-x).powi(2)+(star.y-y).powi(2);
                        // Preserve the earliest catalogue entry when distances tie.
                        if (d < best.0 || (d == best.0 && i < best.1))
                            && (0.33..3.).contains(&(flux/star.flux))
                        {
                            best = (d,i);
                        }
                    }
                }
            }
        }
        let d = best.0.sqrt();
        (d < radius).then_some((d,best.1))
    }
}

pub fn align(reference:&[Star],stars:&[Star],w:usize,h:usize)->io::Result<Registration>{
    if reference.len()<32||stars.len()<32{return Err(sky_quality("可用星点不足，请检查天空范围与曝光"))}
    let range=w.max(h) as f64*0.14;
    let mut votes=HashMap::new();
    for (i,a) in reference.iter().take(450).enumerate(){
        if i%5==0{continue}
        for b in stars.iter().take(450){
            let (x,y)=(b.x-a.x,b.y-a.y);
            if x.abs()>range||y.abs()>range{continue}
            let key=((x/8.).round() as i32,(y/8.).round() as i32);
            *votes.entry(key).or_insert(0)+=1;
        }
    }
    let (&(dx,dy),_)=votes.iter().max_by_key(|(k,v)|(**v,**k)).ok_or_else(||sky_quality("找不到对应星点"))?;
    let mut p=ID;
    p[2]=dx as f64*8.;p[5]=dy as f64*8.;
    let mut used=0;
    let mut curve=[0.;24];
    let position=|matrix,x,y,c:&[f64;24]|{
        let (mut u,mut v)=project(matrix,x,y);
        for (i,b) in basis(x,y,w,h).iter().enumerate(){u+=b*c[i];v+=b*c[i+12];}
        (u,v)
    };
    let grid = StarGrid::new(stars);
    let mut claimed=vec![false;stars.len()];
    let mut wide=false;
    for radius in [22.,11.,5.,2.5,1.5,1.]{
        claimed.fill(false);
        let mut pairs=Vec::new();
        for (i,a) in reference.iter().enumerate(){
            if i%5==0{continue}
            let (x,y)=position(p,a.x,a.y,&curve);
            if let Some((_,b))=grid.nearest(x,y,a.flux,radius) {
                if !claimed[b]{pairs.push((*a,stars[b]));claimed[b]=true;}
            }
        }
        used=pairs.len();
        if used<20||used*6<reference.len().min(stars.len()){return Err(sky_quality("星点匹配不足，请缩短天空窗口"))}
        if radius==5. && used>=150{
            // Restrict the extra degrees of freedom to a measurable
            // non-projective field, not centroid noise in long exposures.
            let trial=correction(p,&pairs,w,h).ok_or_else(||sky_quality("广角星点分布不足"))?;
            let mut offsets:Vec<_>=pairs.iter().map(|(a,_)|{
                let (x,y)=project(p,a.x,a.y);
                let (u,v)=position(p,a.x,a.y,&trial);
                (x-u).hypot(y-v)
            }).collect();
            offsets.sort_unstable_by(f64::total_cmp);
            wide=offsets[used*9/10]>0.45;
        }
        if wide&&used>=150{
            curve=correction(p,&pairs,w,h).ok_or_else(||sky_quality("广角星点分布不足"))?;
        }else{
            curve=[0.;24];
            p=fit(&pairs,w as f64).ok_or_else(||sky_quality("匹配星点分布不足"))?;
        }
    }
    for x in [0.,w as f64] {for y in [0.,h as f64]{
        let (u,v)=position(p,x,y,&curve);
        if !(u.is_finite()&&v.is_finite()) || (x-u).abs().max((y-v).abs())>range*1.8 ||
            (x*p[6]+y*p[7]).abs()>0.2{return Err(invalid("星空变换超出固定机位范围"))}
    }}
    // Reject implausible local stretching, including away from the corners.
    if wide{
        for j in 0..=6 {for i in 0..=8{
            let (x,y)=(w as f64*i as f64/8.,h as f64*j as f64/6.);
            let (u,v)=position(p,x,y,&curve);
            let (a,b)=position(p,x+1.,y,&curve);
            let (c,d)=position(p,x,y+1.,&curve);
            let jac=(a-u)*(d-v)-(b-v)*(c-u);
            if !(0.65..1.45).contains(&jac)||(x-u).hypot(y-v)>range*1.8{
                return Err(sky_quality("广角变换局部拉伸异常，请缩短天空窗口"))
            }
        }}
    }
    // Use high-signal held-out stars for astrometry. Fainter stars have
    // their own aperture flux check after stacking.
    let mut hold=Vec::new();
    let mut expected=0;
    let mut zones=[(0usize,0usize,0usize);6];
    // Terrain can occupy almost the entire lower half of one sector.
    // Split each column using its own reference distribution, before
    // looking at the matches. A high ridge must not empty a test cell.
    let column=|s:&Star|(s.x as usize*3/w).min(2);
    let mid:[f64;3]=std::array::from_fn(|col|{
        let mut ys:Vec<_>=reference.iter().filter(|a|column(a)==col).map(|s|s.y).collect();
        ys.sort_unstable_by(f64::total_cmp);
        ys.get(ys.len()/2).copied().unwrap_or(0.)
    });
    // Measure completeness on the brightest stars. A source that dropped
    // out of a capped catalogue is not a measured displacement. Separately
    // require independent local support and test its measured residuals.
    for (rank,a) in reference.iter().enumerate().step_by(5){
        let (x,y)=position(p,a.x,a.y,&curve);
        if x<16.||y<16.||x>=w as f64-16.||y>=h as f64-16.{continue}
        let col=column(a);
        let zone=&mut zones[col+3*usize::from(a.y>mid[col])];
        if rank>=250&&zone.1>=15{continue}
        if rank<250{expected+=1;}
        zone.0+=1;
        if let Some((d,j))=grid.nearest(x,y,a.flux,6.) {
            if !claimed[j]{
                claimed[j]=true;
                if rank<250{hold.push(d);}
                zone.1+=1;
                if d<1.6{zone.2+=1;}
            }
        }
    }
    hold.sort_unstable_by(f64::total_cmp);
    let held=hold.len();
    if held<5 || held*10<expected*7 || zones.iter().any(|&(n,measured,ok)|n>=5&&(ok<3||ok*2<measured))
        || zones.iter().filter(|z|z.2!=0).count()<3 || hold[held*95/100]>1.6{
        let p95=hold.get(held*95/100).map_or_else(||"无可用数据".to_owned(),|v|format!("{v:.3} px"));
        return Err(sky_quality(&format!("独立星点复核失败，{held} 颗，P95 {p95}，请检查窗口或分界线")))
    }
    Ok(Registration{curve:curve.map(|v|v as f32),matrix:p.map(|x|x as f32),used,held,expected,p50:hold[held/2],p95:hold[held*95/100]})
}

#[cfg(test)]
mod tests{
    use super::*;

    #[test]
    fn ridge_follows_a_faint_sloping_silhouette_below_a_thin_dark_band() {
        let (w,h)=(384,576);
        let silhouette=|x:usize| 426.0-(x as f32/12.0).round()+4.0*(x as f32/13.0).sin();
        let mut pixels=Vec::with_capacity(w*h);
        for y in 0..h {
            for x in 0..w {
                let sky=0.0012+y as f32*0.0000002+x as f32*0.0000004;
                let terrain=0.00014*((y as f32-silhouette(x)+3.0)/6.0).clamp(0.0,1.0);
                let streak=if x<w*2/3&&(352..356).contains(&y){0.00008}else{0.0};
                let noise=(((x*73+y*19)%31) as f32-15.0)*0.0000016;
                let star=if (x*1237+y*701)%3253==0{0.004}else{0.0};
                pixels.push(sky-terrain-streak+noise+star);
            }
        }
        let small=Small{w,h,s:1,p:pixels};
        for (x,y) in small.ridge(w).into_iter().enumerate() {
            assert!((y-silhouette(x)).abs()<=4.0,"x={x}, estimated y={y}, expected y={}",silhouette(x));
        }
    }

    #[test]
    fn parallel_reduction_keeps_the_original_accumulation_order() {
        let (w,h)=(1551,1537);
        let im = Image { w,h, rgb: (0..w*h).map(|i| {
            let a = ((i*541 + (i/w)*751)%1291) as f32 / 12000.;
            [a*0.31,a+0.001,a*1.75]
        }).collect() };
        for s in [2, 3, 4] {
            let mut original = vec![0.; (w/s)*(h/s)];
            for y in 0..(h/s)*s {
                for (x,tile) in im.row(y).chunks_exact(s).enumerate() {
                    original[y/s*(w/s)+x]+=tile.iter().copied().map(luma).sum::<f32>()/(s*s) as f32;
                }
            }
            let reduced = Small::from(&im,s);
            assert!(original.iter().zip(reduced.p).all(|(a,b)|a.to_bits()==b.to_bits()));
        }
    }

    #[test]
    fn nearest_grid_matches_linear_scan_with_ties_and_strict_radius() {
        let star = |x,y,flux| Star { x,y,flux,radius:3. };
        let mut stars = vec![star(17.,16.,1.), star(15.,16.,1.), star(16.,16.,4.)];
        for i in 0..1000 {
            stars.push(star((i*89%503) as f64/2.-31.,(i*79%587) as f64/3.-49.,0.3+(i%14) as f64/5.));
        }
        let grid = StarGrid::new(&stars);
        assert_eq!(grid.nearest(16.,16.,1.,2.),Some((1.,0)));
        assert!(grid.nearest(16.,16.,1.,1.).is_none());
        for radius in [1.,1.5,2.5,5.,6.,11.,22.] {
            for i in 0..2000 {
                let (x,y)=((i*113%652) as f64/3.-20.,(i*97%581) as f64/4.-18.);
                let flux = 0.3+(i%13) as f64/7.;
                let mut best = (f64::INFINITY,0);
                for (j,b) in stars.iter().enumerate() {
                    let d=(b.x-x).powi(2)+(b.y-y).powi(2);
                    if d<best.0 && (0.33..3.).contains(&(flux/b.flux)){best=(d,j);}
                }
                let d=best.0.sqrt();
                assert_eq!(grid.nearest(x,y,flux,radius),(d<radius).then_some((d,best.1)));
            }
        }
    }

    #[test]
    fn smooth_wide_lens_field_and_local_mismatch(){
        let mut reference=vec![];
        let mut target=vec![];
        for i in 0..900{
            let x=(i*2017%7901+110) as f64;
            let y=(i*i*109%4001+100) as f64;
            let star=Star{x,y,flux:1.,radius:2.};
            reference.push(star);
            let u=x/4140.-1.;
            let v=y/2756.-1.;
            target.push(Star{x:x+7.+3.*u*u+v*u,y:y+5.-3.*v*v+u*u*v,..star});
        }
        let fit=align(&reference,&target,8280,5512).unwrap();
        assert!(fit.p95<0.05 && fit.curve.iter().any(|v|v.abs()>0.2));
        // Displacing only the independent checks must not teach the fit
        // the wrong solution, even if most training stars are perfect.
        for s in target.iter_mut().step_by(5){s.y+=3.;}
        assert!(align(&reference,&target,8280,5512).is_err());
    }
    #[test]
    fn known_projection_with_outliers(){
        let mut a=vec![];let mut b=vec![];
        let p=[1.001,0.004,93.4,-0.004,1.,-13.,0.0000001,-0.0000008];
        for i in 0..160{
            let x=(i*3659%7800+100) as f64;
            let y=(i*i*71%3000+100) as f64;
            let star=Star{x,y,flux:1.,radius:3.};
            a.push(star);
            let (x,y)=project(p,x,y);
            if i%7!=0{b.push(Star{x,y,..star});}
        }
        let r=align(&a,&b,8280,5512).unwrap();
        assert!(r.p95<0.0001 && r.used>100);
        assert!(align(&a,&b[..15],8280,5512).is_err());
    }
}

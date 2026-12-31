//! Fixed-tripod single-image stack. Only the reference, current exposure and
//! accumulated sums are needed. No decoded RAW or stack intermediates on disk.
use super::*;
use crate::stars::{self,Star,luma};
use std::thread;
mod quality;
pub type Rgb=[f32;3];
type Sum=[f32;4];
pub struct Image {pub w:usize,pub h:usize,pub rgb:Vec<Rgb>}
impl Image{pub fn row(&self,y:usize)->&[Rgb]{&self.rgb[y*self.w..(y+1)*self.w]}}

// A sensor-fixed colour spike can survive the RAW hot-pixel filter and
// demosaicing can spread it over a few pixels. In a registered sky this
// produces a dotted trail. Confirm a compact single-channel excess at the
// same sensor coordinate on two exposures before any geometric warp.
fn spike(p:Rgb)->Option<usize>{
    let k=if p[0]>p[1] {if p[0]>p[2]{0}else{2}} else if p[1]>p[2]{1}else{2};
    let other=p[(k+1)%3].max(p[(k+2)%3]);
    (p[k]>0.055 && other<0.04 && p[k]>4.*other+0.015).then_some(k)
}
fn surround(im:&Image,i:usize)->Rgb{
    let w=im.w*4;
    let ring=[i-4,i+4,i-w,i+w,i-w-3,i-w+3,i+w-3,i+w+3];
    std::array::from_fn(|k|{
        let mut values=ring.map(|j|im.rgb[j][k]);
        values.sort_unstable_by(f32::total_cmp);
        (values[3]+values[4])*0.5
    })
}
fn fixed_spikes(a:&Image,b:&Image,line:&[f32])->Vec<(usize,usize)>{
    let mut found=vec![];
    for y in 4..a.h-4{for x in 4..a.w-4{
        if (y+8) as f32>=line[x]{continue}
        let i=y*a.w+x;
        let Some(k)=spike(a.rgb[i]) else{continue};
        if spike(b.rgb[i])!=Some(k){continue}
        if a.rgb[i][k]>5.*surround(a,i)[k] && b.rgb[i][k]>5.*surround(b,i)[k]{
            found.push((i,k));
        }
    }}
    found
}
fn suppress_spikes(im:&mut Image,points:&[(usize,usize)]){
    let replacements:Vec<_>=points.iter().filter_map(|&(i,k)|{
        let v=im.rgb[i];
        if spike(v)!=Some(k){return None}
        let bg=surround(im,i);
        (v[k]>5.*bg[k]).then_some((i,bg))
    }).collect();
    for (i,bg) in replacements{im.rgb[i]=bg;}
}

#[derive(Default,Copy,Clone)]
#[repr(C)]
struct Info{time:i64,width:u32,height:u32,iso:u32,temperature:u32,shutter:f64,aperture:f64,focal:f64}
#[derive(Clone,Copy)]
#[repr(C)]
struct Warp { p:[f32;8],w:u32,h:u32,sky:u32,ground:u32,curve:[f32;24] }

fn load(name:&Path)->io::Result<Handle>{
    let path=wide(name.as_os_str());
    unsafe{checked(LoadLibraryExW(path.as_ptr(),std::ptr::null_mut(),0x900))}
}
// Each symbol's x64 ABI is defined by native/bridge.cc or native/stack.cc.
macro_rules! symbol{
    ($dll:expr,$name:literal,$t:ty)=>{std::mem::transmute::<Handle,$t>(checked(GetProcAddress($dll,concat!($name,"\0").as_ptr()))?)};
}
type Start=unsafe extern "C" fn(*const i8,*const i8)->i32;
type Linear=unsafe extern "C" fn(*const i8,*mut Rgb,usize,*mut Info)->i32;
type Buffered=unsafe extern "C" fn(*const i8,*mut Rgb,usize,*mut Info,*mut u8,usize)->i32;
type Timing=unsafe extern "C" fn(*mut u64);
struct Decoder{linear:Linear,buffered:Option<Buffered>,close:Close,timing:Timing}
impl Drop for Decoder{fn drop(&mut self){unsafe{(self.close)()}}}
impl Decoder{
    fn new(home:&Path,work:&Path,landscape:bool)->io::Result<Self>{
        let dll=load(&home.join("native").join("timecraft-rt.dll"))?;
        unsafe{
            let start=symbol!(dll,"tc_start_v5",Start);
            let linear=if landscape{symbol!(dll,"tc_landscape_v9",Linear)}else{symbol!(dll,"tc_linear_v5",Linear)};
            let close=symbol!(dll,"tc_close_v3",Close);
            let timing=symbol!(dll,"tc_timing_v7",Timing);
            // A rebuild without -RebuildEngine can still have the V5 bridge.
            // Fall back to its file path until the native DLL is upgraded.
            let entry=GetProcAddress(dll,b"tc_linear_buffer_v78\0".as_ptr());
            let buffered=if landscape||entry.is_null(){None}else{Some(std::mem::transmute::<Handle,Buffered>(entry))};
            if start(utf8(&home.join("engine"))?.as_ptr(),utf8(work)?.as_ptr())!=0{
                return Err(invalid("堆栈引擎初始化失败"))
            }
            Ok(Self{linear,buffered,close,timing})
        }
    }
    fn frame(&self,path:&Path)->io::Result<(Image,Info)>{
        self.frame_sized(path,CAPACITY/10)
    }
    fn frame_sized(&self,path:&Path,pixels:usize)->io::Result<(Image,Info)>{
        self.decode(path,pixels,None)
    }
    fn frame_buffered(&self,path:&Path,pixels:usize,source:Option<&mut [u8]>)->io::Result<(Image,Info)>{
        self.decode(path,pixels,Some(source.unwrap_or_default()))
    }
    fn decode(&self,path:&Path,pixels:usize,source:Option<&mut [u8]>)->io::Result<(Image,Info)>{
        let mut info=Info::default();
        let mut rgb=Vec::<Rgb>::new();
        rgb.try_reserve_exact(pixels).map_err(|_|invalid("可用内存不足，无法分配显影画面"))?;
        // The native bridge checks capacity (in floats) before writing all
        // three channels of exactly width*height pixels.
        let name=utf8(path)?;
        let rc=unsafe{match (self.buffered,source){
            (Some(run),Some(bytes))=>run(name.as_ptr(),rgb.as_mut_ptr(),rgb.capacity()*3,
                &mut info,if bytes.is_empty(){std::ptr::null_mut()}else{bytes.as_mut_ptr()},bytes.len()),
            _=>(self.linear)(name.as_ptr(),rgb.as_mut_ptr(),rgb.capacity()*3,&mut info),
        }};
        if rc!=0{
            return Err(invalid(match rc{
                21=>"需要带拍摄信息的 Bayer NEF",22=>"机型或画面方向不一致",
                23 if pixels<CAPACITY/10=>"画幅大于中心帧",
                23=>"堆栈支持长边不超过 16384、总像素不超过 6400 万的照片",
                24=>"无法读取中心白平衡",_=>"RAW 读取或显影失败"
            }))
        }
        let (w,h)=(info.width as usize,info.height as usize);
        if w<128||h<128||w*h>pixels{return Err(invalid("画幅异常"))}
        unsafe{rgb.set_len(w*h);}
        if info.iso==0||info.time<=0||info.shutter<=0.||info.aperture<=0.{
            return Err(invalid(&format!("缺少有效拍摄时间或曝光信息 ({} ISO{} {}s f/{})",info.time,info.iso,info.shutter,info.aperture)))
        }
        Ok((Image{w,h,rgb},info))
    }
}
type Create=unsafe extern "C" fn(u32,u32,*const f32)->Handle;
type Add=unsafe extern "C" fn(Handle,*const Rgb,*const Warp)->i32;
type Read=unsafe extern "C" fn(Handle,*mut Sum)->i32;
type Free=unsafe extern "C" fn(Handle);
type Reset=unsafe extern "C" fn(Handle)->i32;
type Reserve=unsafe extern "C" fn(Handle,u32,i32)->i32;
type Keep=unsafe extern "C" fn(Handle,u32,*const Rgb)->i32;
type Recent=unsafe extern "C" fn(Handle,u32)->u32;
type Cached=unsafe extern "C" fn(Handle,u32,*const Rgb,*const Warp)->i32;
type Masked=unsafe extern "C" fn(Handle,u32,*const Rgb,*const Warp,*const u32,u32)->i32;
struct Gpu {
    ptr:Handle,pixels:usize,add:Add,read:Read,free:Free,reset:Reset,
    reserve:Reserve,keep:Keep,recent:Recent,pin:Keep,cached:Cached,masked:Option<Masked>
}
impl Drop for Gpu{fn drop(&mut self){unsafe{(self.free)(self.ptr)}}}
impl Gpu{
    fn new(home:&Path,im:&Image,line:&[f32],legacy:bool)->io::Result<Self>{
        Self::open(home,im.w,im.h,line,legacy)
    }
    fn open(home:&Path,w:usize,h:usize,line:&[f32],legacy:bool)->io::Result<Self>{
        if env::var("TIMECRAFT_DISABLE_GPU").as_deref()==Ok("1"){return Err(invalid("GPU disabled"))}
        if line.len()!=w||w>16384||h>16384{return Err(invalid("GPU 画幅或分界异常"))}
        let dll=load(&home.join("timecraft-gpu.dll"))?;
        unsafe{
            let create=symbol!(dll,"tc_stack_create",Create);
            let add=if legacy{symbol!(dll,"tc_stack_add_v6",Add)}else{symbol!(dll,"tc_stack_add_v7",Add)};
            let read=symbol!(dll,"tc_stack_read",Read);
            let free=symbol!(dll,"tc_stack_free",Free);
            let reset=symbol!(dll,"tc_stack_reset_v78",Reset);
            let reserve=symbol!(dll,"tc_stack_reserve_v78",Reserve);
            let keep=symbol!(dll,"tc_stack_keep_v78",Keep);
            let recent=symbol!(dll,"tc_stack_recent_v78",Recent);
            let pin=symbol!(dll,"tc_stack_pin_v78",Keep);
            let cached=symbol!(dll,"tc_stack_cached_v78",Cached);
            let masked=if legacy{None}else{Some(symbol!(dll,"tc_stack_masked_v78",Masked))};
            let ptr=checked(create(w as u32,h as u32,line.as_ptr()))?;
            Ok(Self{ptr,pixels:w*h,add,read,free,reset,reserve,keep,recent,pin,cached,masked})
        }
    }
    fn reset(&self)->io::Result<()>{
        if unsafe{(self.reset)(self.ptr)}==0{return Err(invalid("GPU 重置失败，请切换到 CPU 重试"))}
        Ok(())
    }
    fn reserve(&self,n:usize,bottom:bool)->bool{
        unsafe{(self.reserve)(self.ptr,n as u32,i32::from(bottom))!=0}
    }
    fn reserve_recent(&self,limit:usize)->usize{
        unsafe{(self.recent)(self.ptr,limit as u32) as usize}
    }
    fn pin(&self,index:usize,im:&Image)->io::Result<()>{
        if im.rgb.len()!=self.pixels{return Err(invalid("全幅缓存画幅不符"))}
        if unsafe{(self.pin)(self.ptr,index as u32+1,im.rgb.as_ptr())}==0{
            return Err(invalid("GPU 全幅缓存写入失败，请切换到 CPU 重试"))
        }
        Ok(())
    }
    fn keep_ground(&self,index:usize,im:Option<&Image>)->io::Result<()>{
        if im.is_some_and(|v|v.rgb.len()!=self.pixels){return Err(invalid("地景缓存画幅不符"))}
        let src=im.map_or(std::ptr::null(),|v|v.rgb.as_ptr());
        if unsafe{(self.keep)(self.ptr,index as u32+1,src)}==0{
            return Err(invalid("GPU 地景缓存写入失败，请切换到 CPU 重试"))
        }
        Ok(())
    }
    fn add(&self,im:&Image,line:&[f32],warp:Warp,tracks:&[meteor::Track],
        protected:&mut Option<Vec<Sum>>)->io::Result<()>{
        self.add_slot(Some(im),None,line,warp,tracks,protected)
    }
    fn add_slot(&self,image:Option<&Image>,key:Option<usize>,line:&[f32],mut warp:Warp,tracks:&[meteor::Track],
        protected:&mut Option<Vec<Sum>>)->io::Result<()>{
        if image.is_some_and(|im|im.rgb.len()!=self.pixels){return Err(invalid("GPU 输入尺寸不符"))}
        if image.is_none()&&(key.is_none()||self.masked.is_none()){return Err(invalid("无效 GPU 缓存引用"))}
        if warp.sky!=0&&!tracks.is_empty(){
            if let Some(masked)=self.masked{
                let src=image.map_or(std::ptr::null(),|im|im.rgb.as_ptr());
                let bits=meteor::exclusion_bits(tracks,warp.w as usize,warp.h as usize);
                if unsafe{masked(self.ptr,key.map_or(0,|k|k as u32+1),src,&warp,
                    bits.as_ptr(),bits.len() as u32)}==0{
                    return Err(invalid("GPU 亮线保护计算中断，请切换到 CPU 重试"));
                }
                return Ok(());
            }
            // The legacy GPU ABI has no per-source mask. Only the affected
            // sky samples take the CPU path and are merged after GPU readback.
            let im=image.unwrap();
            if protected.is_none(){*protected=Some(new_sums(im.rgb.len())?);}
            accumulate(im,line,&Warp{ground:0,..warp},tracks,protected.as_mut().unwrap(),false);
            warp.sky=0;
        }
        if warp.sky==0&&warp.ground==0{return Ok(())}
        let src=image.map_or(std::ptr::null(),|im|im.rgb.as_ptr());
        let ok=unsafe{match key{
            Some(i)=>(self.cached)(self.ptr,i as u32+1,src,&warp),
            None=>(self.add)(self.ptr,src,&warp)
        }};
        if ok==0{
            return Err(invalid("GPU 计算中断，请切换到 CPU 重试"));
        }
        Ok(())
    }
    fn read(&self,sums:&mut [Sum],protected:Option<Vec<Sum>>)->io::Result<()>{
        if sums.len()!=self.pixels{return Err(invalid("GPU 读回尺寸不符"))}
        if unsafe{(self.read)(self.ptr,sums.as_mut_ptr())}==0{
            return Err(invalid("GPU 读回失败，请切换到 CPU 重试"));
        }
        if let Some(masked)=protected{
            bands(sums,|i,sum|{
                let add=masked[i];
                for c in 0..4{sum[c]+=add[c];}
            });
        }
        Ok(())
    }
}

fn new_sums(pixels:usize)->io::Result<Vec<Sum>>{
    let mut sums=Vec::new();
    sums.try_reserve_exact(pixels).map_err(|_|invalid("可用内存不足以计算堆栈"))?;
    sums.resize(pixels,[0.;4]);
    Ok(sums)
}

pub(super) fn bands<T:Send>(out:&mut[T],f:impl Fn(usize,&mut T)+Sync){
    let len=out.len().div_ceil(6);
    thread::scope(|scope|{
        for (j,part) in out.chunks_mut(len).enumerate(){
            let f=&f;
            scope.spawn(move||{for (i,x) in part.iter_mut().enumerate(){f(j*len+i,x)}});
        }
    });
}
fn accumulate(im:&Image,line:&[f32],warp:&Warp,tracks:&[meteor::Track],sums:&mut [Sum],legacy:bool){
    let p=warp.p;
    let (w,h)=(im.w,im.h);
    let (sky_weight,sky_coverage)=quality::sky_weights(warp.sky.max(1));
    bands(sums,|i,s|{
        let col=i%w;
        let (x,y)=(col as f32,(i/w) as f32);
        if y>=line[col]{
            if warp.ground==0{return}
            let rgb=im.rgb[i];
            s[3]=if legacy{s[3]+1.}else{quality::ground_coverage(*s,rgb)};
            for k in 0..3{s[k]+=rgb[k];}
        }else{
            if warp.sky==0{return}
            let dz=x*p[6]+y*p[7];
            let u=(x*(p[0]-1.)+y*p[1]+p[2]-x*dz)/(1.+dz);
            let v=(x*p[3]+y*(p[4]-1.)+p[5]-y*dz)/(1.+dz);
            let a=(2.*x+1.)/w as f32-1.;
            let b=(2.*y+1.)/h as f32-1.;
            let offset=|c:&[f32]|c[0]+a*(c[1]+a*(c[3]+a*c[6]+b*c[7])+b*(c[4]+b*c[8]))+b*(c[2]+b*(c[5]+b*c[9]));
            let u=u+offset(&warp.curve);
            let v=v+offset(&warp.curve[12..]);
            let (sx,sy)=(x+u.floor(),y+v.floor());
            if sx<0.||sy<0.||sx>=(w-1) as f32||sy>=(h-1) as f32{return}
            let (a,b)=(sx as usize,sy as usize);
            if (b+1) as f32>=line[a].min(line[a+1]){return}
            let j=b*w+a;
            let (t,d)=(u-u.floor(),v-v.floor());
            if !tracks.is_empty()&&(
                meteor::excluded(tracks,a,b)
                || t>0.&&meteor::excluded(tracks,a+1,b)
                || d>0.&&meteor::excluded(tracks,a,b+1)
                || t>0.&&d>0.&&meteor::excluded(tracks,a+1,b+1)
            ){return}
            for k in 0..3{
                let lerp=|i:usize|im.rgb[i][k]+t*(im.rgb[i+1][k]-im.rgb[i][k]);
                let top=lerp(j);
                s[k]+=sky_weight*(top+d*(lerp(j+w)-top));
            }
            s[3]+=sky_coverage;
        }
    });
}
fn display(im:&Image,map:&mut View,export:bool){
    let n=im.rgb.len();
    // Viewer owns a CAPACITY byte mapping; n <= CAPACITY/10. Only the
    // worker writes this view, before announcing each completed operation.
    let bytes=unsafe{std::slice::from_raw_parts_mut(map.0 as *mut u8,10*n)};
    let (screen,data)=bytes.split_at_mut(n*4);
    let lut:Vec<u16>=(0..=262144).map(|i|{
        let v=i as f32/262144.;
        let y=if v<0.0031308{12.92*v}else{1.055*v.powf(1./2.4)-0.055};
        (y*65535.).round() as u16
    }).collect();
    let encode=|v:f32|lut[(v.clamp(0.,1.)*262144.+0.5) as usize];
    let screen=unsafe{std::slice::from_raw_parts_mut(screen.as_mut_ptr().cast::<[u8;4]>(),n)};
    bands(screen,|i,p|{
        let rgb=im.rgb[i].map(|v|((encode(v) as u32+128)/257) as u8);
        *p=[rgb[2],rgb[1],rgb[0],255];
    });
    if export{
        let out=unsafe{std::slice::from_raw_parts_mut(data.as_mut_ptr().cast::<[u16;3]>(),n)};
        bands(out,|i,p|*p=im.rgb[i].map(encode));
    }
}
fn neighbor(path:&Path,k:i32)->io::Result<PathBuf>{
    let stem=path.file_stem().and_then(OsStr::to_str).unwrap_or("");
    let prefix=stem.trim_end_matches(|c:char|c.is_ascii_digit());
    let digits=&stem[prefix.len()..];
    let index=digits.parse::<i64>().map_err(|_|invalid("中心文件名需以连续数字结尾"))?;
    let value=index.checked_add(k as i64).filter(|&n|n>=0).ok_or_else(||invalid("中心帧前后张数不足"))?;
    Ok(path.with_file_name(format!("{prefix}{value:0width$}.{}",path.extension().unwrap().to_string_lossy(),width=digits.len())))
}
fn check_exposure(center:Info,frame:Info)->io::Result<()>{
    if frame.width!=center.width || frame.height!=center.height || frame.iso!=center.iso ||
       frame.shutter!=center.shutter || frame.aperture!=center.aperture || frame.focal!=center.focal{
        return Err(invalid("尺寸、曝光参数或焦距与中心帧不符"))
    }
    Ok(())
}
fn check_info(center:Info,frame:Info,k:i32,interval:&mut Option<f64>,last:&mut [i64;2])->io::Result<()>{
    check_exposure(center,frame)?;
    // Frames arrive -1,+1,-2,+2,... . Compare consecutive exposures on
    // each side. A gap at the far end can hide in a centre-to-edge average.
    let prev=&mut last[usize::from(k>0)];
    let dt=(frame.time-*prev) as f64*k.signum() as f64;
    let expect=*interval.get_or_insert(dt);
    if dt<=0. || (dt-expect).abs()>(expect*0.2).max(1.){
        return Err(invalid("拍摄顺序或间隔异常"))
    }
    *prev=frame.time;
    Ok(())
}
fn say(s:String)->io::Result<()> {println!("TS5 {s}");io::stdout().flush()}

fn median(mut v:Vec<f64>)->f64{
    if v.is_empty(){return f64::NAN}
    v.sort_unstable_by(f64::total_cmp);v[v.len()/2]
}
fn noise(im:&Image,line:&[f32],sky:bool)->f64{
    let mut deltas=Vec::new();
    for y in (4..im.h-4).step_by(9){
        let row=im.row(y);
        for x in (4..im.w-4).step_by(7){
            let d=line[x]-y as f32;
            if (if sky{d}else{-d})>100.{
                deltas.push((luma(row[x])-luma(row[x+3])).abs() as f64);
            }
        }
    }
    median(deltas)
}
fn quality(im:&Image,stars:&[Star],baseline:&[Option<Star>],line:&[f32],noise0:[f64;2])->io::Result<()>{
    let mut shifts=vec![];let mut shapes=vec![];let mut faint=vec![];
    let mut eligible=0;
    let mut dim=0;
    for (i,star) in stars.iter().enumerate(){
        let Some(a)=baseline[i] else{continue};
        eligible+=1;
        if i>=stars.len()/2{dim+=1;}
        if let Some(b)=stars::measure(im,star.x,star.y,8){
            shifts.push((a.x-b.x).hypot(a.y-b.y));shapes.push(b.radius/a.radius);
            if i>=stars.len()/2{faint.push(b.flux/a.flux);}
        }
    }
    say(format!("QUALITY sky={:.4} ground={:.4} stars={}/{} faint={}/{} shift={:.4} radius={:.4} faintFlux={:.4}",
        noise(im,line,true)/noise0[0],noise(im,line,false)/noise0[1],shifts.len(),eligible,faint.len(),dim,
        median(shifts),median(shapes),median(faint)))
}
fn compare(a:&[Sum],b:&[Sum],line:&[f32])->io::Result<()>{
    let w=line.len();
    let mut max=0f32;let mut total=0f64;let mut weights=0;
    for (i,(a,b)) in a.iter().zip(b).enumerate(){
        let sky=((i/w) as f32)<line[i%w];
        let count_diff=a[3].floor()!=b[3].floor();
        if count_diff || (a[3]-b[3]).abs()>if sky{0.}else{1./1024.}{weights+=1;}
        let weight=|coverage:f32|if sky{quality::sky_weight(coverage)}else{coverage.floor()};
        let a_weight=weight(a[3]);
        let b_weight=weight(b[3]);
        for i in 0..3{
            let d=(a[i]/(1.+a_weight)-b[i]/(1.+b_weight)).abs();
            if !d.is_finite(){return Err(invalid("GPU 像素无效"))}
            max=max.max(d);total+=d as f64;
        }
    }
    let avg=total/a.len() as f64/3.;
    say(format!("DIFF max={max:.8} mean={avg:.10} weightMismatch={weights}"))?;
    if avg>0.000001||weights>10||max>0.002{return Err(invalid("CPU / GPU 结果差异过大"))}
    Ok(())
}
// Compatibility for task frames rendered with the original stack.
// The fixed foreground extends under a narrow sky-side feather. Both
// ends of the transition are denoised. Never warp a foreground pixel.
struct LegacySeam {fixed:Vec<Sum>,width:usize}
impl LegacySeam{
    fn new(w:usize,feather:i32,both:bool)->Self{
        let width=if both{feather as usize}else{0};
        Self{fixed:vec![[0.;4];width*w],width}
    }
    fn add(&mut self,im:&Image,line:&[f32],tracks:&[meteor::Track]){
        if self.width==0{return}
        for (x,&y) in line.iter().enumerate(){
            for d in 0..self.width.min(y as usize){
                let row=y as usize-d-1;
                // The fixed image also contributes on the sky side of the ridge.
                if meteor::excluded(tracks,x,row){continue}
                let rgb=im.rgb[row*im.w+x];
                let sum=&mut self.fixed[d*im.w+x];
                for k in 0..3{sum[k]+=rgb[k];}
                sum[3]+=1.;
            }
        }
    }
}
fn legacy_blend(base:Rgb,s:Sum,distance:f32,feather:f32,alternate:Rgb)->Rgb{
    let t=if feather>0.{(distance.abs()/feather).min(1.)}else{1.};
    let alpha=t*t*(3.-2.*t);
    // Fade only where very few neighbours survive (outer corners).
    let confidence=if s[3]==1.{0.5}else{1.};
    std::array::from_fn(|i|{
        let avg=base[i]+confidence*(s[i]-s[3]*base[i])/(s[3]+1.);
        alternate[i]+alpha*(avg-alternate[i])
    })
}
fn legacy_compose(center:&mut Image,sums:&[Sum],seam:&LegacySeam,line:&[f32],sky:i32,ground:i32,feather:i32,
    tracks:&[meteor::Track]){
    let w=center.w;
    bands(&mut center.rgb,|i,b|{
        let (x,y)=(i%w,i/w);
        let d=line[x] as i32-y as i32;
        let both=sky>0&&ground>0;
        let alt=if d>0 && d as usize<=seam.width{
            let fixed=seam.fixed[(d as usize-1)*w+x];
            std::array::from_fn(|k|(fixed[k]+b[k])/(fixed[3]+1.))
        }else{*b};
        let fade=if both&&d<=0{0.}else{feather as f32};
        let stacked=legacy_blend(*b,sums[i],d as f32,fade,alt);
        let alpha=if !tracks.is_empty()&&(y as f32)<line[x]{meteor::opacity(tracks,x,y)}else{0.};
        *b=if alpha==0.{stacked}else if alpha==1.{*b}else{
            std::array::from_fn(|k|stacked[k]+alpha*(b[k]-stacked[k]))
        };
    });
}

fn compose(center:&mut Image,sums:&[Sum],line:&[f32],ground:i32,feather:i32,
    tracks:&[meteor::Track]){
    let w=center.w;
    let seam=quality::Seam::new(line,center.h,feather);
    let noise=quality::SeamNoise::new(center,sums,line,feather);
    let motion=(ground>0).then(||quality::GroundMotion::new(center,sums,line));
    let rows=center.h.div_ceil(6);
    thread::scope(|scope|{
        for (band,part) in center.rgb.chunks_mut(rows*w).enumerate(){
            let first_row=band*rows;
            let seam=&seam;
            let noise=&noise;
            let motion=motion.as_ref();
            scope.spawn(move||{
                let mut scan=seam.scan();
                for (offset,row) in part.chunks_exact_mut(w).enumerate(){
                    let y=first_row+offset;
                    scan.row(y);
                    let inputs=&sums[y*w..(y+1)*w];
                    for (x,(base,sum)) in row.iter_mut().zip(inputs.iter().copied()).enumerate(){
                        if sum[3]==0.{continue}
                        let sky=(y as f32)<line[x];
                        let count=sum[3].floor();
                        let weight=if sky{quality::sky_weight(sum[3])}else{count};
                        let change=quality::delta(*base,sum,weight);
                        let confidence=(count*0.5).min(1.);
                        let mut strength=confidence*noise.supported(sky,change,scan.strength(x));
                        if sky {
                            if !tracks.is_empty(){strength*=1.-meteor::opacity(tracks,x,y);}
                        }else if let Some(motion)=motion{
                            strength*=motion.strength(*base,change,sum[3]-count);
                        }
                        if strength!=0.{
                            *base=std::array::from_fn(|k|base[k]+strength*change[k]);
                        }
                    }
                }
            });
        }
    });
}

// Each requested path is explicit. Never expand a folder or reuse the
// stack checks for shutter, aperture, ISO, or tripod alignment here.
pub fn landscape(home:&Path,work:&Path,first:&Path,map:&mut View,lines:impl Iterator<Item=io::Result<String>>)->io::Result<()>{
    let decoder=Decoder::new(home,work,true)?;
    for (index,request) in lines.enumerate(){
        let request=request?;
        if request=="QUIT"{break}
        let path=Path::new(&request);
        if !path.extension().is_some_and(|e|e.eq_ignore_ascii_case("nef"))||
            (index==0&&path!=first)||path.parent()!=first.parent(){
            return Err(invalid("风光序列路径异常"))
        }
        let (mut image,info)=decoder.frame_sized(path,1280*1280)?;
        crate::shadow::linear(&mut image.rgb)?;
        let (w,h)=(image.w,image.h);
        if w>1280||h>1280||w*h*10>LANDSCAPE_BYTES{return Err(invalid("风光预览画幅异常"))}
        // Meter the preview's usable linear range, excluding highlights
        // which clip identically in the display proxy.
        let levels=crate::light::meter(w,h,|i|luma(image.rgb[i].map(|v|v.clamp(0.,1.))));
        if levels.iter().any(|v|!v.is_finite()){return Err(invalid("亮度测量无效"))}
        display(&image,map,false);
        let [all,center,top,bottom]=levels;
        println!("TL9 {index} {w} {h} {} {all} {center} {top} {bottom}",info.time);
        io::stdout().flush()?;
    }
    Ok(())
}

// The viewer reads this linear RGB buffer synchronously before requesting
// the next frame. Preserve negative and super-white values until grading.
fn publish_master(image:&Image,map:&mut View)->io::Result<()>{
    if image.rgb.len()!=image.w*image.h||image.rgb.len()>MASTER_BYTES/12{return Err(invalid("原尺寸画幅异常"))}
    unsafe{std::ptr::copy_nonoverlapping(image.rgb.as_ptr(),map.0.cast::<Rgb>(),image.rgb.len());}
    Ok(())
}
pub fn master(home:&Path,work:&Path,first:&Path,map:&mut View,lines:impl Iterator<Item=io::Result<String>>)->io::Result<()>{
    let decoder=Decoder::new(home,work,false)?;
    let mut dimensions=None;
    for (index,request) in lines.enumerate(){
        let request=request?;
        if request=="QUIT"{break}
        let path=Path::new(&request);
        if !path.extension().is_some_and(|e|e.eq_ignore_ascii_case("nef"))||
            (index==0&&path!=first)||path.parent()!=first.parent(){return Err(invalid("原片回算路径异常"))}
        let (mut image,info)=decoder.frame(path)?;
        crate::shadow::linear(&mut image.rgb)?;
        let (w,h)=(image.w,image.h);
        if *dimensions.get_or_insert((w,h))!=(w,h){return Err(invalid("原尺寸画幅改变"))}
        publish_master(&image,map)?;
        println!("TM11 {index} {w} {h} {}",info.time);
        io::stdout().flush()?;
    }
    Ok(())
}

mod batch;
mod meteor;
pub fn run(home:&Path,work:&Path,path:&Path,map:&mut View,mut lines:impl Iterator<Item=io::Result<String>>,master:bool)->io::Result<()>{
    if !path.extension().is_some_and(|e|e.eq_ignore_ascii_case("nef")){return Err(invalid("请选择中心 NEF"))}
    let start=Instant::now();
    let decoder=Decoder::new(home,work,false)?;
    let (mut center,info)=decoder.frame(path)?;
    let (w,h)=(center.w,center.h);
    let small=stars::Small::from(&center,(w.max(h)/1200).clamp(2,12));
    let mut line=small.ridge(w);
    display(&center,map,false);
    unsafe{std::ptr::copy_nonoverlapping(line.as_ptr(),map.0.cast::<f32>().add(w*h),w);}
    say(format!("REF {w} {h} {} {} {} {} {} {} {}",info.iso,info.shutter,info.aperture,info.focal,
        info.temperature,info.time,start.elapsed().as_millis()))?;
    let Some(command)=lines.next().transpose()? else{return Ok(())};
    if command=="QUIT"{return Ok(())}
    // Keep the same decoder as the first output center. Batch WB is fixed on
    // its first load, even when inspecting a much later frame out of order.
    if let Some(query)=command.strip_prefix("CENTER "){
        let mut fields=query.split_ascii_whitespace();
        let offset=fields.next().and_then(|s|s.parse::<i32>().ok()).filter(|v|(0..100_000).contains(v))
            .ok_or_else(||invalid("对照帧编号无效"))?;
        let scale=fields.next().and_then(|s|s.parse::<usize>().ok()).filter(|&v|matches!(v,1|4))
            .ok_or_else(||invalid("对照帧分辨率无效"))?;
        if master||fields.next().is_some(){return Err(invalid("单帧对照指令无效"))}
        if offset!=0{
            drop(center);
            let (image,meta)=decoder.frame(&neighbor(path,offset)?)?;
            check_exposure(info,meta)?;
            if meta.time<=info.time{return Err(invalid("对照中心拍摄时间异常"))}
            center=image;
        }
        let mut image=batch::reduce(center,scale);
        crate::shadow::linear(&mut image.rgb)?;
        display(&image,map,false);
        return say(format!("CENTER {} {} {offset} {scale}",image.w,image.h))
    }
    let mut args=command.split_ascii_whitespace();
    let batch=match args.clone().next(){
        Some(version @ ("BATCH"|"BATCH16"))=>{
            args.next();
            let n=args.next().and_then(|v|v.parse::<usize>().ok()).unwrap_or_default();
            let scale=args.next().and_then(|v|v.parse::<usize>().ok()).unwrap_or_default();
            Some((n,scale,version=="BATCH16"))
        }
        _=>None,
    };
    let mut field=||args.next().and_then(|s|s.parse::<i32>().ok()).ok_or_else(||invalid("堆栈设置无效"));
    let (sky,ground,feather,verify)=(field()?,field()?,field()?,field()?==1);
    if !(0..=15).contains(&sky)||!(0..=15).contains(&ground)||sky+ground==0||!(0..=500).contains(&feather){
        return Err(invalid("请至少为天空或地景选择一组邻帧"))
    }
    let radius=sky.max(ground);
    let (count,scale)=batch.map_or((2*radius as usize+1,1),|(count,scale,_)|(count,scale));
    let protection=meteor::Protection::parse(&mut args,count,w,h,scale)?;
    if args.clone().next().is_some(){
        for v in &mut line{
            let y=args.next().and_then(|s|s.parse::<f32>().ok()).filter(|t|(0.0..=h as f32).contains(t));
            *v=y.ok_or_else(||invalid("分界线无效"))?;
        }
        if args.next().is_some(){return Err(invalid("分界线宽度异常"))}
    }
    let legacy=env::var("TC_STACK_LEGACY").as_deref()==Ok("1");
    let isolate=!legacy&&ground>0&&env::var("TC_STACK_PRE_PULSE").as_deref()!=Ok("1");
    if let Some((count,scale,modern))=batch{
        let mut plan=batch::Plan::new(count,scale,sky,ground,feather,master);
        plan.protection=protection;
        plan.legacy_quality=legacy;
        plan.isolate_lights=isolate;
        if modern||master{
            let request=lines.next().transpose()?.ok_or_else(||invalid("缺少批量窗口范围"))?;
            plan.set_windows(&request,modern)?;
        }
        return plan.run(home,path,decoder,center,info,line,map,lines)
    }
    let timer=Instant::now();
    let mut list=vec![];
    for d in 1..=radius{for k in [-d,d]{
        let file=neighbor(path,k)?;
        if !file.is_file(){return Err(invalid(&format!("缺少 {}",file.file_name().unwrap().to_string_lossy())))}
        list.push((k,file));
    }}
    let mut reference=if sky>0{stars::detect(&center,&line)}else{vec![]};
    if sky>0 && reference.len()<32{return Err(invalid("中心帧可用星点不足，请调整分界线或仅叠加地景"))}
    let gpu=Gpu::new(home,&center,&line,legacy).ok();
    let cpu=verify||gpu.is_none();
    let backend=if gpu.is_some(){"GPU"}else{"CPU"};
    say(format!("START {backend} {} {}",reference.len(),timer.elapsed().as_millis()))?;
    let mut sums=new_sums(w*h)?;
    let mut protected=None;
    let tripod=crate::ground::Outline::new(&center,&line);
    let mut legacy_seam=legacy.then(||LegacySeam::new(w,feather,sky>0&&ground>0));
    let mut interval=None;
    let mut last=[info.time;2];
    let mut spikes=Vec::new();
    let mut light=None;
    for (k,file) in list{
        let begin=Instant::now();
        say(format!("FRAME {k}"))?;
        let (mut image,meta)=decoder.frame(&file)?;
        check_info(info,meta,k,&mut interval,&mut last)?;
        let decode=begin.elapsed().as_millis();
        if k==-1 && sky>0{
            spikes=fixed_spikes(&center,&image,&line);
            suppress_spikes(&mut center,&spikes);
            if !spikes.is_empty(){reference=stars::detect(&center,&line);}
            say(format!("FIXED_COLOR_PIXELS {}",spikes.len()))?;
        }
        suppress_spikes(&mut image,&spikes);
        let (blocks,shift)=tripod.check(&image)?;
        say(format!("TRIPOD {k} {blocks} {shift:.2}"))?;
        let mut warp=Warp{curve:[0.;24],p:stars::ID.map(|x|x as f32),w:w as u32,h:h as u32,
            sky:(k.abs()<=sky) as u32,ground:(k.abs()<=ground) as u32};
        if isolate&&warp.ground!=0{
            let signature=light.get_or_insert_with(||quality::GroundLight::measure(&center,&line));
            if !signature.compatible(&quality::GroundLight::measure(&image,&line)){
                warp.ground=0;
                say(format!("GROUND_LIGHT {k}"))?;
            }
        }
        let mut report=String::from("0 0 0 0");
        if warp.sky!=0{
            let stars=stars::detect(&image,&line);
            let fit=stars::align(&reference,&stars,w,h)?;
            warp.p=fit.matrix;warp.curve=fit.curve;
            if !legacy{warp.sky=quality::sky_code(fit.p95);}
            report=format!("{} {}/{} {:.3} {:.3}",fit.used,fit.held,fit.expected,fit.p50,fit.p95);
        }
        let solve=begin.elapsed().as_millis()-decode;
        let tracks=protection.at((radius+k) as usize);
        if warp.ground!=0{
            if let Some(seam)=&mut legacy_seam{seam.add(&image,&line,tracks);}
        }
        if let Some(ref g)=gpu{g.add(&image,&line,warp,tracks,&mut protected)?;}
        if cpu{accumulate(&image,&line,&warp,tracks,&mut sums,legacy);}
        let stack=begin.elapsed().as_millis()-decode-solve;
        say(format!("FIT {k} {report} {decode} {solve} {stack} {} {:?}",meta.time,warp.p))?;
    }
    if let Some(g)=gpu{
        if verify{
            let mut other=new_sums(w*h)?;
            g.read(&mut other,protected)?;
            compare(&sums,&other,&line)?;
            sums=other;
        }else{
            g.read(&mut sums,protected)?;
        }
    }
    let noise0=if verify{[noise(&center,&line,true),noise(&center,&line,false)]}else{[0.;2]};
    let baseline:Vec<_>=if verify{reference.iter().map(|a|stars::measure(&center,a.x,a.y,8)).collect()}else{vec![]};
    let mut coverage=vec![0usize;2*radius as usize+1];
    if verify{for a in &sums{coverage[a[3] as usize]+=1;}}
    let tracks=protection.at(radius as usize);
    if let Some(seam)=legacy_seam{
        legacy_compose(&mut center,&sums,&seam,&line,sky,ground,feather,tracks);
    }else{
        compose(&mut center,&sums,&line,ground,feather,tracks);
    }
    drop(sums);
    if verify{
        say(format!("COVERAGE {coverage:?}"))?;
        quality(&center,&reference,&baseline,&line,noise0)?;
    }
    crate::shadow::linear(&mut center.rgb)?;
    display(&center,map,true);
    say(format!("DONE {backend} {} {}",timer.elapsed().as_millis(),radius*2+1))
}

#[cfg(test)]
mod tests{
    use super::*;
    #[test]
    fn only_persistent_isolated_sky_chroma_is_repaired(){
        let mut a=Image{w:64,h:64,rgb:vec![[0.01;3];4096]};
        let mut b=Image{w:64,h:64,rgb:a.rgb.clone()};
        let hot=[0.,0.,0.2];
        a.rgb[650]=hot;b.rgb[650]=hot;
        a.rgb[674]=hot;b.rgb[690]=hot;
        a.rgb[880]=[0.4;3];b.rgb[880]=[0.4;3];
        a.rgb[3434]=hot;b.rgb[3434]=hot;
        let pts=fixed_spikes(&a,&b,&[40.;64]);
        assert_eq!(pts,vec![(650,2)]);
        suppress_spikes(&mut a,&pts);
        assert_eq!(a.rgb[650],[0.01;3]);
        assert_eq!(a.rgb[674],hot);
        assert_eq!(a.rgb[3434],hot);
    }
    #[test]
    fn seam_and_independent_radii(){
        let im=Image{w:6,h:6,rgb:vec![[1.;3];36]};
        let mut sums=vec![[0.;4];36];
        let mut p=Warp{curve:[0.;24],p:stars::ID.map(|x|x as f32),w:6,h:6,sky:1,ground:0};
        p.p[5]=1.25;
        accumulate(&im,&[3.;6],&p,&[],&mut sums,false);
        assert_eq!(sums[0][3],1.);
        assert_eq!(sums[6][3],0.); // a tap touches the ground
        assert_eq!(sums[24][3],0.);
        p.ground=1;p.sky=0;
        accumulate(&im,&[3.;6],&p,&[],&mut sums,false);
        assert_eq!(sums[0][3],1.);
        assert_eq!(sums[24][3],1.);

    }
    #[test]
    fn meteor_neighbor_masks_registered_taps_and_center_opacity_is_preserved(){
        let command="M19 2 0 0.10 0.12890625 0.75 0.12890625 0.02 0 0.10 0.49609375 0.75 0.49609375 0.02";
        let protection=meteor::Protection::parse(&mut command.split_ascii_whitespace(),3,128,128,1).unwrap();
        let tracks=protection.at(0);
        let line=[64.;128];
        let mut image=Image{w:128,h:128,rgb:vec![[0.1;3];128*128]};
        let pixel=|x:usize,y:usize|y*128+x;
        let color=[0.7,0.3,0.9];
        image.rgb[pixel(21,16)]=color;
        image.rgb[pixel(20,63)]=color;
        image.rgb[pixel(20,64)]=color;
        let mut warp=Warp{curve:[0.;24],p:stars::ID.map(|x|x as f32),w:128,h:128,sky:1,ground:1};
        warp.p[2]=1.25;
        let mut sums=new_sums(128*128).unwrap();
        accumulate(&image,&line,&warp,tracks,&mut sums,false);
        assert_eq!(sums[pixel(20,16)],[0.;4]);
        assert_eq!(sums[pixel(20,24)],[0.1,0.1,0.1,1.]);
        assert_eq!(sums[pixel(20,64)],[0.7,0.3,0.9,1.]);
        assert_eq!(image.rgb[pixel(20,63)],color);
        sums[pixel(21,16)]=[0.2,0.2,0.2,2.];
        let mut center=image;
        let mut control=Image{w:128,h:128,rgb:center.rgb.clone()};
        compose(&mut control,&sums,&line,1,4,&[]);
        compose(&mut center,&sums,&line,1,4,tracks);
        assert_ne!(control.rgb[pixel(21,16)],color);
        assert_eq!(center.rgb[pixel(21,16)],color);
        assert_eq!(center.rgb[pixel(20,63)],color);
    }
    #[test]
    fn marginal_registration_suppresses_a_second_star_peak_and_preserves_coverage(){
        let (w,h)=(64,64);
        let line=[48.;64];
        let star=20*w+20;
        let ghost=star+3;
        let mut center=Image{w,h,rgb:vec![[0.01;3];w*h]};
        center.rgb[star]=[0.4;3];
        let aligned=Image{w,h,rgb:center.rgb.clone()};
        let mut offset=Image{w,h,rgb:vec![[0.01;3];w*h]};
        offset.rgb[ghost]=[0.4;3];
        let high=Warp{p:stars::ID.map(|x|x as f32),w:w as u32,h:h as u32,
            sky:quality::sky_code(0.25),ground:0,curve:[0.;24]};
        let low=Warp{sky:quality::sky_code(1.6),..high};
        let mut filtered=new_sums(w*h).unwrap();
        let mut equal=new_sums(w*h).unwrap();
        accumulate(&aligned,&line,&high,&[],&mut filtered,false);
        accumulate(&aligned,&line,&high,&[],&mut equal,false);
        accumulate(&offset,&line,&low,&[],&mut filtered,false);
        accumulate(&offset,&line,&high,&[],&mut equal,false);
        assert_eq!(filtered[ghost][3].floor(),2.);
        assert_eq!(quality::sky_weight(filtered[ghost][3]),1.25);
        let (_,coverage)=quality::sky_weights(low.sky);
        assert_eq!((30.*coverage).floor(),30.);
        assert_eq!(quality::sky_weight(30.*coverage),7.5);
        let mut control=Image{w,h,rgb:center.rgb.clone()};
        compose(&mut center,&filtered,&line,0,0,&[]);
        compose(&mut control,&equal,&line,0,0,&[]);
        assert!(center.rgb[star][0]>control.rgb[star][0]);
        assert!(center.rgb[ghost][0]-0.01<(control.rgb[ghost][0]-0.01)*0.4);
    }

    #[test]
    fn sloped_ridge_uses_the_center_and_never_averages_unregistered_sky(){
        let (w,h)=(32,64);
        let line:Vec<_>=(0..w).map(|x| x as f32+16.25).collect();
        let mut center=Image{w,h,rgb:(0..w*h).map(|i|{
            if ((i/w) as f32)<line[i%w]{[0.05;3]}else{[0.2;3]}
        }).collect()};
        let mut sums=new_sums(w*h).unwrap();
        let warp=Warp{p:stars::ID.map(|x|x as f32),w:w as u32,h:h as u32,
            sky:1,ground:1,curve:[0.;24]};
        let neighbor=Image{w,h,rgb:(0..w*h).map(|i|{
            if ((i/w) as f32)<line[i%w]{[0.06;3]}else{[0.21;3]}
        }).collect()};
        // The offset moves a source sky pixel away from its original column.
        // Near the seam it cannot reappear through an unregistered average.
        let x=10;
        let first_ground=line[x].ceil() as usize;
        let mut shifted=neighbor;
        shifted.rgb[(first_ground-1)*w+x]=[0.9;3];
        let mut warp=warp;
        warp.p[2]=2.;
        accumulate(&shifted,&line,&warp,&[],&mut sums,false);
        accumulate(&shifted,&line,&warp,&[],&mut sums,false);
        compose(&mut center,&sums,&line,1,6,&[]);
        assert_eq!(center.rgb[(first_ground-1)*w+x],[0.05;3]);
        assert_eq!(center.rgb[first_ground*w+x],[0.2;3]);
        assert!(center.rgb[(first_ground-12)*w+x][0]>0.055);
        assert!(center.rgb[(first_ground+12)*w+x][0]>0.205);
        let flat=quality::Seam::new(&[line[x];32],h,6);
        let slope=quality::Seam::new(&line,h,6);
        let (mut sloped_row,mut flat_row)=(slope.scan(),flat.scan());
        sloped_row.row(first_ground+4);
        flat_row.row(first_ground+4);
        assert!(sloped_row.strength(x)<flat_row.strength(x));
    }

    #[test]
    fn stable_sides_of_the_seam_keep_denoising_and_reject_a_bright_displacement(){
        let (w,h)=(128,64);
        let line=[32.;128];
        let mut image=Image{w,h,rgb:(0..w*h).map(|i|{
            let level=if i/w<32{0.02}else{0.004};
            [level+if (i/2)%2==0{0.0003}else{-0.0003};3]
        }).collect()};
        let mut sums:Vec<_>=(0..w*h).map(|i|{
            let level=if i/w<32{0.02}else{0.004};
            [4.*level,4.*level,4.*level,4.]
        }).collect();
        sums[31*w+40]=[0.9,0.45,0.36,4.];
        let edge=image.rgb[31*w+40];
        compose(&mut image,&sums,&line,2,12,&[]);
        assert_eq!(image.rgb[31*w+40],edge);
        for y in 28..36{
            let level=if y<32{0.02}else{0.004};
            assert!((image.rgb[y*w+60][0]-level).abs()<0.000065);
        }
    }
    #[test]
    fn fixed_ground_keeps_center_motion_and_reduces_noise_elsewhere(){
        let (w,h)=(72,64);
        let line=[18.;72];
        let mut center=Image{w,h,rgb:vec![[0.02;3];w*h]};
        let mut neighbor=Image{w,h,rgb:center.rgb.clone()};
        for y in 18..h{
            for x in 0..w{
                let i=y*w+x;
                let noise=if (x/2+y)%2==0{0.0005}else{-0.0005};
                center.rgb[i]=[0.02+noise;3];
                if (32..43).contains(&y){
                    if (18..22).contains(&x){center.rgb[i]=[0.32,0.05,0.07];}
                    if (28..32).contains(&x){neighbor.rgb[i]=[0.32,0.05,0.07];}
                }
            }
        }
        let warp=Warp{p:stars::ID.map(|x|x as f32),w:w as u32,h:h as u32,
            sky:0,ground:1,curve:[0.;24]};
        let mut sums=new_sums(w*h).unwrap();
        for _ in 0..4{accumulate(&neighbor,&line,&warp,&[],&mut sums,false);}
        let old_noise=(center.rgb[50*w+50][0]-0.02).abs();
        let old_ghost=center.rgb[37*w+29];
        compose(&mut center,&sums,&line,1,0,&[]);
        assert_eq!(center.rgb[37*w+19],[0.32,0.05,0.07]);
        assert_eq!(center.rgb[37*w+29],old_ghost);
        assert!((center.rgb[50*w+50][0]-0.02).abs()<old_noise*0.25);
    }


    #[test]
    fn registration_weights_trade_flat_noise_for_local_peak_suppression() {
        let (w,h)=(48,32);
        let line=[32.;48];
        let star=12*w+13;
        let ghost=star+3;
        let mut image=Image{w,h,rgb:vec![[0.01;3];w*h]};
        image.rgb[star]=[0.4;3];
        let warp=Warp{p:stars::ID.map(|x|x as f32),w:w as u32,h:h as u32,
            sky:1,ground:0,curve:[0.;24]};
        let levels=[(0.35,1.),(0.50,0.93),(0.60,0.83),(0.70,0.71),
            (0.80,0.60),(1.0,0.42),(1.2,0.30),(1.6,0.25)];
        let mut prev_ghost=f32::INFINITY;
        for (p95,expected_weight) in levels {
            let mut offset=Image{w,h,rgb:vec![[0.01;3];w*h]};
            offset.rgb[ghost]=[0.4;3];
            let mut result=Image{w,h,rgb:image.rgb.clone()};
            let mut sums=new_sums(w*h).unwrap();
            let sky=quality::sky_code(p95);
            let (weight,_)=quality::sky_weights(sky);
            assert!((weight-expected_weight).abs()<0.015);
            accumulate(&image,&line,&warp,&[],&mut sums,false);
            accumulate(&offset,&line,&Warp{sky,..warp},&[],&mut sums,false);
            compose(&mut result,&sums,&line,0,0,&[]);
            let primary=result.rgb[star][0]-0.01;
            let secondary=result.rgb[ghost][0]-0.01;
            let noise=(2.+weight*weight).sqrt()/(2.+weight);
            assert!(secondary<prev_ghost);
            assert!((primary+secondary-0.39).abs()<1e-6);
            assert!(noise>=1./3_f32.sqrt()-1e-7 && noise<0.64);
            println!("p95={p95:.2} weight={weight:.4} primary={primary:.5} secondary={secondary:.5} flux={:.5} noise_factor={noise:.5}",primary+secondary);
            prev_ghost=secondary;
        }
    }

    #[test]
    fn long_ground_windows_reject_sparse_color_motion_and_keep_center_flashes() {
        let (w,h)=(80,64);
        let line=[0.;80];
        let warp=Warp{p:stars::ID.map(|x|x as f32),w:w as u32,h:h as u32,
            sky:0,ground:1,curve:[0.;24]};
        let sample=|i:usize,frame:usize|->Rgb{
            let light=if i%w<40{0.008}else{0.10};
            std::array::from_fn(|k|{
                let mut seed=(i as u32+1).wrapping_mul(0x45d9f3b)
                    .wrapping_add((frame as u32+1).wrapping_mul(0x27d4eb2d))
                    .wrapping_add((k as u32+1).wrapping_mul(0x119de1f3));
                seed=(seed^(seed>>16)).wrapping_mul(0x45d9f3b);
                light+(((seed^(seed>>16))&1023) as f32/511.5-1.)*0.0008
            })
        };
        let neutral=10*w+61;
        let colored=20*w+61;
        let flash=32*w+61;
        for frames in [3,11,31] {
            for position in [0,frames-2] {
                let mut result=Image{w,h,rgb:(0..w*h).map(|i|sample(i,0)).collect()};
                result.rgb[flash]=[0.18,0.15,0.21];
                let original=result.rgb.clone();
                let mut sums=new_sums(w*h).unwrap();
                for frame in 0..frames-1 {
                    let mut neighbor=Image{w,h,rgb:(0..w*h).map(|i|sample(i,frame+1)).collect()};
                    if frame==position {
                        neighbor.rgb[neutral]=[0.30;3];
                        neighbor.rgb[colored]=[0.139,0.091,0.074];
                    }
                    accumulate(&neighbor,&line,&warp,&[],&mut sums,false);
                }
                assert_eq!(sums[neutral][3].floor(),(frames-1) as f32);
                let unfiltered=original[neutral][0]+quality::delta(
                    original[neutral],sums[neutral],(frames-1) as f32)[0];
                compose(&mut result,&sums,&line,(frames/2) as i32,0,&[]);
                assert_eq!(result.rgb[neutral],original[neutral]);
                assert_eq!(result.rgb[colored],original[colored]);
                assert_eq!(result.rgb[flash],original[flash]);
                let noise=|rgb:&[Rgb]|{
                    let errors=rgb.iter().enumerate().filter(|(i,_)|i%w<40)
                        .map(|(_,color)|(color[0]-0.008).powi(2)).sum::<f32>();
                    (errors/(40*h) as f32).sqrt()
                };
                let ratio=noise(&result.rgb)/noise(&original);
                assert!(ratio<1.15/(frames as f32).sqrt(), "{frames} {position} {ratio}");
                println!("frames={frames} outlier={position} mean={unfiltered:.6} \
                    filtered={:.6} flat_noise_ratio={ratio:.5}",result.rgb[neutral][0]);
            }
        }

        let mut flash=Image{w,h,rgb:vec![[0.15,0.18,0.21];w*h]};
        let original=flash.rgb.clone();
        let neighbor=Image{w,h,rgb:vec![[0.10,0.12,0.14];w*h]};
        let mut sums=new_sums(w*h).unwrap();
        for _ in 0..10 {accumulate(&neighbor,&line,&warp,&[],&mut sums,false);}
        compose(&mut flash,&sums,&line,5,0,&[]);
        assert_eq!(flash.rgb,original);
    }

    #[test]
    #[ignore = "requires a D3D11 device and the freshly linked stack DLL"]
    fn gpu_registration_weight_and_protected_contribution_match(){
        let home=std::env::var_os("TIMECRAFT_STACK_TEST_DLL_DIR").map(PathBuf::from)
            .expect("set TIMECRAFT_STACK_TEST_DLL_DIR to the new DLL directory");
        let (w,h)=(128,96);
        let line:Vec<_>=(0..w).map(|x|53.2+x as f32*0.16).collect();
        let image=Image{w,h,rgb:(0..w*h).map(|i|{
            let level=(i%79) as f32/197.;
            [level,level*0.52,level*0.31]
        }).collect()};
        let command="M19 1 0 0.10 0.1484375 0.75 0.1484375 0.02";
        let protection=meteor::Protection::parse(&mut command.split_ascii_whitespace(),3,w,h,1).unwrap();
        let mut p=stars::ID.map(|x|x as f32);
        p[2]=1.25;
        p[5]=-0.625;
        for legacy in [false,true]{
            let gpu=Gpu::new(&home,&image,&line,legacy).unwrap();
            let mut cpu=new_sums(w*h).unwrap();
            let mut other=new_sums(w*h).unwrap();
            let mut protected=None;
            for (frame,(p95,tracks)) in [(0.4,&[][..]),(0.68,&[][..]),(0.81,&[][..]),(1.6,protection.at(0))].into_iter().enumerate(){
                let sky=if legacy{1}else{quality::sky_code(p95)};
                let warp=Warp{p,w:w as u32,h:h as u32,sky,ground:1,curve:[0.;24]};
                let mut input=Image{w,h,rgb:image.rgb.clone()};
                for y in 66..81 {
                    for x in 23..42 {
                        input.rgb[y*w+x][frame%3]+=frame as f32*0.03;
                    }
                }
                accumulate(&input,&line,&warp,tracks,&mut cpu,legacy);
                gpu.add(&input,&line,warp,tracks,&mut protected).unwrap();
            }
            assert_eq!(protected.is_some(),legacy);
            gpu.read(&mut other,protected).unwrap();
            assert!(cpu.iter().zip(&other).all(|(a,b)|a[3].floor()==b[3].floor()));
            assert!(compare(&cpu,&other,&line).is_ok());
        }
    }

    #[test]
    #[ignore = "requires a D3D11 device and the freshly linked stack DLL"]
    fn gpu_ring_resets_rejects_stale_keys_and_matches_full_upload(){
        let home=PathBuf::from(env::var_os("TIMECRAFT_STACK_TEST_DLL_DIR").unwrap());
        let (w,h)=(137usize,517usize);
        let line:Vec<_>=(0..w).map(|x|213.2+(x%70) as f32).collect();
        let image=|k:usize|Image{w,h,rgb:(0..w*h).map(|i|{
            let v=(i%137+k) as f32/240.;
            [v*0.75,v,v+0.02]
        }).collect()};
        for terrain in [false,true]{
            let gpu=Gpu::open(&home,w,h,&line,false).unwrap();
            assert!(gpu.reserve(3,terrain));
            let warp=Warp{p:stars::ID.map(|x|x as f32),w:w as u32,h:h as u32,sky:if terrain{0}else{5},
                ground:1,curve:[0.;24]};
            for k in 0..7{
                gpu.reset().unwrap();
                let mut sums=new_sums(w*h).unwrap();
                for i in k..k+3{
                    let im=image(i);
                    if terrain{gpu.keep_ground(i,Some(&im)).unwrap();}
                    gpu.add_slot((!terrain).then_some(&im),Some(i),&line,warp,&[],&mut None).unwrap();
                    accumulate(&im,&line,&warp,&[],&mut sums,false);
                }
                let mut out=vec![[1.;4];w*h];
                gpu.read(&mut out,None).unwrap();
                compare(&sums,&out,&line).unwrap();
                if terrain&&k>0{
                    assert!(gpu.add_slot(None,Some(k-1),&line,warp,&[],&mut None).is_err());
                }
            }
        }
    }

    #[test]
    fn file_range_and_duplicate_times(){
        let p=Path::new("星空_0058.NEF");
        assert_eq!(neighbor(p,-5).unwrap(),Path::new("星空_0053.NEF"));
        assert!(neighbor(Path::new("sky.nef"),-2).is_err());
        let a=Info{time:1000,..Info::default()};
        let mut last=[a.time;2];
        let mut interval=None;
        assert!(check_info(a,a,-1,&mut interval,&mut last).is_err());
        let mut interval=Some(17.);
        assert!(check_info(a,Info{time:1034,..a},1,&mut interval,&mut last).is_err());
        for k in 1..=10{
            for offset in [-k,k]{
                let frame=Info{time:a.time+17*offset as i64,..a};
                check_info(a,frame,offset,&mut interval,&mut last).unwrap();
            }
        }
        for time in [1170,1204]{
            assert!(check_info(a,Info{time,..a},11,&mut interval,&mut last).is_err());
        }
        assert_eq!(std::mem::size_of::<Info>(),48);
        assert_eq!(std::mem::size_of::<Warp>(),144);
    }
}

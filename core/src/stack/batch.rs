//! One RAW session, one fixed mask and one reference white balance per
//! sequence. Keep only overlapping exposures. Never cache a rendered stack.
use super::*;
use std::{collections::HashMap,sync::Arc,time::Duration};
mod pipeline;

#[derive(Default)]
struct Stages{
    tripod:Duration,spikes:Duration,detect:Duration,reduce:Duration,align:Duration,
    setup:Duration,add:Duration,readback:Duration,compose:Duration,display:Duration,ack:Duration,
    reloaded:usize,min_cache:usize,
}
fn timed<T>(total:&mut Duration,f:impl FnOnce()->T)->T{
    let start=Instant::now();
    let result=f();
    *total+=start.elapsed();
    result
}

use std::ops::Range;

enum Windows{Legacy,Strict,Auto,Exact(Vec<usize>)}
pub(super) struct Plan{
    range:Option<Range<usize>>,windows:Windows,master:bool,picks:Option<Vec<usize>>,
    count:usize,scale:usize,sky:i32,ground:i32,feather:i32,
    pub(super) protection:meteor::Protection,
    pub(super) legacy_quality:bool,
    pub(super) isolate_lights:bool,
}

fn emit(s:String)->io::Result<()> {println!("TS6 {s}");io::stdout().flush()}

// Keep the full-resolution boundary verbatim. At proxy scale, a block
// belongs to the ground only when a native pixel center touches it.
fn proxy_line(line:&[f32],s:usize,h:usize,legacy:bool)->Vec<f32>{
    if legacy{
        return line.chunks(s).map(|xs|(xs.iter().copied().fold(f32::INFINITY,f32::min)/s as f32).floor()).collect()
    }
    if s==1{return line.to_vec()}
    line.chunks(s).map(|xs|{
        let first_ground=xs.iter().copied().fold(f32::INFINITY,f32::min).ceil() as usize;
        if first_ground>=h{h.div_ceil(s) as f32}else{(first_ground/s) as f32}
    }).collect()
}

pub(super) fn reduce(mut im:Image,s:usize)->Image{
    if s==1{im.rgb.shrink_to_fit();return im}
    let (w,h)=(im.w.div_ceil(s),im.h.div_ceil(s));
    let mut rgb=vec![[0.;3];w*h];
    bands(&mut rgb,|i,p|{
        let (x,y)=(i%w*s,i/w*s);
        let (end,bottom)=((x+s).min(im.w),(y+s).min(im.h));
        for j in y..bottom{for row in &im.row(j)[x..end]{
            for c in 0..3{p[c]+=row[c];}
        }}
        for c in p{*c/=((end-x)*(bottom-y)) as f32;}
    });
    Image{w,h,rgb}
}

// Conjugate the reference -> source transform about pixel centres. Pixel
// (0,0) at 1/4 scale is centred on (1.5,1.5) of the full resolution image.
fn rescale(p:[f32;8],s:usize)->[f32;8]{
    if s==1{return p}
    let s=s as f64;
    let a=(s-1.)/2.;
    let [xx,xy,x,yx,yy,y,u,v]=p.map(f64::from);
    let z=1.+a*(u+v);
    [xx-a*u,xy-a*v,(x+a*(xx+xy-z))/s,yx-a*u,yy-a*v,(y+a*(yx+yy-z))/s,s*u,s*v].map(|n|(n/z) as f32)
}

#[repr(C)]
#[derive(Default)]
struct Memory{len:u32,load:u32,physical:u64,free:u64,commit:u64,available:u64,rest:[u64;3]}
fn memory()->Option<Memory>{
    #[link(name="kernel32")]
    extern "system"{fn GlobalMemoryStatusEx(status:*mut Memory)->i32;}
    let mut m=Memory{len:std::mem::size_of::<Memory>() as u32,..Memory::default()};
    (unsafe{GlobalMemoryStatusEx(&mut m)}!=0).then_some(m)
}
enum Pressure{Release(usize),Hold,Recover(usize)}
impl Memory{
    fn pressure(&self)->Pressure{
        // Use distinct low and high levels so ordinary scratch allocations
        // cannot toggle the steady-state working set on every exposure.
        if self.free<2_000_000_000||self.available<3_000_000_000{
            Pressure::Release(3_500_000_000u64.saturating_sub(self.free)
                .max(4_500_000_000u64.saturating_sub(self.available)) as usize)
        }else if self.free>=6_000_000_000&&self.available>=7_000_000_000{
            // Recover in bytes, not in frame counts. Leave at least half
            // the surplus above both margins free for other processes.
            let spare=(self.free-4_000_000_000).min(self.available-5_000_000_000);
            Pressure::Recover((spare/2).min(4_000_000_000) as usize)
        }
        else{Pressure::Hold}
    }
}
// Account only for the overlapping linear frames. Reserve headroom for
// rtengine's native scratch space, the viewer, readback and the accumulator.
fn cache_budget(master:bool)->usize{
    let budget=if let Some(m)=memory(){
        // In a master export the viewer's RGB16 buffers, grading scratch and
        // the 4K encoder all grow after the first window has been filled.
        let reserve=if master{9_000_000_000}else{5_000_000_000};
        (m.physical/2).min(m.free.min(m.available).saturating_sub(reserve))
    }else{2_000_000_000};
    // Reproducible memory-pressure tests. Never exceed the measured limit.
    let cap=env::var("TIMECRAFT_STACK_CACHE_MB").ok().and_then(|s|s.parse::<u64>().ok())
        .map_or(u64::MAX,|mb|mb.saturating_mul(1_000_000));
    budget.min(cap) as usize
}
fn retain_range(o:usize,r:usize,slots:usize,devices:usize)->Range<usize>{
    // The D3D rings hold the oldest part of the overlap. Anchor there
    // even with a zero host budget. Centering a partial range instead
    // discards usable device-only frames without releasing any RAM.
    let first=if devices!=0{o+1}else{o+r+1-slots.div_ceil(2)};
    first..first+slots
}

#[derive(Clone)]
struct Catalog{stars:Arc<Vec<Star>>,info:Info,weak:bool,light:Option<Arc<quality::GroundLight>>}
// Only exposures behind the next center may be stored without a full
// host image. A future center always keeps the complete RGB32F plane.
enum Pixels{Full(Image),Ground(Vec<Rgb>),Device}
struct Shot{pixels:Pixels,catalog:Catalog}
struct NextWindow{
    live:usize,
    retained:Range<usize>,
    frames:HashMap<usize,Arc<Shot>>,
}
impl Shot{
    fn image(&self)->Option<&Image>{
        if let Pixels::Full(ref im)=self.pixels{Some(im)}else{None}
    }
    fn full(&self)->io::Result<&Image>{
        self.image().ok_or_else(||invalid("全幅缓存帧缺失"))
    }
}

// Once a past frame leaves the maximum sky window only fixed, integer
// ground samples are ever read. Row offsets are shared across all frames.
// Feathering is applied to the center after accumulation, never to a tap.
struct GroundRows{extra:usize,top:usize,offsets:Vec<usize>}
impl GroundRows{
    fn new(line:&[f32],h:usize,extra:usize)->Self{
        let mut offsets=vec![0;h+1];
        for &edge in line{offsets[(edge.ceil() as usize).min(h)]+=1;}
        let top=offsets.iter().position(|&n|n!=0).unwrap_or(h);
        let (mut cols,mut pixels)=(0,0);
        for value in &mut offsets{
            cols+=*value;
            *value=pixels;
            pixels+=cols;
        }
        Self{extra,top,offsets}
    }
    fn len(&self)->usize{*self.offsets.last().unwrap()}
    fn pack(&self,shot:&mut Arc<Shot>,line:&[f32])->io::Result<()>{
        if matches!(shot.pixels,Pixels::Ground(_)){return Ok(())}
        let image=shot.full()?;
        let mut ground=Vec::new();
        ground.try_reserve_exact(self.len()).map_err(|_|invalid("地景缓存内存不足"))?;
        for y in self.top..image.h{
            let src=image.row(y);
            if self.offsets[y+1]-self.offsets[y]==image.w{ground.extend_from_slice(src);}
            else{
                for (&edge,&p) in line.iter().zip(src){
                    if y as f32>=edge{ground.push(p);}
                }
            }
        }
        if ground.len()!=self.len(){return Err(invalid("地景缓存范围异常"))}
        *shot=Arc::new(Shot{pixels:Pixels::Ground(ground),catalog:shot.catalog.clone()});
        Ok(())
    }
    fn add(&self,shot:&Shot,line:&[f32],sums:&mut[Sum])->io::Result<()>{
        let (src,packed)=match &shot.pixels{
            Pixels::Ground(data) if data.len()==self.len()=>(data.as_slice(),true),
            Pixels::Full(image) if image.rgb.len()==sums.len()=>(image.rgb.as_slice(),false),
            _=>return Err(invalid("地景缓存不可用")),
        };
        let w=line.len();
        let rows=(self.offsets.len()-1-self.top).div_ceil(6);
        if rows==0{return Ok(())}
        thread::scope(|scope|{
            for (band,part) in sums[self.top*w..].chunks_mut(rows*w).enumerate(){
                scope.spawn(move||{
                    for (j,row) in part.chunks_exact_mut(w).enumerate(){
                        let y=self.top+band*rows+j;
                        let mut at=self.offsets[y];
                        for (x,(sum,&edge)) in row.iter_mut().zip(line).enumerate(){
                            if (y as f32)<edge{continue}
                            let rgb=src[if packed{at}else{y*w+x}];
                            at+=1;
                            sum[3]=quality::ground_coverage(*sum,rgb);
                            for c in 0..3{sum[c]+=rgb[c];}
                        }
                        debug_assert_eq!(at,self.offsets[y+1]);
                    }
                });
            }
        });
        Ok(())
    }
}
#[derive(Default)]
struct Session {
    gpu:Option<Gpu>,
    proxies:usize,
    terrain:usize,
    recent:usize,
    cpu_ground:Option<GroundRows>,
    pressure:Option<Box<dyn Fn()->Pressure>>,
    overlap:bool,
}
impl Session{
    fn devices(&self)->usize{self.terrain+self.recent}
    fn host(&self,keep:usize)->usize{keep.saturating_sub(self.devices())}
    fn compact(&self,r:usize,keep:usize)->usize{
        self.cpu_ground.as_ref().map_or(0,|g|keep.div_ceil(2).saturating_sub(r-g.extra))
    }
    fn host_bytes(&self,r:usize,keep:usize,bytes:usize)->usize{
        let cropped=self.compact(r,keep);
        (self.host(keep)-cropped)*bytes+cropped*self.cpu_ground.as_ref().map_or(0,|g|g.len()*size_of::<Rgb>())
    }
    fn retain(&self,r:usize,budget:usize,bytes:usize)->usize{
        (0..=2*r).rev().find(|&k|self.host_bytes(r,k,bytes)<=budget).unwrap_or(0)
    }
    fn store(&self,index:usize,r:usize,i:usize,frame:&mut Arc<Shot>)->io::Result<()>{
        let gpu=self.gpu.as_ref().ok_or_else(||invalid("未初始化显存缓存"))?;
        let edge=r-self.terrain;
        if i<=index-edge{
            if frame.image().is_some()||i==index-edge{gpu.keep_ground(i,frame.image())?;}
        }else if let Some(image)=frame.image(){gpu.pin(i,image)?;}
        if frame.image().is_some(){*frame=Arc::new(Shot{pixels:Pixels::Device,catalog:frame.catalog.clone()});}
        Ok(())
    }
    fn transfer(&self,index:usize,r:usize,next:&mut HashMap<usize,Arc<Shot>>)->io::Result<()>{
        if self.terrain+self.recent==0||next.is_empty(){return Ok(())}
        // Process the oldest exposure first. Promote it to the compact
        // terrain ring before reusing the same full slot for a newer frame.
        for i in index+1-r..=index-r+self.terrain+self.recent{
            if let Some(frame)=next.get_mut(&i){self.store(index,r,i,frame)?;}
        }
        Ok(())
    }
}
impl Plan{
    pub(super) fn new(count:usize,scale:usize,sky:i32,ground:i32,feather:i32,master:bool)->Self{
        Self{range:None,windows:Windows::Legacy,master,picks:None,count,scale,sky,ground,feather,legacy_quality:false,isolate_lights:true,
            protection:meteor::Protection::default()}
    }
    pub(super) fn set_windows(&mut self,request:&str,modern:bool)->io::Result<()>{
        let mut fields=request.split_ascii_whitespace();
        if modern&&fields.next()!=Some("WINDOWS"){return Err(invalid("缺少 WINDOWS 窗口设置"))}
        let mut bound=||fields.next().and_then(|v|v.parse::<usize>().ok()).ok_or_else(||invalid("批量窗口范围无效"));
        let span=bound()?..bound()?;
        self.picks=None;
        self.range=Some(span);
        let outputs=self.frames()?;
        self.windows=if modern{
            match (self.master,fields.next()){
                (false,Some("0"))=>Windows::Strict,
                (false,Some("1"))=>Windows::Auto,
                (true,Some("0"))=>{
                    let radii=fields.by_ref().take(outputs).map(|v|v.parse::<usize>().ok()
                        .filter(|&r|r<=self.sky as usize).ok_or_else(||invalid("回算天空半径无效")))
                        .collect::<io::Result<Vec<_>>>()?;
                    if radii.len()!=outputs{return Err(invalid("缺少回算天空半径"))}
                    Windows::Exact(radii)
                }
                // Only the full-resolution worker may request a sparse or reversed
                // sequence. Duplicates in slow motion reuse one graded image upstream.
                (true,Some("2"))=>{
                    let span=self.output_range();
                    let n=fields.next().and_then(|s|s.parse::<usize>().ok())
                        .filter(|n|*n>0&&*n<=outputs).ok_or_else(||invalid("抽帧数量无效"))?;
                    let mut picks=Vec::with_capacity(n);
                    let mut radii=Vec::with_capacity(n);
                    for _ in 0..n{
                        picks.push(fields.next().and_then(|s|s.parse::<usize>().ok())
                            .filter(|o|span.contains(o)).ok_or_else(||invalid("抽帧范围无效"))?);
                        radii.push(fields.next().and_then(|s|s.parse::<usize>().ok())
                            .filter(|&r|r<=self.sky as usize).ok_or_else(||invalid("抽帧天空半径无效"))?);
                    }
                    if !picks.windows(2).all(|p|p[0]<p[1])&&!picks.windows(2).all(|p|p[0]>p[1]){
                        return Err(invalid("抽帧顺序无效"))
                    }
                    self.picks=Some(picks);
                    Windows::Exact(radii)
                }
                _=>return Err(invalid("批量窗口模式无效")),
            }
        }else{Windows::Legacy};
        if fields.next().is_some(){return Err(invalid("多余的批量窗口设置"))}
        Ok(())
    }
    fn order(&self)->std::borrow::Cow<'_,[usize]>{
        match &self.picks{
            Some(chosen)=>std::borrow::Cow::Borrowed(chosen),
            None=>std::borrow::Cow::Owned(self.output_range().collect())
        }
    }
    fn output_range(&self)->Range<usize>{
        self.range.clone().unwrap_or_else(||0..self.count-2*self.sky.max(self.ground) as usize)
    }
    fn frames(&self)->io::Result<usize>{
        let r=self.sky.max(self.ground) as usize;
        if self.count>100_000||self.count<=2*r||!matches!(self.scale,1|4){
            return Err(invalid("批量输入不足一个完整窗口或尺寸无效"))
        }
        let count=self.count-2*r;
        let span=self.output_range();
        if self.master&&self.scale!=1{return Err(invalid("回算只支持全分辨率"))}
        if span.is_empty()||span.end>count{return Err(invalid("批量窗口范围超出序列"))}
        Ok(self.picks.as_ref().map_or(span.len(),Vec::len))
    }
    pub(super) fn run(&self,home:&Path,path:&Path,decoder:Decoder,first:Image,info:Info,
        raw_line:Vec<f32>,map:&mut View,mut replies:impl Iterator<Item=io::Result<String>>)->io::Result<()>{
        let clock=Instant::now();
        let outputs=self.frames()?;
        let r=self.sky.max(self.ground) as usize;
        let (w,h)=(first.w.div_ceil(self.scale),first.h.div_ceil(self.scale));
        let bytes=w*h*12;
        let line=proxy_line(&raw_line,self.scale,first.h,self.legacy_quality);
        let setup=Instant::now();
        let mut session=Session{gpu:Gpu::open(home,w,h,&line,self.legacy_quality).ok(),..Session::default()};
        let budget=cache_budget(self.master);
        let setting=env::var("TIMECRAFT_BATCH_MODE").unwrap_or_default();
        let continuous=self.picks.is_none();
        let extra=r-self.sky as usize;
        // At full size, budget for the left frame held while testing its partner.
        let paired=self.scale==1&&self.sky>0&&matches!(self.windows,Windows::Auto);
        let cache=budget.saturating_sub(bytes*usize::from(paired));
        if let Some(gpu)=session.gpu.as_ref().filter(|_|outputs>1&&continuous&&!self.legacy_quality
            &&env::var("TIMECRAFT_GPU_CACHE").as_deref()!=Ok("0")){
            if self.scale==4&&cache/bytes>=2*r&&gpu.reserve(2*r+1,false){
                session.proxies=2*r+1;
            }else if self.scale==1{
                if self.sky>0&&extra>0&&gpu.reserve(extra,true){session.terrain=extra;}
                session.recent=gpu.reserve_recent(r-session.terrain);
            }
        }
        if session.gpu.is_none()&&outputs>1&&continuous&&!self.legacy_quality&&self.scale==1&&extra>0
            &&env::var("TIMECRAFT_CPU_GROUND_CACHE").as_deref()!=Ok("0"){
            session.cpu_ground=Some(GroundRows::new(&line,h,extra));
        }
        let keep=if outputs>1{session.retain(r,cache,bytes)}else{0};
        let cached_bytes=session.host_bytes(r,keep,bytes);
        if continuous&&cached_bytes>=512_000_000{
            session.pressure=Some(Box::new(||memory().map_or(Pressure::Hold,|m|m.pressure())));
        }
        let headroom=cache>=1_000_000_000+cached_bytes;
        session.overlap=self.master&&continuous&&outputs>1&&headroom&&setting!="serial"&&
            session.gpu.is_some()&&!self.legacy_quality&&env::var("TIMECRAFT_GRADE_OVERLAP").as_deref()!=Ok("0");
        let mut t=Stages::default();
        t.setup=setup.elapsed();
        let pixels=first.w*first.h;
        let mut baseline=[0u64;4];
        // Snapshot before transferring the only decoder. Exclude the reference
        // from all four counters, matching the scope of DecodeMs.
        unsafe{(decoder.timing)(baseline.as_mut_ptr())}
        let options=pipeline::Options::new(continuous,headroom,&setting,session.devices());
        let ((decoded,backend),m)=pipeline::run(|p,b|{
            // The native call needs space for its output and scratch even
            // after all overlap has been released. Fail before overcommit.
            if memory().is_some_and(|m|m.available<(pixels*24+400_000_000) as u64){
                return Err(pipeline::insufficient_commit())
            }
            decoder.frame_buffered(p,pixels,b)
        },path,r,self.output_range(),keep,options,|fetch|
            self.render(first,info,raw_line,&session,map,&mut replies,keep,fetch,&mut t,stars::align,emit))?;
        let mut raw=[0u64;4];
        // tc_timing_v7 writes four cumulative microsecond counters. Both
        // producers have joined and the decoder DLL is still alive.
        unsafe{(decoder.timing)(raw.as_mut_ptr())}
        let ms=[clock.elapsed(),m.read,m.decode,m.wait,t.tripod,t.spikes,t.detect,t.reduce,t.align,
            t.setup,t.add,t.readback,t.compose,t.display,t.ack].map(|v|v.as_millis());
        let counters=ms.into_iter().chain(raw.into_iter().zip(baseline).map(|(n,b)|((n-b)/1000) as u128))
            .map(|n|n.to_string()).collect::<Vec<_>>().join(" ");
        emit(format!("PERF {} {} {} {counters} {} {} {} {} {} {cached_bytes} {} {}",m.mode,m.warmed,m.bytes,
            session.host(keep),session.proxies,session.terrain,session.recent,session.compact(r,keep),t.reloaded,t.min_cache))?;
        emit(format!("DONE {outputs} {decoded} {backend}"))
    }
    fn render(&self,first:Image,info:Info,raw_line:Vec<f32>,session:&Session,map:&mut View,
        replies:&mut impl Iterator<Item=io::Result<String>>,keep:usize,
        fetch:&mut pipeline::Fetch<'_>,t:&mut Stages,
        align:impl Fn(&[Star],&[Star],usize,usize)->io::Result<stars::Registration>,
        mut emit:impl FnMut(String)->io::Result<()>)->io::Result<(usize,&'static str)>{
        let r=self.sky.max(self.ground) as usize;
        let (rw,rh)=(first.w,first.h);
        let s=self.scale;
        let (w,h)=(rw.div_ceil(s),rh.div_ceil(s));
        let line=proxy_line(&raw_line,s,rh,self.legacy_quality);
        let feather=(self.feather+s as i32-1)/s as i32;
        let tripod=timed(&mut t.tripod,||crate::ground::Outline::new(&first,&raw_line));
        let mut cache=HashMap::new();
        let mut catalogs=HashMap::<usize,Catalog>::new();
        let mut decoded=2;
        let mut last=[info.time;2];
        let mut interval=None;
        // Retain compact registration data for the whole active range.
        emit(format!("LOAD {r}"))?;
        let (previous,meta)=fetch(r-1,false)?;
        check_info(info,meta,-1,&mut interval,&mut last)?;
        let mut reference_interval=interval;
        let spikes=if self.sky>0{timed(&mut t.spikes,||fixed_spikes(&first,&previous,&raw_line))}else{vec![]};
        // Preserve the original WB, tripod check and fixed sensor defects
        // even when a range begins in the middle of a sequence.
        let ordered=self.order();
        let sampled=self.picks.is_some();
        let start=ordered[0];
        let mut initial=(start==0).then_some((first,info));
        let mut prev=(start==0).then_some((previous,meta));
        let gpu=session.gpu.as_ref();
        let backend=if gpu.is_some(){"GPU"}else{"CPU"};
        let mut sums=new_sums(w*h)?;
        let auto=matches!(self.windows,Windows::Auto);
        let modern=!matches!(self.windows,Windows::Legacy);
        let mut wait_ack=|n:usize|->io::Result<()>{
            if replies.next().transpose()?.as_deref()!=Some(&format!("ACK {n}")){
                return Err(invalid("未确认本帧写入，已停止序列"))
            }
            Ok(())
        };
        let mut pending_ack=None;
        let bytes=w*h*size_of::<Rgb>();
        let mut live=keep;
        let devices=session.devices();
        t.min_cache=session.host_bytes(r,keep,bytes);
        let render=ordered.iter().enumerate().try_for_each(|(ordinal,&o)|->io::Result<()>{
            let index=o+r;
            let next_output=ordered.get(ordinal+1).copied();
            if live<keep{
                if let Some(Pressure::Recover(extra))=session.pressure.as_ref().map(|read|read()){
                    // Refill only from frames needed for this output.
                    let budget=session.host_bytes(r,live,bytes).saturating_add(extra);
                    live=keep.min(session.retain(r,budget,bytes));
                }
            }
            let retained=match next_output{
                Some(k) if sampled=>{
                    let lo=o.max(k);
                    let hi=o.min(k)+2*r+1;
                    let n=keep.min(hi.saturating_sub(lo));
                    let first=(k+r).saturating_sub(n/2).min(hi-n).max(lo);
                    first..first+n
                }
                Some(_)=>retain_range(o,r,live,devices),
                None=>0..0
            };
            let predicted=if ordinal>0&&!sampled{retain_range(o-1,r,keep,devices)}else{0..0};
            let mut next=NextWindow{live,retained,frames:HashMap::new()};
            let mut get=|i:usize,cache:&mut HashMap<usize,Arc<Shot>>,next:&mut NextWindow,
                         emit:&mut dyn FnMut(String)->io::Result<()>|->io::Result<Arc<Shot>>{
                let mut release=|need:usize,cache:&mut HashMap<usize,Arc<Shot>>,next:&mut NextWindow|{
                    let budget=session.host_bytes(r,next.live,bytes).saturating_sub(need);
                    next.live=session.retain(r,budget,bytes).min(next.live);
                    t.min_cache=t.min_cache.min(session.host_bytes(r,next.live,bytes));
                    let remaining=retain_range(o,r,next.live,devices);
                    // The exiting left exposure may still need its last contribution.
                    // A device key costs no host image, so preserve it until last use.
                    cache.retain(|key,shot|matches!(shot.pixels,Pixels::Device)||remaining.contains(key));
                    if next_output.is_some(){
                        next.retained=remaining;
                        next.frames.retain(|key,_|next.retained.contains(key));
                    }
                };
                // A missing center can need a full decode before the first neighbor.
                if next.live>devices&&!sampled&&(i!=index||initial.is_none()&&!cache.contains_key(&i)){
                    if let Some(Pressure::Release(need))=session.pressure.as_ref().map(|read|read()){
                        release(need,cache,next);
                    }
                }
                if let Some(frame)=cache.remove(&i){return Ok(frame)}
                if initial.is_none()&&prev.is_none(){emit(format!("LOAD {}",i+1))?;}
                let (mut raw,meta)=if i==r&&initial.is_some(){initial.take().unwrap()}else{
                    if i==r-1&&prev.is_some(){prev.take().unwrap()}else{
                        decoded+=1;
                        let evicted=predicted.contains(&i);
                        t.reloaded+=usize::from(evicted);
                        match fetch(i,evicted){
                            // A queued guard can reflect pressure before our most recent
                            // release. Reclaim all optional host overlap and recheck once.
                            Err(e) if !sampled&&keep>devices&&pipeline::guarded(&e)=>{
                                release(usize::MAX,cache,next);
                                fetch(i,true)?
                            }
                            result=>result?,
                        }
                    }
                };
                let catalog=if let Some(old)=catalogs.get(&i){
                    if old.info.time!=meta.time||meta.width!=info.width||meta.height!=info.height||
                        meta.shutter!=info.shutter||meta.iso!=info.iso||meta.aperture!=info.aperture||meta.focal!=info.focal{
                        return Err(invalid("重读时原片发生变化"))
                    }
                    timed(&mut t.spikes,||suppress_spikes(&mut raw,&spikes));
                    old.clone()
                }else{
                    let delta=i as i32-(start+r) as i32;
                    if sampled{
                        check_exposure(info,meta)?;
                        if i.cmp(&r)!=meta.time.cmp(&info.time){return Err(invalid("抽帧拍摄时间异常"))}
                    }else if delta==0&&start>0{
                        check_exposure(info,meta)?;
                        if meta.time<=info.time{return Err(invalid("回算中心拍摄时间异常"))}
                        last=[meta.time;2];
                    }else if delta!=0&&(start>0||i!=r-1){
                        check_info(info,meta,delta,&mut interval,&mut last)?;
                    }
                    let weak=i!=r&&timed(&mut t.tripod,||tripod.check(&raw))?.0<3;
                    let needed=self.sky>0&&i+self.sky as usize>=r&&i<self.count-r+self.sky as usize;
                    timed(&mut t.spikes,||suppress_spikes(&mut raw,&spikes));
                    let stars=if needed{timed(&mut t.detect,||stars::detect(&raw,&raw_line))}else{vec![]};
                    let light=(self.ground>0&&self.isolate_lights&&!self.legacy_quality)
                        .then(||Arc::new(quality::GroundLight::measure(&raw,&raw_line)));
                    let data=Catalog{stars:Arc::new(stars),info:meta,weak,light};
                    catalogs.insert(i,data.clone());
                    data
                };
                Ok(Arc::new(Shot{pixels:Pixels::Full(timed(&mut t.reduce,||reduce(raw,s))),catalog}))
            };
            let center=get(index,&mut cache,&mut next,&mut emit)?;
            let mut adjacent=[center.catalog.info.time;2];
            if next.retained.contains(&index){next.frames.insert(index,Arc::clone(&center));}
            if ordinal!=0{
                if let Some(g)=gpu{timed(&mut t.setup,||g.reset())?;}
                else{sums.fill([0.;4]);}
            }
            let mut legacy_seam=self.legacy_quality.then(||LegacySeam::new(w,feather,self.sky>0&&self.ground>0));
            let mut protected=None;
            let mut max_p95=0f64;
            let mut weak=usize::from(center.catalog.weak);
            let requested_sky=match &self.windows{
                Windows::Exact(radii)=>radii[ordinal],
                _=>self.sky as usize,
            };
            let mut actual_sky=requested_sky;
            let mut failed_input=0;
            let mut pending:Option<(usize,Arc<Shot>,Warp,f64)>=None;
            let mut ground_mask=1u32<<self.ground;
            let mut initial_transfers=Duration::ZERO;
            let mut add=|input:usize,frame:&Shot,mut warp:Warp,p95:f64|->io::Result<()>{
                if warp.ground!=0{
                    if let (Some(a),Some(b))=(&center.catalog.light,&frame.catalog.light){
                        if !a.compatible(b){warp.ground=0;}
                    }
                    if warp.ground!=0{ground_mask|=1u32<<(input+self.ground as usize-index);}
                }
                if warp.sky==0&&warp.ground==0{return Ok(())}
                let began=Instant::now();
                if warp.sky!=0{max_p95=max_p95.max(p95);}
                let tracks=self.protection.at(input);
                if warp.ground!=0{
                    if let Some(seam)=&mut legacy_seam{seam.add(frame.full()?,&line,tracks);}
                }
                if let Some(g)=gpu{
                    let key=(session.proxies!=0||frame.image().is_none()).then_some(input);
                    g.add_slot(frame.image(),key,&line,warp,tracks,&mut protected)?;
                }else if let Some(rows)=session.cpu_ground.as_ref().filter(|_|warp.sky==0){
                    rows.add(frame,&line,&mut sums)?;
                }else{accumulate(frame.full()?,&line,&warp,tracks,&mut sums,self.legacy_quality);}
                t.add+=began.elapsed();
                Ok(())
            };
            for d in 1..=r{for i in [index-d,index+d]{
                let mut frame=get(i,&mut cache,&mut next,&mut emit)?;
                // The initial window has no older GPU keys to overwrite.
                // Offload immediately, avoiding a peak of 31 full images.
                if ordinal==0&&i!=o+session.terrain&&i<=o+session.terrain+session.recent&&next.retained.contains(&i){
                    timed(&mut initial_transfers,||session.store(index,r,i,&mut frame))?;
                }
                if let Some(rows)=&session.cpu_ground{
                    // Already outside even the maximum sky radius. Compact
                    // immediately so the first window never holds 31 full NEFs.
                    if i<o+rows.extra&&next.retained.contains(&i){
                        timed(&mut initial_transfers,||rows.pack(&mut frame,&line))?;
                    }
                }
                // Validate both sides even when a reverse or fast cut reuses a frame
                // cached for a different source window.
                if sampled{
                    check_info(center.catalog.info,frame.catalog.info,i as i32-index as i32,&mut reference_interval,&mut adjacent)?;
                }
                weak+=usize::from(frame.catalog.weak);
                let mut warp=Warp{p:stars::ID.map(|x|x as f32),w:w as u32,h:h as u32,
                    sky:0,ground:(d<=self.ground as usize) as u32,curve:[0.;24]};
                let mut p95=0.;
                if d<=requested_sky{
                    match timed(&mut t.align,||align(&center.catalog.stars,&frame.catalog.stars,rw,rh)){
                        Ok(fit) if d<=actual_sky=>{
                            warp.sky=if self.legacy_quality{1}else{quality::sky_code(fit.p95)};
                            warp.p=rescale(fit.matrix,s);
                            warp.curve=fit.curve.map(|c|c/s as f32);
                            p95=fit.p95;
                        }
                        Ok(_)=>(),
                        Err(e) if auto&&stars::can_shorten(&e)=>{
                            if failed_input==0{
                                failed_input=i+1;
                                actual_sky=d-1;
                            }
                        }
                        Err(e)=>{
                            if modern{emit(format!("ALIGN {} {}",index+1,i+1))?;}
                            return Err(invalid(&format!("中心第 {} 张，相邻第 {} 张，{e}",index+1,i+1)))
                        }
                    }
                }
                // Commit both sky warps only after the right neighbor passes.
                if let Some((left_index,left,mut left_warp,left_p95))=pending.take(){
                    if d>actual_sky{left_warp.sky=0;}
                    add(left_index,&left,left_warp,left_p95)?;
                }
                if next.retained.contains(&i){next.frames.insert(i,Arc::clone(&frame));}
                if auto&&i<index&&warp.sky!=0{
                    pending=Some((i,frame,warp,p95));
                }else{
                    add(i,&frame,warp,p95)?;
                }
            }}
            t.add+=initial_transfers;
            timed(&mut t.add,||session.transfer(index,r,&mut next.frames))?;
            if let Some(rows)=&session.cpu_ground{
                // This frame was eligible for the sky in the current window.
                // Finish both sides of the pair before dropping its sky pixels.
                if let Some(frame)=next.frames.get_mut(&(o+rows.extra)){
                    timed(&mut t.add,||rows.pack(frame,&line))?;
                }
            }
            live=next.live;
            cache=next.frames;
            if sampled{
                catalogs.retain(|&i,_|next_output.is_some_and(|k|i>=k&&i<=k+2*r));
            }else{catalogs.remove(&o);}
            let read=Instant::now();
            if let Some(g)=gpu{g.read(&mut sums,protected)?;}
            t.readback+=read.elapsed();
            let merge=Instant::now();
            let time=center.catalog.info.time;
            let mut result=match Arc::try_unwrap(center){
                Ok(Shot{pixels:Pixels::Full(im),..})=>im,
                Ok(_)=>return Err(invalid("中心帧没有全幅图像")),
                Err(shared)=>{
                    let mut rgb=Vec::new();
                    rgb.try_reserve_exact(w*h).map_err(|_|invalid("可用内存不足以合成堆栈"))?;
                    rgb.extend_from_slice(&shared.full()?.rgb);
                    Image{w,h,rgb}
                }
            };
            let partial=if actual_sky==0{0}else{
                // Coverage carries a nonnegative fractional weight. The
                // integer threshold is equivalent without a floor per pixel.
                let limit=(2*actual_sky) as f32;
                let end=line.iter().copied().fold(0f32,f32::max).ceil() as usize;
                sums.chunks_exact(w).take(end).enumerate().map(|(y,row)|row.iter().zip(&line)
                    .filter(|(v,edge)|v[3]<limit&&(y as f32)<**edge).count()).sum()
            };
            let tracks=self.protection.at(index);
            if let Some(seam)=legacy_seam{
                legacy_compose(&mut result,&sums,&seam,&line,self.sky,self.ground,feather,tracks);
            }else{
                compose(&mut result,&sums,&line,self.ground,feather,tracks);
            }
            t.compose+=merge.elapsed();
            crate::shadow::linear(&mut result.rgb)?;
            // All work above uses private buffers. Only the parent reads the
            // shared map during that time. Never replace its frame before ACK.
            if let Some(n)=pending_ack.take(){timed(&mut t.ack,||wait_ack(n))?;}
            if self.master{publish_master(&result,map)?;}
            else{timed(&mut t.display,||display(&result,map,s==1));}
            drop(result);
            let ack=Instant::now();
            let ordinal=o+1;
            let mut ready=format!("READY {ordinal} {} {w} {h} {time} {backend} {max_p95:.4} {weak} {partial}",index+1);
            if modern{ready.push_str(&format!(" {actual_sky} {failed_input} {ground_mask}"));}
            emit(ready)?;
            if session.overlap&&next_output.is_some()&&live==keep{pending_ack=Some(ordinal);}
            else{wait_ack(ordinal)?;}
            t.ack+=ack.elapsed();
            Ok(())
        });
        // If a later exposure failed while the parent was grading, keep
        // stdin open for the last published frame. Otherwise its ACK can
        // hit a broken pipe and obscure the original alignment/RAW error.
        if let Some(n)=pending_ack{let _=wait_ack(n);}
        render?;
        Ok((decoded,backend))
    }
}

#[cfg(test)]
mod tests{
    use super::*;
    // Exercise the real cache, reduction, CPU accumulator, display and ACK
    // loop without requiring camera files or an installed native DLL.
    #[test]
    fn pipeline_and_serial_render_the_same_moving_windows(){
        let plan=Plan::new(7,4,0,2,0,false);
        let frame=|n:usize|{
            let im=Image{w:128,h:128,rgb:vec![[n as f32/10.;3];128*128]};
            let meta=Info{width:128,height:128,time:n as i64*8,..Default::default()};
            (im,meta)
        };
        let run=|mode:&str,keep:usize,fail:bool|->io::Result<_>{
            let (first,info)=frame(3);
            // The test owns this buffer, not a Windows mapping.
            let mut data=vec![0u32;32*32*3];
            let mut view=std::mem::ManuallyDrop::new(View(data.as_mut_ptr().cast()));
            let mut pixels=vec![];
            let mut replies=(1..=3).map(|i|{
                pixels.push(data[0]);
                Ok(format!("ACK {}",if fail{0}else{i}))
            });
            let options=pipeline::Options::new(true,true,mode,0);
            let ((decodes,backend),_)=pipeline::run(|p,_|{
                Ok(frame(p.file_stem().unwrap().to_str().unwrap().parse().unwrap()))
            },Path::new("003.NEF"),2,plan.output_range(),keep,options,|fetch|{
                plan.render(first,info,vec![0.;128],&Session::default(),&mut view,
                    &mut replies,keep,fetch,&mut Stages::default(),stars::align,emit)
            })?;
            assert_eq!(backend,"CPU");
            assert_eq!(decodes,7+(4-keep)*2);
            assert!(pixels.windows(2).all(|p|p[0]<p[1]));
            Ok(pixels)
        };
        let expected=run("serial",4,false).unwrap();
        for mode in ["pipeline","prefetch","decode"]{
            for keep in [0,1,4]{assert_eq!(run(mode,keep,false).unwrap(),expected);}
            assert!(run(mode,4,true).unwrap_err().to_string().contains("未确认"));
        }
    }
    fn sample_windows(plan:&Plan,mode:&str,failures:&[(usize,&str)],bad_exposure:Option<usize>)
        ->(io::Result<(usize,&'static str)>,Vec<String>,Vec<[f32;4]>,usize){
        sample_session(plan,mode,failures,bad_exposure,&Session::default(),3)
    }
    fn sample_session(plan:&Plan,mode:&str,failures:&[(usize,&str)],bad_exposure:Option<usize>,
        session:&Session,keep:usize)->(io::Result<(usize,&'static str)>,Vec<String>,Vec<[f32;4]>,usize){
        sample_capture(plan,mode,failures,bad_exposure,session,keep,None)
    }
    fn sample_capture(plan:&Plan,mode:&str,failures:&[(usize,&str)],bad_exposure:Option<usize>,
        session:&Session,keep:usize,full:Option<&mut Vec<Vec<u32>>>)
        ->(io::Result<(usize,&'static str)>,Vec<String>,Vec<[f32;4]>,usize){
        capture_guarded(plan,mode,failures,bad_exposure,session,keep,full,|_|Ok(()))
    }
    fn capture_guarded(plan:&Plan,mode:&str,failures:&[(usize,&str)],bad_exposure:Option<usize>,
        session:&Session,keep:usize,mut full:Option<&mut Vec<Vec<u32>>>,mut permit:impl FnMut(usize)->io::Result<()>+Send)
        ->(io::Result<(usize,&'static str)>,Vec<String>,Vec<[f32;4]>,usize){
        let patterned=full.is_some();
        let frame=|n:usize|{
            let mut im=Image{w:128,h:128,rgb:vec![[n.pow(2) as f32/100.;3];128*128]};
            if patterned{
                for (i,p) in im.rgb.iter_mut().enumerate(){
                    let base=if i/128>=64&&n==6{0.023}else{0.003};
                    let a=base+((i*31+n*71)%103) as f32*0.000002;
                    *p=[a,1.1*a,0.8*a];
                }
            }
            let info=Info{width:128,height:128,time:n as i64*8,iso:u32::from(bad_exposure==Some(n)),..Default::default()};
            (im,info)
        };
        let (first,info)=frame(3);
        let mut data=vec![0u32;128*128*3];
        let mut view=std::mem::ManuallyDrop::new(View(data.as_mut_ptr().cast()));
        let mut messages=vec![];
        let mut samples=vec![];
        let order=plan.order();
        let published=std::cell::Cell::new(None);
        let mut replies=order.iter().map(|i|{
            assert_eq!(published.take(),Some((data[0],data[128*92*3])),"map was overwritten before ACK");
            Ok(format!("ACK {}",i+1))
        });
        let options=pipeline::Options::new(true,true,mode,session.devices());
        let calls=std::cell::Cell::new(0);
        let result=pipeline::run(|p,_|{
            let n=p.file_stem().unwrap().to_str().unwrap().parse().unwrap();
            permit(n)?;
            Ok(frame(n))
        },
            Path::new("003.NEF"),2,plan.output_range(),keep,options,|fetch|{
                plan.render(first,info,vec![64.;128],session,&mut view,
                    &mut replies,keep,fetch,&mut Stages::default(),|_,_,_,_|{
                        let call=calls.get();
                        calls.set(call+1);
                        if let Some((_,message))=failures.iter().find(|&&(i,_)|i==call){return Err(if message.starts_with("独立星点"){stars::sky_quality(message)}else{invalid(message)})}
                        Ok(stars::Registration{curve:[0.;24],matrix:stars::ID.map(|x|x as f32),
                            used:30,held:5,expected:5,p50:0.,p95:call as f64/30.})
                    },|message|{
                        if message.starts_with("READY "){
                            if let Some(capture)=full.as_mut(){capture.push(data.clone());}
                            assert!(published.replace(Some((data[0],data[128*92*3]))).is_none());
                            samples.push([16,63,64,96].map(|y|{
                                let i=y*128+50;
                                if plan.master{f32::from_bits(data[i*3])}
                                else if plan.scale==4{
                                    let p=y/4*32+50/4;
                                    data[p].to_le_bytes()[2] as f32/255.
                                }else{
                                    let pixels=unsafe{std::slice::from_raw_parts(data.as_ptr().cast::<u16>(),128*128*6)};
                                    pixels[128*128*2+i*3] as f32/65535.
                                }
                            }));
                        }
                        messages.push(message);
                        Ok(())
                    })
            }).map(|(result,_)|result);
        assert!(published.take().is_none(),"worker exited before the parent acknowledged the last frame");
        (result,messages,samples,calls.get())
    }
    #[test]
    fn transient_commit_shortage_retries_only_the_guarded_exposure(){
        let mut plan=Plan::new(12,1,1,2,3,true);
        plan.set_windows("WINDOWS 1 7 0 0 1 1 0 1 1",true).unwrap();
        let session=Session{overlap:true,..Session::default()};
        let ready=|log:Vec<String>|log.into_iter().filter(|s|s.starts_with("READY ")).collect::<Vec<_>>();
        let mut reference=vec![];
        let (base,log,_,_)=sample_capture(&plan,"serial",&[],None,&session,4,Some(&mut reference));
        let expected=ready(log);
        assert_eq!(expected.len(),6);
        let count=base.unwrap().0;
        for mode in ["serial","prefetch","pipeline","decode"]{
            // 6 first appears as a neighbor. With one slot, 4 needs a second
            // decode as the next center, before the neighbor loop can trim.
            for (keep,frame,attempt) in [(4,6,1),(1,4,2)]{
                let mut pixels=vec![];
                let mut seen=0;
                let (result,log,_,_)=capture_guarded(&plan,mode,&[],None,&session,keep,Some(&mut pixels),|n|{
                    if n==frame{
                        seen+=1;
                        if seen==attempt{return Err(pipeline::insufficient_commit())}
                    }
                    Ok(())
                });
                assert!(seen>attempt);
                assert!(result.unwrap().0>count,"the evicted host frames must be reloaded");
                assert_eq!(expected,ready(log));
                assert_eq!(reference,pixels);
            }
        }
    }
    #[test]
    fn persistent_shortage_stops_and_decode_errors_are_never_retried(){
        let mut plan=Plan::new(12,1,1,2,3,true);
        plan.set_windows("WINDOWS 1 7 0 0 1 1 0 1 1",true).unwrap();
        for mode in ["serial","prefetch","pipeline","decode"]{
            for transient in [false,true]{
                let mut attempts=0;
                let (result,_,_,_)=capture_guarded(&plan,mode,&[],None,&Session::default(),4,None,|n|{
                    if n!=6{return Ok(())}
                    attempts+=1;
                    Err(if transient{pipeline::insufficient_commit()}else{io::Error::new(io::ErrorKind::OutOfMemory,"native allocation failure")})
                });
                let error=result.unwrap_err();
                assert_eq!(attempts,if transient{2}else{1});
                assert_eq!(error.kind(),io::ErrorKind::OutOfMemory);
                if !transient{assert_eq!(error.to_string(),"native allocation failure");}
            }
        }
    }
    #[test]
    fn low_memory_evicts_and_refills_without_moving_any_pixel_or_changing_windows(){
        let failure="独立星点复核失败，测试";
        for master in [true,false]{
            let mut plan=Plan::new(12,1,1,2,3,master);
            plan.set_windows(if master{"WINDOWS 1 7 0 0 1 1 0 1 1"}else{"WINDOWS 1 7 1"},true).unwrap();
            let test=|mode:&str,session:&Session|{
                let failures:&[(usize,&str)]=if master{&[]}else{&[(1,failure),(6,failure)]};
                let mut pixels=vec![];
                let (result,messages,_,_)=sample_capture(&plan,mode,failures,None,session,4,Some(&mut pixels));
                let ready=messages.into_iter().filter(|s|s.starts_with("READY ")).collect::<Vec<_>>();
                assert_eq!(ready.len(),6);
                assert_eq!(ready[2].split_whitespace().last(),Some("4"),"ground pulse keeps center alone");
                assert_eq!(ready.iter().map(|s|s.split_whitespace().nth(10).unwrap()).collect::<Vec<_>>(),["0","1","1","0","1","1"]);
                (result.unwrap().0,ready,pixels)
            };
            let (base,reference,images)=test("serial",&Session::default());
            for mode in ["serial","prefetch","pipeline","decode"]{
                for trigger in [3,6,9]{
                    let call=std::cell::Cell::new(0);
                    let session=Session{cpu_ground:Some(GroundRows::new(&[64.;128],128,1)),
                        pressure:Some(Box::new(move||{
                            call.set(call.get()+1);
                            match call.get(){
                                n if n==trigger=>Pressure::Release(if trigger==6{80_000}else{usize::MAX}),
                                n if n>trigger=>Pressure::Recover(400_000),_=>Pressure::Hold,
                            }
                        })),overlap:master,..Session::default()};
                    let (count,events,actual)=test(mode,&session);
                    assert!(count>base&&count<base+5*4);
                    assert_eq!(reference,events);
                    assert_eq!(images,actual);
                }
            }
        }
    }
    #[test]
    fn memory_hysteresis_watches_physical_and_commit_independently(){
        let pressure=|free:u64,credit:u64|Memory{free:free*1_000_000,available:credit*1_000_000,..Memory::default()}.pressure();
        assert!(matches!(pressure(1000,8500),Pressure::Release(2_500_000_000)));
        assert!(matches!(pressure(7000,1800),Pressure::Release(2_700_000_000)));
        assert!(matches!(pressure(3000,4500),Pressure::Hold));
        assert!(matches!(pressure(6000,7000),Pressure::Recover(1_000_000_000)));
        assert!(matches!(pressure(17000,8100),Pressure::Recover(1_550_000_000)));
        assert!(matches!(pressure(17000,24000),Pressure::Recover(4_000_000_000)));
    }
    #[test]
    fn overlapped_failure_consumes_previous_ack_and_keeps_the_alignment_error(){
        let mut plan=Plan::new(9,1,1,2,3,true);
        plan.set_windows("WINDOWS 0 5 0 1 1 1 1 1",true).unwrap();
        let session=Session{overlap:true,..Session::default()};
        let (result,messages,frames,_)=sample_session(&plan,"pipeline",&[(2,"alignment error")],None,&session,4);
        assert!(result.unwrap_err().to_string().contains("alignment error"));
        assert_eq!(frames.len(),1);
        assert_eq!(messages.last().map(String::as_str),Some("ALIGN 4 3"));
    }
    #[test]
    fn packed_terrain_matches_every_full_pixel_with_fractional_and_empty_rows(){
        let (w,h)=(29,23);
        let warp=Warp{p:[0.;8],w:w as u32,h:h as u32,sky:0,ground:1,curve:[0.;24]};
        for line in [vec![0.;w],vec![h as f32;w],(0..w).map(|x|((x*7)%19) as f32+2.25).collect()]{
            let layout=GroundRows::new(&line,h,2);
            let mut expected=vec![[0.;4];w*h];
            let mut actual=expected.clone();
            for n in 1..=5{
                let pixels=Pixels::Full(Image{w,h,rgb:(0..w*h).map(|i|{
                    let v=((i+83*n)%113) as f32/97.;
                    [v*0.2,v,1.-v]
                }).collect()});
                let catalog=Catalog{stars:Arc::new(vec![]),info:Info::default(),weak:false,light:None};
                let mut frame=Arc::new(Shot{pixels,catalog});
                accumulate(frame.full().unwrap(),&line,&warp,&[],&mut expected,false);
                if n%2!=0{
                    layout.pack(&mut frame,&line).unwrap();
                    assert!(frame.full().is_err());
                }
                layout.add(&frame,&line,&mut actual).unwrap();
                assert_eq!(actual,expected);
            }
        }
    }
    #[test]
    fn cpu_terrain_keeps_center_and_sky_for_later_windows_even_after_a_reduction(){
        for sky in [0,1]{
            let mut plan=Plan::new(9,1,sky,2,3,true);
            plan.set_windows(&format!("WINDOWS 0 5 0 0 {sky} 0 {sky} {sky}"),true).unwrap();
            let (base,_,control,_)=sample_windows(&plan,"serial",&[],None);
            base.unwrap();
            let session=Session{cpu_ground:Some(GroundRows::new(&[64.;128],128,2-sky as usize)),..Session::default()};
            for keep in 0..=4{
                let (result,_,values,_)=sample_session(&plan,"pipeline",&[],None,&session,keep);
                assert_eq!(result.unwrap(),(9+(4-keep)*4,"CPU"));
                assert_eq!(control,values);
            }
        }
    }
    #[test]
    fn budget_counts_actual_terrain_bytes_and_partial_windows(){
        let session=Session{cpu_ground:Some(GroundRows::new(&[3.,4.,5.,6.],6,10)),..Session::default()};
        let bytes=4*6*12;
        for k in 0..=30{
            let reduced=retain_range(0,15,k,0).filter(|&i|i<=10).count();
            assert_eq!(session.compact(15,k),reduced);
            let limit=(k-reduced)*bytes+reduced*6*12;
            assert_eq!(session.host_bytes(15,k,bytes),limit);
            assert_eq!(session.retain(15,limit,bytes),k);
            if limit>0{assert_eq!(session.retain(15,limit-1,bytes),k-1);}
        }
    }
    #[test]
    #[ignore = "requires a D3D11 device and the freshly linked stack DLL"]
    fn gpu_sliding_full_and_terrain_keep_exact_weights_when_sky_is_shortened(){
        let home=PathBuf::from(env::var_os("TIMECRAFT_STACK_TEST_DLL_DIR").unwrap());
        for (sky,terrain,recent) in [(1,1,1),(2,0,2),(2,0,1),(1,1,0)]{
            let mut plan=Plan::new(9,1,sky,2,3,true);
            plan.set_windows(&format!("WINDOWS 0 5 0 {sky} 0 {sky} 1 {sky}"),true).unwrap();
            let command="M19 1 3 0.13 0.128 0.76 0.128 0.018";
            plan.protection=meteor::Protection::parse(&mut command.split_ascii_whitespace(),9,128,128,1).unwrap();
            let (base,_,control,_)=sample_windows(&plan,"serial",&[],None);
            base.unwrap();
            for (keep,pressure) in [(1,false),(3,false),(4,false),(4,true)]{
                let gpu=Gpu::open(&home,128,128,&[64.;128],false).unwrap();
                if terrain>0{assert!(gpu.reserve(terrain,true));}
                assert_eq!(gpu.reserve_recent(recent),recent);
                let mut s=Session{gpu:Some(gpu),terrain,recent,overlap:true,..Session::default()};
                if pressure{
                    let tick=std::cell::Cell::new(0);
                    s.pressure=Some(Box::new(move||{
                        tick.set(tick.get()+1);
                        if tick.get()==6{Pressure::Release(usize::MAX)}else{Pressure::Recover(usize::MAX)}
                    }));
                }
                let (result,_,values,_)=sample_session(&plan,"pipeline",&[],None,&s,keep);
                let (decoded,backend)=result.unwrap();
                assert_eq!(backend,"GPU");
                // Pressure on the second window drops one remaining host
                // exposure, then the next window misses only the host slots.
                // The oldest device key must survive its final contribution.
                if pressure{assert_eq!(decoded,9+1+(4-s.devices()))}
                else{assert_eq!(decoded,9+(4-keep)*4)}
                for (row,expected) in values.iter().zip(&control){
                    for (a,b) in row.iter().zip(expected){assert!((a-b).abs()<1e-6);}
                }
            }
        }
    }
    #[test]
    #[ignore = "requires a D3D11 device and the freshly linked stack DLL"]
    fn gpu_commit_retry_preserves_both_device_rings_and_all_pixels(){
        let home=PathBuf::from(env::var_os("TIMECRAFT_STACK_TEST_DLL_DIR").unwrap());
        let mut plan=Plan::new(12,1,1,2,3,true);
        plan.set_windows("WINDOWS 1 7 0 0 1 1 0 1 1",true).unwrap();
        let run=|inject:bool|{
            let gpu=Gpu::open(&home,128,128,&[64.;128],false).unwrap();
            assert!(gpu.reserve(1,true));
            assert_eq!(gpu.reserve_recent(1),1);
            let s=Session{gpu:Some(gpu),terrain:1,recent:1,overlap:true,..Session::default()};
            let mut pixels=vec![];
            let mut blocked=false;
            let (result,log,_,_)=capture_guarded(&plan,"pipeline",&[],None,&s,4,Some(&mut pixels),|n|{
                if inject&&n==6&&!blocked{blocked=true;return Err(pipeline::insufficient_commit())}
                Ok(())
            });
            assert_eq!(blocked,inject);
            let (count,backend)=result.unwrap();
            assert_eq!(backend,"GPU");
            let events=log.into_iter().filter(|l|l.starts_with("READY ")).collect::<Vec<_>>();
            (count,events,pixels)
        };
        let (normal,events,pixels)=run(false);
        let (retried,other,output)=run(true);
        assert!(retried>normal);
        assert_eq!(events,other);
        assert_eq!(pixels,output);
    }
    #[test]
    fn sparse_and_reverse_masters_preserve_windows(){
        let plan=|mode:&str|{
            let mut p=Plan::new(9,1,2,2,2,true);
            p.set_windows(mode,true).unwrap();
            p
        };
        let compare=|text:&str|{
            let p=plan(text);
            let (result,messages,values,_)=sample_windows(&p,"serial",&[],None);
            result.unwrap();
            let ready=messages.iter().filter(|s|s.starts_with("READY ")).map(|s|
                s.split_ascii_whitespace().nth(1).unwrap().parse::<usize>().unwrap()-1).collect::<Vec<_>>();
            assert_eq!(ready,p.order().as_ref());
            assert_eq!(values.len(),p.frames().unwrap());
            for (j,&o) in ready.iter().enumerate(){
                let q=plan(&format!("WINDOWS {} {} 0 0",o,o+1));
                let (single,_,one,_)=sample_windows(&q,"serial",&[],None);
                single.unwrap();
                assert_eq!(values[j],one[0]);
            }
            assert!(sample_windows(&p,"serial",&[],Some(5)).0.is_err());
        };
        compare("WINDOWS 0 5 2 4 4 0 3 0 1 0 0 0");
        compare("WINDOWS 0 5 2 2 1 0 4 0");
        let exact=plan("WINDOWS 0 5 2 3 4 2 3 1 0 0");
        let (run,report,_,calls)=sample_windows(&exact,"serial",&[],None);
        run.unwrap();
        assert_eq!(calls,6);
        assert_eq!(report.iter().filter(|s|s.starts_with("READY ")).map(|s|s.split_ascii_whitespace().nth(10).unwrap()).collect::<Vec<_>>(),["2","1","0"]);
        for bad in ["0","4 0 0","2 1 1 1 1","3 2 0 0 0 1 1","1 5 0","1 0 3","1 0 1 1"]{
            assert!(Plan::new(9,1,2,2,2,true).set_windows(&format!("WINDOWS 0 5 2 {bad}"),true).is_err());
        }
        assert!(Plan::new(9,1,2,2,2,false).set_windows("WINDOWS 0 5 2 1 1 1",true).is_err());
    }
    #[test]
    fn resumed_auto_windows_match_exact_master_and_keep_both_sides(){
        let mut auto=Plan::new(9,1,2,2,4,false);
        auto.set_windows("WINDOWS 1 4 1",true).unwrap();
        let mut master=Plan::new(9,1,2,2,4,true);
        master.set_windows("WINDOWS 1 4 0 0 1 2",true).unwrap();
        let failure="独立星点复核失败，测试";
        let (result,_,linear,calls)=sample_windows(&master,"serial",&[],None);
        assert_eq!(result.unwrap(),(11,"CPU"));
        assert_eq!(calls,6);
        assert!((linear[0][0]-0.16).abs()<1e-6);
        assert!((linear[1][0]-(0.16+0.25+0.36)/3.).abs()<1e-6);
        assert!((linear[2][0]-0.38).abs()<1e-6);
        for (i,row) in linear.iter().enumerate(){
            let ground=((i+2)..=(i+6)).map(|n|(n*n) as f32/100.).sum::<f32>()/5.;
            assert!((row[2]-(i+4).pow(2) as f32/100.).abs()<1e-6);
            assert!((row[3]-ground).abs()<1e-6);
        }
        for mode in ["serial","pipeline","decode","prefetch"]{
            let (result,messages,samples,calls)=sample_windows(&auto,mode,&[(1,failure),(7,failure)],None);
            assert_eq!(result.unwrap(),(11,"CPU"));
            assert_eq!(calls,12);
            let ready:Vec<_>=messages.iter().filter(|s|s.starts_with("READY "))
                .map(|s|s.split_ascii_whitespace().collect::<Vec<_>>()).collect();
            assert_eq!(ready.len(),3);
            for (a,(ordinal,center,p95,radius,failed)) in ready.iter()
                .zip([("2","4","0.0000","0","5"),("3","5","0.1667","1","7"),("4","6","0.3667","2","0")]){
                assert_eq!((a[1],a[2],a[7],a[10],a[11]),(ordinal,center,p95,radius,failed));
            }
            for (preview,original) in samples.iter().flatten().zip(linear.iter().flatten()){
                let expected=1.055*original.powf(1./2.4)-0.055;
                assert!((preview-expected).abs()<0.00004,"{preview} vs {expected}");
            }
        }
    }
    #[test]
    fn legacy_quality_preserves_the_stored_ground_edge_and_fixed_sky_feather(){
        let mut master=Plan::new(9,1,2,2,4,true);
        master.set_windows("WINDOWS 1 4 0 0 1 2",true).unwrap();
        master.legacy_quality=true;
        let (result,_,legacy,_)=sample_windows(&master,"serial",&[],None);
        assert!(result.is_ok());
        master.legacy_quality=false;
        let (result,_,current,_)=sample_windows(&master,"serial",&[],None);
        assert!(result.is_ok());
        assert!((legacy[0][1]-(0.18*0.84375+0.16*0.15625)).abs()<1e-6);
        assert!((legacy[0][2]-0.18).abs()<1e-6);
        assert!((current[0][1]-0.16).abs()<1e-6);
        assert!((current[0][2]-0.16).abs()<1e-6);
        assert_eq!(legacy[0][3],current[0][3]);
    }
    #[test]
    fn meteor_track_uses_the_source_index_and_reappears_only_on_its_center(){
        let command="M19 1 4 0.25 0.12890625 0.75 0.12890625 0.03";
        let make_plan=|scale,master|{
            let mut plan=Plan::new(9,scale,2,2,4,master);
            let windows=if master{"WINDOWS 1 4 0 2 2 2"}else{"WINDOWS 1 4 1"};
            plan.set_windows(windows,true).unwrap();
            plan.protection=meteor::Protection::parse(&mut command.split_ascii_whitespace(),9,128,128,scale).unwrap();
            plan
        };
        let (result,_,master,_)=sample_windows(&make_plan(1,true),"serial",&[],None);
        assert!(result.is_ok());
        let (result,_,proxy,_)=sample_windows(&make_plan(4,false),"pipeline",&[],None);
        assert!(result.is_ok());
        for (i,expected) in [0.1625,0.25,0.4125].into_iter().enumerate(){
            assert!((master[i][0]-expected).abs()<1e-6,"original: {master:?}");
            let encode=|v:f32|1.055*v.powf(1./2.4)-0.055;
            assert!((proxy[i][0]-encode(expected)).abs()<0.0021,"preview: {proxy:?}");
            let ground=((i+2)..=(i+6)).map(|n|(n*n) as f32/100.).sum::<f32>()/5.;
            assert!((master[i][3]-ground).abs()<1e-6);
            assert!((proxy[i][3]-encode(ground)).abs()<0.0021);
        }
    }
    #[test]
    fn strict_alignment_reports_the_actual_pair_and_auto_preserves_hard_errors(){
        let mut plan=Plan::new(9,1,2,2,4,false);
        let failure="独立星点复核失败，测试";
        plan.set_windows("WINDOWS 1 3 0",true).unwrap();
        let (result,messages,_,_)=sample_windows(&plan,"pipeline",&[(1,failure)],None);
        assert!(result.unwrap_err().to_string().contains("中心第 4 张，相邻第 5 张"));
        assert_eq!(messages.last().unwrap(),"ALIGN 4 5");

        plan.set_windows("WINDOWS 1 3 1",true).unwrap();
        let movement="星空变换超出固定机位范围";
        let (result,messages,_,_)=sample_windows(&plan,"pipeline",&[(1,failure),(2,movement)],None);
        assert!(result.unwrap_err().to_string().contains(movement));
        assert_eq!(messages.last().unwrap(),"ALIGN 4 2");

        let (result,messages,_,_)=sample_windows(&plan,"pipeline",&[(1,failure)],Some(6));
        assert!(result.unwrap_err().to_string().contains("曝光参数"));
        assert!(!messages.iter().any(|s|s.starts_with("READY ")));
    }
    #[test]
    fn validates_window_modes_ranges_and_exact_radii(){
        let preview=||Plan::new(9,4,2,2,4,false);
        for request in ["WINDOWS 2 2 0","WINDOWS 3 6 0","WINDOWS 3 1 0","WINDOWS 1 3 2",
            "WINDOWS 1 3 0 2","WINDOWS 1 3","WINDOW 1 3 0"]{
            assert!(preview().set_windows(request,true).is_err(),"{request}");
        }
        assert!(preview().set_windows("WINDOWS 1 3 1",true).is_ok());
        let master=||Plan::new(9,1,2,2,4,true);
        for request in ["WINDOWS 1 3 0","WINDOWS 1 3 0 1","WINDOWS 1 3 0 1 2 2",
            "WINDOWS 1 3 0 1 3","WINDOWS 1 3 1 1 2"]{
            assert!(master().set_windows(request,true).is_err(),"{request}");
        }
        let mut exact=master();
        exact.set_windows("WINDOWS 1 3 0 0 2",true).unwrap();
        assert_eq!(exact.output_range(),1..3);
        assert_eq!(exact.frames().unwrap(),2);
        assert!(master().set_windows("1 3",false).is_ok());
    }
    #[test]
    fn complete_symmetric_windows(){
        for (count,sky,ground,n) in [(150,5,15,120),(130,5,5,120),(11,5,5,1),(1200,15,0,1170),(7,0,1,5)]{
            assert_eq!(Plan::new(count,4,sky,ground,45,false).frames().unwrap(),n);
        }
        assert!(Plan::new(30,4,15,3,0,false).frames().is_err());
    }
    #[test]
    fn limited_cache_preserves_center_and_overlap(){
        for r in 1..=15{for slots in 0..=2*r{
            let keep=retain_range(18,r,slots,0);
            assert_eq!(keep.len(),slots);
            assert!(keep.start>=19&&keep.end<=19+2*r);
            if slots>0{assert!(keep.contains(&(18+r)));}
        }}
    }
    #[test]
    fn wide_ground_ring_reuses_every_available_slot_after_memory_recovery(){
        let s=Session{terrain:10,recent:3,..Session::default()};
        let frame=8280*5512*12;
        let mut kept=s.retain(15,0,frame);
        assert_eq!(kept,13);
        assert_eq!(s.host_bytes(15,kept,frame),0);
        let mut extra_reads=0;
        for expected in [20,27,30]{
            extra_reads+=30-kept;
            let available=s.host_bytes(15,kept,frame)+4_000_000_000;
            kept=s.retain(15,available,frame);
            assert_eq!(kept,expected);
            assert!(s.host_bytes(15,kept,frame)<=available);
        }
        assert_eq!(extra_reads,30);
    }
    #[test]
    fn vram_survives_partial_and_zero_host_budgets(){
        for r in 1..=15{for terrain in 0..r{for recent in 0..=r-terrain{
            let session=Session{terrain,recent,..Session::default()};
            for slots in 0..=2*r{
                let n=session.retain(r,slots,1);
                let actual=retain_range(18,r,n,session.devices());
                assert_eq!(n,(slots+terrain+recent).min(2*r));
                let cpu=actual.clone().filter(|i|*i>18+terrain+recent).count();
                assert_eq!(session.host(n),cpu);
                assert!((19..19+terrain+recent).all(|i|actual.contains(&i)));
                assert!(cpu<=slots);
                assert!(n==2*r||session.host(n+1)>slots);
            }
        }}}
    }
    #[test]
    fn scaled_transform_preserves_centers(){
        assert_eq!(proxy_line(&[3072.,3072.,3071.,3073.,3080.],4,4000,false),vec![767.,770.]);
        assert_eq!(proxy_line(&[12.25;5],1,13,false),vec![12.25;5]);
        assert_eq!(proxy_line(&[12.25;5],1,13,true),vec![12.;5]);
        assert_eq!(proxy_line(&[11.25;5],4,13,false),vec![3.;2]);
        assert_eq!(proxy_line(&[13.;5],4,13,false),vec![4.;2]);
        let p=[1.002,0.001,25.,0.02,0.985,-13.,0.000001,-0.000007];
        let q=rescale(p,4);
        let eval=|p:[f32;8],x:f32,y:f32|(p[0]*x+p[1]*y+p[2])/(1.+p[6]*x+p[7]*y);
        let v=eval(p,401.5,1201.5);
        assert!((eval(q,100.,300.)-(v-1.5)/4.).abs()<0.0001);
        let im=Image{w:5,h:5,rgb:(0..25).map(|i|[i as f32;3]).collect()};
        assert_eq!(reduce(im,4).rgb,vec![[9.;3],[11.5;3],[21.5;3],[24.;3]]);
    }
}

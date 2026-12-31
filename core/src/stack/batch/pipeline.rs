//! At most one decoder call ahead and one extra file being read.
//! The consumer alone drives the GPU, frame map and stdout protocol.
use super::*;
use std::{fs::File,io::Read,os::windows::{fs::OpenOptionsExt,io::AsRawHandle},
    sync::{mpsc::sync_channel,atomic::{AtomicBool,Ordering}}};

#[link(name="kernel32")]
extern "system"{fn CancelSynchronousIo(thread:Handle)->i32;}

type Frame=io::Result<(Image,Info)>;

// Only the pre-decode commit guard is safe to retry. A real decoder or I/O
// failure, including an allocation failure after decoding began, must propagate.
#[derive(Debug)]
struct CommitShortage;
impl std::fmt::Display for CommitShortage{
    fn fmt(&self,f:&mut std::fmt::Formatter<'_>)->std::fmt::Result{
        f.write_str("系统可提交内存不足，已停止显影。请释放内存后重试")
    }
}
impl std::error::Error for CommitShortage{}
pub(super) fn insufficient_commit()->io::Error{io::Error::new(io::ErrorKind::OutOfMemory,CommitShortage)}
pub(super) fn guarded(error:&io::Error)->bool{
    error.get_ref().is_some_and(|e|e.is::<CommitShortage>())
}
// A direct fetch (second argument true) never consumes an ordered packet.
// Use it for evicted frames and for a rejected pre-decode reservation.
pub(super) type Fetch<'a>=dyn FnMut(usize,bool)->Frame+'a;

#[derive(Default)]
pub(super) struct Metrics{
    pub mode:&'static str,pub bytes:u64,pub warmed:usize,pub read:Duration,
    pub decode:Duration,pub wait:Duration,
}

// Decode the reference's left neighbor for sensor and timing checks,
// then follow the requested windows in center, left, right order.
fn misses(r:usize,span:Range<usize>,keep:usize,devices:usize)->impl Iterator<Item=usize>{
    std::iter::once(r-1).chain(span.enumerate().flat_map(move |(ordinal,o)|{
        let center=o+r;
        let cached=if ordinal>0{retain_range(o-1,r,keep,devices)}else if o==0{r-1..r+1}else{0..0};
        std::iter::once(center).chain((1..=r).flat_map(move |d|[center-d,center+d]))
            .filter(move |i|!cached.contains(i))
    }))
}

// Keep the handle open until rtengine finishes mapping this file. Do not
// use SEQUENTIAL_SCAN: Windows may discard pages as the reader advances.
struct Warm{_lock:File,len:u64,bytes:Option<Vec<u8>>}
fn warm(path:&Path,buf:&mut [u8],stop:&AtomicBool,staged:bool)->io::Result<Warm>{
    let mut file=File::options().read(true).share_mode(1).open(path)?;
    let len=file.metadata()?.len();
    if len>512*1024*1024{return Err(invalid("跳过超大文件预读"))}
    let mut bytes=Vec::new();
    let stage=staged&&len>0&&len<=128*1024*1024&&bytes.try_reserve_exact(len as usize).is_ok();
    if stage{bytes.resize(len as usize,0u8);}
    let mut remaining=len;
    while remaining>0{
        if stop.load(Ordering::Acquire){return Err(invalid("停止预读"))}
        let n=remaining.min(buf.len() as u64) as usize;
        if stage{
            let start=(len-remaining) as usize;
            file.read_exact(&mut bytes[start..start+n])?;
        }else{file.read_exact(&mut buf[..n])?;}
        remaining-=n as u64;
    }
    Ok(Warm{_lock:file,len,bytes:stage.then_some(bytes)})
}

pub(super) struct Options{prefetch:bool,overlap:bool,devices:usize}
impl Options{
    pub(super) fn new(continuous:bool,headroom:bool,setting:&str,devices:usize)->Self{
        // Both preview and full-size forward runs use misses(). A sparse
        // or reversed edit owns a different retention order, so decode it on demand.
        let enabled=continuous&&setting!="serial";
        Self{prefetch:enabled&&setting!="decode",overlap:enabled&&headroom&&setting!="prefetch",devices}
    }
}

pub(super) fn run<T>(mut decode:impl FnMut(&Path,Option<&mut [u8]>)->Frame+Send,path:&Path,r:usize,span:Range<usize>,keep:usize,options:Options,
    consume:impl FnOnce(&mut Fetch<'_>)->io::Result<T>)->io::Result<(T,Metrics)>{
    let Options{prefetch,overlap,devices}=options;
    let resolve=|i:usize|neighbor(path,i as i32-r as i32);
    let mut m=Metrics::default();
    if !prefetch&&!overlap{
        m.mode="serial";
        let value=consume(&mut |i,_|{
            let start=Instant::now();
            let frame=decode(&resolve(i)?,None);
            m.decode+=start.elapsed();
            frame
        })?;
        m.wait=m.decode;
        return Ok((value,m))
    }
    m.mode=if !overlap{"prefetch"}else if prefetch{"pipeline"}else{"decode"};
    let stop=Arc::new(AtomicBool::new(false));
    // The native decoder owns one reference white balance and is not
    // reentrant. Never hold the lock while sending or receiving a packet.
    let decoder=std::sync::Mutex::new(decode);
    let decode=|p:&Path,bytes:Option<&mut [u8]>|{
        let Ok(mut f)=decoder.lock()else{return (Err(invalid("显影线程异常")),Duration::ZERO)};
        let start=Instant::now();
        (f(p,bytes),start.elapsed())
    };
    thread::scope(|scope|{
        let (files,inputs)=sync_channel(0);
        let stopped=Arc::clone(&stop);
        let reference=path.to_owned();
        // Keep the original read lock until the native call returns. Low-memory
        // and explicitly unstaged runs retain the file-cache-only path.
        let staged=overlap&&env::var("TIMECRAFT_RAW_BUFFER").as_deref()!=Ok("0");
        let reader=thread::Builder::new().name("raw-prefetch".into()).spawn(move ||{
            let mut buf=vec![0u8;1024*1024];
            for i in misses(r,span,keep,devices){
                if stopped.load(Ordering::Acquire){break}
                let file=neighbor(&reference,i as i32-r as i32);
                let start=Instant::now();
                // Warming is opportunistic. The real decoder owns error handling.
                let held=if prefetch{file.as_ref().ok().and_then(|p|warm(p,&mut buf,&stopped,staged).ok())}else{None};
                let elapsed=if prefetch{start.elapsed()}else{Duration::ZERO};
                if stopped.load(Ordering::Acquire)||files.send((i,file,held,elapsed)).is_err(){break}
            }
        })?;
        let mut decoded=inputs.into_iter().map(|(i,file,mut held,read)|{
            let (frame,elapsed)=match file{
                Ok(p)=>decode(&p,held.as_mut().and_then(|f|f.bytes.as_deref_mut())),
                Err(e)=>(Err(e),Duration::ZERO),
            };
            (i,frame,elapsed,held.map(|f|f.len),read)
        });
        // A failed reservation must have first claim on reclaimed memory.
        // The background decoder never waits while holding its mutex.
        let (resume,paused)=sync_channel(0);
        let mut blocked=None;
        let mut receive:Box<dyn FnMut()->Option<_>+'_>=if overlap{
            let (results,frames)=sync_channel(0);
            scope.spawn(move ||{
                for packet in decoded{
                    let wait=packet.1.as_ref().is_err_and(guarded);
                    let terminal=packet.1.is_err()&&!wait;
                    if results.send(packet).is_err()||terminal{break}
                    if wait&&paused.recv().is_err(){break}
                }
            });
            Box::new(move ||frames.recv().ok())
        }else{
            Box::new(move ||decoded.next())
        };
        // Drop receiver before scope joins, including on protocol/validation errors.
        let value=consume(&mut |expected,evicted|{
            let start=Instant::now();
            if blocked.is_some_and(|n|n!=expected||!evicted){return Err(invalid("低内存重试顺序异常"))}
            if evicted{
                // Decode just this exposure on demand, without consuming
                // the packet prepared for the next regular miss. This also
                // reruns the commit guard before any native call.
                let (frame,elapsed)=decode(&resolve(expected)?,None);
                if frame.is_ok()&&blocked.take().is_some(){
                    resume.send(()).map_err(|_|invalid("显影线程提前结束"))?;
                }
                m.wait+=start.elapsed();
                m.decode+=elapsed;
                return frame
            }
            let (i,frame,elapsed,bytes,read)=receive().ok_or_else(||invalid("显影线程提前结束"))?;
            m.wait+=start.elapsed();
            if i!=expected{return Err(invalid("预读顺序异常"))}
            if overlap&&frame.as_ref().is_err_and(guarded){blocked=Some(i);}
            m.decode+=elapsed;
            if let Some(n)=bytes{m.warmed+=1;m.bytes+=n;}
            m.read+=read;
            frame
        });
        if value.is_err(){
            stop.store(true,Ordering::Release);
            // Best effort on a stalled share. Only interrupt the dedicated
            // reader, never a running native decoder or a committed write.
            unsafe{CancelSynchronousIo(reader.as_raw_handle());}
        }
        // On cancellation or a failed retry, unblock the decoder before
        // joining the reader, which may itself be waiting for a consumer.
        drop(resume);
        drop(receive);
        reader.join().map_err(|_|invalid("预读线程异常"))?;
        Ok((value?,m))
    })
}

#[cfg(test)]
mod tests{
    use super::*;
    #[test]
    fn warm_reads_in_chunks_and_allows_a_second_reader(){
        let path=Path::new(file!());
        let mut buf=[0;37];
        let stop=AtomicBool::new(false);
        let held=warm(path,&mut buf,&stop,true).unwrap();
        let n=held.len;
        assert_eq!(held.bytes.as_deref(),Some(&include_bytes!("pipeline.rs")[..]));
        assert!(warm(path,&mut buf,&stop,false).unwrap().bytes.is_none());
        assert_eq!(n,include_bytes!("pipeline.rs").len() as u64);
        assert_eq!(File::open(path).unwrap().metadata().unwrap().len(),n);
        drop(held);
        stop.store(true,Ordering::Release);
        assert!(warm(path,&mut buf,&stop,true).is_err());
    }
    #[test]
    fn commit_guard_pauses_lookahead_until_retry_or_cancellation(){
        let path=Path::new("T_0002.NEF");
        for mode in ["decode","pipeline"]{
            for retry in [true,false]{
                let (started,signals)=std::sync::mpsc::channel();
                let mut first=true;
                let result=run(|p,_|{
                    if first{first=false;return Err(insufficient_commit())}
                    if p.ends_with("T_0003.NEF"){started.send(()).unwrap();}
                    Ok((Image{w:0,h:0,rgb:vec![]},Info::default()))
                },path,1,0..2,2,Options::new(true,true,mode,0),|fetch|{
                    let e=fetch(0,false).err().unwrap();
                    assert!(guarded(&e));
                    // Give the producer time to steal freed memory while the
                    // consumer has not yet attempted the rejected index.
                    let early=signals.recv_timeout(Duration::from_millis(80)).is_ok();
                    if retry{
                        fetch(0,true)?;
                        fetch(2,false)?;
                        fetch(3,false)?;
                        assert!(!early,"lookahead decoded before the rejected frame was retried");
                        assert!(signals.try_recv().is_ok());
                        Ok(())
                    }else{
                        assert!(!early);
                        Err(invalid("cancel guarded packet"))
                    }
                });
                if retry{result.unwrap();}else{assert_eq!(result.err().unwrap().to_string(),"cancel guarded packet");}
            }
        }
    }
    #[test]
    fn channels_close_on_cancel_or_decode_failure(){
        let path=Path::new("TEST_0002.NEF");
        let frame=|_:&Path,_:Option<&mut [u8]>|Ok((Image{w:0,h:0,rgb:vec![]},Info::default()));
        for mode in ["prefetch","pipeline","serial","decode"]{
            let settings=||Options::new(true,true,mode,0);
            let cancel=run(frame,path,1,0..28,2,settings(),|fetch|{
                fetch(0,false)?;
                Err::<(),_>(invalid("stop"))
            });
            assert_eq!(cancel.err().unwrap().to_string(),"stop");
            let broken=run(|_,_|Err(invalid("failed")),path,1,0..28,2,settings(),|fetch|fetch(0,false));
            assert_eq!(broken.err().unwrap().to_string(),"failed");
            let (_,m)=run(frame,path,1,0..2,2,settings(),|fetch|{
                for i in [0,2,3]{fetch(i,false)?;}
                Ok(())
            }).unwrap();
            assert_eq!(m.mode,mode);
            assert_eq!(m.warmed,0);
        }
        let low=Options::new(true,false,"",0);
        assert!(low.prefetch&&!low.overlap);
        let sparse=Options::new(false,true,"",0);
        assert!(!sparse.prefetch&&!sparse.overlap);
    }
    #[test]
    fn lookahead_matches_full_and_partial_cache_misses(){
        for r in 1..=15{
            for count in [2*r+1,2*r+2,150,1200]{
                for (keep,devices) in [(0,0),(1,0),(r,0),(2*r-1,0),(2*r,0),(1,1),(r,r),(2*r-1,r),(2*r,r)]{
                    let order=misses(r,0..count-2*r,keep,devices).collect::<Vec<_>>();
                    assert_eq!(order.len(),2*r+(count-2*r-1)*(2*r+1-keep));
                    assert_eq!(&order[..2],&[r-1,r+1]);
                    let mut available=vec![false;count];
                    available[r]=true;
                    let mut actual=order.into_iter();
                    for o in 0..count-2*r{
                        let center=o+r;
                        for k in 0..=2*r{
                            let i=if k%2==0{center+k/2}else{center-1-k/2};
                            if !available[i]{assert_eq!(actual.next(),Some(i));}
                            available[i]=if devices>0{i>o&&i<=o+keep}else{retain_range(o,r,keep,0).contains(&i)};
                        }
                    }
                    assert_eq!(actual.next(),None);
                }
            }
        }
    }
}

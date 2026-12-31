//! A worker owns a single-photo session or one fixed-tripod stack.
mod stars;
mod light;
mod shadow;
const MASTER_BYTES:usize=64_000_000*12;
const LANDSCAPE_BYTES:usize=20_000_000;
mod ground;
mod stack;
use std::env;
use std::ffi::{c_void, CString, OsStr};
use std::io::{self, BufRead, Write};
use std::os::windows::ffi::OsStrExt;
use std::path::{Path, PathBuf};
use std::process::ExitCode;
use std::time::Instant;

const CAPACITY: usize = 640_000_000;
const PHOTO_BYTES: usize = 840_000_000;
type Handle = *mut c_void;

#[link(name="kernel32")]
extern "system" {
    fn LoadLibraryExW(name:*const u16, file:Handle, flags:u32) -> Handle;
    fn GetProcAddress(module:Handle, name:*const u8) -> Handle;
    fn OpenFileMappingW(access:u32, inherit:i32, name:*const u16) -> Handle;
    fn MapViewOfFile(mapping:Handle, access:u32, high:u32, low:u32, len:usize) -> Handle;
    fn UnmapViewOfFile(base:Handle) -> i32;
    fn CloseHandle(handle:Handle) -> i32;
}

fn invalid(msg:&str)->io::Error { io::Error::new(io::ErrorKind::InvalidInput,msg) }
fn wide(path:&OsStr)->Vec<u16> { path.encode_wide().chain(Some(0)).collect() }
fn utf8(path:&Path)->io::Result<CString> {
    CString::new(path.to_str().ok_or_else(||invalid("non-Unicode path"))?)
        .map_err(|_|invalid("invalid path"))
}
fn checked(handle:Handle)->io::Result<Handle> {
    if handle.is_null(){ Err(io::Error::last_os_error()) } else { Ok(handle) }
}
fn supported(path:&Path)->bool{
    matches!(path.extension().and_then(OsStr::to_str).unwrap_or("").to_ascii_lowercase().as_str(),
        "nef"|"tif"|"tiff")
}
fn valid_id(id:&str)->bool{ id.len()==32 && id.bytes().all(|c| c.is_ascii_hexdigit()) }

struct View(Handle);
impl View{
    fn open(id:&str,capacity:usize)->io::Result<Self>{
        if !valid_id(id){return Err(invalid("invalid session id"))}
        let name=wide(OsStr::new(&format!("Local\\TimeCraft-{id}")));
        // SAFETY: file map is created by the viewer for this session. MapViewOfFile
        // rejects a mapping shorter than the fixed pixel buffer.
        unsafe{
            let map=checked(OpenFileMappingW(2,0,name.as_ptr()))?;
            let buf=checked(MapViewOfFile(map,2,0,0,capacity));
            CloseHandle(map);
            Ok(Self(buf?))
        }
    }
}
impl Drop for View {
    fn drop(&mut self){unsafe{ UnmapViewOfFile(self.0); }}
}

#[derive(Debug,PartialEq)]
struct Request { seq:u64, ev:f64, kelvin:u32, contrast:i32, edge:u32, base:u32 }
impl Request{
    fn parse(line:&str)->io::Result<Self>{
        let a:Vec<_>=line.split_ascii_whitespace().collect();
        if a.len()!=6{return Err(invalid("expected sequence EV K contrast edge base"))}
        let r=Self{
            seq:a[0].parse().map_err(|_|invalid("sequence"))?,
            ev:a[1].parse().map_err(|_|invalid("exposure"))?,
            kelvin:a[2].parse().map_err(|_|invalid("temperature"))?,
            contrast:a[3].parse().map_err(|_|invalid("contrast"))?,
            edge:a[4].parse().map_err(|_|invalid("edge"))?,
            base:a[5].parse().map_err(|_|invalid("base"))?,
        };
        if r.seq==0 || !(-5.0..=5.0).contains(&r.ev) ||
            !(r.kelvin==0 || (1500..=60000).contains(&r.kelvin)) ||
            !(-100..=100).contains(&r.contrast) || r.base>2 ||
            !matches!(r.edge,0|1024|2560) || (r.base==2 && r.edge!=0){
            return Err(invalid("recipe out of range"))
        }
        Ok(r)
    }

    fn capacity(&self)->usize {
        if self.base==2 { PHOTO_BYTES } else { CAPACITY }
    }
}

#[repr(C)]
#[derive(Default)]
struct Output { width:u32, height:u32, loads:u32, demosaics:u32, stage:u32, scale:u32, extra:u32 }
impl Output {
    fn valid_for(&self, request:&Request)->bool {
        let pixels=self.width as u64*self.height as u64;
        if pixels==0 || pixels>105_000_000 ||
            (request.edge>0 && self.width.max(self.height)>request.edge) {
            return false;
        }
        if request.base==2 {
            self.scale==1 && u64::from(self.extra)==pixels*8 && pixels*8<=PHOTO_BYTES as u64
        } else {
            pixels*4+u64::from(self.extra)<=CAPACITY as u64 &&
                (request.base!=0 || self.extra==0)
        }
    }
}
type Open = unsafe extern "C" fn(*const i8,*const i8,*const i8,i32)->i32;
type Render = unsafe extern "C" fn(f64,u32,i32,u32,Handle,usize,u32,*mut Output)->i32;
type Close = unsafe extern "C" fn();
type WhiteBalance=unsafe extern "C" fn(*mut f64,*mut f64)->i32;
struct Engine { render:Render, close:Close, wb:WhiteBalance }
impl Engine{
    fn open(home:&Path,path:&Path,work:&Path)->io::Result<Self>{
        let dll_path=home.join("native").join("timecraft-rt.dll");
        if !dll_path.is_file(){return Err(invalid("missing native engine DLL"))}
        let module=wide(dll_path.as_os_str());
        let root=utf8(&home.join("engine"))?;
        let data=utf8(work)?;
        let file=utf8(path)?;
        let raw=path.extension().unwrap().eq_ignore_ascii_case("nef") as i32;
        // SAFETY: the pinned bridge's ABI is defined in native/bridge.cc.
        // Load only from the DLL directory and System32, never the photo's folder.
        // Keep the DLL loaded for the life of this single-photo process.
        unsafe{
            let dll=checked(LoadLibraryExW(module.as_ptr(),std::ptr::null_mut(),0x900))?;
            let open:Open=std::mem::transmute(checked(GetProcAddress(dll,b"tc_open_v3\0".as_ptr()))?);
            let render:Render=std::mem::transmute(checked(GetProcAddress(dll,b"tc_render_v3\0".as_ptr()))?);
            let close:Close=std::mem::transmute(checked(GetProcAddress(dll,b"tc_close_v3\0".as_ptr()))?);
            let wb:WhiteBalance=std::mem::transmute(checked(GetProcAddress(dll,b"tc_get_wb_v58\0".as_ptr()))?);
            let rc=open(root.as_ptr(),data.as_ptr(),file.as_ptr(),raw);
            if rc!=0{return Err(io::Error::other(format!("rtengine open failed ({rc})")))}
            Ok(Self{render,close,wb})
        }
    }
    fn render(&self,r:&Request,buf:&mut View)->io::Result<Output>{
        let mut result=Output::default();
        let rc=unsafe{(self.render)(r.ev,r.kelvin,r.contrast,r.edge,buf.0,r.capacity(),r.base,&mut result)};
        if rc!=0 || !result.valid_for(r) {
            return Err(io::Error::other(format!("rtengine render failed ({rc})")))
        }
        Ok(result)
    }
}
impl Drop for Engine{fn drop(&mut self){ unsafe{(self.close)()} }}

fn run()->io::Result<()>{
    let args:Vec<_>=env::args_os().skip(1).collect();
    let master=args.len()==3 && (args[2]=="--master"||args[2]=="--stack-master");
    let stacking=args.len()==3 && (args[2]=="--stack"||args[2]=="--stack-master");
    let landscape=args.len()==3 && args[2]=="--landscape";
    if !master && !landscape && !stacking && args.len()!=2{return Err(invalid("expected INPUT SESSION_ID"))}
    let path=PathBuf::from(&args[0]);
    let id=args[1].to_str().unwrap_or("");
    if !valid_id(id) || !path.is_absolute() || !path.is_file() || !supported(&path) {
        return Err(invalid("expected an existing NEF/TIFF and session id"))
    }
    let exe=env::current_exe()?;
    let home=exe.parent().ok_or_else(||invalid("missing engine directory"))?;
    // The desktop process validates the selected directory and keeps its
    // ancestors open for the lifetime of the native worker.
    let work=env::var_os("TIMECRAFT_ENGINE_WORK").map(PathBuf::from)
        .filter(|p|p.is_absolute() && p.is_dir())
        .ok_or_else(||invalid("missing engine work directory"))?;
    let mut input=io::stdin().lock().lines();
    if input.next().transpose()?.as_deref()!=Some("GO"){return Err(invalid("viewer disconnected"))}
    let mut buf=View::open(id,if master{MASTER_BYTES}else if landscape{LANDSCAPE_BYTES}
        else if stacking{CAPACITY}else{PHOTO_BYTES})?;
    if landscape{return stack::landscape(home,&work,&path,&mut buf,input);}
    if stacking{return stack::run(home,&work,&path,&mut buf,input,master);}
    if master{return stack::master(home,&work,&path,&mut buf,input);}
    let begin=Instant::now();
    let engine=Engine::open(home,&path,&work)?;
    let open_ms=begin.elapsed().as_millis();
    let mut last=0;
    for line in input{
        let line=line?;
        if line=="QUIT"{break}
        let request=Request::parse(&line)?;
        if request.seq<=last{return Err(invalid("out of order request"))}
        let start=Instant::now();
        let out=engine.render(&request,&mut buf)?;
        shadow::photo(&mut buf,out.width as usize*out.height as usize,request.base==2)?;
        let (mut kelvin,mut green)=(0.,0.);
        if unsafe{(engine.wb)(&mut kelvin,&mut green)}==0{
            println!("WB59 {kelvin:.5} {green:.12}");
        }
        println!("TC3 {} {} {} {} {} {} {} {} {} {}",request.seq,out.width,out.height,
            start.elapsed().as_millis(),if last==0{open_ms}else{0},out.loads,out.demosaics,out.stage,out.scale,out.extra);
        io::stdout().flush()?;
        last=request.seq;
    }
    Ok(())
}
fn main()->ExitCode {
    match run(){Ok(())=>ExitCode::SUCCESS,Err(e)=>{eprintln!("TimeCraft: {e}");ExitCode::FAILURE}}
}
#[cfg(test)]
mod tests{
    use super::*;
    #[test]
    fn neutral_and_native(){
        let q=Request::parse("1 0 0 0 0 0").unwrap();
        assert_eq!(q.edge,0);assert_eq!(q.kelvin,0);
        assert_eq!(std::mem::size_of::<Output>(),28);
    }
    #[test]
    fn manual_preview(){
        assert_eq!(Request::parse("2 1.50 0 -20 1024 0").unwrap().edge,1024);
        assert_eq!(Request::parse("25 -0.25 4100 12 2560 1").unwrap(),
            Request{seq:25,ev:-0.25,kelvin:4100,contrast:12,edge:2560,base:1});
    }
    #[test]
    fn full_size_photo16_uses_one_rgba16_payload_at_offset_zero(){
        let exact=Request::parse("8 -0.3 3800 11 0 2").unwrap();
        let preview=Request::parse("8 -0.3 3800 11 0 1").unwrap();
        let mut out=Output{width:14_000,height:7_500,scale:1,extra:840_000_000,..Default::default()};
        assert_eq!(exact.capacity(),PHOTO_BYTES);
        assert_eq!(preview.capacity(),CAPACITY);
        assert!(out.valid_for(&exact));
        assert!(!out.valid_for(&preview));
        out.extra-=1;
        assert!(!out.valid_for(&exact));
        out.extra+=1;
        out.scale=2;
        assert!(!out.valid_for(&exact));
    }
    #[test]
    fn reject_invalid(){
        for s in ["0 0 0 0 0 0","1 NaN 0 0 0 0","1 1 1499 0 0 0","1 0 0 101 0 0",
                  "1 0 0 0 8999 0","1 1,2 0 0 0 1","2 0 0 1 0 extra","1 0 0 0 2560 2",
                  "1 0 0 0 0 3","1 0 0 0 0"]{
            assert!(Request::parse(s).is_err());
        }
        assert!(!valid_id("../job"));assert!(valid_id("0123456789abcdef0123456789abcdef"));
        assert!(supported(Path::new("照片.NEF")));assert!(supported(Path::new("对比.tiff")));
        assert!(!supported(Path::new("file.tif.exe")));
    }
}

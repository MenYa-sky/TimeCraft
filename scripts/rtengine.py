"""Build the TimeCraft engine from pinned RT sources, in the project's own Windows cache."""
import argparse
from concurrent.futures import ThreadPoolExecutor
import hashlib
import json
import os
from pathlib import Path
import re
import shlex
import shutil
import subprocess as sp
import sys

ROOT = Path(__file__).resolve().parents[1]
os.chdir(ROOT)
N = Path('.cache/native')
RT = N / 'rt'
# Match environment.ps1, including a standalone invocation outside the repository.
override = os.environ.get('TIMECRAFT_DEVTOOLS')
if override and not Path(override).is_absolute():
    raise ValueError('TIMECRAFT_DEVTOOLS must be an absolute directory')
TOOLS = Path(override) if override else ROOT.parent / 'DevTools'
GCC = '16.2.0'
U = TOOLS / 'MinGW' / GCC / 'ucrt64'
SHARED = bool(override) or U.exists() or (TOOLS / 'Manifests' / f'MinGW-{GCC}.sha256').exists()
if not SHARED:
    U = N / 'ucrt64'
OBJ = N / 'obj'
BIN = U / 'bin'
RELEASE = 'rawtherapee-5.13.tar.xz'
SHA = '23bdff4b1817e1274c11a94b11d21cac59e9c1b1d209795d3194710ee73e77bf'
COMPILER = U / 'lib/gcc/x86_64-w64-mingw32' / GCC
MODULES = 'gtkmm-3.0 exiv2 libraw_r lcms2 fftw3f lensfun libiptcdata libjpeg libpng libtiff-4 zlib expat fmt'.split()
SYSTEM = Path(os.environ['SystemRoot']) / 'System32'
PACKAGES = json.loads(Path('scripts/rt-packages.json').read_text(encoding='utf8'))

def run(args, **kw):
    return sp.run(args, check=True, **kw)

def digest(path):
    with path.open('rb') as stream:
        return hashlib.file_digest(stream, 'sha256').hexdigest()

def verify(url, path, sha, allow_download):
    if (not path.exists() or digest(path)!=sha) and allow_download:
        path.parent.mkdir(parents=True, exist_ok=True)
        run([SYSTEM/'curl.exe','-fsSL','--proto','=https','--proto-redir','=https','--retry','2',
             '--connect-timeout','30','--max-time','900','-o',path,url])
    if not path.exists() or digest(path)!=sha:
        raise RuntimeError(f'Verify {path} or prepare with --download')

def check_shared():
    if not SHARED:
        return
    lock = U.parent / 'rt-packages.json'
    if not lock.is_file() or json.loads(lock.read_text(encoding='utf8')) != PACKAGES:
        raise RuntimeError(f'Missing or incompatible MinGW package list: {lock}')
    for tool in ('gcc', 'g++', 'pkgconf', 'objdump', 'nm'):
        if not (BIN/(tool+'.exe')).is_file():
            raise RuntimeError(f'Missing shared tool {tool} in {BIN}')
    for option, expected in [('-dumpfullversion', GCC), ('-dumpmachine', 'x86_64-w64-mingw32')]:
        if sp.check_output([BIN/'g++.exe', option], text=True).strip() != expected:
            raise RuntimeError(f'Expected {expected} in {BIN}')

def prepare(allow_download):
    check_shared()
    N.mkdir(parents=True,exist_ok=True)
    archive=N/RELEASE
    verify('https://github.com/RawTherapee/RawTherapee/releases/download/5.13/'+RELEASE,archive,SHA,allow_download)
    if not (RT/'rtengine/CMakeLists.txt').is_file():
        RT.mkdir(exist_ok=True)
        run([SYSTEM/'tar.exe','-xf',archive,'--strip-components','1','-C',RT,'--exclude','*/rtdata/*'])
    if SHARED:
        # The shared installation is read-only, including with --download.
        configure()
        print('Verified RT 5.13 source, shared package list and build modules:', U, flush=True)
        return
    def get(item):
        key,(name,sha,_,size)=item
        package=N/'pkgs'/name
        verify('https://repo.msys2.org/mingw/ucrt64/'+name,package,sha,allow_download)
    with ThreadPoolExecutor(6) as pool:
        list(pool.map(get,PACKAGES.items()))
    # After moving ucrt64, old extraction receipts can outlive the local tree.
    # A first extracted package must not make the remaining receipts valid again.
    installed = U.is_dir()
    for key,(name,sha,_,size) in PACKAGES.items():
        marker=N/'pkgs'/(key+'.ok')
        if not size or (installed and marker.exists() and marker.read_text().strip()==sha):
            continue
        run([SYSTEM/'tar.exe','-xf',N/'pkgs'/name,'-C',N,'--exclude','ucrt64/share/locale',
             '--exclude','ucrt64/share/man','--exclude','ucrt64/share/doc','--exclude','.BUILDINFO',
             '--exclude','.MTREE','--exclude','.PKGINFO','--exclude','.INSTALL'])
        marker.write_text(sha)
    print('Verified RT 5.13 and Windows build dependencies.',flush=True)

def configure():
    OBJ.mkdir(parents=True,exist_ok=True)
    (OBJ/'rtgui').mkdir(exist_ok=True)
    os.environ['PATH']=str(BIN.resolve())+os.pathsep+os.environ['PATH']
    temp = Path('.cache/temp')
    temp.mkdir(exist_ok=True)
    for name in ('TEMP', 'TMP', 'TMPDIR'):
        os.environ[name] = str(temp)
    os.environ.pop('PKG_CONFIG_PATH', None)
    os.environ['PKG_CONFIG_LIBDIR']=os.pathsep.join(str((U/d).resolve()) for d in ['lib/pkgconfig','share/pkgconfig'])
    # GNU as and ld cannot round-trip the project's Chinese absolute path.
    # Use relative inputs, explicit startup-object paths and streamed assembly.
    def flags(option):
        data=sp.check_output([BIN/'pkgconf.exe', option,*MODULES]).decode('utf8')
        if not SHARED:
            prefix = U.resolve().as_posix()
            data = data.replace(prefix.replace(' ',r'\ '), U.as_posix()).replace(prefix, U.as_posix())
        return shlex.split(data)
    return flags('--cflags'),flags('--libs')

def write_if_changed(path,data):
    if not path.exists() or path.read_text(encoding='utf8')!=data:
        path.write_text(data,encoding='utf8',newline='\n')

def bayer_source(source):
    # LibRaw has already unpacked the 14-bit NEF at this point. For these
    # uncropped, single-exposure mosaics raw2image only scatters each ushort
    # to one of four channels. RT immediately picks that same channel again.
    # Keep all camera/color/black metadata and RT's normal preprocessing.
    text=source.read_text(encoding='utf8')
    hooks=[
        ('#include "rawimage.h"', '''#include "rawimage.h"
#include <cstdlib>
#include <cstring>
thread_local bool tc_mosaic_request = false;
thread_local unsigned tc_mosaic_frames = 0;
extern thread_local const char* tc_input_name;
extern thread_local unsigned char* tc_input_bytes;
extern thread_local int tc_input_size;
extern thread_local unsigned tc_input_frames;'''),
        ('if (!ifp) {\n        ifp = gfopen(ifname);', '''bool directMosaic = false;
    if (!ifp) {
        if (tc_input_name && !std::strcmp(tc_input_name, ifname)) {
            ifp = rtengine::fopen(reinterpret_cast<unsigned*>(tc_input_bytes), tc_input_size);
            ++tc_input_frames;
        } else {
            ifp = gfopen(ifname);
        }'''),
        ('''err = libraw->raw2image();
                if (err) {
                    return err;
                }
                image = libraw->imgdata.image;''', '''const auto &s = rd.sizes;
                const auto &id = rd.iparams;
                const char* referenceMode = std::getenv("TIMECRAFT_RAW_REFERENCE");
                directMosaic = tc_mosaic_request && rd.raw_image && !dng_version &&
                    !std::strcmp(id.make, "Nikon") && !std::strcmp(id.model, "Z 7_2") &&
                    id.raw_count == 1 && libraw->unpack_function_name() &&
                    !std::strcmp(libraw->unpack_function_name(), "nikon_14bit_load_raw()") &&
                    id.filters == filters && filters > 1000 && colors == 3 && isBayer() &&
                    raw_width == 8288 && raw_height == 5520 &&
                    s.raw_width == raw_width && s.raw_height == raw_height &&
                    s.width == width && s.height == height && width == raw_width && height == raw_height &&
                    !s.left_margin && !s.top_margin && !left_margin && !top_margin &&
                    s.raw_pitch == 2u*raw_width && !rd.ioparams.fuji_width &&
                    (!referenceMode || std::strcmp(referenceMode, "1") != 0);
                if (!directMosaic) {
                    err = libraw->raw2image();
                    if (err) {
                        return err;
                    }
                    image = libraw->imgdata.image;
                }'''),
        ('''if (adjust_margins) {
            top_margin = raw_top_margin;
            left_margin = raw_left_margin;
        }''', '''if (adjust_margins) {
            top_margin = raw_top_margin;
            left_margin = raw_left_margin;
        }
        if (directMosaic) {
            if (width != raw_width || height != raw_height || top_margin || left_margin) {
                // A custom camera-constant crop needs the ordinary CFA path.
                const int err = libraw->raw2image();
                if (err) return err;
                image = libraw->imgdata.image;
            } else {
                // Non-owning until compress_image() recycles LibRaw.
                raw_image = libraw->imgdata.rawdata.raw_image;
            }
        }'''),
        ('if (!image && !image_from_float) {','''const bool directMosaic = decoder == Decoder::LIBRAW &&
        raw_image && libraw && raw_image == libraw->imgdata.rawdata.raw_image && !image;
    if (!directMosaic && !image && !image_from_float) {'''),
        ('if (float_raw_image && filters) {','''if (directMosaic) {
        #pragma omp parallel for schedule(static)
        for (int y = 0; y < height; ++y) {
            const auto* row = raw_image + size_t(y)*width;
            std::copy_n(row, width, this->data[y]);
        }
        ++tc_mosaic_frames;
        if (freeImage) raw_image = nullptr;
    } else if (float_raw_image && filters) {''')
    ]
    for before,after in hooks:
        if text.count(before)!=1:raise RuntimeError('5.13 mosaic adapter hook mismatch: '+before[:40])
        text=text.replace(before,after)
    return text

def sources():
    recipe=(RT/'rtengine/CMakeLists.txt').read_text(encoding='utf8').split('add_library(rtengine')[0]
    parts=re.findall(r'^\s*([\w/]+\.(?:cc|c))\s*$',recipe,flags=re.M)
    engine=[RT/'rtengine'/f for f in parts if f!='svgrender.cc']
    # No GUI loop in this host. Keep the worker's one-request-at-a-time model:
    # complete the upstream process() before inspecting any of its buffers.
    # Apply these narrow changes to an isolated build copy of pinned 5.13.
    ipc=RT/'rtengine/improccoordinator.cc'
    patched=ipc.read_text(encoding='utf8')
    body='void ImProcCoordinator::endUpdateParams(int changeFlags)\n{\n    changeSinceLast |= changeFlags;\n\n    paramsUpdateMutex.unlock();\n    startProcessing();'
    hook='imgsrc->demosaic(rp, autoContrast, contrastThreshold, params->pdsharpening.enabled);'
    final_lab='workimg = ipf.lab2rgb(nprevl, 0, 0, pW, pH, params->icm);'
    if patched.count(body)!=1 or patched.count(hook)!=1 or patched.count(final_lab)!=1:
        raise RuntimeError('5.13 coordinator does not match the synchronous adapter')
    patched=patched.replace(body,body.replace('startProcessing();','process();'))
    patched='// TimeCraft synchronous worker adapter and diagnostics\nunsigned tc_demosaics = 0;\n'+patched.replace(hook,'++::tc_demosaics;\n            '+hook)
    # The bridge reads the last completed full-size Lab buffer while the
    # synchronous coordinator is idle. Keep the object owned by rtengine.
    patched='#include "labimage.h"\nvoid tc_set_photo_lab(const rtengine::LabImage*) noexcept;\n'+patched
    patched=patched.replace(final_lab,final_lab+'\n                ::tc_set_photo_lab(nprevl);')
    write_if_changed(OBJ/'improccoordinator.cc',patched)
    engine[engine.index(ipc)]=OBJ/'improccoordinator.cc'
    # GLib passes UTF-8 paths, while CRT fopen uses the system code page.
    cam=RT/'rtengine/camconst.cc'
    raw=cam.read_text(encoding='utf8')
    opener='FILE *stream = fopen(filename, "rt");'
    if raw.count(opener)!=1:
        raise RuntimeError('5.13 camera loader does not match the UTF-8 patch')
    patched=raw.replace(opener,opener.replace('fopen','g_fopen'))
    patched=patched.replace('parse_camera_constants_file(f);','if (parse_camera_constants_file(f)) ++::tc_camera_files;')
    write_if_changed(OBJ/'camconst.cc','#include <glib/gstdio.h>\nunsigned tc_camera_files=0;\n'+patched)
    engine[engine.index(cam)]=OBJ/'camconst.cc'
    # Exiv2 0.28's narrow FileIo can silently miss metadata on Windows
    # paths containing Chinese characters. Tie a read-only GLib mapping
    # to MemIo's lifetime, including the engine metadata cache.
    metadata=RT/'rtengine/metadata.cc'
    original=metadata.read_text(encoding='utf8')
    opener='auto image = Exiv2::ImageFactory::open(Glib::filename_from_utf8(fname));'
    if original.count(opener)!=1:raise RuntimeError('5.13 metadata opener mismatch')
    patched=original.replace(opener,'''using Mapping=std::shared_ptr<GMappedFile>;
    struct MappedInput final : Exiv2::MemIo {
        Mapping keep;
        explicit MappedInput(Mapping f)
          : Exiv2::MemIo(reinterpret_cast<const Exiv2::byte*>(g_mapped_file_get_contents(f.get())),
                         g_mapped_file_get_length(f.get())),keep(std::move(f)) {}
    };
    auto image = [&]() -> Exiv2::Image::UniquePtr {
        if(!check_exif)return Exiv2::ImageFactory::open(Glib::filename_from_utf8(fname));
        auto* raw=g_mapped_file_new(fname.c_str(),false,nullptr);
        if(!raw)throw std::runtime_error("Cannot open image metadata");
        Mapping mapping(raw,g_mapped_file_unref);
        return Exiv2::ImageFactory::open(std::make_unique<MappedInput>(mapping));
    }();''')
    patched=patched.replace('IMAGE_CACHE_SIZE = 200;', 'IMAGE_CACHE_SIZE = 2;')
    patched=patched.replace('    image->readMetadata();','    if(!image)throw std::runtime_error("Unsupported image metadata");\n    image->readMetadata();')
    write_if_changed(OBJ/'metadata.cc',patched)
    engine[engine.index(metadata)]=OBJ/'metadata.cc'
    # AMaZE dynamically assigns 128-pixel steps to OpenMP threads. Reusing
    # a previous tile's scratch data can change a few pixels near corners
    # between two decodes of the same NEF. Start every tile as a fresh one.
    amaze=RT/'rtengine/amaze_demosaic_RT.cc'
    text=amaze.read_text(encoding='utf8')
    size='14 * sizeof(float) * ts * ts + sizeof(char) * ts * tsh + 18 * cldf * 64 + 63'
    hook='memset(&nyquist[3 * tsh], 0, sizeof(unsigned char) * (ts - 6) * tsh);'
    if text.count('calloc('+size+', 1)')!=1 or text.count(hook)!=1:
        raise RuntimeError('5.13 AMaZE tile layout mismatch')
    write_if_changed(OBJ/amaze.name,text.replace(hook,'memset(buffer, 0, '+size+');'))
    engine[engine.index(amaze)]=OBJ/amaze.name
    raw=RT/'rtengine/rawimage.cc'
    write_if_changed(OBJ/raw.name,bayer_source(raw))
    engine[engine.index(raw)]=OBJ/raw.name
    # Observe whether the reference pass clips source RGB before exposure.
    # The extra getImage() for the texture disables clipping, so it must
    # never replace the reference RAW decision.
    for filename, hook, record in [
        ('rawimagesource.cc',
         'const bool doClip = (chmax[0] >= clmax[0] || chmax[1] >= clmax[1] || chmax[2] >= clmax[2]) && !hrp.hrenabled && hrp.clampOOG;',
         'if (hrp.clampOOG) ::tc_headroom = !doClip;'),
        ('stdimagesource.cc','img->getStdImage(ctemp, tran, image, pp);',
         '::tc_headroom = bool(img->getSampleFormat() & (IIOSF_LOGLUV24 | IIOSF_LOGLUV32 | IIOSF_FLOAT16 | IIOSF_FLOAT24 | IIOSF_FLOAT32));')
    ]:
        source=RT/'rtengine'/filename
        text=source.read_text(encoding='utf8')
        if filename=='rawimagesource.cc':
            # Only RawImageSource's single-frame load goes directly into
            # compress_image. Thumbnails and multi-shot loaders need get_image.
            load='errCode = riFrames.back()->loadRaw(true, 0, true, plistener, 0.8);'
            if text.count(load)!=1:raise RuntimeError('5.13 single-frame loader mismatch')
            text='extern thread_local bool tc_mosaic_request;\n'+text.replace(load,'''{
            struct Request {
                Request() { ::tc_mosaic_request = true; }
                ~Request() { ::tc_mosaic_request = false; }
            } request;
            '''+load+'''
        }''')
        if text.count(hook)!=1:raise RuntimeError('5.13 source clip hook mismatch: '+filename)
        write_if_changed(OBJ/filename,'extern bool tc_headroom;\n'+text.replace(hook,hook+'\n    '+record))
        engine[engine.index(source)]=OBJ/filename
    # alignedmalloc.cc is empty without HAVE_UNALIGNED_MALLOC on x64.
    gui=[RT/'rtgui'/f for f in 'editcallbacks.cc multilangmgr.cc options.cc paramsedited.cc pathutils.cc threadutils.cc'.split()]
    return engine+gui

def compile_files(jobs):
    check_shared()
    cflags,libs=configure()
    write_if_changed(OBJ/'rtgui/version.h','#pragma once\n#define RTVERSION "5.13"\n#define CACHEFOLDERNAME "TimeCraft"\n')
    paths=sources()
    if not paths or len(paths)<120:
        raise RuntimeError('unexpected rtengine source list')
    bridge=Path('native/bridge.cc')
    flags=['-pipe','-O2','-fopenmp','-fno-math-errno','-ffp-contract=off','-DNDEBUG','-DSTRICT_MUTEX=1',
           '-DTRACE_MYRWMUTEX=0','-DAUTO_GDK_FLUSH=0','-DMYFILE_MMAP','-DCMS_NO_REGISTER_KEYWORD',
           '-DRT_FFTW3F_OMP','-Wno-attributes','-Wno-deprecated-declarations','-Wno-unused-result','-Wa,-mbig-obj',
           '-I'+OBJ.as_posix(),'-I'+RT.as_posix(),'-I'+(RT/'rtengine').as_posix(),
           '-I'+(RT/'rtengine/klt').as_posix(),'-I'+(RT/'rtgui').as_posix(),*cflags]
    def build(src):
        dest=OBJ/(src.name+'.o')
        cmd=[BIN/('gcc.exe' if src.suffix=='.c' else 'g++.exe'),*flags]
        if src.suffix!='.c':cmd+=['-std=c++17']
        if src.name=='rtthumbnail.cc':cmd+=['-include','shlwapi.h']
        if src.name=='options.cc':cmd+=['-I'+(OBJ/'rtgui').as_posix()]
        if src.name=='procparams.cc':cmd+=['-fno-tree-pta']
        cmd+=['-c',src.as_posix(),'-o',dest.as_posix()]
        stamp=dest.with_suffix('.stamp')
        mark=hashlib.sha256((repr(cmd)+digest(src)).encode()).hexdigest()
        if src==bridge:mark+=digest(Path('native/preview.h'))
        if dest.exists() and stamp.exists() and stamp.read_text()==mark:
            return dest
        print('Compiling',src.name,flush=True)
        with dest.with_suffix('.log').open('wb') as f:
            rc=sp.run(cmd,stdout=f,stderr=sp.STDOUT,creationflags=sp.BELOW_NORMAL_PRIORITY_CLASS).returncode
        if rc:
            print('FAILED',src.name,flush=True)
            return None
        stamp.write_text(mark)
        return dest
    with ThreadPoolExecutor(jobs) as pool:
        objs=list(pool.map(build, paths))
    if None in objs:
        raise RuntimeError('Compilation failed, see .cache/native/obj/*.log')
    if not bridge.exists():
        print('Engine objects ready',flush=True)
        return
    objs.append(build(bridge))
    if not objs[-1]:
        raise RuntimeError('See .cache/native/obj/bridge.cc.log')
    output=N/'timecraft-rt.dll'
    cmd=[BIN/'g++.exe','-pipe','-fopenmp','-shared','-s','-B'+COMPILER.as_posix()+'/',
         '-B'+(U/'lib').as_posix()+'/','-L'+COMPILER.as_posix(),'-L'+(U/'lib').as_posix(),
         '-o',output.as_posix(),*[p.as_posix() for p in objs],*libs,'-lfftw3f_omp','-lws2_32','-lshlwapi','-lwinmm']
    run(cmd,creationflags=sp.BELOW_NORMAL_PRIORITY_CLASS)
    print('Linked',output,flush=True)

def deploy():
    output=N/'timecraft-rt.dll'
    folder=Path('app/native')
    folder.mkdir(parents=True,exist_ok=True)
    # Only the linked DLL tree, isolated from the CLI's different CRT.
    available={p.name.lower():p for p in BIN.glob('*.dll')}
    pending=[output]
    done=set()
    while pending:
        path=pending.pop()
        if path in done:continue
        done.add(path)
        dump=sp.check_output([BIN/'objdump.exe','-p',path.as_posix()]).decode(errors='replace')
        for dep in re.findall(r'DLL Name:\s+(\S+)',dump):
            if dep.lower() in available:pending.append(available[dep.lower()])
            elif not dep.lower().startswith(('api-ms-','ext-ms-')) and not (SYSTEM/dep).exists():
                raise RuntimeError('Missing dependency '+dep)
    for p in done:
        dst=folder/p.name
        if not dst.is_file() or digest(p)!=digest(dst):
            shutil.copyfile(p,dst)
    print('Deployed',len(done),'native DLLs')

if __name__=='__main__':
    parser=argparse.ArgumentParser()
    parser.add_argument('--download',action='store_true')
    parser.add_argument('--prepare',action='store_true')
    parser.add_argument('--jobs',type=int,default=5)
    parser.add_argument('--deploy',action='store_true')
    args=parser.parse_args()
    if args.prepare or args.download:prepare(args.download)
    else:
        compile_files(args.jobs)
        if args.deploy:deploy()

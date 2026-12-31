"""Measure the shipping Windows NEF bridge. No rendered images on disk.

Run from the project with python -B scripts/check-raw.py PHOTO... --repeat 3.
One process is one color/WB session. Use identical input order for comparisons.
--paired-ssd uses one disposable, verified copy at a time in the project cache.
"""
import argparse
import ctypes as c
import hashlib
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import time
import uuid


def paired(args):
    """Compare warmed reads of one remote Nikon Z 7 II exposure and its SSD copy."""
    if args.landscape or args.buffer or args.warm or args.repeat != 1:
        raise ValueError('the paired benchmark controls its own warm-up and reads full size')
    cache = Path(__file__).resolve().parents[1] / '.cache' / 'work' / 'validation-078'
    cache.mkdir(parents=True, exist_ok=True)
    for number,path in enumerate(args.photo):
        path = path.absolute()
        stat = path.stat()
        if not 0 < stat.st_size <= 100_000_000 or path.suffix.lower() != '.nef':
            raise ValueError('expected NEF below the per-file benchmark budget')
        with tempfile.NamedTemporaryFile(dir=cache, prefix='ssd-', suffix='.NEF', delete_on_close=False) as tmp:
            clock = time.perf_counter
            start = clock()
            original = hashlib.sha256()
            with path.open('rb') as src:
                for data in iter(lambda:src.read(1024*1024),b''):
                    original.update(data)
                    tmp.write(data)
            tmp.flush()
            os.fsync(tmp.fileno())
            tmp.close()
            stage_ms = round((clock()-start)*1000,2)
            with open(tmp.name,'rb') as copy:
                if hashlib.file_digest(copy,'sha256').digest() != original.digest():
                    raise IOError('SSD copy differs from original')
            # Separate short-lived processes let the engine release every
            # metadata mapping before Windows removes this single temp file.
            def measure(files, reference):
                env = dict(os.environ, TIMECRAFT_RAW_BUFFER='0' if reference else '1')
                env.pop('TIMECRAFT_RAW_REFERENCE',None)
                if reference:
                    env['TIMECRAFT_RAW_REFERENCE']='1'
                cmd = [sys.executable,'-B','-X','utf8',__file__,*files,'--threads',str(args.threads)]
                result = subprocess.run(cmd,env=env,stdout=subprocess.PIPE,check=True,
                                        creationflags=subprocess.CREATE_NO_WINDOW,timeout=150)
                rows = [json.loads(line) for line in result.stdout.splitlines() if line.startswith(b'{')]
                if len(rows)!=len(files):
                    raise ValueError('incomplete decoder log')
                return rows
            # Every exposure gets the same first-frame WB initialization.
            # Rotate order to avoid assigning all late runs to the reference.
            cases = [(path,False),(tmp.name,False),(tmp.name,True)]
            results = {}
            for idx in ((number+i)%3 for i in range(3)):
                name,old = cases[idx]
                results[idx], = measure([name],old)
            remote,local,reference = (results[i] for i in range(3))
            paths = [(row['direct'],row['staged']) for row in (remote,local,reference)]
            if paths != [(1,1),(1,0),(0,0)]:
                raise ValueError(f'expected optimized network, optimized SSD and reference SSD, got {paths}')
            if any(row['sha256']!=local['sha256'] or row['metadata']!=local['metadata']
                   for row in (remote,reference)):
                raise ValueError('full linear RGB32F or metadata mismatch: '+path.name)
            after = path.stat()
            if (stat.st_size,stat.st_mtime_ns)!=(after.st_size,after.st_mtime_ns):
                raise ValueError('source changed during comparison')
            for row in (local,reference):
                row['image']=path.name
            print(json.dumps(dict(image=path.name,bytes=stat.st_size,stage_ms=stage_ms,warmed=True,
                                  remote=remote,ssd=local,ssd_reference=reference)),flush=True)


class Info(c.Structure):
    _fields_ = [('stamp', c.c_int64), ('width', c.c_uint), ('height', c.c_uint),
                ('iso', c.c_uint), ('kelvin', c.c_uint), ('shutter', c.c_double),
                ('aperture', c.c_double), ('focal', c.c_double)]


def run(args):
    root = Path(__file__).resolve().parents[1]
    work = root / '.cache' / 'work' / 'validation-078' / ('raw-' + uuid.uuid4().hex)
    work.mkdir(parents=True)
    try:
        measure_session(args, root / 'app', work)
    finally:
        # The paired benchmark runs three processes per exposure. Only
        # release this process's own empty directory, never engine files.
        try:
            work.rmdir()
        except OSError:
            pass


def measure_session(args, app, work):
    for name in ('TEMP', 'TMP', 'RT_CACHE', 'RT_SETTINGS', 'TIMECRAFT_ENGINE_WORK'):
        os.environ[name] = str(work)
    os.environ.update(OMP_WAIT_POLICY='PASSIVE', OMP_NUM_THREADS=str(args.threads))
    library = app / 'native' / 'timecraft-rt.dll'
    with os.add_dll_directory(str(library.parent)):
        dll = c.CDLL(str(library))
        dll.tc_start_v5.argtypes = [c.c_char_p, c.c_char_p]
        dll.tc_close_v3.restype = None
        dll.tc_timing_v7.restype = None
        decode = dll.tc_landscape_v9 if args.landscape else dll.tc_linear_v5
        direct = getattr(dll, 'tc_mosaic_count_v78', lambda: 0)
        supplied = getattr(dll, 'tc_input_count_v78', lambda: 0)
        decode.argtypes = [c.c_char_p, c.c_void_p, c.c_size_t, c.POINTER(Info)]
        if args.buffer:
            if args.landscape:
                raise ValueError('staged decode is for stacking')
            buffered = dll.tc_linear_buffer_v78
            buffered.argtypes = [*decode.argtypes, c.c_void_p, c.c_size_t]
            decode = buffered
        if dll.tc_start_v5(str(app / 'engine').encode(), str(work).encode()):
            raise RuntimeError('rtengine initialization failed')
        try:
            buf = (c.c_float * (3 * (1280 * 1280 if args.landscape else 64_000_000)))()
            counters = (c.c_uint64 * 4)()
            clock = time.perf_counter
            for turn in range(args.repeat):
                for path in args.photo:
                    path = path.absolute()
                    stat = path.stat()
                    started = clock()
                    extra = ()
                    if args.buffer:
                        if not 0 < stat.st_size <= 128*1024*1024:
                            raise ValueError('staged decode supports 1..128 MiB')
                        source = bytearray(path.read_bytes())
                        extra = ((c.c_ubyte*len(source)).from_buffer(source), len(source))
                    elif args.warm:
                        with path.open('rb') as file:
                            while file.read(1024 * 1024):
                                pass
                    info = Info()
                    before, used, staged = list(counters), direct(), supplied()
                    start = clock()
                    result = decode(str(path).encode(), buf, len(buf), c.byref(info), *extra)
                    duration = clock() - start
                    if result or not 0 < info.width * info.height <= len(buf) // 3:
                        raise RuntimeError(f'{path.name} decode error {result}')
                    dll.tc_timing_v7(counters)
                    after = path.stat()
                    if stat.st_size != after.st_size or stat.st_mtime_ns != after.st_mtime_ns:
                        raise RuntimeError('input changed')
                    pixels = memoryview(buf).cast('B')[:12 * info.width * info.height]
                    print(json.dumps(dict(
                        image=path.name, turn=turn, landscape=args.landscape, threads=args.threads,
                        direct=direct()-used, staged=supplied()-staged,
                        warm_ms=round((start-started)*1000, 2), elapsed_ms=round(duration*1000, 2),
                        stages_ms=[round((x-y)/1000, 2) for x,y in zip(counters, before)],
                        metadata=[getattr(info, name) for name, _ in info._fields_],
                        sha256=hashlib.sha256(pixels).hexdigest(),
                    )), flush=True)
        finally:
            dll.tc_close_v3()


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('photo', nargs='+', type=Path)
    parser.add_argument('--repeat', type=int, default=1, choices=range(1, 51))
    parser.add_argument('--threads', type=int, default=6, choices=range(1, 65))
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument('--warm', action='store_true')
    mode.add_argument('--buffer', action='store_true')
    mode.add_argument('--paired-ssd', action='store_true')
    parser.add_argument('--landscape', action='store_true')
    options = parser.parse_args()
    (paired if options.paired_ssd else run)(options)

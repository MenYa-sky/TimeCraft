"""Read an actual V10 stack journal, drive the full-resolution worker, and sample linear RGB.

Use the same origin, frame span and output reference for both builds. This times the
stack worker (including I/O), not grading or video encoding. Never edits the journal.
"""
import argparse
import array
import hashlib
import json
import math
import mmap
import os
from pathlib import Path
import subprocess
import time
import uuid

ROOT = Path(__file__).resolve().parents[1]


def require(condition, message):
    if not condition:
        raise ValueError(message)


def check_pixels(view, w, h, ridge, frame, args):
    # Cover the full image including corners, with extra samples at the seam.
    samples = array.array('f')
    for j in range(0, w*h, 509):
        samples.extend(view[j*3:j*3+3])
    for x in range(0, w, 4):
        j = min(max(ridge[x], 8), h-9)
        for y in range(j-8, j+9):
            start = 3*(w*y+x)
            samples.extend(view[start:start+3])
    result = dict(count=len(samples), sha256=hashlib.sha256(view).hexdigest())
    path = args.reference / f'linear-{frame:06d}.bin'
    if args.record:
        with path.open('xb') as file:
            samples.tofile(file)
    else:
        expected = array.array('f')
        with path.open('rb') as file:
            expected.fromfile(file, len(samples))
            require(not file.read(1), 'unexpected reference size')
        errors = [abs(a-b) for a,b in zip(expected, samples)]
        result.update(mean=math.fsum(errors) / len(samples), peak=max(errors))
        require(result['mean'] <= 1e-6 and result['peak'] <= .002, result)
    return result


def run(args):
    plan = json.loads((args.stack / 'plan.json').read_bytes())
    manifest = [json.loads(row) for row in (args.stack / 'frames.jsonl').read_bytes().splitlines()]
    require(plan['version'] == 10 and not plan['Color'] and len(manifest) == plan['frames']
            and 1 <= args.first <= args.last <= len(manifest), 'expected complete V10 default-color stack')
    begin, end = args.first-1, args.last
    rows = manifest[begin:end]
    for item in plan['inputs']:
        name = item['name']
        require(name == Path(name).name and name.lower().endswith('.nef'), 'invalid filename')
        stat = (args.raw / name).stat()
        # The manifest stores .NET UTC ticks since 0001-01-01.
        require(stat.st_size == item['Size'] and stat.st_mtime_ns//100+621355968000000000 == item['Modified'], name)
    app = ROOT / 'app'
    key = uuid.uuid4().hex
    work = ROOT / '.cache' / 'work' / 'validation-078' / ('stack-' + key)
    work.mkdir(parents=True)
    env = dict(os.environ, OMP_WAIT_POLICY='PASSIVE', OMP_NUM_THREADS=str(args.threads),
               TIMECRAFT_DISABLE_GPU='1' if args.cpu else '0')
    for name in ('TEMP', 'TMP', 'RT_CACHE', 'RT_SETTINGS', 'TIMECRAFT_ENGINE_WORK'):
        env[name] = str(work)
    sky, ground = plan['sky']//2, plan['ground']//2
    center = args.raw.resolve() / plan['inputs'][max(sky,ground)]['name']
    args.reference.mkdir(exist_ok=True, parents=True)
    started = time.perf_counter()
    with mmap.mmap(-1, 768_000_000, tagname='Local\\TimeCraft-'+key) as mapping, \
            subprocess.Popen([app/'timecraft-core.exe', center, key, '--stack-master'], cwd=app,
                             stdin=subprocess.PIPE, stdout=subprocess.PIPE, env=env, encoding='utf8',
                             creationflags=subprocess.CREATE_NO_WINDOW) as child:
        def send(line):
            child.stdin.write(line+'\n')
            child.stdin.flush()
        try:
            send('GO')
            frame = begin
            checked = 0
            stats = None
            for line in child.stdout:
                fields = line.split()
                if fields[:1] not in (['TS5'], ['TS6']):
                    continue
                code = fields[1]
                if code == 'REF':
                    w,h = map(int,fields[2:4])
                    require((w,h)==(plan['Width'],plan['Height']), 'size')
                    print(line.strip(), flush=True)
                    tracks = ' '.join(str(t[k]) for t in plan['meteors']
                                      for k in ['Index','X1','Y1','X2','Y2','Radius'])
                    edges = ' '.join(map(str,plan['Boundary']))
                    send(f"BATCH16 {len(plan['inputs'])} 1 {sky} {ground} {plan['feather']} 0 "
                         f"M19 {len(plan['meteors'])} {tracks} {edges}")
                    send(f'WINDOWS {begin} {end} 0 ' + ' '.join(str(m['skyRadius']) for m in rows))
                elif code == 'READY':
                    now = time.perf_counter()
                    m = manifest[frame]
                    require(frame < end and int(fields[2]) == frame+1 and
                            list(map(int,fields[3:7])) == [m['inputIndex'], w, h, m['captureTime']]
                            and fields[7] == ('CPU' if args.cpu else 'GPU') and
                            list(map(int,fields[11:])) == [m['skyRadius'],0,m['groundMask']], line)
                    frame += 1
                    with memoryview(mapping)[:12*w*h].cast('f') as view:
                        metrics = check_pixels(view,w,h,plan['Boundary'],frame,args)
                    checked += time.perf_counter() - now
                    print(line.strip(),json.dumps(metrics),flush=True)
                    send(f'ACK {frame}')
                elif code != 'LOAD':
                    print(line.strip(),flush=True)
                    if code == 'PERF':
                        stats = fields
                    if code == 'DONE':
                        require(stats and frame == end and int(fields[2]) == end-begin, 'incomplete render')
                        print(f'wall_s={time.perf_counter()-started:.3f} measurement_s={checked:.3f}',flush=True)
                        require(child.wait(timeout=20) == 0, 'worker failure')
                        return
            raise RuntimeError('worker stopped')
        finally:
            if child.poll() is None:
                child.kill()


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('raw', type=Path)
    parser.add_argument('stack', type=Path)
    parser.add_argument('reference', type=Path)
    parser.add_argument('first', type=int)
    parser.add_argument('last', type=int)
    parser.add_argument('--threads', type=int, default=6, choices=range(1, 65))
    parser.add_argument('--cpu', action='store_true')
    parser.add_argument('--record', action='store_true')
    run(parser.parse_args())

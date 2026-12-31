"""Read-only cross-checks for a TimeCraft V10 stack journal or a V78 video probe.

python -B scripts/check-phase5.py stack BATCH [--compare PREVIOUS] [--raw ORIGINALS]
python -B scripts/check-phase5.py film MOVIE.mp4 PROBE.bin [--detail]

Video probes contain exact 10-bit samples in the encoder's original planar order.
No frame extraction on disk and no third-party Python packages are required.
"""
import argparse
import array
import collections
import hashlib
import json
import math
from pathlib import Path
import re
import statistics
import struct
import subprocess
import sys

ROOT = Path(__file__).resolve().parents[1]


def require(condition, message):
    if not condition:
        raise ValueError(message)


def digest(data):
    return hashlib.sha256(data).hexdigest().upper()


def verify_stack(folder, raw):
    plan_bytes = (folder / 'plan.json').read_bytes()
    plan = json.loads(plan_bytes)
    fingerprint = digest(plan_bytes)
    done = json.loads((folder / 'complete.json').read_bytes())
    report = json.loads((folder / 'performance.json').read_bytes())
    rows = [json.loads(line) for line in (folder / 'frames.jsonl').read_bytes().splitlines()]
    inputs = plan['inputs']
    require(plan['version'] == 10 and plan['Scale'] == 4 and plan['fps'] == 30
            and plan['Width'] == 8280 and plan['Height'] == 5512, 'unexpected camera/plan')
    s, g = plan['sky']//2, plan['ground']//2
    r = max(s, g)
    require(1 <= r <= 15 and min(s,g) >= 0 and plan['sky'] == 2*s+1 and plan['ground'] == 2*g+1, 'radii')
    require(len(rows) == plan['frames'] == len(inputs)-2*r == done['frames'] == report['frames']
            and len(rows) > 0 and done['fps'] == 30 and done['decodes'] == report['decodes']
            and len(list(folder.glob('frame-*.jpg'))) == len(rows), 'incomplete output')
    require(not any(folder.glob('*.part')) and not (folder/'incomplete.json').exists(), 'unfinished batch')
    names = [f['name'] for f in inputs]
    require(all(re.fullmatch(r'DSC_[0-9]{4}\.NEF', name) for name in names), 'unsafe or unexpected input')
    first = int(names[0][4:8])
    for i, f in enumerate(inputs):
        require(f['name'] == f'DSC_{first+i:04d}.NEF' and f['Size'] > 0, f'input {i}')
        if raw:
            stat = (raw / f['name']).stat()
            require(stat.st_size == f['Size'] and stat.st_mtime_ns//100+621355968000000000 == f['Modified'], f['name'])
    require(plan['reference'] == names[r] and len(plan['Boundary']) == plan['Width']
            and all(0 <= y <= plan['Height'] for y in plan['Boundary']), 'reference or ridge')
    previous = 0
    for n, row in enumerate(rows):
        at, actual, bits = n+r, row['skyRadius'], row['groundMask']
        file = f'frame-{n+1:06d}.jpg'
        require(row['ordinal'] == n+1 and row['pts'] == n and row['timeBase'] == '1/30'
                and row['file'] == file and row['inputIndex'] == at+1 and row['center'] == names[at]
                and row['planHash'] == fingerprint and row['captureTime'] > previous, f'{file} identity')
        previous = row['captureTime']
        require(0 <= actual <= s and row['sky'] == [names[at-actual], names[at+actual]]
                and row['ground'] == [names[at-g], names[at+g]] and 0 < bits < (1 << (2*g+1))
                and bits & (1 << g) and (actual == s and row['failedInput'] == 0 or
                actual < s and abs(row['failedInput']-at-1) == actual+1), f'{file} window')
        require(math.isfinite(row['maxP95']) and row['maxP95'] >= 0 and row['weakInputs'] >= 0, 'registration')
        path = folder / file
        require(not path.is_symlink() and digest(path.read_bytes()) == row['sha256'], f'{file} digest')
    reduced = sum(row['skyRadius'] < s for row in rows)
    weak = sum(row['weakInputs'] > 0 for row in rows)
    require(reduced == done['reduced'] and weak == done['weakFrames'], 'inconsistent counters')
    return rows, dict(inputs=len(inputs), bytes=sum(f['Size'] for f in inputs),
                      frames=len(rows), centers=[rows[0]['center'], rows[-1]['center']],
                      sha256=digest((folder / 'frames.jsonl').read_bytes()), weak=weak, reduced=reduced,
                      protected_lines=len(plan['meteors']),
                      protected_inputs=len(set(t['Index'] for t in plan['meteors'])),
                      ground_windows=dict(collections.Counter(row['groundMask'].bit_count() for row in rows)),
                      max_p95=max(row['maxP95'] for row in rows), performance=report)


def check_stack(args):
    rows, summary = verify_stack(args.folder,args.raw)
    if args.compare:
        before, _ = verify_stack(args.compare,None)
        require(len(before) == len(rows), 'different frame counts')
        require((args.folder/'plan.json').read_bytes() == (args.compare/'plan.json').read_bytes(), 'different plans')
        matching = sum(left == right for left,right in zip(before,rows))
        same = sum(left['sha256'] == right['sha256'] for left,right in zip(before,rows))
        summary.update(same_image_hash=same, same_record=matching)
        require(same == matching == len(rows), f'{same} images, {matching} records match out of {len(rows)}')
    return summary


def metric(hist):
    count = sum(hist.values())
    mse = sum(k*k*v for k,v in hist.items()) / count
    return dict(samples=count, max=max(hist), mae=round(sum(k*v for k,v in hist.items()) / count, 5),
                psnr_db=round(10*math.log10(1023**2/mse),4) if mse else None)


REGIONS = dict(left=(32,32), center=(1824,704), right=(3616,32), ridge=(144,1512), ground=(16,1952))


def read_tiles(path, total, frames, step):
    tiles = {}
    with path.open('rb') as stream:
        tag, count, width, size = struct.unpack('<4sIII',stream.read(16))
        require((tag,count,width,size) == (b'QC78',total,192,len(REGIONS)), 'bad detail header')
        for name,xy in REGIONS.items():
            require(struct.unpack('<II',stream.read(8)) == xy,'unexpected detail rectangle: '+name)
        for n in sorted(frames):
            require(struct.unpack('<I',stream.read(4))[0] == n,'detail index')
            tiles[n] = {}
            for name,(x,y) in REGIONS.items():
                values = array.array('H')
                values.fromfile(stream,width**2)
                require(max(values) <= 1023,'invalid tile bit depth')
                # Bind the dense tiles to the independent sparse Y plane.
                for dy in range(width):
                    base = (y+dy)*3840+x
                    for col in range(-base % step,width,step):
                        require(values[dy*width+col] == frames[n][(base+col)//step],
                                f'different encoder input for {name} at frame {n+1}')
                tiles[n][name] = values
        require(not stream.read(1),'unexpected extra tiles')
    return tiles


def detail_score(before, after, sky):
    # Code values in the actual Main 10 luma plane. Median horizontal neighbor
    # difference includes real texture. It is not a sensor-noise measurement.
    w = 192
    def texture(tile):
        return statistics.median(abs(tile[i]-tile[i-1]) for i in range(1,w*w) if i%w)
    diff = texture(before)
    out = metric(collections.Counter(abs(a-b) for a,b in zip(before,after)))
    out.update(texture=[diff,texture(after)],bias=round((sum(after)-sum(before))/len(before),4))
    if not sky:
        return out
    # Select isolated peaks on the reference only. Measure at the same location
    # after decoding. This measures local contrast, not astrophysical identity.
    disk = [dy*w+dx for dy in range(-2,3) for dx in range(-2,3) if dx or dy]
    ring = [dy*w+dx for dy in range(-5,6) for dx in range(-5,6) if 16 <= dx*dx+dy*dy <= 25]
    core = [dy*w+dx for dy in (-1,0,1) for dx in (-1,0,1)]
    peaks = {'faint': [], 'bright': []}
    threshold = max(18,5*diff)
    for y in range(5,w-5):
        for j in range(y*w+5,y*w+w-5):
            p = before[j]
            if p >= 940 or p <= before[j+1] or p <= before[j-1]:
                continue
            if any(before[j+k] >= p for k in disk):
                continue
            bg = statistics.median(before[j+k] for k in ring)
            height = p-bg
            if height < threshold or sum(before[j+k]-bg >= height*.25 for k in core) < 3:
                continue
            decoded_bg = statistics.median(after[j+k] for k in ring)
            ratio = (max(after[j+k] for k in core)-decoded_bg) / height
            peaks['faint' if height < 2*threshold else 'bright'].append(ratio)
    for label,values in peaks.items():
        out[label] = dict(count=len(values),above_half=sum(v>=.5 for v in values),
                          median_ratio=round(statistics.median(values),5) if values else None)
    out['threshold'] = threshold
    return out


def check_film(args):
    require(sys.byteorder == 'little' and array.array('H').itemsize == 2, 'little-endian 16-bit required')
    y = 3840*2160
    size = y*3//2
    refs = {}
    with args.probe.open('rb') as f:
        tag,total,step = struct.unpack('<4sII',f.read(12))
        require(tag == b'TC78' and step == 251 and 1 <= total <= 1170, 'probe header')
        while data := f.read(4):
            n, = struct.unpack('<I',data)
            require(n < total and n not in refs, 'probe frame')
            values = array.array('H')
            values.fromfile(f,len(range(0,size,step)))
            require(max(values) <= 1023,'invalid input bit depth')
            refs[n] = values
    needed = set(range(0,total,60)) | {total-1} if total > 24 else set(range(total))
    if total == 1170:
        needed.update(n-6316+d for n in (7378,7426) for d in range(-2,3))
    require(needed <= refs.keys() and len(refs) <= 100, 'missing or excess probes')
    tiles = read_tiles(args.probe.with_suffix('.tcspot'),total,refs,step) if args.detail else {}
    ffmpeg = [ROOT/'app/tools/ffmpeg.exe','-hide_banner','-nostdin','-xerror','-i',args.movie]
    flags = getattr(subprocess,'CREATE_NO_WINDOW',0)
    headers = subprocess.run(ffmpeg+['-map','0:v:0','-frames:v','1','-c:v','copy','-bsf:v','trace_headers','-f','null','-'],
                             stdin=subprocess.DEVNULL,stdout=subprocess.DEVNULL,stderr=subprocess.PIPE,
                             creationflags=flags,check=True,timeout=60).stderr.decode(errors='replace')
    stream = next((s for s in headers.splitlines() if 'Video: ' in s), '')
    require(all(s in stream for s in ['hevc (Main 10)','hvc1','yuv420p10le(tv, bt709','3840x2160','30 fps']),stream)
    for key in ['chroma_loc_info_present_flag','chroma_sample_loc_type_top_field','chroma_sample_loc_type_bottom_field']:
        require(re.search(key+r'\s+\d+\s*=\s*1\b', headers), 'expected centered samples: '+key)
    select = '+'.join(f'eq(n\\,{n})' for n in sorted(refs))
    cmd = [*ffmpeg[:4],'-v','error','-threads','4',*ffmpeg[4:],'-an','-vf','select='+select,
           '-fps_mode','passthrough','-pix_fmt','yuv420p10le','-f','rawvideo','pipe:1']
    results = []
    accum = {channel:collections.Counter() for channel in 'YUV'}
    with subprocess.Popen(cmd,stdout=subprocess.PIPE,stdin=subprocess.DEVNULL,creationflags=flags) as child:
        try:
            for n in sorted(refs):
                raw = child.stdout.read(size*2)
                require(len(raw) == size*2,f'decode stopped before {n}')
                plane = memoryview(raw).cast('H')
                bands = {}
                for channel,start,end in [('Y',0,y),('U',y,5*y//4),('V',5*y//4,size)]:
                    lo,hi = (start+step-1)//step,(end+step-1)//step
                    errors = collections.Counter(abs(plane[k*step]-refs[n][k]) for k in range(lo,hi))
                    accum[channel].update(errors)
                    bands[channel] = metric(errors)
                if tiles:
                    bands['detail'] = {}
                    for name,(x,y0) in REGIONS.items():
                        pixels = [v for j in range(y0,y0+192) for v in plane[j*3840+x:j*3840+x+192]]
                        bands['detail'][name] = detail_score(tiles[n][name],pixels,name not in ('ridge','ground'))
                results.append(dict(frame=n+1,**bands))
            require(not child.stdout.read(1) and child.wait(timeout=30) == 0,'extra frames or decode error')
        finally:
            if child.poll() is None:
                child.kill()
    return dict(stream=stream.strip(),chroma='center',frames=total,
                planes={name:metric(hist) for name,hist in accum.items()},probes=results)


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    sub = parser.add_subparsers(required=True)
    stack = sub.add_parser('stack')
    stack.add_argument('folder',type=Path)
    stack.add_argument('--raw',type=Path)
    stack.add_argument('--compare',type=Path)
    stack.set_defaults(run=check_stack)
    film = sub.add_parser('film')
    film.add_argument('movie',type=Path)
    film.add_argument('probe',type=Path)
    film.add_argument('--detail',action='store_true',help='also check sibling .tcspot luma neighborhoods')
    film.set_defaults(run=check_film)
    arguments = parser.parse_args()
    print(json.dumps(arguments.run(arguments),indent=2,ensure_ascii=False,allow_nan=False))

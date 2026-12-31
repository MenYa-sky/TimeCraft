"""Independent, read-only check of the V0.0.77 two-shot acceptance film.

Usage: python -B scripts/check-film.py EDIT.tcedit MOVIE.mp4
Uses the bundled FFmpeg and the Python standard library. Run on the original
acceptance output directory, where both generated WAV stems are stored.
"""
import array
import base64
import json
import math
import os
from pathlib import Path
import re
import subprocess
import sys
import wave


FFMPEG = Path(__file__).resolve().parents[1] / "app" / "tools" / "ffmpeg.exe"
FRAMES, FPS, RATE = 360, 30, 48000
SAMPLES = RATE // FPS


def require(ok, message):
    if not ok:
        raise ValueError(message)


def decode(movie, *args):
    result = subprocess.run(
        [str(FFMPEG), "-hide_banner", "-nostdin", "-nostats", "-xerror", "-threads", "4",
         "-i", str(movie), *args, "pipe:1"], capture_output=True, check=True,
        timeout=600, creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0),
        env={k: v for k, v in os.environ.items() if k.upper() != "FFREPORT"},
    )
    return result.stdout, result.stderr.decode("utf8", "replace")


def verify_edit(project):
    require(project["Version"] == 6 and project["Video"]["Hevc"], "expected styled HEVC project")
    require(project["Opening"] and project["Closing"] and len(project["Captions"]) == 2, "titles missing")
    require([(c["Source"], c["Start"], c["End"], c["Overlap"]) for c in project["Cuts"]]
            == [(0, 0, 135, 0), (1, 0, 237, 12)], "unexpected source order or dissolve")
    night, day = project["Sources"]
    require(night["Frames"] == 135 and day["Files"] == [f"DSC_{i}.NEF" for i in range(9687, 9924)],
            "incomplete source ranges")
    for shot in [night, day]:
        light = shot["Keys"]["Light"]
        require(light["Enabled"] and light["Layers"]["Split"], "missing split deflicker")
        for name in ["Sky", "Ground"]:
            band = light["Layers"][name]
            require(band["Enabled"] and band["Rounds"] == 2 and len(band["Correction"]) == shot["Frames"],
                    f"{name}: expected two measured passes")
    sky = night["Keys"]["Light"]["Layers"]["Sky"]
    locks = base64.b64decode(sky["Manual"], validate=True)
    require(all(locks[i] == 1 and sky["Correction"][i] == 0 for i in (62, 110)), "lost event lock")
    print("Edit: 135 + 237 - 12 = 360 frames, two measured passes per layer and both event locks present")


def check_picture(movie):
    # Check black endpoints directly. Matching a proxy alone would not establish
    # that either endpoint was actually black.
    data, log = decode(movie, "-an", "-vf", "showinfo=checksum=0,scale=320:180:flags=area,format=gray",
                       "-fps_mode", "passthrough", "-f", "rawvideo")
    streams = [line for line in log.split("Stream mapping:")[0].splitlines() if "Stream #" in line]
    require(any(all(x in line for x in ["hevc (Main 10)", "hvc1", "3840x2160", "yuv420p10le", "bt709", "30 fps"])
                for line in streams), "unexpected video stream")
    require(any(all(x in line for x in ["aac", "48000 Hz", "stereo"]) for line in streams),
            "expected AAC stereo 48 kHz")
    pts = [float(x) for x in re.findall(r"pts_time:\s*([0-9.]+)", log)]
    require(len(pts) == FRAMES and all(abs(t-i/FPS) < .0001 for i, t in enumerate(pts)), "bad frame times")
    size = 320*180
    require(len(data) == FRAMES*size, "incorrect decoded length")
    means = [sum(data[i:i+size])/size for i in range(0, len(data), size)]
    require(max(means[0], means[-1]) < 1 and min(means[14:-26]) > 2, "black levels or interior dropout")
    require(len({data[i:i+size] for i in range(0, len(data), size)}) >= FRAMES-1, "repeated interior frames")
    print(f"Video: 3840x2160 HEVC Main10 BT.709, 360 timestamps, first/last mean {means[0]:.3f}/{means[-1]:.3f}")


def samples(kind, data):
    result = array.array(kind)
    result.frombytes(data)
    if sys.byteorder != "little":
        result.byteswap()
    return result


def check_audio(root, tracks, movie):
    # Reconstruct both source envelopes at sample rate without the app's mixer.
    # The two stems in this fixture stay below the export limiter threshold.
    require(len(tracks) == 2, "expected two stems")
    n = FRAMES*SAMPLES
    mix = array.array("d", [0]) * (2*n)
    paths = set()
    for track in tracks:
        path = Path(track["Path"]).resolve(strict=True)
        require(path.parent == root and path.suffix.lower() == ".wav" and path not in paths, "unexpected stem")
        paths.add(path)
        require(not track["Muted"] and (track["Offset"], track["Start"], track["Length"]) == (0, 0, FRAMES),
                "unexpected stem trim")
        with wave.open(str(path), "rb") as w:
            require(w.getparams()[:4] == (2, 2, RATE, n), "expected stereo PCM16")
            pcm = samples("h", w.readframes(n))
        points = [(key["Frame"]*SAMPLES, key["Gain"]) for key in track["Keys"]]
        require(points[0] == (0, 0) and points[-1] == (n-SAMPLES, 0), "missing music fades")
        for (start, left), (end, right) in zip(points, points[1:]):
            require(start < end <= n, "invalid envelope")
            for i in range(start, end):
                gain = (left + (right-left)*(i-start)/(end-start))/32768
                mix[2*i] += gain*pcm[2*i]
                mix[2*i+1] += gain*pcm[2*i+1]
    require(.02 < max(map(abs, mix)) < .95, "unexpected source peak")
    data, log = decode(movie, "-map", "0:a:0", "-af", "ashowinfo", "-f", "f32le")
    # Raw PCM alone cannot reveal a shift of the entire audio track.
    cursor = 0
    for pts, count in re.findall(r"ashowinfo[^\n]*?\bpts:(-?\d+)[^\n]*?\brate:48000 nb_samples:(\d+)", log):
        require(int(pts) == cursor, f"audio presentation timestamp {pts}, expected {cursor}")
        cursor += int(count)
    require(cursor*8 == len(data), "missing or incomplete audio timestamp record")
    heard = samples("f", data)
    require(2*n <= len(heard) < 2*(n+1024), "AAC length")
    for ch in (0, 1):
        a, b = mix[ch::2], heard[ch:2*n:2]
        signal = math.fsum(x*x for x in a)
        noise = math.fsum((x-y)**2 for x, y in zip(a, b))
        snr = 10*math.log10(signal/max(noise, 1e-20))
        require(snr > 20 and max(map(abs, b)) < 1, "incorrect stem mix or clipping")
        print(f"Audio channel {ch+1}: SNR vs independent PCM mix {snr:.2f} dB, peak {max(map(abs,b)):.4f}")
    print(f"Audio: {len(heard)//2} stereo sample times at {RATE} Hz")


def main(edit, movie):
    require(edit.suffix == ".tcedit" and movie.suffix == ".mp4" and movie.parent == edit.parent, "input paths")
    project = json.loads(edit.read_bytes())
    verify_edit(project)
    check_picture(movie)
    check_audio(edit.parent, project["Music"], movie)
    print("PASS")


if __name__ == "__main__":
    if len(sys.argv) != 3:
        raise SystemExit(__doc__)
    main(*(Path(s).resolve(strict=True) for s in sys.argv[1:]))

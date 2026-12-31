"""Offline cross-check for the V0.0.15 two-second acceptance fixture only."""
import json
import pathlib
import re
import subprocess
import sys
import wave

import numpy as np


ROOT = pathlib.Path(__file__).resolve().parents[1]
OUTPUT = ROOT / ".cache" / "work" / "validation-077"
FFMPEG = ROOT / "app" / "tools" / "ffmpeg.exe"


def require(condition, message):
    if not condition:
        raise ValueError(message)


def decode(movie, args):
    return subprocess.check_output(
        [str(FFMPEG), "-nostdin", "-v", "error", "-xerror", "-i", str(movie), *args, "pipe:1"],
        creationflags=subprocess.CREATE_NO_WINDOW, timeout=180,
    )


def sound(movie, project):
    data = decode(movie, ["-map", "0:a:0", "-ac", "2", "-ar", "48000", "-f", "f32le"])
    audio = np.frombuffer(data, np.float32).reshape(-1, 2)
    require(96000 <= len(audio) < 97024 and np.isfinite(audio).all(), "unexpected AAC duration")
    expected = []
    require([t["Start"] for t in project["Music"]] == [0, 24], "track positions")
    for t in project["Music"]:
        require(not t["Muted"] and len(t["Keys"]) == 4, "four volume keys per track")
        path = pathlib.Path(t["Path"]).resolve(strict=True)
        require(path.parent == OUTPUT.resolve() and path.suffix == ".wav", "use generated cues only")
        with wave.open(str(path), "rb") as w:
            require((w.getnchannels(), w.getframerate(), w.getsampwidth()) == (1, 48000, 2), "cue format")
            pcm = np.frombuffer(w.readframes(w.getnframes()), "<i2").astype(float) / 32768
        start = t["Start"] * 1600
        offset = t["Offset"] * 1600
        size = min(96000 - start, t["Length"] * 1600)
        points = t["Keys"]
        envelope = np.interp(np.arange(size), [k["Frame"] * 1600 for k in points], [k["Gain"] for k in points])
        signal = np.zeros(96000)
        signal[start:start + size] = pcm[offset:offset + size] * envelope
        expected.append(signal)
    ref = np.sum(expected, axis=0)
    heard = audio[:96000].mean(axis=1)
    # Compare decoded AAC with the independent sample-domain reconstruction.
    # Correlation removes the constant mono-to-stereo gain.
    corr = np.corrcoef(ref, heard)[0, 1]
    fft = np.fft.rfft
    cross = np.fft.irfft(fft(heard, 262144) * fft(ref, 262144).conj())
    lag = int(np.argmax(cross))
    if lag > len(cross) // 2:
        lag -= len(cross)
    gains = np.linalg.lstsq(np.stack(expected, axis=1), heard, rcond=None)[0]
    print(f"AAC samples {len(audio)}, peak {np.abs(audio).max():.4f}, correlation {corr:.6f}, lag {lag} samples, gains {gains}")
    require(corr > .98 and abs(lag) <= 16 and np.all(gains > .45), "music mix or alignment")


def picture(movie, project):
    video = decode(movie, ["-an", "-vf", "scale=160:90:flags=area:in_color_matrix=bt709:out_range=pc",
                           "-pix_fmt", "rgb48le", "-f", "rawvideo"])
    coded = np.frombuffer(video, "<u2").reshape(-1, 90, 160, 3) / 65535.
    require(len(coded) == 60, "expected 60 4K frames")
    linear = np.where(coded < .081, coded / 4.5, ((coded + .099) / 1.099) ** (1 / .45))
    srgb = np.where(linear <= .0031308, linear * 12.92, 1.055 * linear ** (1 / 2.4) - .055) * 255
    small = np.fromfile(OUTPUT / "workflow-preview.bgra", np.uint8).reshape(60, 90, 160, 4)
    preview = small[:, :, :, 2::-1].astype(float)
    # The thumb and decoded video use different kernels and transfer functions.
    # These are diagnostics, not full-resolution star or seam measurements.
    for label, a, b in [("day", 0, 39), ("transition", 39, 45), ("night", 45, 60)]:
        delta = np.abs(srgb[a:b] - preview[a:b])
        mean = delta.mean(axis=(1, 2, 3))
        print(f"{label} RGB MAE /255 {mean.mean():.3f}, worst frame {mean.max():.3f}, "
              f"p95 channel difference {np.percentile(delta, 95):.2f}")
    # Exclude titles and the transition. The change between consecutive
    # increments includes grading and subject motion as well as residual flicker.
    for label, a, b in [("day", 0, 39), ("night", 45, 60)]:
        def variation(rgb):
            levels = rgb[a:b, :65] / 255.
            y = np.where(levels <= .04045, levels / 12.92, ((levels + .055) / 1.055) ** 2.4)
            ev = np.log2(np.maximum(y.mean(axis=(1, 2)) @ [.2126, .7152, .0722], 1e-8))
            return np.sqrt(np.mean(np.diff(ev, n=2) ** 2))
        print(f"{label} upper area second difference RMS (EV) preview {variation(preview):.6f}, "
              f"encoded {variation(srgb):.6f}")
    scene = srgb[:, :65].mean(axis=(1, 2, 3))
    reference = preview[:, :65].mean(axis=(1, 2, 3))
    require(np.corrcoef(scene, reference)[0, 1] > .97, "scene order or transition")
    print("transition means", np.round(scene[38:46], 2), "proxy", np.round(reference[38:46], 2))
    require(np.all(np.diff(scene[38:46]) < 0), "expected a continuous bright-to-dark dissolve")
    patch = decode(movie, ["-an", "-vf", "crop=1100:300:1370:1860", "-pix_fmt", "gray", "-f", "rawvideo"])
    bright = (np.frombuffer(patch, np.uint8).reshape(60, -1) > 218).sum(axis=1)
    titles = np.zeros(60, dtype=bool)
    require([(t["Start"], t["End"]) for t in project["Captions"]] == [(2, 33), (43, 59)], "caption times")
    for sub in project["Captions"]:
        titles[sub["Start"]:sub["End"]] = True
    print("caption white pixels min on / max off", bright[titles].min(), bright[~titles].max())
    require(bright[titles].min() > 2000 and bright[~titles].max() < 2000, "caption boundaries")


def main():
    if len(sys.argv) != 2 or not re.fullmatch(r"workflow-[\w-]+\.txt", sys.argv[1]):
        sys.exit("usage: python scripts/check-workflow.py workflow-<run>.txt")
    first = (OUTPUT / sys.argv[1]).read_text(encoding="utf-8")
    second = (OUTPUT / "workflow-export.txt").read_text(encoding="utf-8")
    hashes = [re.findall(r"^proxy ([0-9A-F]{64})$", log, re.M) for log in (first, second)]
    require(len(hashes[0]) == 1 and hashes[0] == hashes[1], "cold-start proxy digest mismatch")
    path = pathlib.Path(next(line for line in first.splitlines() if line.endswith(".tcedit") and not line.startswith("PASS")))
    movie = pathlib.Path(second.strip().splitlines()[-1])
    require(all(p.resolve(strict=True).parent == OUTPUT.resolve() for p in (path, movie)), "fixture location")
    require(path.suffix == ".tcedit" and movie.suffix == ".mp4", "fixture file type")
    project = json.loads(path.read_text(encoding="utf-8-sig"))
    require([(cut["End"] - cut["Start"], cut["Overlap"]) for cut in project["Cuts"]] == [(45, 0), (21, 6)],
            "expected the two original clips and a six-frame overlap")
    print("60 preview frames identical after restart", hashes[0][0])
    sound(movie, project)
    picture(movie, project)


if __name__ == "__main__":
    main()

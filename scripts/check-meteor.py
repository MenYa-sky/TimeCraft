"""Read-only verification of a protected stack against its unprotected control.

Pass two completed 1/4 JPEG task directories. The optional --partial flag only
checks published frames from an in-progress run. This is a contrast check on
known tracks, not a test of object identity or detection recall.
"""
from collections import Counter
import hashlib
import json
from pathlib import Path
import sys

import numpy as np
from PIL import Image


def require(ok, message):
    if not ok:
        raise ValueError(message)


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest().upper()


def contrast(folder, ordinal, trail):
    # Search a narrow strip around the predicted line for the strongest
    # median along its length. Drift over the sliding window is small here.
    with Image.open(folder / f"frame-{ordinal:06}.jpg") as im:
        gray = np.array(im.convert("L"), dtype=float)
    h, w = gray.shape
    a, b = [np.array([trail["X"+i]*w, trail["Y"+i]*h]) - .5 for i in "12"]
    delta = b - a
    length = np.linalg.norm(delta)
    normal = np.array([-delta[1], delta[0]]) / length
    axis = a + np.linspace(.12, .88, max(10, int(length)))[:, None] * delta
    offsets = np.arange(-15, 16)
    points = np.rint(axis[None, :, :] + offsets[:, None, None] * normal).astype(int)
    x, y = points[..., 0], points[..., 1]
    require(x.min() >= 0 and x.max() < w and y.min() >= 0 and y.max() < h, "track near edge")
    profiles = gray[y, x]
    # Sidebands outside the mask estimate local background for every sample.
    background = np.median(profiles[np.abs(offsets) >= 11], axis=0)
    return float(np.median(profiles[np.abs(offsets) <= 8] - background, axis=1).max())


def audit(control, output, partial):
    before, after = [json.loads((folder / "plan.json").read_bytes()) for folder in (control, output)]
    require(after["version"] == 8 and after["Scale"] == 4, "expected protected proxies")
    require(all(before[k] == after[k] for k in before if k not in ("version", "meteors")),
            "plans differ beyond protection")
    require(not before.get("meteors") and after["meteors"], "expected two distinct plans")
    target = digest(output / "plan.json")
    base = digest(control / "plan.json")
    def read(folder):
        return [json.loads(line) for line in (folder / "frames.jsonl").read_bytes().splitlines()
                if line.endswith(b"}")]
    old, new = read(control), read(output)
    if partial and new and not (output / new[-1]["file"]).is_file():
        new.pop()
    require(len(old) == before["frames"] and len(new) <= len(old), "frame count")
    if not partial:
        done = json.loads((output / "complete.json").read_bytes())
        require(len(new) == done["frames"] == len(old) and done["fps"] == 30 and
                not (output / "incomplete.json").exists() and not any(output.glob("*.part")), "unfinished")
    require(len(new) > 0, "no published samples")
    hits = [line["Index"] for line in after["meteors"]]
    margin = max(after["sky"], after["ground"]) // 2
    changed = []
    for i, (a, b) in enumerate(zip(old, new)):
        name = f"frame-{i+1:06}.jpg"
        require(a["file"] == b["file"] == name and a["planHash"] == base and b["planHash"] == target,
                f"identity {name}")
        require(all(a[k] == b[k] for k in ("center", "captureTime", "inputIndex", "sky", "ground",
                                           "pts", "timeBase", "ordinal", "skyRadius")), f"mapping {name}")
        require(a["sha256"] == digest(control / name) and b["sha256"] == digest(output / name),
                f"digest {name}")
        if a["sha256"] != b["sha256"]:
            changed.append(i+1)
            require(min(abs(i+margin-j) for j in hits) <= margin, f"unexpected changed window {name}")
    print("PASS verified", len(new), "of", len(old), "changed", len(changed),
          "backends", dict(Counter(r["backend"] for r in new)))
    for track in after["meteors"]:
        center = track["Index"] - margin + 1
        radius = after["sky"] // 2
        if center <= radius or center + radius > len(new):
            continue
        summaries = []
        for folder in (control, output):
            values = [contrast(folder, center+i, track) for i in range(-radius, radius+1)]
            summaries.append((values.pop(radius), float(np.median(values)), max(values)))
        print(f"frame {center} {new[center-1]['center']} center/neighbor-median/neighbor-max",
              " -> ".join("/".join(f"{v:.2f}" for v in row) for row in summaries))
        require(summaries[1][0] > summaries[0][0], "center not stronger")
        require(summaries[1][1] < summaries[0][1], "neighbor median not lower")


if __name__ == "__main__":
    if len(sys.argv) not in (3, 4) or len(sys.argv) == 4 and sys.argv[3] != "--partial":
        raise SystemExit("check-meteor.py CONTROL PROTECTED [--partial]")
    audit(Path(sys.argv[1]), Path(sys.argv[2]), len(sys.argv) == 4)

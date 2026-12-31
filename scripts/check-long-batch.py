"""Read-only audit of a 1,200 NEF, 11/31, adaptive preview and its checkpoint."""
import hashlib
import json
import sys
from collections import Counter
from pathlib import Path

import numpy as np
from PIL import Image


def require(ok, message):
    if not ok:
        raise ValueError(message)


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest().upper()


def rows(path):
    return [json.loads(line) for line in (path / "frames.jsonl").read_text("utf-8").splitlines()]


def describe(label, values, first=1, seam=None):
    v = np.asarray(values)
    require(np.isfinite(v).all(), label)
    peak = int(v.argmax())
    print(f"{label} min={v.min():.6f} median={np.median(v):.6f} "
          f"p95={np.percentile(v, 95):.6f} max={v[peak]:.6f} at={first+peak}"
          + (f" join={v[seam-first]:.6f}" if seam is not None else ""))


def audit(checkpoint, result):
    partial = json.loads((checkpoint / "incomplete.json").read_bytes())
    done = json.loads((result / "complete.json").read_bytes())
    cut = done["reused"]
    require(0 < cut < 1170 and partial["saved"] == cut and not (checkpoint / "complete.json").exists()
            and not (result / "incomplete.json").exists(), "completion markers")
    require(done["frames"] == 1170 and done["fps"] == 30, "duration")
    plan = json.loads((result / "plan.json").read_bytes())
    identity = digest(result / "plan.json")
    require(identity == digest(checkpoint / "plan.json"), "plan changed")
    require((plan["version"], plan["Scale"], plan["sky"], plan["ground"], plan["adaptive"],
             plan["frames"], plan["fps"]) == (7, 4, 11, 31, True, 1170, 30), "unexpected plan")
    inputs = [item["name"] for item in plan["inputs"]]
    start = int(inputs[0][4:-4])
    require(inputs == [f"DSC_{i:04d}.NEF" for i in range(start, start+1200)]
            and plan["reference"] == inputs[15], "input numbering")
    before, frames = rows(checkpoint), rows(result)
    require(len(before) == cut and len(frames) == 1170 and before == frames[:cut], "prefix mapping")
    for folder, count in [(checkpoint, cut), (result, 1170)]:
        require(len(list(folder.glob("frame-*.jpg"))) == count and not any(folder.glob("*.part")),
                f"file count or pending writes in {folder}")
    w, h = ((plan[key]+3)//4 for key in ("Width", "Height"))
    ridge = np.asarray(plan["Boundary"])[::4]
    require(len(ridge) == w and ridge.min() >= 0 and ridge.max() <= plan["Height"], "mask")
    # Sample luminance on a fixed grid on both sides of the original mask,
    # outside the feather. This is a screening metric, not a flicker verdict.
    distance = np.arange(0, h, 4)[:, None]*4 - ridge[None, ::4]
    regions = {"sky": distance < -plan["feather"], "land": distance > plan["feather"]}
    means = {name: [] for name, region in regions.items() if region.any()}
    for i, row in enumerate(frames):
        name = f"frame-{i+1:06d}.jpg"
        c, r = i+15, row["skyRadius"]
        failed = row["failedInput"]
        require(0 <= r <= 5 and (failed == 0 if r == 5 else
                1 <= failed <= len(inputs) and abs(failed-1-c) == r+1), f"radius {name}")
        expected = dict(file=name, ordinal=i+1, pts=i, timeBase="1/30", inputIndex=c+1,
                        center=inputs[c], ground=[inputs[i], inputs[i+30]],
                        sky=[inputs[c-r], inputs[c+r]], planHash=identity)
        require(all(row[key] == val for key, val in expected.items()), f"mapping {name}")
        require(row["sha256"] == digest(result / name), f"hash {name}")
        if i < cut:
            require(row["sha256"] == digest(checkpoint / name), f"old hash {name}")
        with Image.open(result / name) as image:
            require(image.format == "JPEG" and image.size == (w, h), f"dimensions {name}")
            sample = np.asarray(image.convert("L"))[::4, ::4]
            for key in means:
                means[key].append(sample[regions[key]].mean())
    times = np.diff([row["captureTime"] for row in frames])
    require((times > 0).all(), "timestamps")
    weak = sum(row["weakInputs"] > 0 for row in frames)
    reduced = [row["ordinal"] for row in frames if row["skyRadius"] < 5]
    require(weak == done["weakFrames"] and len(reduced) == done["reduced"], "summary mismatch")
    print(f"PASS {w}x{h} frames=1170 prefix={cut} weak={weak} reduced={len(reduced)} "
          f"unique={len(set(row['sha256'] for row in frames))} times={dict(Counter(times.tolist()))}")
    print("backends", dict(Counter(row["backend"] for row in frames)))
    print("reduced ordinals", reduced)
    print("sky counts", dict(Counter(2*row["skyRadius"]+1 for row in frames)))
    describe("accepted maxP95", [row["maxP95"] for row in frames], seam=cut+1)
    describe("partialSkyPixels", [row["partialSkyPixels"] for row in frames], seam=cut+1)
    for label, series in means.items():
        describe(label + " Y8", series, seam=cut+1)
        describe(label + " abs delta Y8", np.abs(np.diff(series)), 2, cut+1)
        describe(label + " abs second difference Y8", np.abs(np.diff(series, 2)), 2, cut+1)


if __name__ == "__main__":
    if len(sys.argv) != 3:
        raise SystemExit("check-long-batch.py CHECKPOINT FINISHED")
    audit(Path(sys.argv[1]), Path(sys.argv[2]))

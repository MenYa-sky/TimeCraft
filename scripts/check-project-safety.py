"""Independent SHA-256 comparison for the 1200-RAW Menya V0.0.42 soak test."""
import argparse
import concurrent.futures
import gzip
import hashlib
import json
import os
from pathlib import Path
import re
import struct
import time

NAMES = [f"DSC_{i}.NEF" for i in range(6301, 7501)]
TICKS_AT_UNIX_EPOCH = 621355968000000000


def require(value, message):
    if not value:
        raise ValueError(message)


def hash_file(path):
    with path.open("rb", buffering=0) as stream:
        before = os.fstat(stream.fileno())
        hasher = hashlib.sha256()
        while block := stream.read(1024 * 1024):
            hasher.update(block)
        after = os.fstat(stream.fileno())
        require(before.st_size == after.st_size == stream.tell()
                and before.st_mtime_ns == after.st_mtime_ns, f"changed while reading {path.name}")
    return hasher.hexdigest().upper(), before


def reference(args):
    inputs = json.loads((args.batch / "plan.json").read_bytes())["inputs"]
    require([x["name"] for x in inputs] == NAMES, "not the 1200-frame Menya plan")

    def inspect(item):
        name = item["name"]
        digest, info = hash_file(args.raw / name)
        require(info.st_size == item["Size"] and
                info.st_mtime_ns // 100 + TICKS_AT_UNIX_EPOCH == item["Modified"], name)
        return name, info.st_size, digest

    start = time.monotonic()
    size = 0
    with args.output.open("x", encoding="ascii") as out, concurrent.futures.ThreadPoolExecutor(5) as pool:
        for count, (name, length, digest) in enumerate(pool.map(inspect, inputs), 1):
            print(digest, name, sep="  ", file=out, flush=True)
            size += length
            if count % 100 == 0:
                print(count, size, round(time.monotonic() - start, 2), flush=True)


def read_hashes(path):
    found = {}
    for line in path.read_text("ascii").splitlines():
        match = re.fullmatch(r"([A-F0-9]{64})  (DSC_\d{4}\.NEF)", line)
        require(match and match[2] not in found, f"bad SHA-256 entry in {path}")
        found[match[2]] = match[1]
    require(list(found) == NAMES, f"wrong order or missing RAW files in {path}")
    return found


def latest_seal(path):
    with path.open("rb") as stream:
        magic, header_size, packed_size, header_hash = struct.unpack("<8siq32s", stream.read(52))
        require(magic == b"TCREV001" and 0 < header_size <= 8192 and
                52 + header_size + packed_size == path.stat().st_size, "bad revision size")
        header = stream.read(header_size)
        require(hashlib.sha256(header).digest() == header_hash, "bad revision header")
        meta = json.loads(header)
        require(meta["Id"] == path.stem and 0 < meta["Bytes"] <= 512 * 1024**2, "bad revision metadata")
        with gzip.GzipFile(fileobj=stream) as compressed:
            data = compressed.read(meta["Bytes"] + 1)
        require(len(data) == meta["Bytes"] and
                hashlib.sha256(data).hexdigest().upper() == meta["Sha256"], "bad revision payload")
    record = json.loads(data)
    require(record["Version"] == 2 and len(record["Media"]) == 1204, "unexpected project")
    digests = record["Integrity"]["Digests"]
    by_name = {Path(name).name: value for name, value in digests.items()}
    require(len(digests) == len(by_name) == 2374, "unexpected or duplicate media")
    return by_name


def compare(args):
    baseline = read_hashes(args.baseline)
    require(baseline == read_hashes(args.report), "independent RAW digest mismatch")
    versions = sorted(p.name for p in args.project.glob("*.tcrev"))
    require(versions and versions == sorted(p.name for p in args.backup.glob("*.tcrev")),
            "two disks have different version sets")
    for name in versions:
        require(hash_file(args.project / name)[0] == hash_file(args.backup / name)[0], name)
    seal = latest_seal(args.backup / versions[-1])
    require(all(seal[name] == digest for name, digest in baseline.items()), "RAW seal mismatch")
    rows = (args.batch / "frames.jsonl").read_text("utf-8").splitlines()
    require(len(rows) == 1170, "wrong batch size")
    for i, line in enumerate(rows, 1):
        row = json.loads(line)
        name = f"frame-{i:06}.jpg"
        require(row["file"] == name and seal[name] == row["sha256"], name)
    for name in ("frames.jsonl", "complete.json", "plan.json"):
        require(seal[name] == hash_file(args.batch / name)[0], name)
    require(seal[args.music.name] == hash_file(args.music)[0], "audio seal mismatch")
    print(f"PASS all {len(versions)} revision files identical across disks")
    print("PASS 1200 RAW, 1170 JPEG, 3 batch metadata files and 1 soundtrack match the restored manifest")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    modes = parser.add_subparsers(required=True)
    for task, fields in [(reference, "batch raw output"), (compare, "baseline report project backup batch music")]:
        mode = modes.add_parser(task.__name__)
        mode.set_defaults(run=task)
        for field in fields.split():
            mode.add_argument(field, type=Path)
    options = parser.parse_args()
    options.run(options)

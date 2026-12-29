"""Recompute the fixed TwinLab inputs using integer arithmetic, without JieSuan."""
import argparse
import hashlib
import math
from pathlib import Path
import struct


def expected(batch):
    # Every sample element is an integer divided by 8. Accumulate in 1/64 units.
    values = [(i * 37 + i // 7 + 11) % 23 - 11 for i in range(4608)]
    values[0] = batch
    for row in range(128):
        for col in range(16):
            dot = sum(values[32 * row + k] * values[4096 + 16 * k + col]
                      for k in range(32))
            yield max(dot, 0) / 64


def verify(folder, count):
    paths = sorted(folder.glob("*.jsr"))
    if len(paths) != count or list(folder.glob("*.partial")):
        raise ValueError("incomplete result set")
    run = paths[0].stem.rsplit("-", 1)[0]
    combined = hashlib.sha256()
    max_error = 0
    for batch, path in enumerate(paths, 1):
        if path.name != f"{run}-{batch:03d}.jsr":
            raise ValueError(f"wrong session or sequence at batch {batch}")
        raw = path.read_bytes()
        values = struct.unpack("<2048f", raw)
        for idx, (actual, target) in enumerate(zip(values, expected(batch))):
            if not math.isfinite(actual) or actual < 0 or abs(actual - target) > 1e-4 + 1e-5 * target:
                raise ValueError(f"mismatch at batch {batch}, element {idx}")
            max_error = max(max_error, abs(actual - target))
        combined.update(raw)
    print(f"PASS batches={count} values={2048 * count} max_abs_error={max_error} "
          f"sha256={combined.hexdigest()}")


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("folder", type=Path)
    parser.add_argument("count", type=int, choices=range(2, 13))
    args = parser.parse_args()
    verify(args.folder, args.count)

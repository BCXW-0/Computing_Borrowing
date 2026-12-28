"""Independent integer verification for one bounded 640 x 448 GPU field."""
import hashlib
import json
from pathlib import Path

import numpy as np


def verify(folder):
    packet, = folder.glob("JieSuan24-*.jsq")
    req = packet.read_bytes()
    if packet.stem != "JieSuan24-" + hashlib.sha256(req).hexdigest()[:20].upper():
        raise ValueError("wrong request")
    image = folder / (packet.stem + ".render.jri")
    digest = hashlib.sha256(image.read_bytes()).hexdigest().upper()
    receipt = f"RECEIVED render.u16 bytes={image.stat().st_size} SHA256={digest}"
    if receipt not in (folder / "owner.log").read_text().splitlines():
        raise ValueError("owner receipt missing")
    if not any("task=render " in log and digest in log and "worker=0" in log
               for log in (p.read_text(encoding="utf-8") for p in folder.glob("*.jlg.txt"))):
        raise ValueError("no matching provider receipt")
    ctx = hashlib.sha256(b"JS24-private-v1/render.jri/" + req).digest()
    actual = np.fromfile(folder / "render.u16", dtype="<u2").reshape(448, 640)
    expected = reference(ctx)
    mismatch = int(np.count_nonzero(expected != actual))
    if mismatch:
        raise ValueError(f"{mismatch} pixels differ")
    report = dict(width=640, height=448, samples=actual.size*4, mismatches=mismatch,
                  raw_bytes=actual.nbytes, sha256=hashlib.sha256(actual.tobytes()).hexdigest())
    print(json.dumps(report))
    return actual, report


def reference(ctx):
    # Generate one 2x grid in a different loop order than the CUDA kernel.
    y, x = np.indices((896, 1280), dtype=np.int64)
    a = ((2*x + 1 - 1280)*22282 + ctx[0]*53).ravel()
    b = ((2*y + 1 - 896)*22282 - ctx[1]*53).ravel()
    iters = np.zeros(a.size, dtype=np.uint16)
    ids = np.arange(a.size)
    for step in range(240):
        square_x, square_y = a*a, b*b
        keep = (square_x+square_y) < 2**50
        ids = ids[keep]
        iters[ids] += 1
        a, b = ((square_x[keep]-square_y[keep]) >> 24) - 13421773, (
            (a[keep]*b[keep]) >> 23) + 2617246
    return iters.reshape(448, 2, 640, 2).sum(axis=(1, 3)).astype("<u2")


if __name__ == "__main__":
    import sys
    verify(Path(sys.argv[1]).resolve(strict=True))

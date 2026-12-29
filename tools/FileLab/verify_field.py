"""Independent integer verification for one bounded 640 x 448 GPU field."""
import hashlib
import json
import re
from pathlib import Path

import numpy as np


def authenticated_output(folder, packet, sealed, records):
    """Local evidence assumes the original owner journal is protected from modification."""
    purpose = sealed.name[len(packet.stem)+1:]
    if not re.fullmatch(r"render\.jri|r[0-9a-f]{12}\.jlg", purpose) or sealed.name != packet.stem+"."+purpose:
        raise ValueError("return scope")
    name = "render.u16" if purpose == "render.jri" else purpose+".txt"
    raw = sealed.read_bytes()
    plain = (folder/name).read_bytes()
    request = hashlib.sha256(packet.read_bytes()).hexdigest().upper()
    cipher = hashlib.sha256(raw).hexdigest().upper()
    if packet.stem != "JieSuan24-"+request[:20]:
        raise ValueError("wrong request")
    receipt = f"RECEIVED {name} bytes={len(raw)} SHA256={cipher}"
    proof = f"BOUND {purpose} request={request} packet={cipher} plain={hashlib.sha256(plain).hexdigest().upper()}"
    for prefix, expected in (("RECEIVED "+name+" ", receipt), ("BOUND "+purpose+" ", proof)):
        if [r for r in records if r.startswith(prefix)] != [expected]:
            raise ValueError("missing or conflicting owner evidence")
    return plain


def verify(folder):
    packet, = folder.glob("JieSuan24-*.jsq")
    req = packet.read_bytes()
    image = folder / (packet.stem + ".render.jri")
    digest = hashlib.sha256(image.read_bytes()).hexdigest().upper()
    records = (folder/"owner.log").read_text(encoding="utf-8-sig").splitlines()
    pixels = authenticated_output(folder, packet, image, records)
    logs = [authenticated_output(folder, packet, p, records).decode("utf8")
            for p in folder.glob(packet.stem+".r*.jlg")]
    if not any("task=render " in log and digest in log and "worker=0" in log for log in logs):
        raise ValueError("no matching provider receipt")
    ctx = hashlib.sha256(b"JS24-private-v1/render.jri/" + req).digest()
    actual = np.frombuffer(pixels, dtype="<u2").reshape(448, 640)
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

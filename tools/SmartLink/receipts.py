"""Read only the borrower-side block manifest and transfer metadata. No network or vault imports."""
import json
import math
import re
from pathlib import Path

from model import MIB, LABELS, check, digest, read, encode


def history(state):
    raw = read(state/"blocks.json", 2*MIB)
    groups = json.loads(raw)
    expected = {}
    tag = groups[0]["blocks"][0][0].split("-w")[0]
    check(re.fullmatch("JS24M-[0-9a-f]{8}", tag), "tag")
    for i, g in enumerate(groups):
        for j, (name, size, sha) in enumerate(g["blocks"]):
            check(name == f"{tag}-w{i}{j:04d}.bin" and 0 < size <= 32*MIB and
                  re.fullmatch("[0-9a-f]{64}", sha), "manifest")
            expected[name] = size, sha
    check(1 <= len(expected) <= 1024, "count")
    rows = {}
    path = state/"out.jsonl"
    if path.exists():
        for line in path.read_text("utf8").splitlines():
            r = json.loads(line)
            name = r["name"]
            if not name.startswith(tag+"-w"):
                continue
            check(name in expected and name not in rows, "receipt")
            size, sha = expected[name]
            legacy = ('via' not in r and name in list(expected)[:4]
                      and r["size"] == size and r["sha"] == sha)
            check(legacy or (r["size"] == size+28 and re.fullmatch("[0-9a-f]{64}", r["sha"])),
                  "size")
            check(math.isfinite(r["seconds"]) and r["seconds"] >= 0 and
                  r.get("via", "ssh") in (*LABELS, "public", "readback", "recovered"), "timing")
            rows[name] = r
    return tag, expected, rows, digest(raw)


def audit(state):
    tag, expected, rows, sha = history(state)
    left = [n for n in expected if n not in rows]
    total = sum(expected[n][0]+28 for n in left)
    lanes = {}
    for r in rows.values():
        label = "readback" if r.get("recovered") else r.get("via", "ssh")
        track = lanes.setdefault(label, {"blocks": 0, "bytes": 0, "seconds": 0.})
        track["blocks"] += 1
        track["bytes"] += r["size"]
        track["seconds"] += r["seconds"]
    for t in lanes.values():
        t["MiB_s"] = round(t["bytes"]/MIB/t["seconds"], 3) if t["seconds"] else None
        t["seconds"] = round(t["seconds"], 3)
    ready = state/"ready.weights.json"
    if ready.exists():
        proof = json.loads(read(ready, MIB))
        check(proof["manifest"] == sha and len(expected) == proof["count"] and not left, "ready")
    return dict(total=len(expected), confirmed=len(rows), remaining_bytes=total,
                first_pending=next((i for i, n in enumerate(expected) if n not in rows), None),
                routes=lanes, ready_record=ready.exists(), ended=(state/"ended.json").exists())


if __name__ == "__main__":
    import sys
    print(encode(audit(Path(sys.argv[1]))).decode())

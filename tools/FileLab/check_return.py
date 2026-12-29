"""Check local receipts for one completed CUDA + field trial. Never creates a request."""
import hashlib
import json
from pathlib import Path
from statistics import median
import sys

from verify_field import authenticated_output, verify


def require(test, reason):
    if not test:
        raise ValueError(reason)


def check_repeats(root, transfers):
    """Cross-check optional read-only repeats against the original download receipts."""
    samples = {}
    seen = set()
    for path in sorted(root.glob("return-*.json")):
        batch = json.loads(path.read_text("utf-8-sig"))
        if isinstance(batch, dict):  # PowerShell serializes a one-item pipeline as an object
            batch = [batch]
        require(isinstance(batch, list) and 1 <= len(batch) <= 5, "bad repeat count")
        for row in batch:
            match, = [record for record in transfers if record["op"] == "get"
                      and record["sha256"] == row["sha256"] and record["bytes"] == row["bytes"]]
            name = match["file"].split(".", 1)[1]
            require(name in ("cuda.jsb", "cpu.jsb", "render.jri") and row["localFile"] not in seen
                    and row["getMs"] > 0 and row["statusMs"] >= 0, "invalid repeat")
            seen.add(row["localFile"])
            samples.setdefault(name, []).append(row["getMs"])
    return {name: {"count": len(times), "median_ms": median(times)} for name, times in samples.items()}


def check(root):
    packet, = root.glob("JieSuan24-*.jsq")
    stem = packet.stem
    records = (root / "owner.log").read_text(encoding="utf-8-sig").splitlines()
    measured = root / "transfers.jsonl"
    transfers = [json.loads(line) for line in measured.read_text("utf-8-sig").splitlines()] if measured.exists() else []
    def verified_bytes(path):
        data = path.read_bytes()
        digest = hashlib.sha256(data).hexdigest().upper()
        if transfers:
            match, = [entry for entry in transfers if entry["file"] == path.name]
            require(match["op"] == ("put" if path == packet else "get") and
                    match["bytes"] == len(data) and match["sha256"] == digest, "transfer mismatch")
        return data, digest

    verified_bytes(packet)
    messages = []
    for sealed in sorted(root.glob(f"{stem}.r*.jlg")):
        ciphertext, digest = verified_bytes(sealed)
        name = sealed.name[len(stem)+1:] + ".txt"
        require(f"RECEIVED {name} bytes={len(ciphertext)} SHA256={digest}" in records, "no log receipt")
        plain = authenticated_output(root, packet, sealed, records)
        require(len(plain) + 412 == len(ciphertext) and plain not in ciphertext, "unexpected log envelope")
        messages.append(plain.decode("utf-8"))
    for task, ext in (("cuda", "cuda.jsb"), ("render", "render.jri")):
        _, digest = verified_bytes(root / (stem+"."+ext))
        report, = [line for line in messages if line.startswith(f"JS24 task={task} shared=True")
                   and "本轮完成" in line and f"SHA256={digest}" in line]
        require("NVIDIA" in report, "missing device preflight")
        if task == "cuda":
            require(any(line.startswith("VERIFIED device=3 batches=4 values=8192 staged=0 worker=0 ")
                        and line.endswith(digest) for line in records), "missing CUDA receipt")
            seq = sorted((root / "results-cuda").glob("*.jsr"))
            require([f.name for f in seq] == [f"{stem}-{n:03}.jsr" for n in range(1, 5)], "wrong sequence")
            require(hashlib.sha256(b"".join(f.read_bytes() for f in seq)).hexdigest() ==
                    "073c6e280a9141e0c23d04f4c88956d33e0a404c42e1c89cdfa1ccd153fd54e6",
                    "fixed matrix mismatch")
        else:
            require("buffer zero readback=573440 B, worker=0" in report, "field cleanup not confirmed")
    _, result = verify(root)
    pictures = list((root / "ComfyUI").glob("JieSuan-Current_*.png"))
    require(pictures, "missing local ComfyUI output")
    for image in pictures:
        rec = json.loads(image.with_suffix(".json").read_text(encoding="utf-8"))
        require(rec["sha256"] == result["sha256"] and
                rec["image_sha256"] == hashlib.sha256(image.read_bytes()).hexdigest(), "image mismatch")
    print(json.dumps({"validated_log_packets": len(messages), "cuda_values": 8192,
                      "transfer_records": len(transfers), "images": len(pictures),
                      "repeat_downloads": check_repeats(root, transfers)}))


if __name__ == "__main__":
    check(Path(sys.argv[1]).resolve(strict=True))

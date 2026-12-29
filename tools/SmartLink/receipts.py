"""Borrower-only source bindings and durable session receipts. No network or vault imports."""
import json
import math
import os
import re
from pathlib import Path

from model import MIB, LABELS, Plan, Refused, check, digest, read, encode, publish


def bind_key(state, box, tag, source, mode, before):
    """Borrower-only authenticated key continuity check, without exporting the key."""
    from cryptography.exceptions import InvalidTag
    before()
    path = state/"model-proof.bin"
    aad = encode(["smartlink-key-v1", tag, source, mode])
    if not os.path.lexists(path):
        check(not any((state/n).exists() for n in ("task-mode.json", "out.jsonl", "sessions.jsonl"))
              and not any(state.glob("source-*.json")), "missing key binding")
        nonce = os.urandom(12)
        publish(state, path.name, nonce + box.encrypt(nonce, b"", aad), before)
    proof = read(path, 28, 28)
    try:
        check(box.decrypt(proof[:12], proof[12:], aad) == b"", "credential mismatch")
    except InvalidTag:
        raise Refused("credential mismatch") from None
    before()


def key_id(state):
    path = state/"model-proof.bin"
    check(path.exists(), "missing key binding")
    return digest(read(path, 28, 28))


def log_bytes(path):
    if not os.path.lexists(path):
        return b""
    return read(path, 16*MIB, 0 if path.lstat().st_size == 0 else None)


def parse_line(line):
    try:
        item = json.loads(line)
        check(isinstance(item, dict), "invalid journal record")
        return item
    except (ValueError, UnicodeError):
        raise Refused("invalid journal; inspect or run recover") from None


def recover(state):
    """Called only under the local writer lock. Never reconstruct a grant or finished."""
    check(not (state/"ready.weights.json").exists(), "already published; preserve records")
    originals, restored, tails = {}, {}, {}
    for name in ("sessions", "out"):
        raw = originals[name] = log_bytes(state/(name+".jsonl"))
        head, sep, tail = raw.rpartition(b"\n")
        prefix = head + sep
        for line in prefix.splitlines():
            parse_line(line)
        if tail:
            try:
                parse_line(tail)
            except Refused:
                check(tail.startswith(b"{") and not tail.endswith(b"}"), "not an incomplete tail")
                tails[name] = tail
            else:
                prefix += tail + b"\n"
        restored[name] = prefix
    # An interrupted start may have receipts but no longer be trusted. Drop only its
    # matching suffix from the active ledger. Unknown remote blocks require readback.
    starts = {parse_line(line)["run"] for line in restored["sessions"].splitlines()}
    orphan = None
    kept = []
    for line in restored["out"].splitlines():
        row = parse_line(line)
        run = row.get("run")
        if run in starts:
            check(orphan is None, "non-tail receipt damage")
            kept.append(line+b"\n")
            continue
        check("sessions" in tails and type(run) is str and re.fullmatch("[a-f0-9]{16}", run)
              and orphan in (None, run), "unbound receipt")
        orphan = run
        plan = Plan.parse(read(state/f"sl-{run}-manifest.sl", 192*1024))
        event = dict(run=run, mode=plan.mode, manifest=digest(read(state/"blocks.json", 2*MIB)),
                     plan=digest(plan.data()))
        check(plan.run == run and encode(event).startswith(tails["sessions"])
              and row.get("manifest") == event["manifest"] and row.get("mode") == plan.mode
              and any((b.name,b.size,b.sha) == (row["name"],row["size"],row["sha"])
                      for b in plan.blocks), "conflicting orphan")
    restored["out"] = b"".join(kept)
    history(state, restored)  # validate the entire retained prefix before any mutation
    changed = [k for k in ("out", "sessions") if originals[k] != restored[k]]
    for k in changed:
        raw = originals[k]
        name = f"recovery-{k}-{digest(raw)}.bin"
        if not (state/name).exists():
            publish(state, name, raw)
        check(read(state/name, 16*MIB) == raw, "recovery snapshot")
    for k in changed:
        path = state/(k+".jsonl")
        raw, target = originals[k], restored[k]
        check(log_bytes(path) == raw and (raw.startswith(target) or target == raw+b"\n"), "journal changed")
        with path.open("r+b") as f:
            if len(target) > len(raw):
                f.seek(0, 2)
                f.write(b"\n")
            else:
                f.truncate(len(target))
            f.flush()
            os.fsync(f.fileno())
    history(state)
    return dict(repaired=changed, discarded_incomplete=list(tails), requires_readback=bool(orphan or "out" in tails))


def append_record(path, item):
    raw = log_bytes(path)
    if raw:
        parse_line(raw.removesuffix(b"\n").rsplit(b"\n", 1)[-1])
    separator = b"\n" if raw and not raw.endswith(b"\n") else b""
    with path.open("ab") as out:
        out.write(separator + encode(item) + b"\n")
        out.flush()
        os.fsync(out.fileno())


def save_plan(state, plan, source, budget, active=lambda: None):
    # Keep the source digest local. Only the ciphertext manifest is offered to the peer.
    def guard():
        budget.left()
        active()
    raw = plan.data()
    check(digest(read(state/"blocks.json", 2*MIB)) == source, "source changed")
    policy = state/"task-mode.json"
    if not policy.exists():
        publish(state, policy.name, encode([source, plan.mode, key_id(state)]), guard)
    check(read(policy, 512) == encode([source, plan.mode, key_id(state)]), "task mode changed")
    publish(state, f"source-{plan.run}.json", encode([source, digest(raw)]), guard)
    publish(state, plan.leaf("manifest"), raw, guard)


class Sessions:
    """Only an authenticated finish for the current plan can confirm a paired transfer."""
    def __init__(self, state, source, logs=None):
        self.state, self.source = state, source
        self.path = state/"sessions.jsonl"
        self.runs = {}
        self.pending = {}
        self.active = None
        if self.path.exists():
            for line in (logs["sessions"] if logs else log_bytes(self.path)).splitlines():
                event = parse_line(line)
                run = event["run"]
                check(re.fullmatch("[a-f0-9]{16}", run), "session")
                raw = read(state/f"sl-{run}-manifest.sl", 192*1024)
                plan = Plan.parse(raw)
                check(plan.run == run, "session plan")
                self.apply(plan, event)

    def validate(self, plan):
        binding = self.state/f"source-{plan.run}.json"
        check(binding.exists() and read(binding, 512) == encode([self.source, digest(plan.data())]),
              "missing or changed source binding")
        check(read(self.state/"task-mode.json", 512) == encode([self.source, plan.mode, key_id(self.state)]),
              "task mode changed")

    def apply(self, plan, event):
        self.validate(plan)
        mode = event["mode"]
        check(event["manifest"] == self.source and event["plan"] == digest(plan.data()), "session binding")
        blocks = {b.name: b for b in plan.blocks}
        if mode == "finished":
            check(self.active == plan.run, "unexpected finish")
            self.pending.clear()
            self.active = None
            return
        check(mode == plan.mode and plan.run not in self.runs, "session mode or reuse")
        if self.pending:
            check(mode == "paired" and self.pending.keys() <= blocks.keys(),
                  "fresh paired plan must cover unconfirmed session")
        self.runs[plan.run] = mode, blocks
        if mode == "paired":
            self.pending = blocks.copy()
            self.active = plan.run

    def record(self, plan, mode):
        check(not os.path.lexists(self.state/"ready.weights.json"), "already published")
        event = dict(run=plan.run, mode=mode, manifest=self.source, plan=digest(plan.data()))
        check(read(self.state/plan.leaf("manifest"), 192*1024) == plan.data(), "local plan")
        self.apply(plan, event)
        append_record(self.path, event)


def history(state, logs=None):
    raw = read(state/"blocks.json", 2*MIB)
    source = digest(raw)
    sessions = Sessions(state, source, logs)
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
        for line in (logs["out"] if logs else log_bytes(path)).splitlines():
            r = parse_line(line)
            name = r["name"]
            check(name.startswith(tag+"-w"), "unrelated receipt")
            check(name in expected and name not in rows, "receipt")
            check(r.get("manifest") == source and r.get("run") in sessions.runs,
                  "unbound or changed receipt; use a fresh task")
            mode, blocks = sessions.runs[r["run"]]
            check(r.get("mode") == mode and name in blocks and
                  r["size"] == blocks[name].size == expected[name][0]+28 and
                  r["sha"] == blocks[name].sha, "receipt binding")
            check(math.isfinite(r["seconds"]) and r["seconds"] >= 0 and
                  r.get("via", "ssh") in (*LABELS, "public", "readback", "recovered"), "timing")
            rows[name] = r
    return tag, expected, rows, sessions


def audit(state):
    tag, expected, rows, sessions = history(state)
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
        check(proof["manifest"] == sessions.source and len(expected) == proof["count"]
              and not left and not sessions.pending, "ready")
    return dict(total=len(expected), confirmed=len(rows), remaining_bytes=total,
                first_pending=next((i for i, n in enumerate(expected) if n not in rows), None),
                awaiting_finished=bool(sessions.pending), routes=lanes,
                ready_record=ready.exists(), ended=(state/"ended.json").exists())


if __name__ == "__main__":
    import sys
    print(encode(audit(Path(sys.argv[1]))).decode())

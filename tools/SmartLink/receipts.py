"""Borrower-only source bindings and durable session receipts. No network or vault imports."""
import json
import math
import os
import re
from pathlib import Path

from model import MIB, LABELS, Plan, check, digest, read, encode, publish


def append_record(path, item):
    with path.open("ab") as out:
        out.write(encode(item) + b"\n")
        out.flush()
        os.fsync(out.fileno())


def save_plan(state, plan, source, budget):
    # Keep the source digest local. Only the ciphertext manifest is offered to the peer.
    raw = plan.data()
    check(digest(read(state/"blocks.json", 2*MIB)) == source, "source changed")
    policy = state/"task-mode.json"
    if not policy.exists():
        publish(state, policy.name, encode([source, plan.mode]), budget.left)
    check(read(policy, 512) == encode([source, plan.mode]), "task mode changed")
    publish(state, f"source-{plan.run}.json", encode([source, digest(raw)]), budget.left)
    publish(state, plan.leaf("manifest"), raw, budget.left)


class Sessions:
    """Only an authenticated finish for the current plan can confirm a paired transfer."""
    def __init__(self, state, source):
        self.state, self.source = state, source
        self.path = state/"sessions.jsonl"
        self.runs = {}
        self.pending = {}
        self.active = None
        if self.path.exists():
            for line in read(self.path, 4*MIB).splitlines():
                event = json.loads(line)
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
        check(read(self.state/"task-mode.json", 512) == encode([self.source, plan.mode]),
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
            check(mode == "paired" and self.pending.items() <= blocks.items(),
                  "fresh paired plan must cover unconfirmed session")
        self.runs[plan.run] = mode, blocks
        if mode == "paired":
            self.pending = blocks.copy()
            self.active = plan.run

    def record(self, plan, mode):
        event = dict(run=plan.run, mode=mode, manifest=self.source, plan=digest(plan.data()))
        check(read(self.state/plan.leaf("manifest"), 192*1024) == plan.data(), "local plan")
        self.apply(plan, event)
        append_record(self.path, event)


def history(state):
    raw = read(state/"blocks.json", 2*MIB)
    source = digest(raw)
    sessions = Sessions(state, source)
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
        for line in read(path, 16*MIB).splitlines():
            r = json.loads(line)
            name = r["name"]
            if not name.startswith(tag+"-w"):
                continue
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

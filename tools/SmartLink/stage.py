"""Borrower-side integration API. Local only. Stage missing pre-approved blocks with the original AES-GCM format."""
import hashlib
import json
import os
import secrets
import shutil
import time

from model import Block, Plan, MIB, Budget, check, digest, directory, encode, publish, read, single_writer
from receipts import history, save_plan


def stage(state, outbox, weights, box, expires, now=time.time, *, mode="paired", recheck=False):
    """Inputs are local approved paths and an application-owned AESGCM instance."""
    with single_writer(state):
        return _stage(state, outbox, weights, box, expires, now, mode, recheck)


def _stage(state, outbox, weights, box, expires, now, mode, recheck):
    tag, expected, rows, sessions = history(state)
    check(mode in ("paired", "ssh") and (not recheck or mode == "paired"), "authorization mode")
    policy = state/"task-mode.json"
    if policy.exists():
        check(read(policy, 512) == encode([sessions.source, mode]), "task mode changed")
    check(directory(outbox).name == tag and 0 < expires-now() <= 28800, "scope")
    raw_manifest = read(state/"blocks.json", 2*MIB)
    check(digest(raw_manifest) == sessions.source, "source changed")
    groups = json.loads(raw_manifest)
    run = secrets.token_hex(8)
    missing = []
    for group, (source, pinned) in zip(groups, weights, strict=True):
        check(group["sha"] == pinned, "source identity")
        if all(n in rows for n, _, _ in group["blocks"]):
            continue
        with source.open("rb") as f:
            check(hashlib.file_digest(f, "sha256").hexdigest() == pinned, "source identity")
            f.seek(0)
            for name, size, sha in group["blocks"]:
                if name in rows:
                    f.seek(size, 1)
                    continue
                check(now() < expires and not any((state/n).exists() for n in
                      ("STOP_LINK", "ended.json", "STOP_HYBRID", "HOLD")), "stopped")
                raw = f.read(size)
                check(len(raw) == size and digest(raw) == sha, "source hash")
                path = outbox / name
                aad = name.encode("ascii")
                if not os.path.lexists(path):
                    check(shutil.disk_usage(outbox).free > 3*1024*MIB+size, "disk")
                    nonce = os.urandom(12)
                    publish(outbox, name, nonce+box.encrypt(nonce, raw, aad))
                data = read(path, size+28, size+28)
                check(box.decrypt(data[:12], data[12:], aad) == raw, "seal")
                missing.append(Block(name, len(data), digest(data)))
            check(not f.read(1), "length")
    # A new paired run can re-confirm previous receipts without resending their bytes.
    if mode == "paired" and (missing or sessions.pending or recheck):
        missing.extend(Block(n, rows[n]["size"], rows[n]["sha"]) for n in expected if n in rows)
    if not missing:
        return None
    plan = Plan(tag, run, expires, tuple(missing), mode)
    check(set(sessions.pending.values()) <= set(plan.blocks), "pending ciphertext changed")
    save_plan(state, plan, sessions.source, Budget(plan, state))
    return plan

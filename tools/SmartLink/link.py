"""Explicitly paired model transfers. Never starts an experiment, touches a vault, or installs a service."""
import argparse
import asyncio
import datetime
import json
import logging
import os
from pathlib import Path
import sys
import time

sys.path.insert(0, str(Path(__file__).resolve().parent))
from direct import Path as Direct, loop_factory
from mailbox_link import Lar, Local
from model import Budget, Plan, check, digest, directory, encode, publish, read, single_writer
from receipts import audit, history
from router import provide, transfer


def report(obj):
    print(encode(obj).decode(), flush=True)


def endpoints(args):
    result = {}
    for name in ("lan", "ipv6", "tcp", "ice"):
        spec = getattr(args, name, None)
        if spec:
            stun = (spec[2], int(spec[3])) if name == "ice" else None
            result[name] = Direct(name, *spec[:2], stun=stun)
    return result


def journal(state, row, route, seconds):
    item = dict(at=datetime.datetime.now().astimezone().isoformat(timespec="seconds"),
                name=row.name, size=row.size, sha=row.sha, via=route, seconds=round(seconds, 6))
    if route in ("recovered", "readback"):
        item["recovered"] = True
    with (state/"out.jsonl").open("ab") as out:
        out.write(encode(item) + b"\n")
        out.flush()
        os.fsync(out.fileno())


async def finalize(state, lar, budget):
    # The application still authenticates each blob and the assembled weights before loading.
    budget.left()
    tag, expected, rows, sha = history(state)
    check(not any(g.get("synthetic") for g in json.loads(read(state/"blocks.json",2<<20))),
          "measurement only")
    check(tag == lar.plan.tag and set(expected) == set(rows), "incomplete receipts")
    items = await lar.inventory()
    check(all(items.get(n) == size+28 for n,(size,_) in expected.items()), "incomplete cache")
    budget.left()
    path = state/"ready.weights.json"
    if path.exists():
        check(audit(state)["ready_record"], "ready")
    else:
        proof = dict(stamp=datetime.datetime.now().astimezone().isoformat(timespec="seconds"),
                     count=len(rows), manifest=sha, first_four_waiting=False)
        publish(state, path.name, encode(proof), budget.left)


def trace(state):
    def emit(event):
        report(event)
        obj = dict(event, at=datetime.datetime.now().astimezone().isoformat(timespec="seconds"))
        with (state/"routes.jsonl").open("ab") as out:
            out.write(encode(obj)+b"\n")
    return emit


async def run(args):
    if args.action == "audit":
        report(audit(directory(args.state)))
        return
    raw = read(args.manifest, 192*1024)
    check(digest(raw) == args.approve, "approval")
    plan = Plan.parse(raw)
    check(time.time() < plan.expires <= time.time()+28800, "expired")
    if args.action == "receive":
        root = directory(args.manifest.parent)
        check(root.name == plan.tag and args.manifest.name == plan.leaf("manifest") and
              root.parent.name == "TEMP(Data transmission)", "destination")
        budget = Budget(plan, root, args.minutes*60, args.reserve*60)
        paths = endpoints(args)
        check(paths, "select candidates")
        with single_writer(root, "smartlink.lock"):
            await provide(plan, Local(root, budget), paths, root, budget)
        print("Completed", flush=True)  # no device, paths or logs on lender
        return

    state = directory(args.state)
    budget = Budget(plan, state, args.minutes*60, args.reserve*60)
    with single_writer(state):
        tag, expected, rows, _ = history(state)
        check(tag == plan.tag, "task")
        allowed = {row.name for row in plan.blocks}
        for row in plan.blocks:
            check(row.name in expected and row.size == expected[row.name][0]+28, "sealed block")
        known = {n: r["sha"] for n, r in rows.items() if n in allowed}
        check(all(b.name not in known or known[b.name] == b.sha for b in plan.blocks), "receipt")
        if len(known) == len(plan.blocks):
            report({"remaining_blocks": 0, "action": "no_upload"})
            if getattr(args, "finalize", False):
                await finalize(state, Lar(directory(args.channel), plan, budget), budget)
            return
        lar = Lar(directory(args.channel), plan, budget)
        if args.action == "offer":
            items = await lar.inventory()
            name = plan.leaf("manifest")
            if name in items:
                check(items[name] == len(raw) and await lar.get_manifest() == raw, "offer conflict")
            else:
                await lar.put(name, raw)
            report({"manifest": name, "approval_sha256": digest(raw)})
            return
        paths = endpoints(args)
        await transfer(plan, lar, paths, lar.src, budget, known,
                       lambda *values: journal(state, *values), trace(state))
        if args.finalize:
            await finalize(state, lar, budget)


def cli():
    parser = argparse.ArgumentParser()
    sub = parser.add_subparsers(dest="action", required=True)
    for op in ("audit", "offer", "send", "receive"):
        p = sub.add_parser(op)
        if op != "receive":
            p.add_argument("--state", type=Path, required=True)
        if op == "audit":
            continue
        p.add_argument("--manifest", type=Path, required=True)
        p.add_argument("--approve", required=True, help="SHA-256 from the approved local plan")
        p.add_argument("--minutes", type=int, default=480)
        p.add_argument("--reserve", type=int, default=0, help="minutes reserved within deadline")
        if op != "receive":
            p.add_argument("--channel", type=Path, required=True)
        if op == "send":
            p.add_argument("--finalize", action="store_true", help="publish the application ready marker")
        if op in ("send", "receive"):
            for name in ("lan", "ipv6", "tcp"):
                p.add_argument("--"+name, nargs=2, metavar=("LOCAL_IP", "TRUSTED_IP"))
            p.add_argument("--ice", nargs=4, metavar=("LOCAL_V4", "PEER_PUBLIC_V4", "STUN_V4", "PORT"))
    return parser.parse_args()


def main():
    logging.disable(logging.CRITICAL)
    args = cli()
    try:
        asyncio.run(run(args), loop_factory=loop_factory)
    except (Exception, KeyboardInterrupt) as exc:
        if args.action == "receive":
            print("Stopped")
        else:
            report({"stopped": type(exc).__name__, "reason": str(exc) if type(exc).__name__ == "Refused"
                    else "not confirmed, check receipts before resuming"})
        return 1
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

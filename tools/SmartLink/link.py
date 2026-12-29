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
from model import Block, Budget, Plan, Refused, check, digest, directory, encode, publish, read, single_writer
from receipts import append_record, audit, history, key_id, log_bytes, recover
from router import provide, transfer, verify_peer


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


def journal(sessions, plan, row, route, seconds):
    mode, blocks = sessions.runs[plan.run]
    check(blocks.get(row.name) == row, "unexpected block")
    item = dict(at=datetime.datetime.now().astimezone().isoformat(timespec="seconds"),
                manifest=sessions.source, run=plan.run, mode=mode,
                name=row.name, size=row.size, sha=row.sha, via=route, seconds=round(seconds, 6))
    if route in ("recovered", "readback"):
        item["recovered"] = True
    append_record(sessions.state/"out.jsonl", item)
    return item


async def check_inventory(lar, rows):
    items = await lar.inventory()
    check(all(items.get(n) == r["size"] for n, r in rows.items()), "confirmed block missing or changed")
    return items


async def check_contents(lar, rows, budget, session=None):
    await check_inventory(lar, rows)
    active_names = {b.name for b in lar.plan.blocks} if session else set()
    lar.preflight(sum(r["size"] for n, r in rows.items() if n not in active_names))
    verified = set()
    if session is not None:
        check(lar.plan.mode == "paired", "unexpected verification session")
        for b in lar.plan.blocks:
            check(b.name in rows and rows[b.name]["sha"] == b.sha and rows[b.name]["size"] == b.size,
                  "verification scope")
        await verify_peer(lar, session, lar.plan, budget)
        verified = {b.name for b in lar.plan.blocks}
    # No active receiver, or a block from an earlier plan. A listing cannot prove its contents.
    for name, row in rows.items():
        if name not in verified:
            budget.left()
            await lar.verify_receipt(Block(name, row["size"], row["sha"]))
    await check_inventory(lar, rows)


def publication_state(state, plan):
    # Parse the exact journals we fingerprint, including earlier plans and finished.
    logs = {k: log_bytes(state/(k+".jsonl")) for k in ("sessions", "out")}
    tag, expected, rows, sessions = history(state, logs)
    sessions.validate(plan)
    check(read(state/plan.leaf("manifest"), 192*1024) == plan.data(), "local plan")
    check(not sessions.pending, "missing authenticated finished")
    source = read(state/"blocks.json", 2<<20)
    check(digest(source) == sessions.source and tag == plan.tag, "source changed")
    check(not any(g.get("synthetic") for g in json.loads(source)), "measurement only")
    binding = (sessions.source, key_id(state), plan.mode, digest(logs["sessions"]))
    return binding, expected, rows, sessions, logs["out"]


async def finalize(state, lar, budget, session=None, *, reconcile=False):
    # Keep the writer lock through the last local check and the exclusive rename.
    budget.left()
    plan = lar.plan
    binding, expected, rows, sessions, ledger = publication_state(state, plan)
    missing = []
    scope = dict(rows)
    if reconcile:
        check(session is None and plan.mode == "ssh" and plan.run in sessions.runs
              and not os.path.lexists(state/"ready.weights.json"), "unexpected recovery")
        # No uploads in this path. Authenticate every block in a single final pass.
        for b in plan.blocks:
            if b.name not in rows:
                check(b.name in expected and b.size == expected[b.name][0]+28, "recovery scope")
                missing.append(b)
                scope[b.name] = dict(size=b.size, sha=b.sha)
    check(set(expected) == set(scope), "incomplete receipts")
    await check_contents(lar, scope, budget, session)

    def before_publish():
        budget.left()
        current, wanted, recorded, _, raw = publication_state(state, plan)
        check(current == binding and wanted == expected and recorded == rows and raw == ledger,
              "publication state changed")
        budget.left()

    if missing:
        before_publish()
        appended = []
        for b in missing:
            budget.left()
            row = journal(sessions, plan, b, "readback", 0)
            rows[b.name] = row
            appended.append(encode(row) + b"\n")
        if ledger and not ledger.endswith(b"\n"):
            ledger += b"\n"
        ledger += b"".join(appended)
    check(set(expected) == set(rows), "incomplete receipts")
    path = state/"ready.weights.json"
    if path.exists():
        before_publish()
        check(audit(state)["ready_record"], "ready")
    else:
        proof = dict(stamp=datetime.datetime.now().astimezone().isoformat(timespec="seconds"),
                     count=len(rows), manifest=sessions.source, first_four_waiting=False)
        publish(state, path.name, encode(proof), before_publish)


def trace(state):
    def emit(event):
        emit.last = event
        report(event)
        obj = dict(event, at=datetime.datetime.now().astimezone().isoformat(timespec="seconds"))
        with (state/"routes.jsonl").open("ab") as out:
            out.write(encode(obj)+b"\n")
    emit.last = {}
    return emit


async def run(args):
    if args.action == "recover":
        state = directory(args.state)
        with single_writer(state):
            report(recover(state))
        return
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
        check(plan.mode == "paired" and paths, "paired receiver required")
        with single_writer(root, "smartlink.lock"):
            await provide(plan, Local(root, budget), paths, root, budget)
        print("Completed", flush=True)  # no device, paths or logs on lender
        return

    state = directory(args.state)
    budget = Budget(plan, state, args.minutes*60, args.reserve*60)
    with single_writer(state):
        emit = trace(state)
        if args.action == "send":
            emit({"verification": "checking", "remaining_blocks": len(plan.blocks)})
        try:
            await dispatch(args, plan, raw, state, budget, emit)
        except (Exception, asyncio.CancelledError):
            if args.action == "send" and emit.last.get("verification") != "pending":
                emit({"verification": "failed"})
            raise


async def dispatch(args, plan, raw, state, budget, emit):
    tag, expected, rows, sessions = history(state)
    check(tag == plan.tag, "task")
    sessions.validate(plan)
    allowed = {row.name for row in plan.blocks}
    for row in plan.blocks:
        check(row.name in expected and row.size == expected[row.name][0]+28, "sealed block")
    known = {n: r["sha"] for n, r in rows.items() if n in allowed}
    check(all(b.name not in known or known[b.name] == b.sha for b in plan.blocks), "receipt")
    prior = os.path.lexists(state/"ready.weights.json")
    if prior:
        check(args.action == "send" and plan.run in sessions.runs and audit(state)["ready_record"],
              "already published; use the original plan with --finalize --verify-content")
    lar = Lar(directory(args.channel), plan, budget)
    cap = getattr(args, "readback_mib", 128)
    check(0 <= cap <= 32769, "readback budget")
    lar.remaining = cap << 20
    force = getattr(args, "verify_content", False)
    if args.action == "offer":
        check(plan.mode == "paired", "only paired plans can be offered")
        items = await lar.inventory()
        name = plan.leaf("manifest")
        if name in items:
            check(items[name] == len(raw) and await lar.get_manifest() == raw, "offer conflict")
        else:
            await lar.put(name, raw)
        report({"manifest": name, "approval_sha256": digest(raw), "mode": plan.mode})
        return
    paths = endpoints(args)
    plan.check_paths(paths)
    if args.finalize:
        check(not any(g.get("synthetic") for g in json.loads(read(state/"blocks.json", 2<<20))),
              "measurement only")
        check(set(expected) == set(rows) | allowed, "incomplete final plan")
    items = await check_inventory(lar, rows) if rows else None
    if force:
        check(args.finalize, "verify-content requires finalize")
    fresh_pair = paths and plan.run not in sessions.runs
    if len(known) == len(plan.blocks) and not fresh_pair:
        if sessions.pending:
            emit({"remaining_bytes": 0, "verification": "pending"})
            raise Refused("missing authenticated finished; re-pair with fresh plan")
        verify = args.finalize and (force or not prior)
        if verify:
            await finalize(state, lar, budget)
        emit({"remaining_blocks": 0, "remaining_bytes": 0, "action": "no_upload",
              "previously_published": prior, "verification": "verified" if verify else "inventory",
              "confirmed": verify})
        return
    if plan.run in sessions.runs:
        check(not paths and not sessions.pending and sessions.runs[plan.run][0] == "ssh",
              "fresh paired plan required")
    else:
        sessions.record(plan, plan.mode)
    final_readback = 0
    if args.finalize:
        final_readback = sum(size + 28 for n, (size, _) in expected.items() if not paths or n not in allowed)
        if not paths:
            if items is None:
                items = await lar.inventory()
            if all(n in items for n in expected):
                await finalize(state, lar, budget, reconcile=True)
                emit({"confirmed": True, "remaining_bytes": 0, "action": "no_upload", "verification": "verified"})
                return
    session = await transfer(plan, lar, paths, lar.src, budget, known,
                             lambda *values: journal(sessions, plan, *values), emit,
                             verify=args.finalize, final_readback=final_readback)
    budget.left()
    if paths:
        check(session is not None, "missing authenticated finished")
        sessions.record(plan, "finished")
    if args.finalize:
        emit({"verification": "checking"})
        await finalize(state, lar, budget, session)
    emit({"confirmed": True, "remaining_bytes": 0})


class Parser(argparse.ArgumentParser):
    def error(self, message):
        raise Refused("invalid arguments; see --help")


def cli():
    parser = Parser(prog="SmartLink", allow_abbrev=False)
    sub = parser.add_subparsers(dest="action", required=True)
    for op in ("audit", "recover", "offer", "send", "receive"):
        p = sub.add_parser(op)
        if op != "receive":
            p.add_argument("--state", type=Path, required=True)
        if op in ("audit", "recover"):
            continue
        p.add_argument("--manifest", type=Path, required=True)
        p.add_argument("--approve", required=True, help="SHA-256 from the approved local plan")
        p.add_argument("--minutes", type=int, default=480)
        p.add_argument("--reserve", type=int, default=0, help="minutes reserved within deadline")
        if op != "receive":
            p.add_argument("--channel", type=Path, required=True)
        if op == "send":
            p.add_argument("--verify-content", action="store_true", help="force fresh check of a published task")
            p.add_argument("--readback-mib", type=int, default=128, help="maximum ciphertext download in MiB")
            p.add_argument("--finalize", action="store_true", help="publish the application ready marker")
        if op in ("send", "receive"):
            for name in ("lan", "ipv6", "tcp"):
                p.add_argument("--"+name, nargs=2, metavar=("LOCAL_IP", "TRUSTED_IP"))
            p.add_argument("--ice", nargs=4, metavar=("LOCAL_V4", "PEER_PUBLIC_V4", "STUN_V4", "PORT"))
    return parser.parse_args()


def main():
    logging.disable(logging.CRITICAL)
    try:
        args = cli()
    except Refused:
        print("Invalid arguments. See --help.", file=sys.stderr)
        return 2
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

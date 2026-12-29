"""Local benchmark controller. No configurable destinations, paths or input files."""
from pathlib import Path
import sys
sys.path.insert(0, str(Path(__file__).resolve().parent))

from isolation import ROOT
from datetime import datetime, timezone
from hashlib import sha256
from importlib.metadata import version
import json
import multiprocessing as mp
import os
import secrets
import statistics
import time
import unittest

from endpoint import PACE, BURST, ACK_WAIT, worker
from ice_loop import ICE_BUDGET
from protocol import Grant, MAX_PLAIN, SLICE, require

ROUTES = ["host", "nat", "ssh"]
FAULTS = ["dependent", "lost", "partial"]


def receive(pipe):
    if not pipe.poll(20):
        raise TimeoutError("worker watchdog")
    return pipe.recv()


def check(row):
    a, b, mode = row["tx"], row["rx"], row["mode"]
    require(a["pid"] != b["pid"] and a["role"] != b["role"], "two endpoints")
    require(a["removed"] and b["removed"], "cleanup")
    require([r["cipher_sha256"] for r in a["blocks"]] == b["disk_sha256"], "disk")
    require(b["commits"] == len(a["blocks"]) == len(b["flush_ms"]), "one commit")
    require(b["commits"] == (2 if mode in ROUTES else 1), "planned file count")
    require(0 < b["ssh_port"] < 65536, "SSH endpoint")
    fallback = mode in FAULTS or mode == "ssh"
    require((a["ssh_ms"] is not None) == fallback == (b["ssh_requests"] > 0), "route")
    if mode != "ssh":
        for src, dst in ((a["ice"], b["ice"]), (b["ice"], a["ice"])):
            expected = None if mode == "dependent" else dst["advertised"]
            require(src["nominated"] == expected, "ICE pair")
            if mode in ("nat", "dependent"):
                require(src["bindings"] >= 1 and src["inner"] != src["advertised"], "binding")
                require((src["peer_mapping"] == src["advertised"]) == (mode == "nat"), "NAT")
                require(src["peer_out"] > 0, "punch attempt")
            if mode == "dependent":
                require(src["filtered"] > 0 and not src.get("app_out"), "unreachable")
            else:
                require(src["app_out"] == dst["app_in"] > 0, "UDP payload path")
        if mode == "nat":
            require(b["ice"]["filtered"] >= 1 and b["ice"]["peer_in"] > 0, "filter opened")
    for slot, item in enumerate(a["blocks"]):
        n = item["plain_bytes"] + 28
        require(slot == item["slot"] and item["plain_bytes"] == MAX_PLAIN, "file plan")
        require(len(bytes.fromhex(item["cipher_sha256"])) == 32, "digest")
        require(0 < b["flush_ms"][slot] <= item["ack_ms"] <= a["negotiation_to_last_ack_ms"],
                "timing order")
        require(item["mib_s"] == round(MAX_PLAIN / 1048576 * 1000 / item["ack_ms"], 5),
                "effective rate")
        require(item["udp_bytes"] + item["ssh_bytes"] == n, "no duplicate submission")
        if mode in ("partial", "lost"):
            prefix = n if mode == "lost" else 3 * SLICE
            require(b["dropped_acks"] == 1 and item["confirmed_prefix"] == prefix
                    and item["queries"] == 2 and item["ssh_bytes"] == n - prefix, "resume")
            if mode == "lost":
                require(b["ssh_requests"] == b["rechecks"] == 1, "query only")
        else:
            require(item["queries"] == 1 and item["ssh_bytes"] == (n if fallback else 0),
                    "initial route")


def trial(peers, source, mode, rep):
    dest = "B" if source == "A" else "A"
    grant = Grant(secrets.token_hex(16), source, dest, time.time_ns()+30_000_000_000,
                  2 if mode in ROUTES else 1)
    # This private parent/child pipe models the pre-paired control plane.
    # It carries only a fresh lab grant, ephemeral keying material and signed offers.
    setup = (grant, secrets.token_bytes(32), mode)
    tx, rx = peers[source], peers[dest]
    for p in (tx, rx):
        p.send(setup)
    for _ in range(2):  # public identity pins, then session descriptions
        left, right = receive(tx), receive(rx)
        rx.send(left)
        tx.send(right)
    sent = receive(tx)
    rx.send("complete")
    row = dict(mode=mode, rep=rep, tx=sent, rx=receive(rx))
    check(row)
    print(f"{source}->{dest} {mode:9} {rep}   {sent['blocks'][-1]['ack_ms']:8.3f} ms   OK",
          flush=True)
    return row


def summarize(rows):
    stats = {}
    for source in "AB":
        for mode in ROUTES:
            group = [r["tx"] for r in rows if r["mode"] == mode and r["tx"]["role"] == source]
            blocks = [r["blocks"][1] for r in group]
            prep = [r["ssh_ms"] if mode == "ssh" else r["ice_ms"] for r in group]
            times = [r["ack_ms"] for r in blocks]
            stats[f"{source}-{mode}"] = dict(
                samples=len(times), median_setup_ms=round(statistics.median(prep), 3),
                median_ack_ms=round(statistics.median(times), 3), worst_ack_ms=max(times),
                aggregate_mib_s=round(sum(b["plain_bytes"] for b in blocks) / 1048576
                                      * 1000 / sum(times), 5))
    return stats


def sources():
    files = sorted(ROOT.glob("*.py")) + [ROOT/"requirements.txt", ROOT/"setup.ps1"]
    return {path.name: sha256(path.read_bytes().replace(b"\r\n", b"\n")).hexdigest()
            for path in files}


def tests():
    import test_peerlab
    suite = unittest.defaultTestLoader.loadTestsFromModule(test_peerlab)
    names = [case.id() for group in suite for case in group]
    return suite, names


def plan():
    for rep in range(3):
        for source in "AB":
            for mode in ROUTES[rep:] + ROUTES[:rep]:
                yield source, mode, rep+1
    for mode in FAULTS:
        yield "A", mode, 1


def run():
    started = datetime.now(timezone.utc).isoformat()
    hashes = sources()
    suite, names = tests()
    result = unittest.TextTestRunner(verbosity=1).run(suite)
    require(result.wasSuccessful() and result.testsRun == len(names) and not result.skipped,
            "policy tests")
    ctx = mp.get_context("spawn")
    peers, workers, rows = {}, [], []
    try:
        for role in "AB":
            peers[role], child = ctx.Pipe()
            proc = ctx.Process(target=worker, args=(child, role), daemon=True)
            proc.start()
            workers.append(proc)
            child.close()
        for spec in plan():
            rows.append(trial(peers, *spec))
            time.sleep(0.05)
    finally:
        for pipe in peers.values():
            try:
                pipe.send(None)
            except (BrokenPipeError, OSError):
                pass
            pipe.close()
        for proc in workers:
            proc.join(3)
            if proc.is_alive():
                proc.terminate()
                proc.join(3)
    require(all(p.exitcode == 0 for p in workers), "worker cleanup")
    require(sources() == hashes, "code changed during test")
    return dict(boundary="127.0.0.1 only / userspace NAT / synthetic data",
                start_utc=started, end_utc=datetime.now(timezone.utc).isoformat(),
                python=sys.version.split()[0], platform=sys.platform,
                versions={p: version(p) for p in ("aioice", "asyncssh", "cryptography")},
                source_sha256=hashes, passed_tests=names, workers_exited=True,
                limits=dict(plain_bytes=MAX_PLAIN, burst_bytes=BURST, pace_Bps=PACE,
                            ice_timeout_s=ICE_BUDGET, ack_timeout_s=ACK_WAIT),
                summary=summarize(rows), trials=rows)


def verify(path):
    report = json.loads(path.read_text(encoding="utf-8"))
    require(report["source_sha256"] == sources(), "source hashes")
    require(report["passed_tests"] == tests()[1], "test inventory")
    rows = report["trials"]
    require([(r["tx"]["role"], r["mode"], r["rep"]) for r in rows] == list(plan()), "plan")
    for r in rows:
        check(r)
    digests = [d for r in rows for d in r["rx"]["disk_sha256"]]
    require(len(digests) == len(set(digests)), "unique random files")
    require(report["workers_exited"] and report["summary"] == summarize(rows), "summary")
    print(path.name, "verified", len(rows), "trials,", len(digests), "unique files")


if __name__ == "__main__":
    args = sys.argv[1:]
    if args in (["--verify"], ["--verify-latest"]):
        verify(ROOT / "latest.json")
    elif not args:
        target = ROOT / "latest.json"
        result = run()
        require(not target.is_symlink(), "report path")
        tmp = ROOT / "latest.json.part"
        with tmp.open("x", encoding="utf-8") as f:
            json.dump(result, f, indent=2)
            f.write("\n")
        os.replace(tmp, target)
        verify(target)
    else:
        raise SystemExit("usage: run.py [--verify | --verify-latest]")

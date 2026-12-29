"""Calibrate forward uploads only. A lost response is never permission to send again."""
import asyncio
import json
import os
import tempfile
import time
from contextlib import AsyncExitStack

from direct import Session
from model import (PROBE, LABELS, Refused, Sample, Selector, check, digest, directory,
                   encode, publish)

NETWORK = (OSError, EOFError, asyncio.IncompleteReadError)
POLL = .25
PERMIT_SECONDS = 15


def permit_ms(budget):
    return int(min(PERMIT_SECONDS, budget.left()) * 1000)


def deadline(started, ms):
    # Charge the entire round trip against the lender's remaining time, without clock sync.
    check(type(ms) is int and 0 < ms <= PERMIT_SECONDS * 1000, "provider permit")
    end = started + ms / 1000
    check(time.monotonic() < end, "provider permit expired")
    return end


async def wait_file(box, name, budget, wait=60):
    end = time.monotonic() + min(wait, budget.left())
    while time.monotonic() < end:
        budget.left()
        if name in await box.inventory():
            return await box.get(name, 16384)
        await asyncio.sleep(POLL)
    raise TimeoutError("signalling timeout")


async def control(box, session, plan, name, obj):
    await box.put(plan.leaf(name), session.wrap(name, encode(obj)))


async def receive(box, session, plan, name, budget, wait=60):
    frame = await wait_file(box, plan.leaf(name), budget, wait)
    return json.loads(session.unwrap(name, frame))


async def relay_permit(box, session, plan, budget, serial, index):
    challenge = [index, plan.blocks[index].sha, os.urandom(16).hex()]
    started = time.monotonic()
    await control(box, session, plan, f"ask-{serial}", challenge)
    label = f"grant-{serial}"
    frame = await wait_file(box, plan.leaf(label), budget, PERMIT_SECONDS)
    echo, ms = json.loads(session.unwrap(label, frame))
    check(echo == challenge, "provider permit mismatch")
    return deadline(started, ms)


async def negotiate(stack, plan, box, paths, budget, client):
    session = Session(plan)
    me, them = ("sender", "home") if client else ("home", "sender")
    if not client:
        await box.put(plan.leaf(me), session.public)
    session.pair(await wait_file(box, plan.leaf(them), budget, 60 if client else 300))
    if client:
        await box.put(plan.leaf(me), session.public)

    async def gather(path):
        stack.push_async_callback(path.close)
        try:
            return await asyncio.wait_for(path.gather(client), min(6, budget.left()))
        except NETWORK:
            return None

    started = time.perf_counter()
    offers = dict(zip(paths, await asyncio.gather(*(gather(p) for p in paths.values()))))
    await control(box, session, plan, me+"-offer", offers)
    peer = await receive(box, session, plan, them+"-offer", budget)
    check(type(peer) is dict and set(peer) <= set(LABELS[1:]), "offer")

    async def connect(key):
        if not peer.get(key) or not offers[key]:
            return None
        try:
            pipe = await asyncio.wait_for(paths[key].connect(session, peer[key]), min(budget.left(), 12))
            return pipe, time.perf_counter() - started
        except NETWORK:
            return None

    results = await asyncio.gather(*(connect(k) for k in paths))
    return session, {k: item for k, item in zip(paths, results) if item}


class Sink:
    """One event loop, no await between the final authorization check and publication."""
    def __init__(self, plan, root, budget):
        self.plan = plan
        self.root = directory(root)
        self.budget = budget
        self.retired = False
        self.published = set()

    def state(self, index):
        check(type(index) is int and 0 <= index < len(self.plan.blocks), "index")
        row = self.plan.blocks[index]
        if os.path.lexists(self.root / row.name):
            row.load(self.root)
            return row.sha
        return None

    def fence(self, index):
        self.budget.left()
        self.retired = True
        return dict(index=index, digest=self.state(index), retired=True)

    def commit(self, index, data):
        self.budget.left()
        check(not self.retired, "retired")
        check(0 <= index < len(self.plan.blocks), "index")
        b = self.plan.blocks[index]
        b.verify(data)
        if self.state(index) is None:
            check(index not in self.published, "vanished")
            publish(self.root, b.name, data, self.budget.left)
            self.published.add(index)
        return b.sha

    async def serve(self, pipe):
        probes = 0
        granted = None
        try:
            while not self.retired:
                data = await asyncio.wait_for(pipe.read(), self.budget.left())
                self.budget.left()
                if self.retired:
                    return
                check(len(data) > 5, "closed")
                index = int.from_bytes(data[1:5], "big")
                if data[0:1] == b"P":
                    check(index == probes < 4 and 5 < len(data) <= PROBE+5, "probe")
                    with tempfile.TemporaryFile(dir=self.root) as f:
                        f.write(data[5:])
                        f.flush()
                        os.fsync(f.fileno())
                        f.seek(0)
                        sha = digest(f.read())
                    probes += 1
                elif data[:1] == b"A":
                    check(probes == 4 and granted is None and index < len(self.plan.blocks)
                          and data[5:] == bytes.fromhex(self.plan.blocks[index].sha), "request")
                    granted = index
                    await pipe.write(data[:5] + permit_ms(self.budget).to_bytes(4, "big"))
                    continue
                else:
                    check(data[0:1] == b"B" and index == granted, "unexpected data")
                    granted = None
                    sha = self.commit(index, data[5:])
                await pipe.write(data[:5] + bytes.fromhex(sha))
        except NETWORK:
            return


async def provide(plan, box, paths, root, budget):
    """No keys for the model. Only allow the selected ciphertext manifest."""
    check(plan.mode == "paired" and paths, "paired receiver required")
    sink = Sink(plan, root, budget)
    async with AsyncExitStack() as stack:
        session, pipes = await negotiate(stack, plan, box, paths, budget, False)
        tasks = [asyncio.create_task(sink.serve(p)) for p, _ in pipes.values()]
        try:
            fence, end = plan.leaf("fence"), plan.leaf("end")
            serial, last = 0, -1
            while True:
                budget.left()
                for task in tasks:
                    if task.done():
                        task.result()
                if not sink.retired and box.arrived(fence):
                    req = await receive(box, session, plan, "fence", budget)
                    result = sink.fence(req["index"])
                    await control(box, session, plan, "retired", result)
                ask = f"ask-{serial}"
                if serial < len(plan.blocks) and box.arrived(plan.leaf(ask)):
                    challenge = await receive(box, session, plan, ask, budget)
                    index, sha, nonce = challenge
                    check(type(index) is int and last < index < len(plan.blocks)
                          and sha == plan.blocks[index].sha and len(nonce) == 32
                          and sink.state(index) is None, "relay request")
                    await control(box, session, plan, f"grant-{serial}", [challenge, permit_ms(budget)])
                    last, serial = index, serial + 1
                if box.arrived(end):
                    done = await receive(box, session, plan, "end", budget)
                    check(type(done) is dict and set(done) == {"reconfirm", "verify"}
                          and type(done["verify"]) is bool, "end")
                    indices = done["reconfirm"]
                    check(type(indices) is list and len(indices) <= len(plan.blocks)
                          and indices == sorted(set(indices)), "reconfirm")
                    sink.retired = True
                    # Recovery of a lost finish must cover the actual earlier ciphertext.
                    for i in indices:
                        budget.left()
                        check(sink.state(i) is not None, "missing cached block")
                    items = await box.inventory()
                    check(all(items.get(b.name) == b.size for b in plan.blocks), "inventory")
                    await control(box, session, plan, "finished", "ok")
                    if done["verify"]:
                        await verify_local(box, session, plan, budget, sink)
                    return len(sink.published)
                await asyncio.sleep(POLL)
        finally:
            sink.retired = True
            for task in tasks:
                task.cancel()
            await asyncio.gather(*tasks, return_exceptions=True)


async def verify_local(box, session, plan, budget, sink):
    challenge = await receive(box, session, plan, "verify", budget)
    check(type(challenge) is str and len(challenge) == 32, "verification request")
    try:
        for index in range(len(plan.blocks)):
            budget.left()
            check(sink.state(index) is not None, "missing cached block")
    except (OSError, Refused):
        await control(box, session, plan, "verified", [challenge, False])
        raise
    await control(box, session, plan, "verified", [challenge, True])


async def verify_peer(box, session, plan, budget):
    # Session authentication covers the complete approved plan. Never reuse a saved finish.
    challenge = os.urandom(16).hex()
    await control(box, session, plan, "verify", challenge)
    wait = 60 + sum(b.size for b in plan.blocks) / (64 << 20)
    proof = await receive(box, session, plan, "verified", budget, wait)
    check(proof == [challenge, True], "provider content check failed")


async def request(pipe, op, index, data, timeout, before_body=lambda: None):
    header = op + index.to_bytes(4, "big")
    sha = bytes.fromhex(digest(data))
    async with asyncio.timeout(timeout):
        if op == b"B":
            ask = b"A" + header[1:]
            started = time.monotonic()
            await pipe.write(ask + sha)
            grant = await pipe.read(9)
            check(len(grant) == 9 and grant[:5] == ask, "direct permit")
            deadline(started, int.from_bytes(grant[5:], "big"))
            before_body()
        await pipe.write(header + data)
        ack = await pipe.read(37)
    check(ack == header + sha, "bad acknowledgement")


def probe_sizes(left, lanes):
    # Total probe payload is at most one eighth of remaining data, across all lanes.
    unit = min(PROBE, left // (8 * lanes * 8))
    if unit < 4096:
        return ()
    return tuple(min(PROBE, unit * k) for k in (1, 2, 2, 3))


async def calibrate(plan, box, pipes, budget, sizes):
    sel = Selector()
    for key, (_, seconds) in pipes.items():
        sel.tracks[key] = Sample(setup=seconds)
    for i, size in enumerate(sizes):
        # Same random bytes within each round. The relay's normal SAVED includes fsync and reread.
        payload = os.urandom(size)
        order = list(sel.tracks)
        for key in order if i % 2 == 0 else reversed(order):
            track = sel.tracks[key]
            if track.failed:
                continue
            budget.left()
            t0 = time.perf_counter()
            if key == "ssh":
                await box.put(plan.leaf("sample-"+str(i)), payload)
            else:
                try:
                    await request(pipes[key][0], b"P", i, payload, min(12, budget.left()))
                except NETWORK:
                    track.failed = True
                    continue
            elapsed = time.perf_counter()-t0
            if i:
                track.measure(elapsed, size)
            else:
                track.roundtrip = elapsed
    return sel


async def sync_one(box, block, items, confirmed=False):
    """An unknown ACK requires a full matching readback. Size alone never proves identity."""
    if block.name not in items:
        check(not confirmed, "confirmed block missing")
        return False
    check(items[block.name] == block.size, "size conflict")
    if not confirmed:
        block.verify(await box.get(block.name, block.size))
    return True


async def retire(plan, box, session, budget, index):
    # The original route cannot publish after this authenticated barrier.
    await control(box, session, plan, "fence", {"index": index})
    response = await receive(box, session, plan, "retired", budget)
    row = plan.blocks[index]
    check(response == {"index": index, "retired": True, "digest": response.get("digest")}
          and response["digest"] in (None, row.sha), "ambiguous state")
    items = await box.inventory()
    check((row.name in items) == (response["digest"] is not None), "fence race")
    if row.name in items:
        check(items[row.name] == row.size, "fence conflict")
        return True
    return False


async def transfer(plan, box, paths, source, budget, confirmed, record, report=lambda _: None,
                   *, verify=False, final_readback=0):
    plan.check_paths(paths)
    check(set(confirmed) <= {row.name for row in plan.blocks}, "scope")
    items = await box.inventory()
    pending = []
    # Recovery before any write and fresh verification after the last write are
    # separate reads. Reserve space for both before fetching or dispatching data.
    check(final_readback >= 0, "readback size")
    box.preflight(final_readback + sum(row.size for row in plan.blocks
                                      if row.name in items and row.name not in confirmed))
    for index, row in enumerate(plan.blocks):
        budget.left()
        check(row.name not in confirmed or confirmed[row.name] == row.sha, "receipt conflict")
        if await sync_one(box, row, items, row.name in confirmed):
            if row.name not in confirmed:
                record(row, "readback", 0)
        else:
            pending.append(index)
    left = sum(plan.blocks[i].size for i in pending)
    report({"remaining_blocks": len(pending), "remaining_bytes": left})
    if not pending and not paths:
        return
    async with AsyncExitStack() as stack:
        session, pipes = None, {}
        if paths:
            session, pipes = await negotiate(stack, plan, box, paths, budget, True)
            check(session is not None, "missing provider")
        serial = 0
        sizes = probe_sizes(left, 1+len(pipes)) if pipes else ()
        if pipes:
            report({"probe_bytes": sum(sizes)*(1+len(pipes)), "probe_sizes": sizes})
        sel = await calibrate(plan, box, pipes, budget, sizes) if sizes else None
        if sel:
            report({"measured_MiB_s": {k: round(t.rate()/1048576, 3)
                                        for k, t in sel.tracks.items() if t.rate()},
                    "probe_MiB_s": {k: [round(r/1048576, 3) for r in t.times]
                                    for k, t in sel.tracks.items()},
                    "setup_seconds": {k: round(t.setup, 3) for k, t in sel.tracks.items()},
                    "unavailable": [k for k in paths if k not in pipes or sel.tracks[k].failed]})
        for position, index in enumerate(pending):
            budget.left()
            row = plan.blocks[index]
            data = row.load(source)
            key = sel.choose(left, len(pending)-position) if sel else "ssh"
            if sel:
                check(budget.left() > sel.tracks[key].estimate(len(data), 1), "insufficient time")
            report({"selected": key, "index": index, "remaining_bytes": left,
                    "time_budget_s": int(budget.left())})
            started = time.perf_counter()
            if key != "ssh":
                try:
                    timeout = max(15, 4*len(data)/sel.tracks[key].rate()+5)
                    await request(pipes[key][0], b"B", index, data, min(timeout, budget.left()), budget.left)
                except NETWORK:
                    # Retire ALL direct writers, including delayed packets from this request.
                    done = await retire(plan, box, session, budget, index)
                    key = "recovered" if done else "ssh"
                    sel = None
                    report({"fenced": index, "already_committed": done})
            if key == "ssh":
                dispatch_by = None
                if session:
                    dispatch_by = await relay_permit(box, session, plan, budget, serial, index)
                    serial += 1
                budget.left()
                try:
                    await box.put(row.name, data, dispatch_by=dispatch_by)
                except NETWORK:
                    items = await box.inventory()
                    if row.name in items:
                        box.preflight(final_readback + row.size)
                    if not await sync_one(box, row, items):
                        raise Refused("uncertain upload; reconcile on resume") from None
                    key = "readback"
            seconds = time.perf_counter()-started
            record(row, key, seconds)
            left -= row.size
            if sel and key in sel.tracks:
                sel.tracks[key].measure(seconds, row.size, probe=False)
            report({"index": index, "path": key, "remaining_bytes": left,
                    "seconds": round(seconds, 3), "eta_s": round(left / sel.tracks[key].rate())
                    if sel and key in sel.tracks else None})
        if session:
            previous = [i for i, b in enumerate(plan.blocks) if b.name in confirmed]
            report({"verification": "pending", "remaining_bytes": 0})
            await control(box, session, plan, "end", {"reconfirm": previous, "verify": verify})
            # Large recoveries re-read local ciphertext. The session deadline still takes priority.
            wait = 60 + sum(plan.blocks[i].size for i in previous) / (64 << 20)
            check(await receive(box, session, plan, "finished", budget, wait) == "ok", "receipt")
        report({"verification": "checking"})
        latest = await box.inventory()
        check(all(latest.get(b.name) == b.size for b in plan.blocks), "incomplete")
        return session

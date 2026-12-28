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


async def receive(box, session, plan, name, budget):
    frame = await wait_file(box, plan.leaf(name), budget)
    return json.loads(session.unwrap(name, frame))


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
        try:
            while not self.retired:
                data = await asyncio.wait_for(pipe.read(), self.budget.left())
                self.budget.left()
                if self.retired:
                    return
                check(len(data) > 5, "closed")
                index = int.from_bytes(data[1:5], "big")
                if data[0:1] == b"P":
                    check(index == probes < 4 and len(data) == PROBE+5, "probe")
                    with tempfile.TemporaryFile(dir=self.root) as f:
                        f.write(data[5:])
                        f.flush()
                        os.fsync(f.fileno())
                        f.seek(0)
                        sha = digest(f.read())
                    probes += 1
                else:
                    check(data[0:1] == b"B" and probes == 4, "unexpected data")
                    sha = self.commit(index, data[5:])
                await pipe.write(data[:5] + bytes.fromhex(sha))
        except NETWORK:
            return


async def provide(plan, box, paths, root, budget):
    """No keys for the model. Only allow the selected ciphertext manifest."""
    sink = Sink(plan, root, budget)
    async with AsyncExitStack() as stack:
        session, pipes = await negotiate(stack, plan, box, paths, budget, False)
        tasks = [asyncio.create_task(sink.serve(p)) for p, _ in pipes.values()]
        try:
            fence, end = plan.leaf("fence"), plan.leaf("end")
            while True:
                budget.left()
                for task in tasks:
                    if task.done():
                        task.result()
                if not sink.retired and box.arrived(fence):
                    req = await receive(box, session, plan, "fence", budget)
                    result = sink.fence(req["index"])
                    await control(box, session, plan, "retired", result)
                if box.arrived(end):
                    check(await receive(box, session, plan, "end", budget) == "done")
                    sink.retired = True
                    items = await box.inventory()
                    check(all(items.get(b.name) == b.size for b in plan.blocks), "inventory")
                    await control(box, session, plan, "finished", "ok")
                    return len(sink.published)
                await asyncio.sleep(POLL)
        finally:
            sink.retired = True
            for task in tasks:
                task.cancel()
            await asyncio.gather(*tasks, return_exceptions=True)


async def request(pipe, op, index, data, timeout):
    header = op + index.to_bytes(4, "big")
    async with asyncio.timeout(timeout):
        await pipe.write(header + data)
        ack = await pipe.read(37)
    check(ack == header + bytes.fromhex(digest(data)), "bad acknowledgement")


async def calibrate(plan, box, pipes, budget):
    sel = Selector()
    for key, (_, seconds) in pipes.items():
        sel.tracks[key] = Sample(setup=seconds)
    for i in range(4):
        # Same random bytes within each round. The relay's normal SAVED includes fsync and reread.
        payload = os.urandom(PROBE)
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
            if i:
                track.measure(time.perf_counter()-t0)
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


async def transfer(plan, box, paths, source, budget, confirmed, record, report=lambda _: None):
    check(set(confirmed) <= {row.name for row in plan.blocks}, "scope")
    items = await box.inventory()
    pending = []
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
    if not pending:
        return
    async with AsyncExitStack() as stack:
        session, pipes = None, {}
        if paths:
            try:
                session, pipes = await negotiate(stack, plan, box, paths, budget, True)
            except TimeoutError:
                # No block has been sent. A late server won't see any block requests.
                report({"direct": "unavailable"})
        sel = await calibrate(plan, box, pipes, budget) if pipes else None
        if sel:
            report({"measured_MiB_s": {k: round(t.rate()/1048576, 3)
                                        for k, t in sel.tracks.items() if t.rate()},
                    "probe_MiB_s": {k: [round(r/1048576, 3) for r in t.times]
                                    for k, t in sel.tracks.items()},
                    "setup_seconds": {k: round(t.setup, 3) for k, t in sel.tracks.items()},
                    "unavailable": [k for k in paths if k not in pipes or sel.tracks[k].failed]})
        for index in pending:
            budget.left()
            row = plan.blocks[index]
            data = row.load(source)
            key = sel.choose(left) if sel else "ssh"
            if sel:
                check(budget.left() > len(data)/sel.tracks[key].rate(), "insufficient time")
            report({"selected": key, "index": index, "remaining_bytes": left,
                    "time_budget_s": int(budget.left())})
            started = time.perf_counter()
            if key != "ssh":
                try:
                    timeout = max(15, 4*len(data)/sel.tracks[key].rate()+5)
                    await request(pipes[key][0], b"B", index, data, min(timeout, budget.left()))
                except NETWORK:
                    # Retire ALL direct writers, including delayed packets from this request.
                    done = await retire(plan, box, session, budget, index)
                    key = "recovered" if done else "ssh"
                    sel = None
                    report({"fenced": index, "already_committed": done})
            if key == "ssh":
                budget.left()
                try:
                    await box.put(row.name, data)
                except NETWORK:
                    if not await sync_one(box, row, await box.inventory()):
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
            await control(box, session, plan, "end", "done")
            check(await receive(box, session, plan, "finished", budget) == "ok", "receipt")
        latest = await box.inventory()
        check(all(latest.get(b.name) == b.size for b in plan.blocks), "incomplete")

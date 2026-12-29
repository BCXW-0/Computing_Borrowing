"""Each worker owns its private key, sockets and disposable synthetic files."""
import asyncio
from contextlib import AsyncExitStack
from hashlib import sha256
import os
from pathlib import Path
import tempfile
import time

from isolation import TEMP
import asyncssh
from cryptography.hazmat.primitives.ciphers.aead import AESGCM
from ice_loop import local_ice
from protocol import (HOST, MAX_PLAIN, SLICE, Store, Refused, canonical, receipt,
                      request, require, seal, signed, verify_offer)
from ssh_file import Listener, file_channel

PACE = 512 * 1024
BURST = 8 * SLICE
ACK_WAIT = 0.4


def elapsed(t0):
    return round(1000 * (time.perf_counter() - t0), 3)


async def serve_udp(ice, store, fault, stats):
    while True:
        frame = await ice.recv()
        try:
            reply, state, offset = store.handle(frame, "udp")
        except Refused:
            await ice.send(b"\x00\x53!")
            continue
        if ((fault == "lost" and state == b"C") or
                (fault == "partial" and offset == SLICE * 3)):
            stats["dropped_acks"] = stats.get("dropped_acks", 0) + 1
            continue
        await ice.send(reply)


class Sender:
    def __init__(self, stack, grant, key, pin, port, ice):
        self.stack, self.grant, self.key, self.pin = stack, grant, key, pin
        self.port, self.ice = port, ice
        self.ssh = None
        self.ssh_ms = None

    async def open_ssh(self):
        self.grant.check()
        start = time.perf_counter()
        self.ssh = await self.stack.enter_async_context(file_channel(self.port, self.key, self.pin))
        self.ssh_ms = elapsed(start)

    async def exchange(self, frame):
        if self.ssh:
            return await self.ssh(frame)
        async with asyncio.timeout(ACK_WAIT):
            await self.ice.send(frame)
            return await self.ice.recv()

    async def sync(self, slot, blob):
        frame = request(self.grant, self.key, b"Q", slot)
        return receipt(self.grant, self.pin, frame, await self.exchange(frame), blob)[1]

    async def send(self, slot, blob):
        start = time.perf_counter()
        row = dict(slot=slot, plain_bytes=len(blob)-28, cipher_sha256=sha256(blob).hexdigest(),
                   udp_bytes=0, ssh_bytes=0, queries=0, confirmed_prefix=None)
        pos = 0
        query = True
        while True:
            self.grant.check()
            try:
                if query:
                    row["queries"] += 1
                    pos = await self.sync(slot, blob)
                    query = False
                    if self.ssh:
                        row["confirmed_prefix"] = pos
                if pos == len(blob):
                    break
                # Equal pacing budget on both paths, including the first burst.
                end = min(len(blob), pos + BURST)
                await asyncio.sleep((end - pos) / PACE)
                while pos < end:
                    data = blob[pos:end if self.ssh else min(end, pos+SLICE)]
                    frame = request(self.grant, self.key, b"P", slot, pos, data)
                    row["ssh_bytes" if self.ssh else "udp_bytes"] += len(data)
                    reply = await self.exchange(frame)
                    _, new_pos = receipt(self.grant, self.pin, frame, reply, blob)
                    require(new_pos == pos + len(data), "non-contiguous")
                    pos = new_pos
            except (TimeoutError, ConnectionError):
                if self.ssh:
                    raise
                # No further UDP writes. Always reconcile before submitting a suffix.
                await self.open_ssh()
                query = True
        row["ack_ms"] = elapsed(start)
        row["mib_s"] = round((len(blob) - 28) / 1048576 * 1000 / row["ack_ms"], 5)
        return row


def wait_stop(pipe):
    require(pipe.poll(15) and pipe.recv() == "complete", "controller timeout")


async def endpoint(pipe, role, grant, secret, mode, root):
    sender = role == grant.sender
    other = grant.receiver if sender else grant.sender
    result = dict(role=role, pid=os.getpid())
    key = asyncssh.generate_private_key("ssh-ed25519")
    pipe.send(key.export_public_key())
    pin = asyncssh.import_public_key(pipe.recv())
    aes = AESGCM(secret)
    manifest, blobs = [], []
    if sender:
        for slot in range(grant.count):
            source = root / f"random-{slot}.bin"
            source.write_bytes(os.urandom(MAX_PLAIN))
            blob, entry = seal(grant, aes, slot, source.read_bytes())
            blobs.append(blob)
            manifest.append(entry)
    async with AsyncExitStack() as stack:
        start = time.perf_counter()
        ice = await stack.enter_async_context(local_ice(mode, sender))
        server = None if sender else await stack.enter_async_context(Listener(key, pin))
        result["prepare_ms"] = elapsed(start)
        ports = ice.offer() if ice else dict(port=0)
        ssh = server.port if server else 0
        offer = dict(role=role, ip=HOST, ssh=ssh, manifest=manifest, **ports)
        pipe.send((ports["port"], ssh, signed(key, grant.context(b"offer"), canonical(offer))))
        remote_udp, remote_ssh, frame = pipe.recv()
        doc = verify_offer(grant, pin, other, frame, remote_udp, remote_ssh)
        require(bool(remote_udp) == bool(ice) and bool(remote_ssh) == sender, "ports")
        if server:
            server.store = Store(root, grant, aes, doc["manifest"], key, pin)
            result["ssh_port"] = ssh

        start = time.perf_counter()
        connected = await ice.negotiate(doc) if ice else False
        result["ice_ms"] = elapsed(start) if ice else None
        if sender:
            client = Sender(stack, grant, key, pin, remote_ssh, ice)
            if not connected:
                await client.open_ssh()
            result["blocks"] = [await client.send(i, blob) for i, blob in enumerate(blobs)]
            result["ssh_ms"] = client.ssh_ms
            result["negotiation_to_last_ack_ms"] = elapsed(start)
        else:
            task = (asyncio.create_task(serve_udp(ice, server.store, mode, result))
                    if connected else None)
            try:
                await asyncio.to_thread(wait_stop, pipe)
            finally:
                if task:
                    task.cancel()
                    try:
                        await task
                    except asyncio.CancelledError:
                        pass
            store = server.store
            result.update(ssh_requests=server.requests, commits=store.commits,
                          rechecks=store.rechecks, flush_ms=store.flush_ms,
                          disk_sha256=[sha256(store.reread(i, store.path(i))).hexdigest()
                                       for i in range(grant.count)])
            require(not store.pending and len(list(root.iterdir())) == grant.count, "leftovers")
        if ice:
            result["ice"] = ice.evidence()
    return result


def worker(pipe, role):
    with pipe:
        while True:
            item = pipe.recv()
            if item is None:
                return
            grant, secret, mode = item
            with tempfile.TemporaryDirectory(prefix=f"{role}-", dir=TEMP) as folder:
                result = asyncio.run(endpoint(pipe, role, grant, secret, mode, Path(folder)))
            result["removed"] = not Path(folder).exists()
            pipe.send(result)

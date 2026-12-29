"""Bounded file mailboxes. No remote commands. Every LAR operation verifies the original pairing."""
import asyncio
import datetime
import re
import secrets
import shutil
import subprocess
import time

from model import LIMIT, PROBE, check, digest, directory, publish, read


class Local:
    """Home endpoint reads and writes only the fixed plan's task directory."""
    def __init__(self, root, budget):
        self.root, self.budget = directory(root), budget

    async def inventory(self):
        self.budget.left()
        # A writer can rename its private staging file between enumeration and stat.
        return {f.name: f.lstat().st_size for f in directory(self.root).iterdir()
                if f.suffix in (".bin", ".sl") and f.is_file()}

    def arrived(self, name):
        self.budget.left()
        return (self.root/name).is_file()

    async def put(self, name, data):
        self.budget.left()
        publish(self.root, name, data, self.budget.left)

    async def get(self, name, cap):
        self.budget.left()
        return read(self.root/name, cap)


class Lar:
    def __init__(self, base, plan, budget):
        self.exe = directory(base)/"Lar.exe"
        self.plan, self.budget = plan, budget
        self.remote = "TEMP(Data transmission)\\" + plan.tag
        self.src = directory(base/"Outbox"/plan.tag)
        self.inbox = directory(base/"Inbox"/plan.tag)
        self.expected = {b.name: b for b in plan.blocks}
        self.outgoing = {plan.leaf(k) for k in ("sender", "sender-offer", "end", "fence", "verify",
                         "sample-0", "sample-1", "sample-2", "sample-3", "manifest")}
        self.incoming = {plan.leaf(k) for k in ("home", "home-offer", "finished", "retired", "verified")}
        for i in range(len(plan.blocks)):
            self.outgoing.add(plan.leaf(f"ask-{i}"))
            self.incoming.add(plan.leaf(f"grant-{i}"))
        self.remaining = 128 << 20
        self.seen = {}
        self.used = set()
        self.serial = asyncio.Lock()

    def command(self, *args):
        try:
            result = subprocess.run([str(self.exe), *args], stdin=subprocess.DEVNULL, capture_output=True,
                                    creationflags=subprocess.CREATE_NO_WINDOW, timeout=self.budget.left())
        except subprocess.TimeoutExpired:
            raise TimeoutError("LAR interrupted") from None
        if result.returncode:
            raise OSError("LAR unavailable")
        return result.stdout.decode("utf8").strip()

    def invoke(self, *args, dispatch_by=None):
        status = self.command("status")
        prefix = "OK ONLINE mTLS 1.3 until "
        check(status.startswith(prefix), "pair unavailable")
        expire = datetime.datetime.fromisoformat(status[len(prefix):]).timestamp()
        check(expire > time.time() and expire >= self.plan.expires, "LAR lease")
        self.budget.left()
        if dispatch_by is not None:
            check(time.monotonic() < dispatch_by, "provider permit expired")
        return self.command(*args)

    async def call(self, *args, dispatch_by=None):
        async with self.serial:
            return await asyncio.to_thread(self.invoke, *args, dispatch_by=dispatch_by)

    async def inventory(self):
        lines = (await self.call("list", self.remote)).splitlines()
        check(lines and lines[-1] == f"OK {len(lines)-1} entries", "incomplete listing")
        sizes = {}
        for line in lines[:-1]:
            kind, n, name = line.split("\t", 2)
            if (name in self.incoming or name in self.outgoing or
                    re.fullmatch(self.plan.tag+r"-w[0-9]{5}\.bin", name)):
                check(kind == "F" and name not in sizes and n.isdigit(), "ambiguous listing")
                sizes[name] = int(n)
        self.seen = sizes
        return sizes

    async def put(self, name, data, *, dispatch_by=None):
        check(name not in self.used, "duplicate attempt")
        if name in self.expected:
            self.expected[name].verify(data)
            check(self.expected[name].load(self.src) == data, "changed")
        else:
            check(name in self.outgoing and len(data) <= PROBE, "scope")
            publish(self.src, name, data, self.budget.left)
        self.used.add(name)
        result = await self.call("put", self.plan.tag+"\\"+name, self.remote+"\\"+name,
                                 dispatch_by=dispatch_by)
        check(result == f"OK {len(data)} bytes SHA256 {digest(data).upper()}", "LAR receipt")

    async def get_manifest(self):
        return await self.get(self.plan.leaf("manifest"), 192*1024)

    async def get(self, name, cap):
        check(name in self.incoming or name in self.expected or name == self.plan.leaf("manifest"), "scope")
        return await self._readback(name, cap)

    async def verify_receipt(self, block):
        # A resume plan can omit earlier receipts. Allow those task blocks for reads only.
        check(re.fullmatch(self.plan.tag+r"-w[0-9]{5}\.bin", block.name)
              and self.seen.get(block.name) == block.size, "receipt scope")
        block.verify(await self._readback(block.name, block.size))

    def preflight(self, size):
        check(size <= self.remaining, "readback budget exceeded; use paired verification or set readback-mib")
        if size:
            check(shutil.disk_usage(directory(self.inbox)).free >= size + (512 << 20), "Inbox space")

    async def _readback(self, name, cap):
        check(0 < self.seen.get(name, 0) <= cap <= LIMIT, "scope")
        if name.endswith(".bin"):
            self.preflight(self.seen[name])
            self.remaining -= self.seen[name]
        leaf = "read-" + secrets.token_hex(6) + "-" + name
        result = await self.call("get", self.remote+"\\"+name, self.plan.tag+"\\"+leaf)
        data = read(self.inbox / leaf, cap, self.seen[name])
        check(result == f"OK {len(data)} bytes SHA256 {digest(data).upper()}", "LAR readback")
        return data

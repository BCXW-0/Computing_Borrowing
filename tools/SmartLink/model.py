"""Upload-only policy. The manifest covers the exact pre-sealed bytes, never model keys."""
import hashlib
import json
import math
import os
import re
import shutil
import stat
import tempfile
import time
from contextlib import contextmanager
from dataclasses import dataclass, field
from pathlib import Path
from statistics import median

MIB = 1 << 20
LIMIT = 32 * MIB + 28
PROBE = 512 * 1024
LABELS = ("ssh", "lan", "ipv6", "ice", "tcp")


class Refused(Exception):
    """Policy, integrity or state failure. Never treat as a retryable network error."""


def check(ok, why="invalid"):
    if not ok:
        raise Refused(why)


def digest(data):
    return hashlib.sha256(data).hexdigest()


def encode(value):
    return json.dumps(value, ensure_ascii=True, separators=(",", ":"), sort_keys=True,
                      allow_nan=False).encode("ascii")


def directory(path):
    path = Path(path).absolute()
    for part in (path, *path.parents):
        s = part.lstat()
        check(stat.S_ISDIR(s.st_mode) and not getattr(s, "st_file_attributes", 0) & 1024, "folder")
    return path


def read(path, cap, exact=None):
    s = path.lstat()
    check(stat.S_ISREG(s.st_mode) and not getattr(s, "st_file_attributes", 0) & 1024
          and s.st_nlink == 1 and (s.st_size > 0 or exact == 0) and s.st_size <= cap, "file")
    with path.open("rb") as f:
        check(os.path.samestat(s, os.fstat(f.fileno())), "changed file")
        data = f.read(cap + 1)
    check(len(data) == s.st_size and (exact is None or len(data) == exact), "size")
    return data


def publish(root, name, data, before=lambda: None):
    """Exclusive, same-directory publication. Only remove our own unpublished temp."""
    directory(root)
    check(name == "ready.weights.json" or re.fullmatch(r"[A-Za-z0-9-]{1,96}\.(?:bin|sl|json)", name), "leaf")
    check(shutil.disk_usage(root).free >= len(data) + 512 * MIB, "disk")
    dest = root / name
    with tempfile.NamedTemporaryFile(dir=root, suffix=".partial", delete=False) as f:
        temp = Path(f.name)
        try:
            f.write(data)
            f.flush()
            os.fsync(f.fileno())
            f.close()
            check(read(temp, len(data)) == data, "readback")
            before()
            if os.name == "nt":
                temp.rename(dest)  # refuses replacement on Windows
            else:
                os.link(temp, dest)
        finally:
            f.close()
            temp.unlink(missing_ok=True)
    check(read(dest, len(data)) == data, "publish")


@contextmanager
def single_writer(folder, name="transfer.lock"):
    directory(folder)
    target = folder / name
    if os.path.lexists(target):
        st = target.lstat()
        check(stat.S_ISREG(st.st_mode) and st.st_nlink == 1
              and not getattr(st, "st_file_attributes", 0) & 1024, "lock")
    with target.open("a+b") as stream:
        stream.seek(0)
        if os.name == "nt":
            import msvcrt
            msvcrt.locking(stream.fileno(), msvcrt.LK_NBLCK, 1)
        else:
            import fcntl
            fcntl.flock(stream.fileno(), fcntl.LOCK_EX | fcntl.LOCK_NB)
        yield


@dataclass(frozen=True)
class Block:
    name: str
    size: int
    sha: str

    def verify(self, data):
        check(len(data) == self.size and digest(data) == self.sha, "ciphertext conflict")

    def load(self, root):
        data = read(directory(root) / self.name, self.size, self.size)
        self.verify(data)
        return data


@dataclass(frozen=True)
class Plan:
    tag: str
    run: str
    expires: int
    blocks: tuple[Block, ...]
    mode: str

    def __post_init__(self):
        check(self.mode in ("paired", "ssh"), "authorization mode")
        check(re.fullmatch("JS24M-[0-9a-f]{8}", self.tag) and re.fullmatch("[0-9a-f]{16}", self.run)
              and type(self.expires) is int and 1 <= len(self.blocks) <= 1024, "scope")
        check(len({b.name for b in self.blocks}) == len(self.blocks), "duplicates")
        for b in self.blocks:
            check(re.fullmatch(self.tag + r"-w[0-9]{5}\.bin", b.name) and type(b.size) is int
                  and 28 < b.size <= LIMIT and re.fullmatch("[0-9a-f]{64}", b.sha), "entry")

    def data(self):
        return encode(["js24-up-4", self.tag, self.run, self.expires, self.mode,
                       [[b.name, b.size, b.sha] for b in self.blocks]])

    @classmethod
    def parse(cls, raw):
        check(len(raw) <= 192 * 1024, "large manifest")
        fields = json.loads(raw)
        check(type(fields) is list and len(fields) == 6 and fields[0] == "js24-up-4",
              "manifest version; prepare a new task")
        _, tag, run, expires, mode, rows = fields
        plan = cls(tag, run, expires, tuple(Block(*r) for r in rows), mode)
        check(raw == plan.data(), "manifest")
        return plan

    def check_paths(self, paths):
        check(bool(paths) == (self.mode == "paired"), "candidates do not match approved mode")

    def leaf(self, kind):
        check(re.fullmatch("[a-z0-9-]{1,32}", kind))
        return f"sl-{self.run}-{kind}.sl"


class Budget:
    def __init__(self, plan, root, seconds=28800, reserve=0):
        self.root = directory(root)
        check(0 < seconds <= 28800 and 0 <= reserve < seconds, "lifetime")
        self.expiry = plan.expires - reserve
        self.end = time.monotonic() + min(seconds - reserve, self.expiry - time.time())
        self.left()

    def left(self):
        available = min(self.end - time.monotonic(), self.expiry - time.time())
        check(available > 0, "expired")
        check(not any((self.root / f).exists() for f in
                      ("STOP_LINK", "STOP_HYBRID", "HOLD", "ended.json")), "stopped")
        return available


@dataclass
class Sample:
    # A full probe round has identical payload sizes, direction and persistence requirements.
    times: list[float] = field(default_factory=list)
    live: list[float] = field(default_factory=list)
    setup: float = 0
    failed: bool = False
    roundtrip: float = 0.

    def measure(self, elapsed, size=PROBE, *, probe=True):
        check(math.isfinite(elapsed) and elapsed > 0 and size > 0, "timing")
        if probe:
            check(size <= PROBE)
            self.times.append(size / elapsed)
        else:
            self.live.append(size / elapsed)
            self.live = self.live[-3:]

    def rate(self):
        if self.failed or len(self.times) < 3:
            return 0
        return median(self.live) if self.live else median(self.times)

    def estimate(self, size, count):
        # Live throughput already includes challenge, transmission, flush and ACK.
        return size / self.rate() + (0 if self.live else self.roundtrip * count)


class Selector:
    """Change at boundaries only. Include a setup margin and avoid route flapping."""
    def __init__(self):
        self.tracks = {"ssh": Sample()}
        self.active = "ssh"

    def choose(self, left, count=1):
        check(left > 0 and self.tracks["ssh"].rate() > 0, "no baseline")
        if not self.tracks[self.active].rate():
            self.active = "ssh"
        old = self.tracks[self.active].estimate(left, count)
        candidates = [(t.estimate(left, count) + (t.setup if k != self.active else 0), k)
                      for k, t in self.tracks.items() if k in LABELS and t.rate()]
        cost, best = min(candidates)
        if cost <= old * .8 and old - cost >= 1:
            self.active = best
        return self.active

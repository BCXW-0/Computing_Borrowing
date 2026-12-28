"""One direction, one writer, a signed allowlist of immutable synthetic blocks."""
from dataclasses import asdict, dataclass
from hashlib import sha256
import json
import os
from pathlib import Path
import struct
import tempfile
import time

from cryptography.exceptions import InvalidTag
from cryptography.hazmat.primitives.ciphers.aead import AESGCM


MAX_PLAIN = 32 * 1024
MAX_FRAME = MAX_PLAIN + 512
SLICE = 960
HEADER = struct.Struct("!cBI12s")  # operation, slot, byte offset, request nonce
ACK = struct.Struct("!cI32s")       # state, durable/partial length, prefix digest
HOST = "127.0.0.1"


class Refused(Exception):
    """A policy/integrity failure is terminal on every route."""


def require(ok, reason):
    if not ok:
        raise Refused(reason)


def canonical(obj):
    return json.dumps(obj, sort_keys=True, separators=(",", ":")).encode("ascii")


@dataclass(frozen=True)
class Grant:
    session: str
    sender: str
    receiver: str
    expires_ns: int
    count: int

    def check(self):
        require((self.sender, self.receiver) in (("A", "B"), ("B", "A")), "direction")
        require(1 <= self.count <= 4, "quota")
        require(time.time_ns() < self.expires_ns, "expired")

    def context(self, purpose):
        self.check()
        return b"PeerLab/1/" + purpose + b"\0" + canonical(asdict(self)) + b"\0"


def signed(key, context, body):
    sig = key.sign(context + body, b"ssh-ed25519")
    return len(sig).to_bytes(2) + sig + body


def checked(pin, context, frame):
    require(2 < len(frame) <= MAX_FRAME, "frame")
    n = int.from_bytes(frame[:2])
    require(n == 83 and len(frame) > n + 2, "Ed25519 signature length")
    body = frame[n+2:]
    try:
        valid = pin.verify(context + body, frame[2:n+2])
    except ValueError:
        valid = False
    require(valid, "identity or signature")
    return body


def verify_offer(grant, pin, peer, frame, expected_port, expected_ssh):
    doc = json.loads(checked(pin, grant.context(b"offer"), frame))
    require(doc["role"] == peer and peer in (grant.sender, grant.receiver), "peer")
    require(doc["ip"] == HOST and doc["port"] == expected_port
            and doc["ssh"] == expected_ssh, "candidate")
    entries = doc["manifest"]
    require(len(entries) == (grant.count if peer == grant.sender else 0), "manifest")
    for size, digest, plain in entries:
        require(type(size) is int and 28 < size <= MAX_PLAIN + 28, "size")
        require(all(len(s) == 64 and len(bytes.fromhex(s)) == 32
                    for s in (digest, plain)), "digest")
    return doc


def seal(grant, aes, slot, plain):
    require(0 <= slot < grant.count and 0 < len(plain) <= MAX_PLAIN, "scope")
    nonce = os.urandom(12)
    blob = nonce + aes.encrypt(nonce, plain, grant.context(b"file") + bytes([slot]))
    return blob, (len(blob), sha256(blob).hexdigest(), sha256(plain).hexdigest())


def request(grant, key, op, slot, offset=0, data=b""):
    body = HEADER.pack(op, slot, offset, os.urandom(12)) + data
    return signed(key, grant.context(b"request"), body)


def receipt(grant, pin, req, frame, blob):
    ctx = grant.context(b"receipt") + sha256(req).digest()
    raw = checked(pin, ctx, frame)
    require(len(raw) == ACK.size, "receipt size")
    state, offset, digest = ACK.unpack(raw)
    require(state in (b"C", b"P"), "receiver refused")
    require(offset <= len(blob) and (state == b"C") == (offset == len(blob)), "offset")
    require(sha256(blob[:offset]).digest() == digest, "receipt digest")
    return state, offset


class Store:
    """Single event loop. Final paths are derived only from validated integer slots."""

    def __init__(self, root: Path, grant: Grant, aes: AESGCM, manifest, key, pin):
        self.root, self.grant, self.aes = root, grant, aes
        self.manifest, self.key, self.pin = manifest, key, pin
        self.pending = {}
        self.ssh_only = False
        self.ssh_synced = set()
        self.commits = 0
        self.rechecks = 0
        self.flush_ms = []

    def path(self, slot):
        require(0 <= slot < self.grant.count, "slot")
        return self.root / f"part-{slot:03d}.bin"

    def validate(self, slot, blob):
        size, digest, plain_digest = self.manifest[slot]
        require(len(blob) == size and sha256(blob).hexdigest() == digest, "cipher hash")
        try:
            plain = self.aes.decrypt(blob[:12], blob[12:],
                                     self.grant.context(b"file") + bytes([slot]))
        except InvalidTag:
            raise Refused("AEAD") from None
        require(sha256(plain).hexdigest() == plain_digest, "plain hash")

    def reread(self, slot, path):
        require(not path.is_symlink() and path.is_file(), "conflict")
        with path.open("rb") as stream:
            blob = stream.read(MAX_PLAIN + 29)
        self.validate(slot, blob)
        return blob

    def publish(self, slot, blob):
        self.validate(slot, blob)
        t0 = time.perf_counter()
        target = self.path(slot)
        f = tempfile.NamedTemporaryFile(dir=self.root, suffix=".part", delete=False)
        tmp = Path(f.name)
        try:
            with f:
                f.write(blob)
                f.flush()
                os.fsync(f.fileno())
            self.reread(slot, tmp)
            self.grant.check()
            # Same-directory hard link gives create-if-absent even against a race.
            try:
                os.link(tmp, target)
            except FileExistsError:
                raise Refused("conflict") from None
            self.commits += 1
            result = self.reread(slot, target)
            self.flush_ms.append(round(1000 * (time.perf_counter() - t0), 3))
            return result
        finally:
            tmp.unlink(missing_ok=True)

    def handle(self, frame, route):
        raw = checked(self.pin, self.grant.context(b"request"), frame)
        require(len(raw) >= HEADER.size, "header")
        op, slot, offset, _ = HEADER.unpack_from(raw)
        data = raw[HEADER.size:]
        target = self.path(slot)
        size = self.manifest[slot][0]
        require((op == b"Q" and offset == 0 and not data) or
                (op == b"P" and data and offset + len(data) <= size), "operation")
        # After a verified SSH query the old UDP writer cannot race the suffix.
        if route == "ssh":
            require(op == b"Q" or slot in self.ssh_synced, "query first")
            self.ssh_only = True
        else:
            require(route == "udp" and not self.ssh_only, "retired route")
        if target.exists() or target.is_symlink():
            current = self.reread(slot, target)
            require(op == b"Q" or current[offset:offset+len(data)] == data, "conflict")
            self.rechecks += 1
        else:
            current = self.pending.get(slot, b"")
            if op == b"P":
                if offset == len(current):
                    current += data
                else:
                    require(current[offset:offset+len(data)] == data, "conflict")
                if len(current) == size:
                    current = self.publish(slot, current)
                    self.pending.pop(slot, None)
                else:
                    self.pending[slot] = current
        state = b"C" if len(current) == size else b"P"
        if route == "ssh" and op == b"Q":
            self.ssh_synced.add(slot)
        ack = ACK.pack(state, len(current), sha256(current).digest())
        ctx = self.grant.context(b"receipt") + sha256(frame).digest()
        return signed(self.key, ctx, ack), state, len(current)

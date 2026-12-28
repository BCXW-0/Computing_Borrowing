"""Negative tests run only against disposable files and our own loopback sockets."""
from pathlib import Path
import sys
sys.path.insert(0, str(Path(__file__).resolve().parent))

from isolation import TEMP, guard
import asyncio
from contextlib import AsyncExitStack
from dataclasses import replace
from hashlib import sha256
import os
import secrets
import tempfile
import time
import unittest
from unittest.mock import patch

import asyncssh
from cryptography.hazmat.primitives.ciphers.aead import AESGCM

from endpoint import Sender, serve_udp
from ice_loop import local_ice
from protocol import (HOST, Grant, Refused, Store, canonical, receipt, request,
                      seal, signed, verify_offer)
from ssh_file import Listener, file_channel


def identity():
    return asyncssh.generate_private_key("ssh-ed25519")


class Fixture:
    def setUp(self):
        folder = tempfile.TemporaryDirectory(dir=TEMP)
        self.addCleanup(folder.cleanup)
        self.root = Path(folder.name)
        self.grant = Grant(secrets.token_hex(16), "A", "B", time.time_ns()+10**10, 1)
        self.a, self.b = identity(), identity()
        self.ap, self.bp = self.a.convert_to_public(), self.b.convert_to_public()
        aes = AESGCM.generate_key(bit_length=256)
        self.blob, self.entry = seal(self.grant, AESGCM(aes), 0, os.urandom(4096))
        self.store = Store(self.root, self.grant, AESGCM(aes), [self.entry], self.b, self.ap)
        self.path = self.store.path(0)

    def put(self, data=None, offset=0):
        return request(self.grant, self.a, b"P", 0, offset,
                       self.blob if data is None else data)

    def query(self):
        return request(self.grant, self.a, b"Q", 0)


class Policy(Fixture, unittest.TestCase):
    def test_guard_pure_function(self):
        # Calls the guard only. No sockets or name lookups are made here.
        guard("socket.bind", (None, (HOST, 0)))
        for event, addr in (("bind", ("0.0.0.0", 0)), ("bind", (HOST, 1)),
                            ("connect", ("::", 0)), ("sendto", ("0.0.0.0", 0))):
            with self.assertRaises(PermissionError):
                guard("socket." + event, (None, addr))

    def test_wrong_offer_pin_or_candidate(self):
        doc = dict(role="A", manifest=[self.entry], ip=HOST, port=65432, ssh=0)
        offer = signed(self.a, self.grant.context(b"offer"), canonical(doc))
        verify_offer(self.grant, self.ap, "A", offer, 65432, 0)
        for pin, port in ((self.bp, 65432), (self.ap, 65431)):
            with self.assertRaises(Refused):
                verify_offer(self.grant, pin, "A", offer, port, 0)
        doc["ip"] = "0.0.0.0"
        other = signed(self.a, self.grant.context(b"offer"), canonical(doc))
        with self.assertRaises(Refused):
            verify_offer(self.grant, self.ap, "A", other, 65432, 0)

    def test_reject_cross_session_direction_and_identity(self):
        for grant, key in ((replace(self.grant, session="other"), self.a),
                           (replace(self.grant, sender="B", receiver="A"), self.a),
                           (self.grant, self.b)):
            with self.assertRaises(Refused):
                self.store.handle(request(grant, key, b"P", 0, 0, self.blob), "udp")
        self.assertFalse(self.path.exists())

    def test_no_path_no_wrong_slot_no_gap_no_oversize(self):
        frames = [request(self.grant, self.a, b"P", 1, 0, self.blob),
                  request(self.grant, self.a, b"/", 0, 0, b"../other"),
                  self.put(self.blob[9:], 9), self.put(self.blob+b"!")]
        for frame in frames:
            with self.assertRaises(Refused):
                self.store.handle(frame, "udp")
        self.assertEqual(list(self.root.iterdir()), [])

    def test_wrong_ciphertext_hash(self):
        changed = self.blob[:-1] + bytes([self.blob[-1] ^ 1])
        with self.assertRaisesRegex(Refused, "cipher hash"):
            self.store.handle(self.put(changed), "udp")
        self.assertFalse(self.path.exists())

    def test_valid_digest_bad_tag(self):
        changed = self.blob[:-1] + bytes([self.blob[-1] ^ 1])
        self.store.manifest[0] = (len(changed), sha256(changed).hexdigest(), self.entry[2])
        with self.assertRaisesRegex(Refused, "AEAD"):
            self.store.handle(self.put(changed), "udp")
        self.assertFalse(self.path.exists())

    def test_wrong_cleartext_hash(self):
        self.store.manifest[0] = (*self.entry[:2], "0"*64)
        with self.assertRaisesRegex(Refused, "plain hash"):
            self.store.handle(self.put(), "udp")
        self.assertFalse(self.path.exists())

    def test_receipt_is_bound_to_request_and_receiver(self):
        q = self.query()
        reply, _, _ = self.store.handle(q, "udp")
        for key, req in ((self.ap, q), (self.bp, self.query())):
            with self.assertRaises(Refused):
                receipt(self.grant, key, req, reply, self.blob)

    def test_idempotent_duplicate_and_corrupt_existing(self):
        req = self.put()
        self.store.handle(req, "udp")
        first = self.path.stat()
        self.store.handle(req, "udp")
        self.assertEqual(self.store.commits, 1)
        self.assertEqual(first.st_ino, self.path.stat().st_ino)
        self.assertEqual(first.st_mtime_ns, self.path.stat().st_mtime_ns)
        other = os.urandom(len(self.blob))
        self.path.write_bytes(other)  # simulate local disk corruption
        for frame in (self.query(), req):
            with self.assertRaises(Refused):
                self.store.handle(frame, "udp")
        self.assertEqual(self.path.read_bytes(), other)

    def test_atomic_create_conflict(self):
        link = os.link

        def race(tmp, dest):
            dest.write_bytes(b"existing")
            link(tmp, dest)

        with patch("protocol.os.link", race), self.assertRaisesRegex(Refused, "conflict"):
            self.store.handle(self.put(), "udp")
        self.assertEqual(self.path.read_bytes(), b"existing")
        self.assertEqual(list(self.root.iterdir()), [self.path])
        self.assertEqual(self.store.commits, 0)

    def test_expiry_just_before_publish(self):
        read = self.store.reread

        def expire(slot, path):
            result = read(slot, path)
            self.store.grant = replace(self.grant, expires_ns=0)
            return result

        with patch.object(self.store, "reread", expire), self.assertRaisesRegex(Refused, "expired"):
            self.store.handle(self.put(), "udp")
        self.assertEqual(list(self.root.iterdir()), [])

    def test_query_before_resume_and_retire_udp(self):
        self.store.handle(self.put(self.blob[:20]), "udp")
        suffix = self.put(self.blob[20:], 20)
        with self.assertRaisesRegex(Refused, "query first"):
            self.store.handle(suffix, "ssh")
        self.store.handle(self.query(), "ssh")
        with self.assertRaisesRegex(Refused, "retired"):
            self.store.handle(suffix, "udp")
        self.store.handle(suffix, "ssh")
        self.assertEqual(self.path.read_bytes(), self.blob)


class Live(Fixture, unittest.IsolatedAsyncioTestCase):
    async def asyncSetUp(self):
        self.stack = await self.enterAsyncContext(AsyncExitStack())
        self.server = await self.stack.enter_async_context(Listener(self.b, self.ap))
        self.server.store = self.store

    async def test_reject_wrong_ssh_host(self):
        with self.assertRaises(asyncssh.HostKeyNotVerifiable):
            async with file_channel(self.server.port, self.a, self.ap):
                self.fail("wrong host accepted")

    async def test_reject_wrong_ssh_client(self):
        with self.assertRaises(asyncssh.PermissionDenied):
            async with file_channel(self.server.port, identity(), self.bp):
                self.fail("wrong client accepted")

    async def test_bad_app_signature_on_real_ssh(self):
        async with file_channel(self.server.port, self.a, self.bp) as exchange:
            bad = request(self.grant, self.b, b"Q", 0)
            self.assertEqual(await exchange(bad), b"!")
        self.assertFalse(self.path.exists())
        self.assertFalse(self.store.ssh_only)

    async def test_ssh_expiry_even_on_open_channel(self):
        async with file_channel(self.server.port, self.a, self.bp) as exchange:
            short = replace(self.grant, expires_ns=time.time_ns()+200_000_000)
            self.store.grant = short
            blob, entry = seal(short, self.store.aes, 0, os.urandom(100))
            self.store.manifest = [entry]
            req = request(short, self.a, b"P", 0, 0, blob)
            q = request(short, self.a, b"Q", 0)
            receipt(short, self.bp, q, await exchange(q), blob)
            await asyncio.sleep(0.23)
            self.assertEqual(await exchange(req), b"!")
        self.assertFalse(self.path.exists())

    async def test_ssh_duplicate_checks_disk(self):
        async with file_channel(self.server.port, self.a, self.bp) as exchange:
            await exchange(self.query())
            req = self.put()
            for _ in range(2):
                r = await exchange(req)
                self.assertEqual(receipt(self.grant, self.bp, req, r, self.blob)[0], b"C")
        self.assertEqual(self.store.commits, 1)
        self.assertEqual(self.store.rechecks, 1)

    async def test_udp_integrity_failure_must_not_downgrade(self):
        tx = await self.stack.enter_async_context(local_ice("host", True))
        rx = await self.stack.enter_async_context(local_ice("host", False))
        ok = await asyncio.gather(tx.negotiate(rx.offer()), rx.negotiate(tx.offer()))
        self.assertEqual(ok, [True, True])
        service = asyncio.create_task(serve_udp(rx, self.store, None, {}))
        try:
            client = Sender(self.stack, self.grant, self.a, self.bp, self.server.port, tx)
            changed = self.blob[:-1] + bytes([self.blob[-1] ^ 1])
            with self.assertRaises(Refused):
                await client.send(0, changed)
            self.assertIsNone(client.ssh)
            self.assertFalse(self.path.exists())
            self.assertEqual(self.server.requests, 0)
        finally:
            service.cancel()
            await asyncio.gather(service, return_exceptions=True)


if __name__ == "__main__":
    unittest.main(verbosity=2)

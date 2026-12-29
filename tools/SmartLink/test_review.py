"""Failure injection for the public SmartLink entry points; loaded by test_link.py."""
import asyncio
from contextlib import redirect_stdout, redirect_stderr
import io
import json
import os
from pathlib import Path
import sys
import time
from types import SimpleNamespace
from unittest.mock import patch

from cryptography.hazmat.primitives.ciphers.aead import AESGCM
import link
import router
from model import Refused, MIB, PROBE, publish
from receipts import audit, history
from stage import stage


def standalone(test):
    test.mode = "ssh"
    return test


class ReviewCases:
    def publication_faults(self):
        paired = self.mode == "paired"
        for i, name in enumerate(("model-proof.bin", "task-mode.json", "out.jsonl", "sessions.jsonl",
                                  "both-bindings", "valid-receipt-edit")):
            with self.subTest(mode=self.mode, name=name):
                if i:
                    self.setUp()
                path = self.state/name
                original = self.lar._readback
                hits = []

                async def damage(leaf, cap):
                    data = await original(leaf, cap)
                    if leaf == (self.plan.leaf("verified") if paired else self.plan.blocks[-1].name):
                        hits.append(leaf)
                        if name == "both-bindings":
                            proof = os.urandom(28)
                            (self.state/"model-proof.bin").write_bytes(proof)
                            mode = self.state/"task-mode.json"
                            policy = json.loads(mode.read_bytes())
                            policy[-1] = link.digest(proof)
                            mode.write_bytes(link.encode(policy))
                        elif name == "valid-receipt-edit":
                            log = self.state/"out.jsonl"
                            rows = [json.loads(line) for line in log.read_bytes().splitlines()]
                            rows[-1]["seconds"] += 1
                            log.write_bytes(b"".join(link.encode(r)+b"\n" for r in rows))
                        else:
                            raw = path.read_bytes()
                            path.write_bytes(raw[:-16] if name.endswith(".jsonl") else bytes(len(raw)))
                    return data

                with patch.object(self.lar, "_readback", damage), self.assertRaises(Refused):
                    asyncio.run(self.together(ready=True) if paired else self.entry(ready=True))
                self.assertEqual(len(hits), 1)
                self.assertFalse((self.state/"ready.weights.json").exists())
                self.assertEqual(len(self.lar.writes), 2)
                self.assertEqual(len(list(self.lar.inbox.glob("*.bin"))), 0 if paired else 2)

    @standalone
    def test_ssh_publication_faults(self):
        self.publication_faults()

    def test_paired_publication_faults(self):
        self.publication_faults()

    @standalone
    def test_recovery_checks_again_at_ready_rename(self):
        import model
        asyncio.run(self.entry())
        (self.state/"out.jsonl").unlink()
        original = model.read
        def change(path, *args):
            data = original(path, *args)
            if path.parent == self.state and path.suffix == ".partial":
                (self.state/"model-proof.bin").write_bytes(bytes(28))
            return data
        with patch.object(model, "read", change), self.assertRaisesRegex(Refused, "task mode"):
            asyncio.run(self.entry(ready=True))
        self.assertFalse((self.state/"ready.weights.json").exists())
        self.assertFalse(list(self.state.glob("*.partial")))
        self.assertEqual(len(self.lar.writes), 2)

    @standalone
    def test_lost_ack_preserves_final_budget(self):
        self.lar.lost = True
        with self.assertRaisesRegex(Refused, "readback budget"):
            asyncio.run(self.entry(ready=True, cap=3))
        self.assertEqual(self.lar.writes, [self.plan.blocks[0].name])
        self.assertFalse(list(self.lar.inbox.glob("*.bin")))
        self.assertFalse(audit(self.state)["ready_record"])
        self.lar.lost = False
        asyncio.run(self.entry(ready=True, cap=5))
        self.assertEqual(self.lar.writes, [b.name for b in self.plan.blocks])
        self.assertTrue(audit(self.state)["ready_record"])

    def test_published_journals_are_closed(self):
        spare = self.restage()
        asyncio.run(self.together(ready=True))
        def snapshot():
            return {p.name: p.read_bytes() for p in self.state.iterdir()
                    if p.name not in ("routes.jsonl", "transfer.lock")}
        baseline = snapshot()
        with self.assertRaisesRegex(Refused, "published"):
            self.restage()
        for op in ("offer", "send"):
            with self.assertRaisesRegex(Refused, "published"):
                asyncio.run(self.entry(True, True, spare, op))
        asyncio.run(self.entry(True, True, force=True))
        self.assertEqual(snapshot(), baseline)
        self.assertTrue(audit(self.state)["ready_record"])
        self.assertEqual(len(self.lar.writes), 2)

    @standalone
    def test_missing_ledger_no_upload_one_read_per_block(self):
        asyncio.run(self.entry())
        (self.state/"out.jsonl").unlink()
        asyncio.run(self.entry(ready=True, cap=3))
        self.assertEqual(len(list(self.lar.inbox.glob("*.bin"))), 2)
        self.assertEqual(len(self.lar.writes), 2)
        self.assertEqual(audit(self.state)["routes"]["readback"]["blocks"], 2)
        self.assertTrue(audit(self.state)["ready_record"])

    @standalone
    def test_mixed_recovery_preflights_both_passes(self):
        first, last = self.plan.blocks
        publish(self.root, first.name, first.load(self.src))
        with self.assertRaisesRegex(Refused, "readback budget"):
            asyncio.run(self.entry(ready=True, cap=3))
        self.assertFalse(self.lar.writes)
        self.assertFalse(list(self.lar.inbox.glob("*.bin")))
        self.assertEqual(audit(self.state)["confirmed"], 0)
        original = self.lar.put
        async def change_after_recovery(*args, **kwargs):
            await original(*args, **kwargs)
            (self.root/first.name).write_bytes(bytes(first.size))
        with patch.object(self.lar, "put", change_after_recovery), self.assertRaisesRegex(Refused, "conflict"):
            asyncio.run(self.entry(ready=True, cap=5))
        self.assertEqual(self.lar.writes, [last.name])
        self.assertFalse(audit(self.state)["ready_record"])

    def restage(self, box=None):
        return stage(self.state, self.src, self.weights, box or self.box, self.plan.expires,
                     mode=self.mode, recheck=self.mode == "paired")

    def partial(self):
        b = self.plan.blocks[0]
        publish(self.root, b.name, b.load(self.src))
        self.log(b, "ssh", 1.)
        return b

    @standalone
    def test_key_continuity_after_lost_local_ciphertext(self):
        first = self.partial()
        missing = self.plan.blocks[1]
        (self.src/missing.name).unlink()
        with self.assertRaisesRegex(Refused, "credential"):
            self.restage(AESGCM(os.urandom(32)))
        self.assertFalse((self.src/missing.name).exists())
        self.assertFalse(self.lar.writes)
        self.assertFalse((self.state/"ready.weights.json").exists())
        fresh = self.restage()
        self.assertEqual([b.name for b in fresh.blocks], [missing.name])
        lar = type(self.lar)(self.top, fresh, self.office)
        lar.root, lar.writes, lar.cost, lar.lost = self.root, [], 0, False
        self.lar = lar
        asyncio.run(self.entry(ready=True, plan=fresh))
        self.assertEqual(lar.writes, [missing.name])
        for b, raw in zip((first, fresh.blocks[0]), self.data):
            sealed = b.load(self.root)
            self.assertEqual(self.box.decrypt(sealed[:12], sealed[12:], b.name.encode()), raw)
        self.assertTrue(audit(self.state)["ready_record"])

    def test_key_binding_conflict_and_recheck(self):
        asyncio.run(self.together())
        with self.assertRaisesRegex(Refused, "credential"):
            self.restage(AESGCM(os.urandom(32)))
        proof = self.state/"model-proof.bin"
        proof.write_bytes(os.urandom(28))
        with self.assertRaises(Refused):
            self.restage()
        proof.unlink()
        with self.assertRaisesRegex(Refused, "missing key"):
            asyncio.run(self.entry(paired=True, ready=True))
        self.assertFalse((self.state/"ready.weights.json").exists())

    @standalone
    def test_stop_before_open_and_mid_digest(self):
        path = self.weights[0][0]
        original = Path.open
        calls = []
        def observe(p, *args, **kwargs):
            if p == path:
                calls.append(p)
            return original(p, *args, **kwargs)
        for name in ("STOP_LINK", "HOLD", "STOP_HYBRID", "ended.json"):
            marker = self.state/name
            marker.touch()
            with patch.object(Path, "open", observe), self.assertRaisesRegex(Refused, "stopped"):
                self.restage()
            marker.unlink()
        self.assertFalse(calls)
        class Reader(io.BytesIO):
            def read(reader, n):
                calls.append(n)
                (self.state/"HOLD").touch()
                return super().read(n)
        data = path.read_bytes()
        def stream(p, *args, **kwargs):
            return Reader(data) if p == path else original(p, *args, **kwargs)
        with patch.object(Path, "open", stream), self.assertRaisesRegex(Refused, "stopped"):
            self.restage()
        self.assertEqual(calls, [MIB])

    def test_hold_after_seal(self):
        path = self.src/self.plan.blocks[0].name
        path.unlink()
        class StopBox:
            decrypt = self.box.decrypt
            def encrypt(_, *args):
                value = self.box.encrypt(*args)
                (self.state/"HOLD").touch()
                return value
        with self.assertRaisesRegex(Refused, "stopped"):
            self.restage(StopBox())
        self.assertFalse(path.exists())
        self.assertFalse(list(self.src.glob("*.partial")))

    def recover(self):
        with redirect_stdout(io.StringIO()):
            asyncio.run(link.run(SimpleNamespace(action="recover", state=self.state)))

    @standalone
    def test_missing_newline_on_both_journals(self):
        self.partial()
        for stem in ("sessions", "out"):
            path = self.state/(stem+".jsonl")
            path.write_bytes(path.read_bytes()[:-1])
        self.assertEqual(audit(self.state)["confirmed"], 1)
        asyncio.run(self.entry())
        self.recover()
        self.assertEqual(audit(self.state)["confirmed"], 2)
        self.assertEqual(len(self.lar.writes), 1)
        for stem in ("sessions", "out"):
            self.assertTrue((self.state/(stem+".jsonl")).read_bytes().endswith(b"\n"))

    def torn(self, stem):
        self.partial()
        path = self.state/(stem+".jsonl")
        raw = path.read_bytes()[:-17]
        path.write_bytes(raw)
        with self.assertRaises(Refused):
            asyncio.run(self.entry())
        self.assertFalse(self.lar.writes)
        self.recover()
        self.recover()
        self.assertIn(raw, [p.read_bytes() for p in self.state.glob("recovery-*.bin")])
        self.assertEqual(audit(self.state)["confirmed"], 0)
        asyncio.run(self.entry(ready=True))
        self.assertEqual(self.lar.writes, [self.plan.blocks[1].name])
        self.assertEqual(audit(self.state)["routes"]["readback"]["blocks"], 1)

    @standalone
    def test_torn_block(self):
        self.torn("out")

    @standalone
    def test_torn_start(self):
        self.torn("sessions")

    def test_torn_finish_needs_new_pair(self):
        asyncio.run(self.together())
        path = self.state/"sessions.jsonl"
        path.write_bytes(path.read_bytes()[:-17])
        self.recover()
        with self.assertRaisesRegex(Refused, "missing authenticated finished"):
            asyncio.run(self.entry(paired=True, ready=True))
        self.assertFalse(audit(self.state)["ready_record"])
        asyncio.run(self.together(self.restage(), ready=True))
        self.assertTrue(audit(self.state)["ready_record"])
        self.assertEqual(len(self.lar.writes), 2)

    @standalone
    def test_middle_corruption_never_repaired(self):
        asyncio.run(self.entry())
        path = self.state/"out.jsonl"
        raw = b'{"broken":\n'+path.read_bytes()[:-17]
        path.write_bytes(raw)
        with self.assertRaises(Refused):
            self.recover()
        self.assertEqual(path.read_bytes(), raw)

    def test_receive_parse_privacy(self):
        for args in (["--minutes", "PRIVATE-ID"], ["--reserve", "PRIVATE-IP"],
                     ["PRIVATE-PATH"], ["--ice","PRIVATE-IP"]):
            out, err = io.StringIO(), io.StringIO()
            with redirect_stdout(out), redirect_stderr(err), patch.object(sys,"argv",
                    ["link.py","receive","--manifest","PRIVATE-PATH","--approve","PRIVATE-ID",*args]):
                self.assertEqual(link.main(), 2)
            self.assertNotIn("PRIVATE", out.getvalue()+err.getvalue())
        with redirect_stdout(io.StringIO()) as help_text, patch.object(sys, "argv",
                ["link.py","receive","--help"]), self.assertRaises(SystemExit) as ex:
            link.main()
        self.assertEqual(ex.exception.code, 0)
        self.assertIn("--minutes", help_text.getvalue())

    @standalone
    def test_readback_budget_and_idempotent_finalize(self):
        asyncio.run(self.entry())
        with patch("mailbox_link.shutil.disk_usage", return_value=SimpleNamespace(free=0)):
            with self.assertRaisesRegex(Refused, "Inbox space"):
                asyncio.run(self.entry(ready=True))
        with self.assertRaisesRegex(Refused, "readback budget"):
            asyncio.run(self.entry(ready=True, cap=0))
        self.assertFalse(list(self.lar.inbox.glob("*.bin")))
        asyncio.run(self.entry(ready=True))
        for _ in range(2):
            asyncio.run(self.entry(ready=True))
        self.assertEqual(len(list(self.lar.inbox.glob("*.bin"))), 2)
        self.assertIn("目录已核对", self.panel())
        asyncio.run(self.entry(ready=True, force=True))
        self.assertEqual(len(list(self.lar.inbox.glob("*.bin"))), 4)

    def test_repeated_paired_ready_without_download(self):
        asyncio.run(self.together(ready=True))
        for _ in range(2):
            asyncio.run(self.entry(paired=True, ready=True))
        self.assertFalse(list(self.lar.inbox.glob("*.bin")))

    def test_probe_budget(self):
        for left in (4096, 128*1024, MIB, 32*MIB, 2**34):
            for lanes in range(2, 6):
                sizes = router.probe_sizes(left, lanes)
                self.assertLessEqual(sum(sizes)*lanes, left//8)
                self.assertTrue(all(4096 <= n <= PROBE for n in sizes))
                self.assertEqual(list(sizes), sorted(sizes))
        self.assertFalse(router.probe_sizes(128*1024, 2))

    def test_paired_three_blocks_credential_recovery(self):
        # Build a separate task, lose both unconfirmed local blocks, keep the first ACK.
        self.data.append(os.urandom(65536))
        self.state = self.top/"second-state"
        self.state.mkdir()
        self.build()
        first = self.plan.blocks[0]
        self.sessions.record(self.plan, "paired")
        publish(self.root, first.name, first.load(self.src))
        self.log(first, "ssh", 1.)
        for b in self.plan.blocks[1:]:
            (self.src/b.name).unlink()
        with self.assertRaisesRegex(Refused, "credential"):
            self.restage(AESGCM(os.urandom(32)))
        self.assertFalse(self.lar.writes)
        self.assertFalse((self.state/"ready.weights.json").exists())
        self.assertFalse(any((self.src/b.name).exists() for b in self.plan.blocks[1:]))
        fresh = self.restage()
        asyncio.run(self.together(fresh, ready=True))
        self.assertEqual(self.lar.writes, [b.name for b in self.plan.blocks[1:]])
        for b in fresh.blocks:
            data = b.load(self.root)
            i = int(b.name[-8:-4])
            self.assertEqual(self.box.decrypt(data[:12], data[12:], b.name.encode()), self.data[i])
        self.assertTrue(audit(self.state)["ready_record"])

    def test_tiny_tail_no_probes_still_permitted(self):
        self.sessions.record(self.plan, "paired")
        first = self.plan.blocks[0]
        publish(self.root, first.name, first.load(self.src))
        self.log(first, "ssh", 1.)
        fresh = self.restage()
        async def test():
            self.lar = type(self.lar)(self.top, fresh, self.office)
            self.lar.root, self.lar.writes, self.lar.cost, self.lar.lost = self.root, [], 0, False
            def paths():
                from direct import Path as Lane
                return {"tcp": Lane("tcp","127.0.0.1","127.0.0.1",loop=True)}
            with patch.object(link, "Lar", return_value=self.lar), patch.object(link, "endpoints",
                    side_effect=lambda args: paths()), patch.object(router, "POLL", .02), redirect_stdout(io.StringIO()):
                args = SimpleNamespace(action="send", manifest=self.state/fresh.leaf("manifest"),
                    approve=link.digest(fresh.data()), minutes=5, reserve=0, state=self.state,
                    channel=self.top, finalize=True)
                await asyncio.wait_for(asyncio.gather(link.run(args),
                    router.provide(fresh,self.local,paths(),self.root,self.home)),10)
        asyncio.run(test())
        self.assertFalse(list(self.root.glob("*sample-*.sl")))
        self.assertTrue((self.root/fresh.leaf("grant-0")).exists())
        self.assertEqual(self.lar.writes,[self.plan.blocks[1].name])

    @standalone
    def test_cancel_before_local_rename_preserves_other_files(self):
        import model
        target = self.src/self.plan.blocks[0].name
        target.unlink()
        other = self.src/"unrelated.partial"
        other.write_bytes(b"preserve")
        original = model.read
        def interrupt(p, *args):
            value = original(p, *args)
            if p.parent == self.src and p.suffix == ".partial":
                (self.state/"HOLD").touch()
            return value
        with patch.object(model,"read",interrupt), self.assertRaisesRegex(Refused,"stopped"):
            self.restage()
        self.assertFalse(target.exists())
        self.assertEqual(list(self.src.glob("*.partial")), [other])
        self.assertEqual(other.read_bytes(), b"preserve")

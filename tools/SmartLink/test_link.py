"""Offline real loopback sockets, only the LAR executable is replaced by a bounded file transport."""
import asyncio
import ipaddress
import json
import os
from pathlib import Path
import secrets
import sys
import tempfile
import time
import unittest
from unittest.mock import patch
from types import SimpleNamespace
from contextlib import redirect_stdout
import io

sys.path.insert(0, str(Path(__file__).resolve().parent))
from cryptography.exceptions import InvalidTag
from cryptography.hazmat.primitives.ciphers.aead import AESGCM
from direct import Path as Lane, Session, loop_factory
from link import journal, finalize
import link
from aioice import stun
from mailbox_link import Local, Lar
from model import *
import router
from receipts import audit, history
from stage import stage
from sample import prepare


def only_loopback(event, args):
    if event in ("socket.connect", "socket.bind", "socket.sendto", "socket.getaddrinfo",
                 "socket.gethostbyname"):
        addr = args[0] if event.startswith("socket.get") else args[-1]
        host = addr[0] if isinstance(addr, tuple) else addr
        if not ipaddress.ip_address(host).is_loopback:
            raise AssertionError("nonloopback")
    if event == "subprocess.Popen":
        raise AssertionError("no external command")


class LocalLar(Lar):
    def command(self, *args):
        op = args[0]
        if op == "status":
            return "OK ONLINE mTLS 1.3 until 2099-01-01 00:00:00"
        if op == "list":
            assert args[1] == self.remote
            files = [n for n in self.root.iterdir() if n.suffix != ".partial" and n.is_file()]
            return "\n".join([f"F\t{n.stat().st_size}\t{n.name}" for n in files]+[f"OK {len(files)} entries"])
        _, source, target = args
        name = source.split("\\")[-1]
        if op == "put":
            assert target == self.remote+"\\"+name and source == self.plan.tag+"\\"+name
            data = read(self.src/name, LIMIT)
            if "sample-" in name or name.endswith(".bin"):
                time.sleep(self.cost * len(data)/PROBE)
            publish(self.root, name, data)
            if name.endswith(".bin"):
                self.writes.append(name)
                if self.lost:
                    raise OSError("lost")
        else:
            assert op == "get" and source == self.remote+"\\"+name
            data = read(self.root/name, LIMIT)
            publish(self.inbox, target.split("\\")[-1], data)
        return f"OK {len(data)} bytes SHA256 {digest(data).upper()}"


class NoRoute:
    async def gather(self, client):
        return None

    async def close(self):
        pass


from test_review import ReviewCases, standalone


class Test(ReviewCases, unittest.TestCase):
    def setUp(self):
        t = tempfile.TemporaryDirectory()
        self.addCleanup(t.cleanup)
        top = self.top = Path(t.name)
        self.tag = "JS24M-a1123344"
        self.root = top/"TEMP(Data transmission)"/self.tag
        self.src = top/"Outbox"/self.tag
        self.state = top/"state"
        for d in (self.src, self.root, top/"Inbox"/self.tag, self.state):
            d.mkdir(parents=True)
        self.box = AESGCM(AESGCM.generate_key(bit_length=256))
        self.data = [os.urandom(2*MIB), os.urandom(128*1024)]
        self.reports = []
        self.mode = getattr(getattr(self, self._testMethodName), "mode", "paired")
        self.build()

    def build(self):
        rows = [[f"{self.tag}-w0{i:04}.bin", len(x), digest(x)] for i,x in enumerate(self.data)]
        raw = b"".join(self.data)
        source = self.top/"test.bin"
        source.write_bytes(raw)
        (self.state/"blocks.json").write_bytes(encode([dict(sha=digest(raw), blocks=rows)]))
        self.weights = [(source, digest(raw))]
        plan = stage(self.state, self.src, self.weights, self.box, int(time.time())+600, mode=self.mode)
        self.plan = Plan.parse(plan.data())
        self.sessions = history(self.state)[3]
        self.office = Budget(plan,self.state)
        self.home = Budget(plan,self.root)
        self.lar = LocalLar(self.top, plan, self.office)
        self.lar.root, self.lar.writes, self.lar.cost, self.lar.lost = self.root, [], 0, False
        self.local = Local(self.root,self.home)

    def log(self, row, via, secs):
        if not self.sessions.runs:
            self.sessions.record(self.plan, "ssh")
        journal(self.sessions, self.plan, row, via, secs)

    async def send(self, paths, known=None):
        if not self.sessions.runs:
            self.sessions.record(self.plan, "paired" if paths else "ssh")
        if await router.transfer(self.plan,self.lar,paths,self.src,self.office,known or {},self.log,
                                 self.reports.append):
            self.sessions.record(self.plan, "finished")

    async def pair(self, kinds, fault="", timeout=35, reflector=None):
        def paths():
            return {k:Lane(k,*([("::1" if k=="ipv6" else "127.0.0.1")]*2),
                           stun=reflector if k=="ice" else None,loop=True) for k in kinds}
        original = router.request
        async def request(pipe, op, index, data, limit, *args):
            if op == b"B" and index == 0 and fault == "missing":
                raise OSError("lost before body")
            await original(pipe, op, index, data, limit, *args)
            if op == b"B" and index == 0 and fault == "lost":
                raise OSError("ack lost")
        with patch.object(router,"request",request), patch.object(router,"POLL",.03):
            provider = asyncio.create_task(router.provide(self.plan,self.local,paths(),self.root,self.home))
            try:
                await asyncio.wait_for(self.send(paths()), timeout)
                committed = await asyncio.wait_for(provider, 5)
            finally:
                provider.cancel()
                await asyncio.gather(provider, return_exceptions=True)
        for i,b in enumerate(self.plan.blocks):
            data = b.load(self.root)
            self.assertEqual(self.box.decrypt(data[:12],data[12:],b.name.encode()),self.data[i])
        self.assertFalse(list(self.root.glob("*.partial")))
        self.assertEqual(audit(self.state)["remaining_bytes"],0)
        return committed

    def test_select(self):
        s = Selector()
        s.tracks["lan"] = Sample([2*MIB]*2)
        s.tracks["ssh"] = Sample([MIB]*3)
        self.assertEqual(s.choose(16*MIB),"ssh")
        s.tracks["lan"].times.append(MIB)
        self.assertEqual(s.choose(MIB),"ssh")
        self.assertEqual(s.choose(16*MIB),"lan")
        for _ in range(2):
            s.tracks["lan"].measure(2,MIB,probe=False)
        self.assertEqual(s.choose(16*MIB),"ssh")
        s.tracks["ice"] = Sample([8*MIB]*3,setup=20)
        self.assertEqual(s.choose(16*MIB),"ssh")

    @standalone
    def test_ssh_native(self):
        asyncio.run(self.send({}))
        self.assertEqual(len(self.lar.writes),2)
        self.assertEqual(audit(self.state)["routes"]["ssh"]["blocks"],2)

    @standalone
    def test_finalize(self):
        with self.assertRaises(Refused):
            asyncio.run(finalize(self.state,self.lar,self.office))
        asyncio.run(self.send({}))
        asyncio.run(finalize(self.state,self.lar,self.office))
        self.assertTrue(audit(self.state)["ready_record"])

    def test_standalone_sample(self):
        plan=prepare(self.top,self.top,size=128*1024,count=2,mode='ssh')
        state=self.top/plan.tag
        dst=self.top/"TEMP(Data transmission)"/plan.tag
        dst.mkdir()
        budget=Budget(plan,state)
        lar=LocalLar(self.top,plan,budget)
        lar.root,lar.writes,lar.cost,lar.lost=dst,[],0,False
        sessions = history(state)[3]
        sessions.record(plan, "ssh")
        asyncio.run(router.transfer(plan,lar,{},lar.src,budget,{},
                    lambda *values:journal(sessions,plan,*values)))
        self.assertEqual(audit(state)["remaining_bytes"],0)
        with self.assertRaises(Refused):
            asyncio.run(finalize(state,lar,budget))
        self.assertFalse((state/"ready.weights.json").exists())

    def test_control_manifest(self):
        async def run():
            name = self.plan.leaf("manifest")
            await self.lar.put(name,self.plan.data())
            await self.lar.inventory()
            self.assertEqual(await self.lar.get_manifest(),self.plan.data())
            with self.assertRaises(Refused):
                await self.lar.put(name,self.plan.data())
        asyncio.run(run())

    def test_reflexive(self):
        class Reflector(asyncio.DatagramProtocol):
            hits=0
            def connection_made(self, transport):
                self.transport=transport
            def datagram_received(self,data,source):
                req=stun.parse_message(data)
                answer=stun.Message(stun.Method.BINDING,stun.Class.RESPONSE,
                                    transaction_id=req.transaction_id)
                answer.attributes["XOR-MAPPED-ADDRESS"]=source
                self.transport.sendto(bytes(answer),source)
                self.hits+=1
        async def run():
            server,proto=await asyncio.get_running_loop().create_datagram_endpoint(
                Reflector,local_addr=("127.0.0.1",0))
            try:
                self.lar.cost=.55
                committed=await self.pair(["ice"],reflector=server.get_extra_info("sockname"))
                self.assertEqual(committed,2)
                self.assertGreaterEqual(proto.hits,2)
                self.assertEqual(self.lar.writes,[])
            finally:
                server.close()
        asyncio.run(run())

    def test_unavailable_candidates(self):
        own={"tcp":Lane("tcp","127.0.0.1","127.0.0.1",loop=True)}
        other={"lan":Lane("lan","127.0.0.1","127.0.0.1",loop=True)}
        async def run():
            await asyncio.wait_for(asyncio.gather(
                router.provide(self.plan,self.local,other,self.root,self.home),self.send(own)),5)
        asyncio.run(run())
        self.assertEqual(len(self.lar.writes),2)

    def test_missing_fence(self):
        session=Session(self.plan)
        session.pair(Session(self.plan).public)
        with patch.object(router,"receive",side_effect=TimeoutError):
            with self.assertRaises(TimeoutError):
                asyncio.run(router.retire(self.plan,self.lar,session,self.office,0))
        self.assertFalse(self.lar.writes)

    def test_live_rates(self):
        from datetime import datetime
        from rates import throughput,route_panel
        now=datetime.now().astimezone()
        rows=[dict(via=v,at=now.isoformat(),size=MIB+28,seconds=s)
              for v,s in (("ssh",10.),("ipv6",1.),("ipv6",1.))]
        info=throughput(rows,now,{},False,10*MIB)
        self.assertIn("IPv6",info["label"])
        self.assertIn("1.00 MiB/s",info["detail"])
        events=[{"remaining_blocks":2},{"measured_MiB_s":{"ssh":.4,"tcp":10}},
                {"selected":"tcp","at":now.isoformat()}]
        self.assertIn("本块选用 私网 TCP",route_panel(events,now))
        events.append({"fenced":0,"at":now.isoformat()})
        self.assertIn("本块选用 SSH",route_panel(events,now))
        self.assertNotIn("本块选用",route_panel(events,now.replace(year=now.year+1)))

    @standalone
    def test_ssh_uncertain(self):
        self.lar.lost = True
        asyncio.run(self.send({}))
        self.assertEqual(len(self.lar.writes),2)
        self.assertEqual(audit(self.state)["routes"]["readback"]["blocks"],2)

    def test_ssh_after_probes(self):
        # Keep real probe traffic but control relative rates. Local fsync jitter
        # can legitimately make either route faster on a loaded Windows runner.
        real = router.calibrate
        async def baseline(*args):
            selection = await real(*args)
            self.assertGreater(selection.tracks["lan"].rate(), 0)
            self.assertGreater(selection.tracks["ssh"].rate(), 0)
            selection.tracks["ssh"] = Sample([100*MIB]*3)
            selection.tracks["lan"] = Sample([MIB]*3)
            return selection
        with patch.object(router, "calibrate", baseline):
            self.assertEqual(asyncio.run(self.pair(["lan"])),0)
        self.assertEqual(len(self.lar.writes),2)

    def test_udp_and_tcp(self):
        self.lar.cost = .30
        self.assertEqual(asyncio.run(self.pair(["tcp","lan","ipv6"])),2)
        self.assertEqual(set(next(e["measured_MiB_s"] for e in self.reports if "measured_MiB_s" in e)), {"tcp","lan","ipv6","ssh"})
        self.assertEqual(self.lar.writes,[])

    def test_ack_lost(self):
        self.lar.cost = .30
        self.assertEqual(asyncio.run(self.pair(["tcp"],"lost")),1)
        self.assertEqual(self.lar.writes,[self.plan.blocks[1].name])
        self.assertEqual(audit(self.state)["routes"]["readback"]["blocks"],1)

    def test_uncommitted(self):
        self.lar.cost = .30
        self.assertEqual(asyncio.run(self.pair(["tcp"],"missing")),0)
        self.assertEqual(self.lar.writes,[b.name for b in self.plan.blocks])

    def test_fence_rejects_late_write(self):
        s = router.Sink(self.plan,self.root,self.home)
        self.assertIsNone(s.fence(0)["digest"])
        with self.assertRaises(Refused):
            s.commit(0,self.plan.blocks[0].load(self.src))

    @standalone
    def test_ack_unknown_local(self):
        b = self.plan.blocks[0]
        publish(self.root,b.name,b.load(self.src))
        asyncio.run(self.send({}))
        self.assertEqual(self.lar.writes,[self.plan.blocks[1].name])
        self.assertEqual(audit(self.state)["confirmed"],2)

    @standalone
    def test_conflict(self):
        b = self.plan.blocks[0]
        publish(self.root,b.name,os.urandom(b.size))
        with self.assertRaises(Refused):
            asyncio.run(self.send({}))
        self.assertEqual(self.lar.writes,[])

    @standalone
    def test_confirmed_missing(self):
        b = self.plan.blocks[0]
        with self.assertRaises(Refused):
            asyncio.run(self.send({}, {b.name:b.sha}))
        self.assertEqual(self.lar.writes,[])

    async def entry(self, paired=False, ready=False, plan=None, action="send", force=False, cap=128):
        plan = plan or self.plan
        args = SimpleNamespace(action=action, manifest=self.state/plan.leaf("manifest"),
                               approve=digest(plan.data()), minutes=5, reserve=0,
                               state=self.state, channel=self.top, finalize=ready, verify_content=force, readback_mib=cap)
        paths = {"tcp": NoRoute()} if paired else {}
        with patch.object(link, "Lar", return_value=self.lar), patch.object(link, "endpoints",
                return_value=paths), redirect_stdout(io.StringIO()):
            await link.run(args)

    def panel(self):
        from datetime import datetime
        from rates import route_panel
        events = [json.loads(s) for s in (self.state/"routes.jsonl").read_bytes().splitlines()]
        return route_panel(events, datetime.now().astimezone())

    async def together(self, plan=None, ready=False):
        plan = plan or self.plan
        if plan is not self.plan:
            old = self.lar
            self.lar = LocalLar(self.top, plan, Budget(plan, self.state))
            self.lar.root, self.lar.writes, self.lar.cost, self.lar.lost = self.root, old.writes, 0, False
        with patch.object(router, "POLL", .02):
            provider = asyncio.create_task(router.provide(plan, self.local, {"tcp": NoRoute()},
                                                           self.root, self.home))
            try:
                await self.entry(True, ready, plan)
                await asyncio.wait_for(provider, 5)
            finally:
                provider.cancel()
                await asyncio.gather(provider, return_exceptions=True)

    @standalone
    def test_send_entry_rechecks_all_receipts(self):
        asyncio.run(self.entry())
        asyncio.run(self.entry())
        for b in self.plan.blocks:
            (self.root/b.name).unlink()
        with self.assertRaisesRegex(Refused, "confirmed block missing"):
            asyncio.run(self.entry())
        self.assertEqual(self.lar.writes, [b.name for b in self.plan.blocks])

    def test_offer_stop_before_first_send(self):
        from dataclasses import replace
        other = replace(self.plan, mode="ssh")
        self.assertNotEqual(digest(other.data()), digest(self.plan.data()))
        asyncio.run(self.entry(action="offer"))
        leaf = self.plan.leaf("manifest")
        args = SimpleNamespace(action="receive", manifest=self.root/leaf, approve=digest(self.plan.data()),
                               minutes=5, reserve=0)
        original = Local.put
        async def stop_on_start(box, name, data):
            await original(box, name, data)
            if name == self.plan.leaf("home"):
                (self.root/"STOP_LINK").touch()
        with patch.object(Local, "put", stop_on_start), patch.object(link, "endpoints",
                return_value={"tcp": NoRoute()}), self.assertRaisesRegex(Refused, "stopped"):
            asyncio.run(link.run(args))
        with self.assertRaisesRegex(Refused, "approved mode"):
            asyncio.run(self.entry(ready=True))
        with self.assertRaisesRegex(Refused, "task mode changed"):
            stage(self.state, self.src, self.weights, self.box, self.plan.expires, mode="ssh")
        self.assertFalse(self.lar.writes)
        self.assertFalse((self.state/"ready.weights.json").exists())
        self.assertFalse((self.state/"sessions.jsonl").exists())

    @standalone
    def test_explicit_ssh_rejects_candidates(self):
        with self.assertRaisesRegex(Refused, "only paired plans"):
            asyncio.run(self.entry(action="offer"))
        with self.assertRaisesRegex(Refused, "approved mode"):
            asyncio.run(self.entry(paired=True))
        self.assertFalse(self.lar.writes)
        asyncio.run(self.entry(ready=True))
        self.assertTrue(audit(self.state)["ready_record"])
        self.assertEqual(len(self.lar.writes), 2)

    def test_mode_required_on_resume(self):
        asyncio.run(self.together())
        with self.assertRaisesRegex(Refused, "approved mode"):
            asyncio.run(self.entry(ready=True))
        self.assertFalse((self.state/"ready.weights.json").exists())
        self.assertEqual(len(self.lar.writes), 2)

    def delayed_corruption(self, paired):
        asyncio.run(self.together() if paired else self.entry())
        b = self.plan.blocks[1]
        original = b.load(self.root)
        (self.root/b.name).write_bytes(os.urandom(b.size))
        with self.assertRaisesRegex(Refused, "ciphertext conflict"):
            asyncio.run(self.entry(paired=paired, ready=True))
        self.assertFalse((self.state/"ready.weights.json").exists())
        self.assertIn("当前核对失败", self.panel())
        with patch.object(self.lar, "verify_receipt", side_effect=AssertionError("inventory only")):
            asyncio.run(self.entry(paired=paired))
        self.assertIn("目录已核对，内容未复核", self.panel())
        self.assertNotIn("本轮传输已完成", self.panel())
        self.assertFalse((self.state/"ready.weights.json").exists())
        (self.root/b.name).write_bytes(original)
        asyncio.run(self.entry(paired=paired, ready=True))
        self.assertTrue(audit(self.state)["ready_record"])
        self.assertIn("本轮传输已完成", self.panel())
        self.assertEqual(len(self.lar.writes), 2)

    def test_delayed_paired_finalize_detects_equal_length_damage(self):
        self.delayed_corruption(True)

    @standalone
    def test_delayed_ssh_finalize_detects_equal_length_damage(self):
        self.delayed_corruption(False)

    @standalone
    def test_finalize_covers_earlier_plan(self):
        b = self.plan.blocks[0]
        publish(self.root, b.name, b.load(self.src))
        self.log(b, "ssh", 1.)
        partial = stage(self.state, self.src, self.weights, self.box, self.plan.expires, mode="ssh")
        self.assertEqual(partial.blocks, self.plan.blocks[1:])
        self.lar = LocalLar(self.top, partial, Budget(partial, self.state))
        self.lar.root, self.lar.writes, self.lar.cost, self.lar.lost = self.root, [], 0, False
        asyncio.run(self.entry(plan=partial))
        (self.root/b.name).write_bytes(os.urandom(b.size))
        with self.assertRaisesRegex(Refused, "ciphertext conflict"):
            asyncio.run(self.entry(plan=partial, ready=True))
        self.assertFalse((self.state/"ready.weights.json").exists())
        (self.root/b.name).write_bytes(b.load(self.src))
        asyncio.run(self.entry(plan=partial, ready=True))
        self.assertTrue(audit(self.state)["ready_record"])
        self.assertEqual(self.lar.writes, [partial.blocks[0].name])

    @standalone
    def test_content_check_unavailable_blocks_ready(self):
        asyncio.run(self.entry())
        with patch.object(self.lar, "verify_receipt", side_effect=OSError), self.assertRaises(OSError):
            asyncio.run(self.entry(ready=True))
        self.assertFalse((self.state/"ready.weights.json").exists())
        self.assertEqual(len(self.lar.writes), 2)

    def test_live_finalize_verifies_on_receiver(self):
        with patch.object(self.lar, "verify_receipt", side_effect=AssertionError("unneeded GET")):
            asyncio.run(self.together(ready=True))
        self.assertTrue((self.root/self.plan.leaf("verified")).exists())
        self.assertTrue(audit(self.state)["ready_record"])
        self.assertFalse(list(self.lar.inbox.glob("*.bin")))

    def test_live_verification_rejects_damage_after_finished(self):
        verify = link.verify_peer
        async def corrupt(*args):
            b = self.plan.blocks[-1]
            (self.root/b.name).write_bytes(os.urandom(b.size))
            await verify(*args)
        with patch.object(link, "verify_peer", corrupt), self.assertRaisesRegex(Refused, "content check failed"):
            asyncio.run(self.together(ready=True))
        self.assertFalse(audit(self.state)["ready_record"])
        self.assertEqual(len(self.lar.writes), 2)

    def test_fresh_verification_only_plan_avoids_download(self):
        asyncio.run(self.together())
        fresh = stage(self.state, self.src, self.weights, self.box, self.plan.expires, recheck=True)
        self.assertEqual(fresh.blocks, self.plan.blocks)
        asyncio.run(self.together(fresh, ready=True))
        self.assertTrue(audit(self.state)["ready_record"])
        self.assertEqual(len(self.lar.writes), 2)
        self.assertFalse(list(self.lar.inbox.glob("*.bin")))

    @standalone
    def test_panel_follows_current_inventory(self):
        asyncio.run(self.entry())
        self.assertIn("本轮传输已完成", self.panel())
        previous = (self.state/"routes.jsonl").read_bytes()
        b = self.plan.blocks[0]
        (self.root/b.name).unlink()
        with self.assertRaisesRegex(Refused, "confirmed block missing"):
            asyncio.run(self.entry())
        self.assertIn("当前核对失败", self.panel())
        self.assertNotIn("本轮传输已完成", self.panel())
        self.assertTrue((self.state/"routes.jsonl").read_bytes().startswith(previous))
        publish(self.root, b.name, b.load(self.src))
        asyncio.run(self.entry())
        self.assertIn("目录已核对，内容未复核", self.panel())
        self.assertNotIn("当前核对失败", self.panel())
        asyncio.run(self.entry(ready=True))
        self.assertIn("本轮传输已完成", self.panel())
        self.assertEqual(len(self.lar.writes), 2)

    @standalone
    def test_equal_length_source_change(self):
        asyncio.run(self.entry())
        original = (self.state/"blocks.json").read_bytes()
        source = self.weights[0][0]
        changed = os.urandom(len(self.data[0]))
        source.write_bytes(changed + self.data[1])
        sha = digest(source.read_bytes())
        updated = original.replace(self.weights[0][1].encode(), sha.encode()).replace(
            digest(self.data[0]).encode(), digest(changed).encode())
        self.assertEqual(len(original), len(updated))
        (self.state/"blocks.json").write_bytes(updated)
        with self.assertRaisesRegex(Refused, "source binding"):
            stage(self.state, self.src, [(source, sha)], self.box, self.plan.expires, mode=self.mode)
        with self.assertRaisesRegex(Refused, "source binding"):
            asyncio.run(self.entry(ready=True))
        self.assertFalse((self.state/"ready.weights.json").exists())

    @standalone
    def test_unbound_receipt(self):
        b = self.plan.blocks[0]
        (self.state/"out.jsonl").write_bytes(encode(dict(name=b.name, size=b.size, sha=b.sha,
                                                         via="ssh", seconds=1)) + b"\n")
        with self.assertRaisesRegex(Refused, "unbound"):
            asyncio.run(self.entry(ready=True))
        self.assertFalse(self.lar.writes)

    def test_lost_finished_requires_fresh_paired_confirmation(self):
        from datetime import datetime
        from rates import route_panel
        original = router.receive
        async def lose(box, session, plan, name, budget, *args):
            result = await original(box, session, plan, name, budget, *args)
            if name == "finished":
                raise TimeoutError
            return result
        def panel():
            events = [json.loads(s) for s in (self.state/"routes.jsonl").read_bytes().splitlines()]
            return route_panel(events, datetime.now().astimezone())
        with patch.object(router, "receive", lose), self.assertRaises(TimeoutError):
            asyncio.run(self.together(ready=True))
        self.assertEqual(audit(self.state)["confirmed"], 2)
        self.assertTrue(audit(self.state)["awaiting_finished"])
        self.assertIn("等待最终确认", panel())
        for paired in (False, True):
            with self.assertRaisesRegex(Refused, "missing authenticated finished" if paired else "approved mode"):
                asyncio.run(self.entry(paired, True))
        with self.assertRaisesRegex(Refused, "missing authenticated finished"):
            asyncio.run(finalize(self.state, self.lar, self.office))
        self.assertFalse((self.state/"ready.weights.json").exists())
        fresh = stage(self.state, self.src, self.weights, self.box, self.plan.expires, mode=self.mode)
        self.assertEqual(fresh.blocks, self.plan.blocks)
        asyncio.run(self.together(fresh, ready=True))
        self.assertEqual(self.lar.writes, [b.name for b in self.plan.blocks])
        self.assertIn("本轮传输已完成", panel())
        self.assertTrue(audit(self.state)["ready_record"])
        self.assertFalse(audit(self.state)["awaiting_finished"])

    def test_paired_finalize_and_retry(self):
        asyncio.run(self.together())
        asyncio.run(self.entry(paired=True, ready=True))
        self.assertTrue(audit(self.state)["ready_record"])
        self.assertEqual(len(self.lar.writes), 2)

    def test_reconfirmation_checks_existing_ciphertext(self):
        asyncio.run(self.together())
        ledger = self.state/"sessions.jsonl"
        ledger.write_bytes(ledger.read_bytes().splitlines(keepends=True)[0])
        first = self.plan.blocks[0]
        (self.root/first.name).write_bytes(os.urandom(first.size))
        fresh = stage(self.state, self.src, self.weights, self.box, self.plan.expires, mode=self.mode)
        async def deny():
            sender = asyncio.create_task(self.together(fresh, ready=True))
            try:
                await asyncio.wait_for(rejected.wait(), 5)
                self.assertFalse((self.root/fresh.leaf("finished")).exists())
            finally:
                sender.cancel()
                await asyncio.gather(sender, return_exceptions=True)
        rejected = asyncio.Event()
        original = router.Sink.state
        def verify(sink, index):
            try:
                return original(sink, index)
            except Refused:
                rejected.set()
                raise
        with patch.object(router.Sink, "state", verify):
            asyncio.run(deny())
        self.assertTrue(audit(self.state)["awaiting_finished"])
        self.assertFalse((self.state/"ready.weights.json").exists())
        self.assertEqual(len(self.lar.writes), 2)

    @standalone
    def test_changed_receipt_and_removed_session(self):
        asyncio.run(self.entry())
        ledger = self.state/"out.jsonl"
        original = ledger.read_bytes()
        ledger.write_bytes(original.replace(self.plan.blocks[0].sha.encode(), b"0"*64))
        with self.assertRaisesRegex(Refused, "receipt binding"):
            asyncio.run(self.entry(ready=True))
        ledger.write_bytes(original)
        (self.state/"sessions.jsonl").unlink()
        with self.assertRaisesRegex(Refused, "unbound"):
            asyncio.run(self.entry(ready=True))
        self.assertFalse((self.state/"ready.weights.json").exists())

    def revoked(self, stop):
        original = self.lar.command
        def after_first(*args):
            result = original(*args)
            if args[0] == "put" and args[1].endswith(self.plan.blocks[0].name):
                stop()
            return result
        with patch.object(self.lar, "command", after_first), patch.object(router, "PERMIT_SECONDS", 2):
            with self.assertRaises(TimeoutError):
                asyncio.run(self.together())
        with self.assertRaisesRegex(Refused, "approved mode"):
            asyncio.run(self.entry())
        self.assertEqual(self.lar.writes, [self.plan.blocks[0].name])
        self.assertFalse((self.root/self.plan.blocks[1].name).exists())

    def test_stop_after_first_relay_block(self):
        self.revoked(lambda: (self.root/"STOP_LINK").touch())

    def test_provider_expiry_after_first_relay_block(self):
        self.revoked(lambda: setattr(self.home, "end", 0))

    def test_provider_offline_after_first_relay_block(self):
        self.revoked(lambda: setattr(self.local, "arrived", lambda _: False))

    def test_no_unpaired_downgrade(self):
        with patch.object(router, "negotiate", side_effect=TimeoutError), self.assertRaises(TimeoutError):
            asyncio.run(self.entry(paired=True))
        with self.assertRaisesRegex(Refused, "approved mode"):
            asyncio.run(self.entry())
        self.assertFalse(self.lar.writes)

    def test_expired_grant_before_lar_put(self):
        b = self.plan.blocks[0]
        with self.assertRaisesRegex(Refused, "permit expired"):
            asyncio.run(self.lar.put(b.name, b.load(self.src), dispatch_by=time.monotonic()-1))
        self.assertFalse(self.lar.writes)

    def test_stop_after_fence(self):
        self.lar.cost = .30
        original = router.retire
        async def stop(*args):
            result = await original(*args)
            (self.root/"STOP_LINK").touch()
            return result
        async def run():
            with patch.object(router, "retire", stop), patch.object(router, "PERMIT_SECONDS", 2):
                with self.assertRaises(TimeoutError):
                    await self.pair(["tcp"], "missing")
        asyncio.run(run())
        self.assertFalse(self.lar.writes)
        self.assertTrue((self.root/self.plan.leaf("retired")).exists())

    @standalone
    def test_resume(self):
        b = self.plan.blocks[0]
        publish(self.root,b.name,b.load(self.src))
        self.log(b,"ssh",1.)
        p = stage(self.state,self.src,self.weights,self.box,int(time.time())+100,mode=self.mode)
        self.assertEqual(p.blocks,self.plan.blocks[1:])
        asyncio.run(self.send({}, {b.name:b.sha}))
        self.assertEqual(self.lar.writes,[self.plan.blocks[1].name])
        self.assertIsNone(stage(self.state,self.src,self.weights,self.box,int(time.time())+100,mode=self.mode))

    def test_binding(self):
        a,b = Session(self.plan),Session(self.plan)
        a.pair(b.public)
        b.pair(a.public)
        data = a.wrap("sender-offer",b"data")
        self.assertEqual(b.unwrap("sender-offer",data),b"data")
        with self.assertRaises(InvalidTag):
            b.unwrap("home-offer",data)
        with self.assertRaises(InvalidTag):
            b.unwrap("sender-offer",data[:-1]+bytes([data[-1]^1]))

    @standalone
    def test_interlock(self):
        with single_writer(self.state), self.assertRaises(OSError), single_writer(self.state):
            pass
        (self.state/"ended.json").touch()
        with self.assertRaises(Refused):
            asyncio.run(self.send({}))

    @standalone
    def test_boundaries(self):
        for own,peer in [("0.0.0.0","10.0.0.2"),("10.0.0.1","1.1.1.1"),("::","::1")]:
            with self.assertRaises(Refused):
                Lane("tcp",own,peer)
        with self.assertRaises(Refused):
            Plan.parse(self.plan.data().replace(b"-w0",b"../"))
        with self.assertRaises(Refused):
            Budget(self.plan,self.state,10,11)
        self.office.end=0
        with self.assertRaises(Refused):
            asyncio.run(self.send({}))

    @standalone
    def test_wrong_lease(self):
        with patch.object(self.lar,"command",return_value="OK ONLINE mTLS 1.3 until 2020-01-01 00:00:00"):
            with self.assertRaises(Refused):
                asyncio.run(self.send({}))

    def test_no_replacement(self):
        b = self.plan.blocks[0]
        publish(self.root,b.name,b"prior")
        with self.assertRaises(FileExistsError):
            publish(self.root,b.name,b.load(self.src))
        self.assertEqual((self.root/b.name).read_bytes(),b"prior")


def offline():
    if os.name == "nt":
        class Policy(asyncio.WindowsSelectorEventLoopPolicy):
            def new_event_loop(self):
                return asyncio.SelectorEventLoop() if "--baseline" in sys.argv else loop_factory()
        asyncio.set_event_loop_policy(Policy())
    sys.addaudithook(only_loopback)


if __name__ == "__main__":
    offline()
    unittest.main(verbosity=2)

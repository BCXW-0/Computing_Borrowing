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

sys.path.insert(0, str(Path(__file__).resolve().parent))
from cryptography.exceptions import InvalidTag
from cryptography.hazmat.primitives.ciphers.aead import AESGCM
from direct import Path as Lane, Session, loop_factory
from link import journal, finalize
from aioice import stun
from mailbox_link import Local, Lar
from model import *
import router
from receipts import audit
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
            files = [n for n in self.root.iterdir() if n.is_file()]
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


class Test(unittest.TestCase):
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
        self.build()

    def build(self):
        rows = [[f"{self.tag}-w0{i:04}.bin", len(x), digest(x)] for i,x in enumerate(self.data)]
        raw = b"".join(self.data)
        source = self.top/"test.bin"
        source.write_bytes(raw)
        (self.state/"blocks.json").write_bytes(encode([dict(sha=digest(raw), blocks=rows)]))
        self.weights = [(source, digest(raw))]
        plan = stage(self.state, self.src, self.weights, self.box, int(time.time())+600)
        self.plan = Plan.parse(plan.data())
        self.office = Budget(plan,self.state)
        self.home = Budget(plan,self.root)
        self.lar = LocalLar(self.top, plan, self.office)
        self.lar.root, self.lar.writes, self.lar.cost, self.lar.lost = self.root, [], 0, False
        self.local = Local(self.root,self.home)

    def log(self, row, via, secs):
        journal(self.state, row, via, secs)

    def send(self, paths, known=None):
        return router.transfer(self.plan,self.lar,paths,self.src,self.office,known or {},self.log,
                               self.reports.append)

    async def pair(self, kinds, fault="", timeout=35, reflector=None):
        def paths():
            return {k:Lane(k,*([("::1" if k=="ipv6" else "127.0.0.1")]*2),
                           stun=reflector if k=="ice" else None,loop=True) for k in kinds}
        original = router.request
        async def request(pipe, op, index, data, limit):
            if op == b"B" and index == 0 and fault == "missing":
                raise OSError("lost before body")
            await original(pipe, op, index, data, limit)
            if op == b"B" and index == 0 and fault == "lost":
                raise OSError("ack lost")
        with patch.object(router,"request",request), patch.object(router,"POLL",.03):
            pair = asyncio.gather(router.provide(self.plan,self.local,paths(),self.root,self.home),
                                  self.send(paths()))
            result = await asyncio.wait_for(pair,timeout)
        for i,b in enumerate(self.plan.blocks):
            data = b.load(self.root)
            self.assertEqual(self.box.decrypt(data[:12],data[12:],b.name.encode()),self.data[i])
        self.assertFalse(list(self.root.glob("*.partial")))
        self.assertEqual(audit(self.state)["remaining_bytes"],0)
        return result[0]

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

    def test_ssh_native(self):
        asyncio.run(self.send({}))
        self.assertEqual(len(self.lar.writes),2)
        self.assertEqual(audit(self.state)["routes"]["ssh"]["blocks"],2)

    def test_finalize(self):
        with self.assertRaises(Refused):
            asyncio.run(finalize(self.state,self.lar,self.office))
        asyncio.run(self.send({}))
        asyncio.run(finalize(self.state,self.lar,self.office))
        self.assertTrue(audit(self.state)["ready_record"])

    def test_standalone_sample(self):
        plan=prepare(self.top,self.top,size=128*1024,count=2)
        state=self.top/plan.tag
        dst=self.top/"TEMP(Data transmission)"/plan.tag
        dst.mkdir()
        budget=Budget(plan,state)
        lar=LocalLar(self.top,plan,budget)
        lar.root,lar.writes,lar.cost,lar.lost=dst,[],0,False
        asyncio.run(router.transfer(plan,lar,{},lar.src,budget,{},
                    lambda *values:journal(state,*values)))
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

    def test_ssh_uncertain(self):
        self.lar.lost = True
        asyncio.run(self.send({}))
        self.assertEqual(len(self.lar.writes),2)
        self.assertEqual(audit(self.state)["routes"]["readback"]["blocks"],2)

    def test_ssh_after_probes(self):
        self.assertEqual(asyncio.run(self.pair(["lan"])),0)
        self.assertEqual(len(self.lar.writes),2)

    def test_udp_and_tcp(self):
        self.lar.cost = .30
        self.assertEqual(asyncio.run(self.pair(["tcp","lan","ipv6"])),2)
        self.assertEqual(set(self.reports[1]["measured_MiB_s"]), {"tcp","lan","ipv6","ssh"})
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

    def test_ack_unknown_local(self):
        b = self.plan.blocks[0]
        publish(self.root,b.name,b.load(self.src))
        asyncio.run(self.send({}))
        self.assertEqual(self.lar.writes,[self.plan.blocks[1].name])
        self.assertEqual(audit(self.state)["confirmed"],2)

    def test_conflict(self):
        b = self.plan.blocks[0]
        publish(self.root,b.name,os.urandom(b.size))
        with self.assertRaises(Refused):
            asyncio.run(self.send({}))
        self.assertEqual(self.lar.writes,[])

    def test_confirmed_missing(self):
        b = self.plan.blocks[0]
        with self.assertRaises(Refused):
            asyncio.run(self.send({}, {b.name:b.sha}))
        self.assertEqual(self.lar.writes,[])

    def test_resume(self):
        b = self.plan.blocks[0]
        publish(self.root,b.name,b.load(self.src))
        self.log(b,"ssh",1.)
        p = stage(self.state,self.src,self.weights,self.box,int(time.time())+100)
        self.assertEqual(p.blocks,self.plan.blocks[1:])
        asyncio.run(self.send({}, {b.name:b.sha}))
        self.assertEqual(self.lar.writes,[self.plan.blocks[1].name])
        self.assertIsNone(stage(self.state,self.src,self.weights,self.box,int(time.time())+100))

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

    def test_interlock(self):
        with single_writer(self.state), self.assertRaises(OSError), single_writer(self.state):
            pass
        (self.state/"ended.json").touch()
        with self.assertRaises(Refused):
            asyncio.run(self.send({}))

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

"""Local-only end-to-end payload timing. Never connects to a relay or a non-loopback host."""
import asyncio
import json
import os
from pathlib import Path
import secrets
import sys
import tempfile
import time

sys.path.insert(0, str(Path(__file__).resolve().parent))
from cryptography.hazmat.primitives.ciphers.aead import AESGCM
from direct import Path as Lane, Session, loop_factory
from model import MIB, Block, Plan, Budget, check, digest, publish
from router import Sink, request
from test_link import offline


async def bench(kind, chunk, count):
    with tempfile.TemporaryDirectory() as temp:
        root = Path(temp)
        box = AESGCM(AESGCM.generate_key(bit_length=256))
        entries, hashes = [], []
        tag = "JS24M-"+secrets.token_hex(4)
        src = root/"test"
        src.mkdir()
        for i in range(count):
            name = f"{tag}-w0{i:04}.bin"
            raw = os.urandom(chunk)
            nonce = os.urandom(12)
            data = nonce+box.encrypt(nonce,raw,name.encode())
            publish(src,name,data)
            entries.append(Block(name,len(data),digest(data)))
            hashes.append(digest(raw))
        del data,raw
        plan = Plan(tag,secrets.token_hex(8),int(time.time())+600,tuple(entries),"paired")
        a,b = Session(plan),Session(plan)
        a.pair(b.public)
        b.pair(a.public)
        host = "::1" if kind=="ipv6" else "127.0.0.1"
        x,y = (Lane(kind,host,host,loop=True) for _ in range(2))
        task = None
        try:
            t0 = time.perf_counter()
            l,r = await asyncio.gather(x.gather(True),y.gather(False))
            p,q = await asyncio.wait_for(asyncio.gather(x.connect(a,r),y.connect(b,l)),10)
            connect = time.perf_counter()-t0
            sink = Sink(plan,root,Budget(plan,root))
            task = asyncio.create_task(sink.serve(q))
            for i in range(4):
                await request(p,b"P",i,os.urandom(512*1024),12)
            sec = []
            for i,row in enumerate(entries):
                data = row.load(src)
                t0 = time.perf_counter()
                await request(p,b"B",i,data,180)
                sec.append(time.perf_counter()-t0)
                data = row.load(root)
                check(digest(box.decrypt(data[:12],data[12:],row.name.encode()))==hashes[i])
            check(len(sink.published)==count)
            print(json.dumps(dict(path=kind, bytes=chunk, blocks=count,
                    setup_ms=round(connect*1000,2), elapsed_s=[round(x,4) for x in sec],
                    MiB_s=round(chunk*count/MIB/sum(sec),3),verified=count)),flush=True)
        finally:
            if task:
                task.cancel()
                await asyncio.gather(task,return_exceptions=True)
            await asyncio.gather(x.close(),y.close())


if __name__ == "__main__":
    offline()
    factory = asyncio.new_event_loop if "--baseline" in sys.argv else loop_factory
    count = 3 if "--repeat" in sys.argv else 1
    for label in ("tcp","lan","ipv6"):
        asyncio.run(bench(label,32*MIB,count), loop_factory=factory)

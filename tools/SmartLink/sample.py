"""Prepare a fresh, upload-only synthetic measurement in a local staging area. Never invokes LAR."""
import argparse
import os
from pathlib import Path
import secrets
import sys
import time

sys.path.insert(0, str(Path(__file__).resolve().parent))
from cryptography.hazmat.primitives.ciphers.aead import AESGCM
from model import Block, Budget, MIB, Plan, check, digest, directory, encode, publish
from receipts import save_plan


def prepare(parent, channel, *, size=32*MIB, count=3, minutes=30):
    check(1 <= minutes <= 120 and 1 <= count <= 3 and 1 <= size <= 32*MIB)
    tag = "JS24M-"+secrets.token_hex(4)
    state = directory(parent)/tag
    source = directory(channel/"Outbox")/tag
    inbox = directory(channel/"Inbox")/tag
    for folder in (state,source,inbox):
        folder.mkdir()
    box = AESGCM(AESGCM.generate_key(bit_length=256))
    parts, entries = [], []
    for i in range(count):
        name = f"{tag}-w0{i:04}.bin"
        raw, nonce = os.urandom(size), os.urandom(12)
        data = nonce+box.encrypt(nonce,raw,name.encode())
        publish(source,name,data)
        row = Block(name,len(data),digest(data))
        encrypted = row.load(source)
        check(box.decrypt(encrypted[:12],encrypted[12:],name.encode()) == raw, "sample")
        entries.append(row)
        parts.append([name,size,digest(raw)])
    manifest = encode([dict(synthetic=True, blocks=parts)])
    publish(state, "blocks.json", manifest)
    plan = Plan(tag,secrets.token_hex(8),int(time.time())+60*minutes,tuple(entries))
    save_plan(state, plan, digest(manifest), Budget(plan, state))
    return plan


if __name__ == "__main__":
    cli = argparse.ArgumentParser()
    cli.add_argument("--channel",type=Path,required=True)
    cli.add_argument("--parent",type=Path,required=True)
    options = cli.parse_args()
    plan = prepare(options.parent,options.channel)
    print(encode(dict(tag=plan.tag,manifest=plan.leaf("manifest"),
                      sha256=digest(plan.data()),staged_bytes=sum(b.size for b in plan.blocks))).decode())

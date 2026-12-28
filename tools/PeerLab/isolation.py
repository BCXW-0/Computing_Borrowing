"""Process-local guardrails for the runner and tests, never imported by the product."""
import os
from pathlib import Path
import sys
import tempfile

ROOT = Path(__file__).resolve().parent
TEMP = ROOT / ".tmp"
TEMP.mkdir(exist_ok=True)
if TEMP.resolve().parent != ROOT or TEMP.is_symlink() or TEMP.is_junction():
    raise RuntimeError("unsafe temp root")
tempfile.tempdir = str(TEMP)
for name in ("TMP", "TEMP", "TMPDIR"):
    os.environ[name] = str(TEMP)
for name in ("HOME", "USERPROFILE"):
    os.environ[name] = str(TEMP / "empty-home")
for name in ("SSH_AUTH_SOCK", "SSH_AGENT_PID", "SSH_ASKPASS"):
    os.environ.pop(name, None)


def guard(event, args):
    if event in ("socket.bind", "socket.connect", "socket.sendto", "socket.sendmsg"):
        addr = args[1]
        if isinstance(addr, tuple) and (addr[0] != "127.0.0.1" or
                                       (event == "socket.bind" and addr[1] != 0)):
            raise PermissionError("only ephemeral loopback sockets")
    if event in ("socket.getaddrinfo", "socket.gethostbyname", "socket.gethostbyaddr"):
        if args[0] != "127.0.0.1":
            raise PermissionError("no name service")
    if event == "open" and isinstance(args[0], str):
        if ".ssh" in Path(args[0]).parts:
            raise PermissionError("no SSH files")


sys.addaudithook(guard)

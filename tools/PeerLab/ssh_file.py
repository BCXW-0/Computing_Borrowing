"""Loopback-only SSH file subsystem. No shell, SFTP, forwarding or local SSH state."""
import asyncio
from contextlib import asynccontextmanager
import socket

import asyncssh

from protocol import HOST, MAX_FRAME, Refused, require

SUBSYSTEM = "peerlab-file-v1"
COMMON = dict(config=None, encoding=None, family=socket.AF_INET, agent_forwarding=False,
              gss_kex=False, gss_auth=False, host_based_auth=False, kbdint_auth=False,
              public_key_auth=True, password_auth=False, x509_trusted_certs=None,
              x509_trusted_cert_paths=[], compression_algs=["none"], login_timeout=3)


def packet(frame):
    require(0 < len(frame) <= MAX_FRAME, "SSH frame")
    return len(frame).to_bytes(4) + frame


class FileSession(asyncssh.SSHServerSession):
    def __init__(self, server):
        self.server = server
        self.buffer = bytearray()

    def connection_made(self, chan):
        self.chan = chan

    def subsystem_requested(self, subsystem):
        return subsystem == SUBSYSTEM

    def data_received(self, data, datatype):
        self.buffer.extend(data)
        try:
            require(datatype is None and len(self.buffer) <= MAX_FRAME + 4, "frame")
            if len(self.buffer) < 4:
                return
            n = int.from_bytes(self.buffer[:4])
            require(0 < n <= MAX_FRAME, "size")
            if len(self.buffer) < 4 + n:
                return
            require(len(self.buffer) == 4 + n, "pipelining")
            reply, _, _ = self.server.store.handle(bytes(self.buffer[4:]), "ssh")
            self.buffer.clear()
            self.server.requests += 1
            self.chan.write(packet(reply))
        except Refused:
            self.chan.write(packet(b"!"))
            self.chan.exit(1)


class OnlyFiles(asyncssh.SSHServer):
    def __init__(self, server):
        self.server = server

    def connection_made(self, conn):
        self.conn = conn
        self.server.connections.add(conn)

    def connection_lost(self, exc):
        self.server.connections.discard(self.conn)

    def public_key_auth_supported(self):
        return True

    def validate_public_key(self, username, key):
        return username == "peerlab" and key == self.server.pin

    def session_requested(self):
        return FileSession(self.server) if self.server.store is not None else False


class Listener:
    def __init__(self, key, pin):
        self.key, self.pin = key, pin
        self.connections = set()
        self.requests = 0
        self.store = None

    async def __aenter__(self):
        self.listener = await asyncssh.listen(
            HOST, 0, server_factory=lambda: OnlyFiles(self), server_host_keys=[self.key],
            gss_host=None, rdns_lookup=False, allow_pty=False, x11_forwarding=False,
            allow_scp=False, max_sessions=1, max_startups=2, authorized_client_keys=None,
            **COMMON)
        self.port = self.listener.get_port()
        if self.listener.get_addresses() != [(HOST, self.port)]:
            await self.__aexit__()
            raise Refused("SSH bind")
        return self

    async def __aexit__(self, *_):
        self.listener.close()
        await self.listener.wait_closed()
        connections = list(self.connections)
        for conn in connections:
            conn.close()
        for conn in connections:
            await conn.wait_closed()


@asynccontextmanager
async def file_channel(port, key, pin):
    async with asyncssh.connect(
        HOST, port, local_addr=(HOST, 0), username="peerlab", client_keys=[key],
        known_hosts=([pin], [], []), agent_path=None, agent_identities=None,
        client_host_keysign=False, preferred_auth="publickey", disable_trivial_auth=True,
        pkcs11_provider=None, connect_timeout=3, **COMMON
    ) as conn:
        require(conn.get_extra_info("sockname")[0] == HOST and
                conn.get_extra_info("peername") == (HOST, port), "SSH socket")
        require(conn.get_server_host_key() == pin, "SSH host")
        writer, reader, _ = await conn.open_session(subsystem=SUBSYSTEM, encoding=None)

        async def exchange(frame):
            async with asyncio.timeout(3):
                writer.write(packet(frame))
                await writer.drain()
                n = int.from_bytes(await reader.readexactly(4))
                require(0 < n <= MAX_FRAME, "SSH response size")
                return await reader.readexactly(n)

        try:
            yield exchange
        finally:
            writer.close()
            await writer.wait_closed()

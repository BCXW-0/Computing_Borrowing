"""One scoped ICE socket per approved path. No interface discovery, wildcard bind or public TCP."""
import asyncio
import datetime as dt
import ipaddress
import os
import re
import ssl
import struct
import time
from contextlib import suppress

from aioice import Candidate, Connection
from aioice.candidate import candidate_foundation, candidate_priority
from aioquic.asyncio.protocol import QuicConnectionProtocol
from aioquic.buffer import Buffer
from aioquic.quic.configuration import QuicConfiguration
from aioquic.quic.connection import QuicConnection
from aioquic.quic.packet import pull_quic_header
from cryptography import x509
from cryptography.hazmat.primitives import hashes, serialization
from cryptography.hazmat.primitives.asymmetric import ec, x25519
from cryptography.hazmat.primitives.ciphers.aead import AESGCM
from cryptography.hazmat.primitives.kdf.hkdf import HKDF

from model import LIMIT, check, digest

PRIVATE = tuple(ipaddress.ip_network(s) for s in ("10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16"))
U32 = struct.Struct("!I")


class NetworkLoop(asyncio.SelectorEventLoop):
    """Local clock for QUIC pacing. Do not change the global Windows timer period."""
    def __init__(self):
        super().__init__()
        self._clock_resolution = time.get_clock_info("perf_counter").resolution

    def time(self):
        return time.perf_counter()


def loop_factory():
    return NetworkLoop() if os.name == "nt" else asyncio.new_event_loop()


class Session:
    """Public keys exchanged ONLY through the existing authenticated LAR pair."""
    def __init__(self, plan):
        self.private = x25519.X25519PrivateKey.generate()
        self.public = self.private.public_key().public_bytes_raw()
        self.scope = bytes.fromhex(digest(plan.data()))

    def pair(self, other):
        check(len(other) == 32 and other != self.public and not hasattr(self, "box"), "identity")
        shared = self.private.exchange(x25519.X25519PublicKey.from_public_bytes(other))
        self.box = AESGCM(HKDF(algorithm=hashes.SHA256(), length=32, salt=self.scope,
                               info=b"js24:upload:v4").derive(shared))
        del self.private

    def wrap(self, label, plain):
        nonce = os.urandom(12)
        return nonce + self.box.encrypt(nonce, plain, self.scope + label.encode("ascii"))

    def unwrap(self, label, data):
        return self.box.decrypt(data[:12], data[12:], self.scope + label.encode("ascii"))


class Pipe:
    def __init__(self, session, label, reader, writer):
        self.session, self.label, self.reader, self.writer = session, label, reader, writer
        self.n = 0

    def context(self):
        self.n += 1
        return f"{self.label}/{self.n}"

    async def write(self, data):
        frame = self.session.wrap(self.context(), data)
        self.writer.write(U32.pack(len(frame)) + frame)
        await self.writer.drain()

    async def read(self, cap=LIMIT+64):
        n, = U32.unpack(await self.reader.readexactly(4))
        check(28 < n <= cap+28, "length")
        return self.session.unwrap(self.context(), await self.reader.readexactly(n))


def cert_pair():
    key = ec.generate_private_key(ec.SECP256R1())
    name = x509.Name([x509.NameAttribute(x509.NameOID.COMMON_NAME, "peer.invalid")])
    now = dt.datetime.now(dt.timezone.utc)
    cert = (x509.CertificateBuilder().subject_name(name).issuer_name(name).public_key(key.public_key())
            .serial_number(x509.random_serial_number()).not_valid_before(now-dt.timedelta(minutes=10))
            .not_valid_after(now+dt.timedelta(hours=9))
            .add_extension(x509.SubjectAlternativeName([x509.DNSName("peer.invalid")]), False)
            .sign(key, hashes.SHA256()))
    return key, cert


class BoundIce(Connection):
    async def gather(self, own):
        # Pinned aioice 0.10.2 adapter: restrict gathering and inbound packets to the grant.
        self._local_candidates_start = True
        self._local_candidates = await self.get_component_candidates(1, [own], timeout=2)
        self._local_candidates_end = True
        if not self._protocols:
            raise OSError("bind")
        self.allowed = set()
        for protocol in self._protocols:
            handle = protocol.datagram_received

            def restricted(data, source, receive=handle):
                if source[:2] in self.allowed:
                    receive(data, source)
            protocol.datagram_received = restricted

    async def shutdown(self):
        for pair in self._check_list:
            if pair.task and not pair.task.done():
                pair.task.cancel()
        await self.close()


class Nominated:
    def __init__(self, pair):
        self.pair = pair

    def sendto(self, data, addr):
        check(addr == self.pair.remote_addr, "migration")
        self.pair.protocol.transport.sendto(data, addr)


class Path:
    """Address literals are a local allowlist. The peer cannot cause arbitrary dials."""
    def __init__(self, label, own, peer, *, stun=None, loop=False):
        a, b = ipaddress.ip_address(own), ipaddress.ip_address(peer)
        check(label in ("lan", "ipv6", "ice", "tcp") and a.version == b.version
              and (a.version == 6) == (label == "ipv6"), "family")
        for addr in (a, b):
            check(not (addr.is_link_local or addr.is_multicast or addr.is_unspecified or addr.is_reserved
                       and not addr.is_loopback or "%" in str(addr)), "address")
        if loop:
            check(a.is_loopback and b.is_loopback and
                  (not stun or ipaddress.ip_address(stun[0]).is_loopback), "loopback")
        elif label == "ipv6":
            check(all(addr.is_global or addr in ipaddress.ip_network("fc00::/7")
                      for addr in (a, b)), "IPv6")
        elif label == "ice":
            check(any(a in n for n in PRIVATE) and b.is_global and stun and
                  ipaddress.IPv4Address(stun[0]).is_global and not ipaddress.IPv4Address(stun[0]).is_multicast
                  and 1024 <= stun[1] <= 65535, "STUN scope")
        else:
            check(all(any(addr in n for n in PRIVATE) for addr in (a, b)), "trusted private address")
        check((label == "ice") == bool(stun), "no implicit STUN")
        self.label, self.own, self.peer, self.stun = label, str(a), str(b), stun
        self.ice = self.server = self.writer = self.quic = self.reader_task = None
        self.closed = False

    def accepted(self, reader, writer):
        if self.label == "tcp" and writer.get_extra_info("peername")[0] != self.peer:
            writer.close()
            return
        if self.incoming.done() or self.closed:
            writer.close()
            return
        self.writer = writer
        self.incoming.set_result((reader, writer))

    async def gather(self, client):
        self.client = client
        self.incoming = asyncio.get_running_loop().create_future()
        if self.label == "tcp":
            if client:
                return {"ip": self.own}
            self.server = await asyncio.start_server(self.accepted, self.own, 0, backlog=1)
            return {"ip": self.own, "port": self.server.sockets[0].getsockname()[1]}
        self.ice = BoundIce(ice_controlling=client, stun_server=self.stun)
        await self.ice.gather(self.own)
        kind = "srflx" if self.stun else "host"
        offers = [c for c in self.ice.local_candidates if c.type == kind]
        if not offers:
            raise OSError("no candidate")
        c = offers[0]
        doc = dict(ip=c.host, port=c.port, user=self.ice.local_username, pwd=self.ice.local_password)
        if not client:
            self.key, self.cert = cert_pair()
            doc["cert"] = self.cert.public_bytes(serialization.Encoding.PEM).decode("ascii")
        return doc

    async def connect(self, session, doc):
        if doc["ip"] != self.peer:
            raise ConnectionError("not allowed")
        if self.client or self.ice:
            port = doc["port"]
            check(type(port) is int and 1024 <= port <= 65535, "port")
        if self.ice:
            check(re.fullmatch(r"[A-Za-z0-9+/]{4,32}", doc["user"])
                  and re.fullmatch(r"[A-Za-z0-9+/]{22,64}", doc["pwd"]), "ICE")
            self.ice.remote_username, self.ice.remote_password = doc["user"], doc["pwd"]
            kind = "srflx" if self.stun else "host"
            self.ice.allowed.add((self.peer, port))
            await self.ice.add_remote_candidate(Candidate(candidate_foundation(kind, "udp", self.peer),
                1, "udp", candidate_priority(1, kind), self.peer, port, kind))
            await self.ice.add_remote_candidate(None)
            await self.ice.connect()
            pair = self.ice._nominated[1]
            check(pair.remote_addr == (self.peer, port), "unexpected ICE pair")
            await self.open_quic(pair, doc)
        elif self.client:
            self.accepted(*await asyncio.open_connection(self.peer, port, local_addr=(self.own, 0)))
        rd, wr = await self.incoming
        if self.server:
            self.server.close()
        pipe = Pipe(session, self.label, rd, wr)
        if self.client:
            await pipe.write(b"JS24-up")
            check(await pipe.read(16) == b"JS24-ok", "peer")
        else:
            check(await pipe.read(16) == b"JS24-up", "peer")
            await pipe.write(b"JS24-ok")
        return pipe

    async def open_quic(self, pair, doc):
        config = QuicConfiguration(is_client=self.client, alpn_protocols=["js24-up-4"],
            idle_timeout=180, max_datagram_size=1200, max_data=4 << 20, max_stream_data=4 << 20,
            congestion_control_algorithm="cubic", migrate_to_preferred_address=False)
        cid = None
        if self.client:
            config.server_name = "peer.invalid"
            config.cadata = doc["cert"].encode("ascii")
            config.verify_mode = ssl.CERT_REQUIRED
        else:
            config.private_key, config.certificate = self.key, self.cert
            first = await self.ice.recv()
            cid = pull_quic_header(Buffer(data=first), host_cid_length=8).destination_cid
        conn = QuicConnection(configuration=config, original_destination_connection_id=cid)
        q = self.quic = QuicConnectionProtocol(conn, stream_handler=self.accepted)
        q.connection_made(Nominated(pair))
        if self.client:
            q.connect(pair.remote_addr)
        else:
            q.datagram_received(first, pair.remote_addr)

        async def pump():
            while True:
                q.datagram_received(await self.ice.recv(), pair.remote_addr)
        self.reader_task = asyncio.create_task(pump())
        if self.client:
            await q.wait_connected()
            self.accepted(*await q.create_stream())

    async def close(self):
        self.closed = True
        if self.server:
            self.server.close()
        if self.writer:
            self.writer.close()
        if self.quic:
            self.quic.close()
            if self.quic._timer:
                self.quic._timer.cancel()
            if self.quic._transmit_task:
                self.quic._transmit_task.cancel()
        if self.reader_task:
            self.reader_task.cancel()
            with suppress(asyncio.CancelledError, ConnectionError):
                await self.reader_task
        if self.ice:
            await self.ice.shutdown()
        elif self.writer:
            with suppress(OSError, TimeoutError):
                await asyncio.wait_for(self.writer.wait_closed(), 1)
        if self.server:
            await asyncio.wait_for(self.server.wait_closed(), 2)

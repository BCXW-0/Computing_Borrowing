"""Real aioice nomination over loopback. No interface discovery or default servers."""
import asyncio
from collections import Counter
from contextlib import asynccontextmanager

from aioice import Connection, Candidate, stun
from aioice.candidate import candidate_foundation, candidate_priority
from aioice.ice import StunProtocol

from protocol import HOST, require

ICE_BUDGET = 1.15


async def bind(protocol):
    await asyncio.get_running_loop().create_datagram_endpoint(
        lambda: protocol, local_addr=(HOST, 0))
    addr = protocol.transport.get_extra_info("sockname")
    require(addr[0] == HOST and addr[1] > 0, "UDP bind")
    return addr


class Socket(asyncio.DatagramProtocol):
    def __init__(self, receive):
        self.datagram_received = receive
        self.closed = asyncio.Event()
        self.transport = None

    def connection_made(self, transport):
        self.transport = transport

    def connection_lost(self, exc):
        self.closed.set()

    async def close(self):
        if self.transport:
            self.transport.close()
            await self.closed.wait()


class Gateway:
    """LAN envelope contains a 2-byte port. Only WAN sockets emit bare packets.

    Stable: endpoint-independent mapping with address/port-dependent filtering.
    Dependent: separate mappings for the two destinations (STUN and peer).
    """

    def __init__(self, dependent):
        self.count = Counter()
        self.lan = Socket(self.outbound)
        self.stun = Socket(self.reflect)
        self.mapping = Socket(lambda data, src: self.inbound(self.mapping, data, src))
        self.peer_mapping = (Socket(lambda data, src: self.inbound(self.peer_mapping, data, src))
                             if dependent else self.mapping)
        self.sockets = list(dict.fromkeys([self.lan, self.stun, self.mapping, self.peer_mapping]))
        self.allowed = set()
        self.first_drop = asyncio.Event()
        self.peer = None

    async def start(self, inner):
        self.inner = inner
        for sock in self.sockets:
            sock.addr = await bind(sock)

    def outbound(self, data, source):
        if source != self.inner or not 2 < len(data) <= 1402:
            return
        dst = (HOST, int.from_bytes(data[:2]))
        if dst == self.stun.addr:
            sock = self.mapping
        elif dst == self.peer:
            sock = self.peer_mapping
            self.count["peer_out"] += 1
        else:
            return
        self.allowed.add((sock.addr, dst))
        sock.transport.sendto(data[2:], dst)

    def inbound(self, sock, data, source):
        if (sock.addr, source) not in self.allowed:
            self.count["filtered"] += 1
            self.first_drop.set()
            return
        if source == self.peer:
            self.count["peer_in"] += 1
        self.lan.transport.sendto(source[1].to_bytes(2) + data, self.inner)

    def reflect(self, data, source):
        # A separate STUN socket reports only the actual source tuple it observed.
        if source != self.mapping.addr:
            return
        q = stun.parse_message(data)
        if q.message_class == stun.Class.REQUEST and q.message_method == stun.Method.BINDING:
            r = stun.Message(stun.Method.BINDING, stun.Class.RESPONSE,
                             transaction_id=q.transaction_id)
            r.attributes["XOR-MAPPED-ADDRESS"] = source
            self.stun.transport.sendto(bytes(r), source)
            self.count["bindings"] += 1

    async def close(self):
        for sock in self.sockets:
            await sock.close()


class Wire(StunProtocol):
    """Adapt only the UDP edge. aioice runs the ICE checklist and selects the pair."""

    def __init__(self, receiver, gateway):
        super().__init__(receiver)
        self.gateway = gateway
        self.peer = None
        self.stats = Counter()

    def emit(self, data, addr):
        if self.gateway:
            require(addr in (self.peer, self.gateway.stun.addr), "non-lab destination")
            self.transport.sendto(addr[1].to_bytes(2) + data, self.gateway.lan.addr)
        else:
            require(self.peer and addr == self.peer, "non-lab destination")
            self.transport.sendto(data, addr)

    def send_stun(self, message, addr):
        self.stats["stun_out"] += 1
        self.emit(bytes(message), addr)

    async def send_data(self, data, addr):
        require(len(data) <= 1200, "UDP size")
        self.stats["app_out"] += 1
        self.emit(data, addr)

    def datagram_received(self, data, addr):
        if self.gateway:
            if addr != self.gateway.lan.addr or len(data) <= 2:
                return
            addr, data = (HOST, int.from_bytes(data[:2])), data[2:]
            if addr == self.gateway.stun.addr:
                return super().datagram_received(data, addr)
        if addr != self.peer:
            return
        # Application frames always start with the Ed25519 signature length.
        if data.startswith(b"\x00\x53"):
            self.stats["app_in"] += 1
            self.receiver.data_received(data, 1)
            return
        try:
            msg = stun.parse_message(data)
            if "MESSAGE-INTEGRITY" not in msg.attributes:
                return
            password = (self.receiver.local_password if msg.message_class == stun.Class.REQUEST
                        else self.receiver.remote_password)
            stun.parse_message(data, integrity_key=password.encode("ascii"))
        except ValueError:
            return
        self.stats["stun_in"] += 1
        super().datagram_received(data, addr)


def candidate(addr, kind):
    return Candidate(foundation=candidate_foundation(kind, "udp", HOST),
                     component=1, transport="udp", priority=candidate_priority(1, kind),
                     host=addr[0], port=addr[1], type=kind)


class LocalICE(Connection):
    # aioice 0.10.2 adapter. Never call its default NIC enumerator.
    async def prepare(self, gateway):
        self.gateway = gateway
        self.wire = Wire(self, gateway)
        self.inner = await bind(self.wire)
        self._protocols.append(self.wire)
        self.wire.local_candidate = candidate(self.inner, "host")
        self._local_candidates = [self.wire.local_candidate]
        self.exposed = self.inner
        if gateway:
            await gateway.start(self.inner)
            req = stun.Message(stun.Method.BINDING, stun.Class.REQUEST)
            response, source = await self.wire.request(req, gateway.stun.addr, retransmissions=1)
            self.exposed = response.attributes["XOR-MAPPED-ADDRESS"]
            require(source == gateway.stun.addr and self.exposed == gateway.mapping.addr
                    and self.exposed != self.inner, "STUN mapping")
            self._local_candidates.append(candidate(self.exposed, "srflx"))
        self._local_candidates_start = self._local_candidates_end = True

    def offer(self):
        return dict(port=self.exposed[1], ufrag=self.local_username, pwd=self.local_password)

    async def negotiate(self, doc):
        self.remote_username, self.remote_password = doc["ufrag"], doc["pwd"]
        addr = (HOST, doc["port"])
        self.wire.peer = addr
        if self.gateway:
            self.gateway.peer = addr
        await self.add_remote_candidate(candidate(addr, "srflx" if self.gateway else "host"))
        await self.add_remote_candidate(None)
        try:
            async with asyncio.timeout(ICE_BUDGET):
                # Observe a rejected inbound check before the receiver opens its filter.
                if self.gateway and not self.ice_controlling:
                    await self.gateway.first_drop.wait()
                await self.connect()
        except (TimeoutError, ConnectionError):
            await self.stop_checks()
            return False
        require(self._nominated[1].remote_addr == addr, "unexpected nomination")
        return True

    async def stop_checks(self):
        # Cancelling connect() alone leaves aioice checker tasks retransmitting.
        tasks = [pair.task for pair in self._check_list if pair.task]
        for task in tasks:
            task.cancel()
        await asyncio.gather(*tasks, return_exceptions=True)

    def evidence(self):
        result = dict(inner=self.inner[1], advertised=self.exposed[1],
                      nominated=self._nominated[1].remote_addr[1] if self._nominated else None,
                      **self.wire.stats)
        if self.gateway:
            result.update(self.gateway.count)
            result["peer_mapping"] = self.gateway.peer_mapping.addr[1]
            result["stun_port"] = self.gateway.stun.addr[1]
            result["lan_port"] = self.gateway.lan.addr[1]
        return result


@asynccontextmanager
async def local_ice(mode, sender):
    if mode == "ssh":
        yield None
        return
    gateway = Gateway(mode == "dependent") if mode in ("nat", "dependent") else None
    conn = LocalICE(ice_controlling=sender, use_ipv6=False)
    try:
        await conn.prepare(gateway)
        yield conn
    finally:
        await conn.stop_checks()
        await conn.close()
        if gateway:
            await gateway.close()

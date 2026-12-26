#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""altctrl_fake_device.py - a software stand-in for an AltCtrl ESP32.

Speaks protocol v1 (see /PROTOCOL.md) well enough to exercise the whole Unity side without any
hardware: 1 Hz ANNOUNCE, CLAIM/ACK/BUSY, a RELIABLE SCHEMA with retransmits, 2 Hz HEARTBEAT, a
binary INPUT stream, RELEASE, and a 2.5 s peer-heartbeat timeout. OUTPUT packets are decoded and
the `led` value is printed, so the downlink can be watched too (in software only: this says nothing
about real hardware).

It also carries three fault injectors that real hardware will never produce on demand, and which
are the only reproducible evidence for the "late/stale packets are dropped by seq" and "a bad
schema is refused" behaviours:

    --no-schema           never send SCHEMA          -> Unity's 3 s schema wait must time out
    --bad-hash-every N    every Nth INPUT gets a wrong schemaHash -> must be dropped, values hold
    --stale-seq           periodically replay an old data seq     -> must be dropped, values hold

Python 3.8+, standard library only.

    python Tools/altctrl_fake_device.py --role test_device --rate 30
    python Tools/altctrl_fake_device.py --role test_device --bind 127.0.0.1   # local-only test

!! READ THIS BEFORE RUNNING IT ON THE SAME MACHINE AS UNITY !!
Unity's discovery socket is bound to 0.0.0.0:47600 with SO_REUSEADDR, and Unity's CLAIM is a
UNICAST to <device ip>:47600. PROTOCOL.md 2.2 says it plainly: a unicast datagram addressed to a
port several SO_REUSEADDR sockets share is delivered to exactly one of them, and which one is
unspecified. So this script binds a CONCRETE local IPv4 by default (never 0.0.0.0) - Windows
prefers the socket with the more specific bind address, which is the only stable way to coexist.
If you still see "pressed Assign, stuck on claiming, times out after 1.5 s with nothing in the
log", the unicast went to Unity: run this script on a second machine on the LAN instead.
"""

import argparse
import math
import random
import socket
import struct
import sys
import time

PROTOCOL_VERSION = 1
PORT = 47600
HEADER_SIZE = 12
MAX_PACKET = 1200

MSG_ANNOUNCE = 0x01
MSG_CLAIM = 0x02
MSG_ACK = 0x03
MSG_BUSY = 0x04
MSG_RELEASE = 0x05
MSG_SCHEMA = 0x06
MSG_HEARTBEAT = 0x08
MSG_INPUT = 0x10
MSG_OUTPUT = 0x11

FLAG_RELIABLE = 0x01
FLAG_JSON = 0x02
FLAG_RETRANSMIT = 0x04

ANNOUNCE_INTERVAL = 1.0
HEARTBEAT_INTERVAL = 0.5
SESSION_TIMEOUT = 2.5
CONTROL_RETRY = 0.2
CONTROL_MAX_RETRIES = 5

TYPE_CODES = {"u8": 1, "i8": 2, "u16": 3, "i16": 4, "u32": 5, "i32": 6, "f32": 7, "bool": 8}
TYPE_SIZES = {1: 1, 2: 1, 3: 2, 4: 2, 5: 4, 6: 4, 7: 4, 8: 1}

# Same three fields, in the same order, as examples/SensorStream - so a slot assigned to a real
# device and one assigned to this script read identically.
INPUTS = [
    {"name": "wave", "type": "f32", "rate": 30, "min": -1.0, "max": 1.0, "unit": "norm"},
    {"name": "btn", "type": "bool", "rate": 30, "min": 0.0, "max": 1.0, "unit": ""},
    {"name": "touch", "type": "u16", "rate": 30, "min": 0.0, "max": 100.0, "unit": "raw"},
]
OUTPUTS = [{"name": "led", "type": "u8"}]


def fnv1a(data):
    """FNV-1a 32 over ASCII bytes (PROTOCOL.md 7.3)."""
    h = 0x811C9DC5
    for b in bytearray(data):
        h ^= b
        h = (h * 0x01000193) & 0xFFFFFFFF
    return h


def canonical_string(role, inputs, outputs):
    def part(fields):
        return ",".join("%s:%d" % (f["name"], TYPE_CODES[f["type"]]) for f in fields)
    return "%s|%s|%s" % (role, part(inputs), part(outputs))


def schema_hash(role, inputs, outputs):
    return fnv1a(canonical_string(role, inputs, outputs).encode("ascii"))


def write_header(msg_type, seq, session_id, flags):
    return struct.pack("<BBBBIHBB", 0x41, 0x43, PROTOCOL_VERSION, msg_type,
                       seq & 0xFFFFFFFF, session_id & 0xFFFF, flags, 0)


def parse_header(data):
    if len(data) < HEADER_SIZE:
        return None
    magic0, magic1, version, msg_type, seq, session_id, flags, _res = struct.unpack(
        "<BBBBIHBB", data[:HEADER_SIZE])
    if magic0 != 0x41 or magic1 != 0x43 or version != PROTOCOL_VERSION:
        return None
    return {"type": msg_type, "seq": seq, "session": session_id, "flags": flags}


def json_get_string(text, key):
    """Good enough for the flat control payloads of PROTOCOL.md 6.0."""
    needle = '"%s":"' % key
    at = text.find(needle)
    if at < 0:
        return None
    at += len(needle)
    end = text.find('"', at)
    if end < 0:
        return None
    return text[at:end]


def detect_local_ipv4():
    """The address of the interface that would reach the internet. No packet is sent."""
    probe = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    try:
        probe.connect(("8.8.8.8", 80))
        return probe.getsockname()[0]
    except Exception:
        return "127.0.0.1"
    finally:
        probe.close()


def directed_broadcast(local_ip):
    """PROTOCOL.md 2.3: localIP | ~mask. Python cannot read the netmask portably, so assume the
    /24 that a home LAN almost always is; anything else should pass --broadcast."""
    if local_ip == "127.0.0.1":
        return "127.0.0.1"
    parts = local_ip.split(".")
    if len(parts) != 4:
        return "255.255.255.255"
    return "%s.%s.%s.255" % (parts[0], parts[1], parts[2])


class FakeDevice(object):
    def __init__(self, args):
        self.args = args
        self.role = args.role
        self.name = args.name
        self.device_id = args.device_id
        self.rate = max(0, args.rate)
        self.hash = schema_hash(self.role, INPUTS, OUTPUTS)

        self.control_seq = 1
        self.data_seq = 1 if args.data_seq_start is None else args.data_seq_start
        self.session_id = 0
        self.claimed = False
        self.owner = ""
        self.owner_addr = None
        self.last_peer_heartbeat = 0.0
        self.last_heartbeat_sent = 0.0
        self.last_announce = 0.0
        self.last_input = 0.0
        self.started = time.time()

        # dedup ring: (ip, port, msgType, seq) -> (at, ack_json, ack_header_session)
        self.dedup = []

        # reliable send slot
        self.rel = None

        self.input_count = 0
        self.claim_seen = False

        # OUTPUT receive state; reset for every session
        self.last_output_seq = None
        self.led_logged = None
        self.led_logged_at = 0.0

        self.sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        self.sock.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        self.sock.setsockopt(socket.SOL_SOCKET, socket.SO_BROADCAST, 1)
        self.sock.bind((args.bind, PORT))
        self.sock.settimeout(0.01)

    # -- helpers ---------------------------------------------------------

    def log(self, text):
        sys.stdout.write("[fake] %s\n" % text)
        sys.stdout.flush()

    def next_control_seq(self):
        seq = self.control_seq
        self.control_seq = (self.control_seq + 1) & 0xFFFFFFFF
        return seq

    def send(self, payload, addr):
        try:
            self.sock.sendto(payload, addr)
        except OSError as ex:
            self.log("send to %s failed: %s" % (addr, ex))

    def uptime_ms(self):
        return int((time.time() - self.started) * 1000.0)

    # -- outbound --------------------------------------------------------

    def send_announce(self):
        body = ('{"deviceId":"%s","role":"%s","status":"%s","protocol":%d,"fw":"0.3.0",'
                '"name":"%s","uptimeMs":%d,"owner":"%s","sessionId":%d}'
                % (self.device_id, self.role, "claimed" if self.claimed else "idle",
                   PROTOCOL_VERSION, self.name, self.uptime_ms(), self.owner, self.session_id))
        packet = write_header(MSG_ANNOUNCE, self.next_control_seq(), 0, FLAG_JSON)
        self.send(packet + body.encode("utf-8"), (self.args.broadcast, PORT))

    def send_ack(self, addr, ack_type, ack_seq, ok, json_session, header_session, msg=""):
        body = ('{"ackType":%d,"ackSeq":%d,"ok":%s,"sessionId":%d,"msg":"%s"}'
                % (ack_type, ack_seq, "true" if ok else "false", json_session, msg))
        packet = write_header(MSG_ACK, self.next_control_seq(), header_session, FLAG_JSON)
        self.send(packet + body.encode("utf-8"), addr)
        return body

    def send_busy(self, addr, ack_seq):
        body = '{"ackSeq":%d,"owner":"%s","reason":"claimed"}' % (ack_seq, self.owner)
        packet = write_header(MSG_BUSY, self.next_control_seq(), 0, FLAG_JSON)
        self.send(packet + body.encode("utf-8"), addr)

    def send_heartbeat(self):
        body = '{"t":%d,"seqAck":0}' % self.uptime_ms()
        packet = write_header(MSG_HEARTBEAT, self.next_control_seq(), self.session_id, FLAG_JSON)
        self.send(packet + body.encode("utf-8"), self.owner_addr)

    def schema_json(self):
        def field(f):
            return ('{"name":"%s","type":"%s","rate":%d,"min":%.6f,"max":%.6f,"unit":"%s"}'
                    % (f["name"], f["type"], f["rate"], f["min"], f["max"], f["unit"]))
        inputs = ",".join(field(f) for f in INPUTS)
        outputs = ",".join('{"name":"%s","type":"%s"}' % (f["name"], f["type"]) for f in OUTPUTS)
        declared = self.args.force_hash if self.args.force_hash else "0x%08X" % self.hash
        return ('{"deviceId":"%s","role":"%s","schemaHash":"%s","inputs":[%s],"outputs":[%s]}'
                % (self.device_id, self.role, declared, inputs, outputs))

    def send_schema(self):
        if self.args.no_schema:
            self.log("SCHEMA suppressed (--no-schema)")
            return
        body = self.schema_json().encode("utf-8")
        seq = self.next_control_seq()
        packet = write_header(MSG_SCHEMA, seq, self.session_id, FLAG_JSON | FLAG_RELIABLE) + body
        self.rel = {"type": MSG_SCHEMA, "seq": seq, "packet": bytearray(packet),
                    "retries": 0, "next": time.time() + CONTROL_RETRY, "addr": self.owner_addr}
        self.send(bytes(packet), self.owner_addr)
        self.log("SCHEMA -> %s:%d (len=%d, hash=0x%08X)"
                 % (self.owner_addr[0], self.owner_addr[1], len(packet), self.hash))

    def tick_reliable(self, now):
        if self.rel is None or now < self.rel["next"]:
            return
        if self.rel["retries"] >= CONTROL_MAX_RETRIES:
            self.log("SCHEMA not acknowledged after %d retries (session continues)"
                     % CONTROL_MAX_RETRIES)
            self.rel = None
            return
        self.rel["packet"][10] |= FLAG_RETRANSMIT      # same seq, byte-identical otherwise
        self.send(bytes(self.rel["packet"]), self.rel["addr"])
        self.rel["retries"] += 1
        self.rel["next"] = now + CONTROL_RETRY

    def pack_input(self, now):
        phase = (now - self.started) % 2.0 / 2.0
        wave = math.sin(phase * 2.0 * math.pi)
        btn = 1 if ((now - self.started) % 4.0) < 2.0 else 0     # square wave
        touch = self.input_count % 101                            # counter

        hash_value = self.hash
        if self.args.bad_hash_every > 0 and (self.input_count % self.args.bad_hash_every) == 0:
            hash_value = (self.hash ^ 0xDEADBEEF) & 0xFFFFFFFF

        return struct.pack("<IfBH", hash_value, wave, btn, touch)

    def send_input(self, now):
        payload = self.pack_input(now)

        seq = self.data_seq
        self.data_seq = (self.data_seq + 1) & 0xFFFFFFFF

        # Replay an old seq every 10th packet. The receiver must drop it by the data-domain
        # monotonic rule (PROTOCOL.md 4.1) and its displayed values must not twitch.
        if self.args.stale_seq and self.input_count > 10 and (self.input_count % 10) == 0:
            seq = (seq - 5) & 0xFFFFFFFF

        packet = write_header(MSG_INPUT, seq, self.session_id, 0) + payload
        self.send(packet, self.owner_addr)
        self.input_count += 1

    # -- inbound ---------------------------------------------------------

    def dedup_find(self, key, now):
        for entry in self.dedup:
            if entry[0] == key and (now - entry[1]) < 3.0:
                return entry
        return None

    def dedup_record(self, key, now, ack_body, ack_header_session):
        self.dedup.append((key, now, ack_body, ack_header_session))
        if len(self.dedup) > 8:
            self.dedup.pop(0)

    def handle(self, data, addr, now):
        header = parse_header(data)
        if header is None:
            return
        body = data[HEADER_SIZE:].decode("utf-8", "replace")

        if header["flags"] & FLAG_RELIABLE:
            key = (addr[0], addr[1], header["type"], header["seq"], header["session"])
            hit = self.dedup_find(key, now)
            if hit is not None:
                packet = write_header(MSG_ACK, self.next_control_seq(), hit[3], FLAG_JSON)
                self.send(packet + hit[2].encode("utf-8"), addr)
                self.log("duplicate 0x%02X seq=%d, re-ACK only" % (header["type"], header["seq"]))
                return

        if header["type"] == MSG_CLAIM:
            self.handle_claim(header, body, addr, now)
        elif header["type"] == MSG_RELEASE:
            if self.session_matches(header, addr):
                ack = self.send_ack(addr, MSG_RELEASE, header["seq"], True, 0, self.session_id)
                self.dedup_record((addr[0], addr[1], MSG_RELEASE, header["seq"], header["session"]), now,
                                  ack, self.session_id)
                self.log("RELEASE from %s:%d" % addr)
                self.end_session("release")
        elif header["type"] == MSG_HEARTBEAT:
            if self.session_matches(header, addr):
                self.last_peer_heartbeat = now
        elif header["type"] == MSG_ACK:
            if self.session_matches(header, addr):
                self.handle_ack(body)
        elif header["type"] == MSG_OUTPUT:
            if self.session_matches(header, addr):
                self.handle_output(data[HEADER_SIZE:], header["seq"], now)

    def handle_output(self, payload, seq, now):
        """OUTPUT = schemaHash (u32) + led (u8). Same checks as the firmware: length, hash, seq."""
        if len(payload) != 5:
            self.log("OUTPUT dropped: %d byte payload, expected 5" % len(payload))
            return
        hash_value, led = struct.unpack("<IB", payload)
        if hash_value != self.hash:
            self.log("OUTPUT dropped: schemaHash 0x%08X != 0x%08X" % (hash_value, self.hash))
            return
        if self.last_output_seq is not None:
            ahead = (seq - self.last_output_seq) & 0xFFFFFFFF
            if ahead == 0 or ahead >= 0x80000000:
                return                         # duplicate or late (PROTOCOL.md 4.1)
        self.last_output_seq = seq

        # A ramp changes up to 60 times a second; print at most twice a second.
        if led != self.led_logged and (now - self.led_logged_at) >= 0.5:
            self.led_logged = led
            self.led_logged_at = now
            self.log("OUTPUT led = %d" % led)

    def session_matches(self, header, addr):
        return (self.claimed and header["session"] != 0 and header["session"] == self.session_id
                and self.owner_addr == addr)

    def handle_claim(self, header, body, addr, now):
        role = json_get_string(body, "role")
        claimer = json_get_string(body, "claimer") or "unknown"
        self.claim_seen = True

        if role != self.role:
            ack = self.send_ack(addr, MSG_CLAIM, header["seq"], False, 0, 0,
                                "role mismatch: device is %s" % self.role)
            self.dedup_record((addr[0], addr[1], MSG_CLAIM, header["seq"], header["session"]), now, ack, 0)
            self.log("CLAIM from %s:%d rejected (role %r)" % (addr[0], addr[1], role))
            return

        if self.claimed and self.owner_addr != addr:
            self.send_busy(addr, header["seq"])
            self.log("BUSY -> %s:%d (owned by %s)" % (addr[0], addr[1], self.owner))
            return

        if not self.claimed:
            self.session_id = random.randint(1, 0xFFFF)
            self.claimed = True
            self.last_peer_heartbeat = now
            self.last_heartbeat_sent = 0.0
            self.last_input = 0.0
            self.input_count = 0
            self.last_output_seq = None
            self.led_logged = None
            self.led_logged_at = 0.0
        self.owner = claimer
        self.owner_addr = addr

        ack = self.send_ack(addr, MSG_CLAIM, header["seq"], True, self.session_id, 0)
        self.dedup_record((addr[0], addr[1], MSG_CLAIM, header["seq"], header["session"]), now, ack, 0)
        self.log("CLAIM from %s:%d claimer=%r -> session %d"
                 % (addr[0], addr[1], claimer, self.session_id))

        # PROTOCOL.md 6.6 note (M3): SCHEMA follows EVERY successful CLAIM ACK.
        self.send_schema()

    def handle_ack(self, body):
        if self.rel is None:
            return
        ack_type = None
        ack_seq = None
        for key in ("ackType", "ackSeq"):
            needle = '"%s":' % key
            at = body.find(needle)
            if at < 0:
                return
            at += len(needle)
            end = at
            while end < len(body) and (body[end].isdigit() or body[end] == "-"):
                end += 1
            try:
                value = int(body[at:end])
            except ValueError:
                return
            if key == "ackType":
                ack_type = value
            else:
                ack_seq = value

        if ack_type == self.rel["type"] and ack_seq == self.rel["seq"]:
            ok = '"ok":true' in body
            self.rel = None
            self.log("SCHEMA acked (ok=%s)" % ok)

    def end_session(self, reason):
        self.claimed = False
        self.session_id = 0
        self.owner = ""
        self.owner_addr = None
        self.rel = None
        self.log("session ended (%s) -> idle" % reason)

    # -- main loop -------------------------------------------------------

    def run(self):
        self.log("bound to %s:%d, role=%r, id=%s, hash=0x%08X, rate=%d Hz"
                 % (self.args.bind, PORT, self.role, self.device_id, self.hash, self.rate))
        self.log("canonical = %s" % canonical_string(self.role, INPUTS, OUTPUTS))
        self.log("announcing to %s:%d" % (self.args.broadcast, PORT))

        period = (1.0 / self.rate) if self.rate > 0 else 0.0
        hinted = False

        while True:
            now = time.time()

            try:
                data, addr = self.sock.recvfrom(2048)
                if len(data) <= MAX_PACKET:
                    self.handle(data, addr, now)
                continue                       # drain the socket before doing timed work
            except socket.timeout:
                pass
            except OSError:
                pass

            now = time.time()

            if not hinted and not self.claim_seen and (now - self.started) > 5.0:
                hinted = True
                self.log("no CLAIM yet. If Unity's panel sits on 'claiming...' and times out, "
                         "the unicast was most likely delivered to Unity's own 0.0.0.0:47600 "
                         "socket - run this script on another machine on the LAN "
                         "(PROTOCOL.md 2.2).")

            if (now - self.last_announce) >= ANNOUNCE_INTERVAL:
                self.last_announce = now
                self.send_announce()

            if self.claimed:
                if (now - self.last_peer_heartbeat) >= SESSION_TIMEOUT:
                    self.end_session("peer heartbeat timeout")
                    continue
                if (now - self.last_heartbeat_sent) >= HEARTBEAT_INTERVAL:
                    self.last_heartbeat_sent = now
                    self.send_heartbeat()
                self.tick_reliable(now)
                if period > 0.0 and (now - self.last_input) >= period:
                    self.send_input(now)
                    self.last_input += period
                    if (now - self.last_input) > period * 4.0:
                        self.last_input = now

            time.sleep(0.002)


def main(argv):
    parser = argparse.ArgumentParser(description="A software AltCtrl device (protocol v1).")
    parser.add_argument("--role", default="fake_wheel", help="role to announce (default: fake_wheel)")
    parser.add_argument("--name", default="Fake-01", help="friendly name")
    parser.add_argument("--device-id", default="FA:CE:00:00:00:01", help="fake MAC address")
    parser.add_argument("--rate", type=int, default=30, help="INPUT packets per second (0 = none)")
    parser.add_argument("--bind", default=None,
                        help="local IPv4 to bind (default: this machine's LAN address; NEVER 0.0.0.0 "
                             "- see the module docstring)")
    parser.add_argument("--broadcast", default=None,
                        help="ANNOUNCE destination (default: the /24 directed broadcast of --bind)")
    parser.add_argument("--no-schema", action="store_true", help="never send SCHEMA")
    parser.add_argument("--bad-hash-every", type=int, default=0, metavar="N",
                        help="corrupt the schemaHash of every Nth INPUT packet")
    parser.add_argument("--stale-seq", action="store_true",
                        help="replay an old data seq every 10th INPUT packet")
    parser.add_argument("--force-hash", default=None, metavar="0xXXXXXXXX",
                        help="declare this schemaHash in SCHEMA instead of the real one "
                             "(exercises the receiver's hash re-check)")
    parser.add_argument("--data-seq-start", type=int, default=None,
                        help="initial data-domain seq (e.g. 2147483650 to test the 2^31 gap rule)")
    args = parser.parse_args(argv[1:])

    if args.bind is None:
        args.bind = detect_local_ipv4()
    if args.bind == "0.0.0.0":
        sys.stderr.write("refusing to bind 0.0.0.0: Unity's discovery socket already owns it and "
                         "unicast delivery would be a coin flip (PROTOCOL.md 2.2).\n")
        return 2
    if args.broadcast is None:
        args.broadcast = directed_broadcast(args.bind)

    try:
        device = FakeDevice(args)
    except OSError as ex:
        sys.stderr.write("could not bind %s:%d - %s\n" % (args.bind, PORT, ex))
        return 1

    try:
        device.run()
    except KeyboardInterrupt:
        sys.stdout.write("\n[fake] stopping\n")
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))

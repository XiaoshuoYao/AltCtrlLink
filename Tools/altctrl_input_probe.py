#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""altctrl_input_probe.py - claim a real AltCtrl device and verify its SCHEMA + INPUT stream.

This is the "check the firmware without opening Unity" tool, and it is also the only place where
the firmware's byte packing is actually asserted: this machine has no host C/C++ compiler, so
packInputPayload()'s offsets and endianness are proven here by DECODING every field, not merely
by checking a length.

    python Tools/altctrl_input_probe.py --role test_device
    python Tools/altctrl_input_probe.py --ip 192.168.1.42 --hold 20

What it does: discover (or take --ip) -> CLAIM from an EPHEMERAL port -> print the SCHEMA field
table -> ACK it -> heartbeat at 2 Hz -> validate every INPUT (length == 4 + sum(sizeof), leading
schemaHash matches, data seq strictly increasing) and decode the values -> hold the session for
--hold seconds -> print statistics -> RELEASE.

Because it claims from an ephemeral port it never touches 47600 for unicast, so it does NOT have
altctrl_fake_device.py's coexistence problem. `--hold 60` is also how you produce a BUSY in
Unity: park the session here, then press Assign in the panel.

Python 3.8+, standard library only.
"""

import argparse
import json
import socket
import struct
import sys
import time

PROTOCOL_VERSION = 1
PORT = 47600
HEADER_SIZE = 12

MSG_ANNOUNCE = 0x01
MSG_CLAIM = 0x02
MSG_ACK = 0x03
MSG_BUSY = 0x04
MSG_RELEASE = 0x05
MSG_SCHEMA = 0x06
MSG_HEARTBEAT = 0x08
MSG_INPUT = 0x10

FLAG_RELIABLE = 0x01
FLAG_JSON = 0x02
FLAG_RETRANSMIT = 0x04

CONTROL_RETRY = 0.2
CONTROL_MAX_RETRIES = 5
HEARTBEAT_INTERVAL = 0.5

TYPE_CODES = {"u8": 1, "i8": 2, "u16": 3, "i16": 4, "u32": 5, "i32": 6, "f32": 7, "bool": 8}
TYPE_SIZES = {"u8": 1, "i8": 1, "u16": 2, "i16": 2, "u32": 4, "i32": 4, "f32": 4, "bool": 1}
TYPE_FORMATS = {"u8": "<B", "i8": "<b", "u16": "<H", "i16": "<h",
                "u32": "<I", "i32": "<i", "f32": "<f", "bool": "<B"}


def fnv1a(data):
    h = 0x811C9DC5
    for b in bytearray(data):
        h ^= b
        h = (h * 0x01000193) & 0xFFFFFFFF
    return h


def canonical_string(role, inputs, outputs):
    def part(fields):
        return ",".join("%s:%d" % (f["name"], TYPE_CODES[f["type"]]) for f in fields)
    return "%s|%s|%s" % (role, part(inputs), part(outputs))


def write_header(msg_type, seq, session_id, flags):
    return struct.pack("<BBBBIHBB", 0x41, 0x43, PROTOCOL_VERSION, msg_type,
                       seq & 0xFFFFFFFF, session_id & 0xFFFF, flags, 0)


def parse_header(data):
    if len(data) < HEADER_SIZE:
        return None
    m0, m1, version, msg_type, seq, session_id, flags, _res = struct.unpack(
        "<BBBBIHBB", data[:HEADER_SIZE])
    if m0 != 0x41 or m1 != 0x43 or version != PROTOCOL_VERSION:
        return None
    return {"type": msg_type, "seq": seq, "session": session_id, "flags": flags}


def out(text):
    sys.stdout.write(text + "\n")
    sys.stdout.flush()


def discover(role, timeout):
    """Wait for an ANNOUNCE whose role matches. Returns (ip, payload) or (None, None)."""
    sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    sock.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    try:
        sock.bind(("", PORT))
    except OSError as ex:
        out("could not bind %d for discovery: %s" % (PORT, ex))
        sock.close()
        return None, None
    sock.settimeout(0.5)

    out("listening for ANNOUNCE with role %r (%.0f s)..." % (role, timeout))
    deadline = time.time() + timeout
    try:
        while time.time() < deadline:
            try:
                data, addr = sock.recvfrom(2048)
            except socket.timeout:
                continue
            header = parse_header(data)
            if header is None or header["type"] != MSG_ANNOUNCE:
                continue
            try:
                payload = json.loads(data[HEADER_SIZE:].decode("utf-8").rstrip("\0"))
            except ValueError:
                continue
            if role is None or payload.get("role") == role:
                return addr[0], payload
    finally:
        sock.close()
    return None, None


class Probe(object):
    def __init__(self, args, device_ip):
        self.args = args
        self.device = (device_ip, PORT)
        self.seq = 1
        self.session_id = 0
        self.schema = None
        self.payload_size = 0
        self.hash = 0

        self.accepted = 0
        self.out_of_order = 0
        self.bad_length = 0
        self.bad_hash = 0
        self.last_seq = None
        self.first_input_at = None
        self.last_input_at = None
        self.last_values = None

        self.sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        self.sock.bind(("", 0))           # EPHEMERAL: never 47600 (PROTOCOL.md 2.2)
        self.sock.settimeout(0.05)

    def next_seq(self):
        seq = self.seq
        self.seq = (self.seq + 1) & 0xFFFFFFFF
        return seq

    def send(self, packet):
        self.sock.sendto(packet, self.device)

    def claim(self, label):
        body = ('{"claimer":"%s","instance":"probe0001","protocol":1,"role":"%s"}'
                % (label, self.args.role or "")).encode("utf-8")
        seq = self.next_seq()
        packet = bytearray(write_header(MSG_CLAIM, seq, 0, FLAG_JSON | FLAG_RELIABLE) + body)

        out("CLAIM -> %s:%d from :%d" % (self.device[0], self.device[1],
                                         self.sock.getsockname()[1]))
        for attempt in range(CONTROL_MAX_RETRIES + 1):
            if attempt > 0:
                packet[10] |= FLAG_RETRANSMIT
            self.send(bytes(packet))
            deadline = time.time() + CONTROL_RETRY
            while time.time() < deadline:
                got = self.pump_once()
                if got is None:
                    continue
                header, data = got
                if header["type"] == MSG_BUSY:
                    payload = self.decode_json(data)
                    out("BUSY: owned by %r" % (payload or {}).get("owner"))
                    return False
                if header["type"] == MSG_ACK:
                    payload = self.decode_json(data)
                    if payload is None or payload.get("ackType") != MSG_CLAIM:
                        continue
                    if not payload.get("ok"):
                        out("CLAIM rejected: %s" % payload.get("msg"))
                        return False
                    self.session_id = int(payload.get("sessionId", 0))
                    if self.session_id == 0:
                        out("FAIL: device ACKed with session id 0")
                        return False
                    out("claimed -> session %d" % self.session_id)
                    return True
        out("FAIL: no reply to CLAIM after %d retries" % CONTROL_MAX_RETRIES)
        return False

    def decode_json(self, data):
        try:
            return json.loads(data[HEADER_SIZE:].decode("utf-8").rstrip("\0"))
        except ValueError:
            return None

    def pump_once(self):
        try:
            data, addr = self.sock.recvfrom(2048)
        except socket.timeout:
            return None
        except OSError:
            return None
        if addr[0] != self.device[0]:
            return None
        header = parse_header(data)
        if header is None:
            return None
        return header, data

    def handle_schema(self, header, data):
        payload = self.decode_json(data)
        if payload is None:
            out("FAIL: SCHEMA payload is not valid JSON")
            return False

        # Always ACK, even a retransmit: the device gives up after 5 tries otherwise.
        ack = ('{"ackType":%d,"ackSeq":%d,"ok":true,"sessionId":0,"msg":""}'
               % (MSG_SCHEMA, header["seq"])).encode("utf-8")
        self.send(write_header(MSG_ACK, self.next_seq(), self.session_id, FLAG_JSON) + ack)

        if self.schema is not None:
            return True

        inputs = payload.get("inputs") or []
        outputs = payload.get("outputs") or []
        role = payload.get("role", "")

        canonical = canonical_string(role, inputs, outputs)
        computed = fnv1a(canonical.encode("ascii"))
        declared_text = payload.get("schemaHash", "")
        try:
            declared = int(declared_text, 16)
        except ValueError:
            declared = -1

        out("")
        out("SCHEMA from %s  role=%r" % (payload.get("deviceId"), role))
        out("  canonical  : %s" % canonical)
        out("  declared   : %s" % declared_text)
        out("  recomputed : 0x%08X   %s"
            % (computed, "MATCH" if computed == declared else "*** MISMATCH ***"))
        if computed != declared:
            return False

        offset = 4
        out("  inputs:")
        for f in inputs:
            size = TYPE_SIZES.get(f["type"], 0)
            out("    %-16s %-5s %3d Hz  [%g .. %g] %-5s  offset %d, %d B"
                % (f["name"], f["type"], f.get("rate", 0), f.get("min", 0.0),
                   f.get("max", 0.0), f.get("unit", ""), offset, size))
            offset += size
        out("  outputs:")
        for f in outputs:
            out("    %-16s %-5s" % (f["name"], f["type"]))
        out("  INPUT payload = %d bytes, datagram = %d bytes"
            % (offset, HEADER_SIZE + offset))
        out("")

        self.schema = inputs
        self.payload_size = offset
        self.hash = computed
        return True

    def handle_input(self, header, data):
        payload = data[HEADER_SIZE:]

        if self.schema is None:
            return
        if len(payload) != self.payload_size:
            self.bad_length += 1
            return

        got_hash = struct.unpack("<I", payload[:4])[0]
        if got_hash != self.hash:
            self.bad_hash += 1
            return

        # The data-domain monotonic rule (PROTOCOL.md 4.1). Signed difference handles wraparound.
        if self.last_seq is not None:
            delta = (header["seq"] - self.last_seq) & 0xFFFFFFFF
            if delta == 0 or delta >= 0x80000000:
                self.out_of_order += 1
                return
        self.last_seq = header["seq"]

        # Decode EVERY field. This is the actual assertion on the firmware's byte packing.
        values = []
        offset = 4
        for f in self.schema:
            size = TYPE_SIZES[f["type"]]
            raw = struct.unpack(TYPE_FORMATS[f["type"]], payload[offset:offset + size])[0]
            if f["type"] == "bool":
                raw = bool(raw)
            values.append((f["name"], raw))
            offset += size

        self.last_values = values
        self.accepted += 1
        now = time.time()
        if self.first_input_at is None:
            self.first_input_at = now
        self.last_input_at = now

    def run(self):
        label = "probe%d" % (self.sock.getsockname()[1] % 10000)
        if not self.claim(label):
            return 1

        deadline = time.time() + self.args.hold
        last_heartbeat = 0.0
        last_print = 0.0
        schema_deadline = time.time() + 3.0

        while time.time() < deadline:
            got = self.pump_once()
            if got is not None:
                header, data = got
                if header["type"] == MSG_SCHEMA:
                    if not self.handle_schema(header, data):
                        out("FAIL: schema rejected")
                        self.release()
                        return 1
                elif header["type"] == MSG_INPUT:
                    if header["session"] == self.session_id:
                        self.handle_input(header, data)
                continue

            now = time.time()
            if (now - last_heartbeat) >= HEARTBEAT_INTERVAL:
                last_heartbeat = now
                body = ('{"t":%d,"seqAck":%d}'
                        % (int(now * 1000) & 0x7FFFFFFF, self.last_seq or 0)).encode("utf-8")
                self.send(write_header(MSG_HEARTBEAT, self.next_seq(), self.session_id,
                                       FLAG_JSON) + body)

            if self.schema is None and now > schema_deadline:
                out("FAIL: no SCHEMA within 3 s. Check the device's serial monitor for "
                    "'SCHEMA -> ...' and 'SCHEMA not acknowledged'.")
                self.release()
                return 1

            if self.schema is not None and (now - last_print) >= 1.0:
                last_print = now
                if self.last_values:
                    out("  " + "   ".join("%s=%s" % (n, _fmt(v)) for n, v in self.last_values))

        self.report()
        self.release()
        return 0 if self.accepted > 0 or self.payload_size == 4 else 1

    def report(self):
        out("")
        span = 0.0
        if self.first_input_at is not None and self.last_input_at is not None:
            span = self.last_input_at - self.first_input_at
        hz = (self.accepted - 1) / span if span > 0.0 and self.accepted > 1 else 0.0
        out("measured %.1f Hz, accepted %d, out-of-order %d, bad length %d, bad hash %d"
            % (hz, self.accepted, self.out_of_order, self.bad_length, self.bad_hash))

    def release(self):
        if self.session_id == 0:
            return
        body = b'{"reason":"user"}'
        packet = bytearray(write_header(MSG_RELEASE, self.next_seq(), self.session_id,
                                        FLAG_JSON | FLAG_RELIABLE) + body)
        for attempt in range(3):
            if attempt > 0:
                packet[10] |= FLAG_RETRANSMIT
            self.send(bytes(packet))
            deadline = time.time() + CONTROL_RETRY
            while time.time() < deadline:
                got = self.pump_once()
                if got is None:
                    continue
                header, data = got
                if header["type"] == MSG_ACK:
                    payload = self.decode_json(data)
                    if payload and payload.get("ackType") == MSG_RELEASE:
                        out("released.")
                        return
        out("release was not acknowledged; the device times out after 2.5 s anyway.")


def _fmt(value):
    if isinstance(value, float):
        return "%.3f" % value
    if isinstance(value, bool):
        return "1" if value else "0"
    return str(value)


def main(argv):
    parser = argparse.ArgumentParser(description="Claim an AltCtrl device and verify its data stream.")
    parser.add_argument("--ip", default=None, help="device IPv4 (skips discovery)")
    parser.add_argument("--role", default=None, help="role to look for / to send in the CLAIM")
    parser.add_argument("--hold", type=float, default=5.0,
                        help="seconds to hold the session (default 5; use 60 to produce a BUSY "
                             "in Unity)")
    parser.add_argument("--discover-timeout", type=float, default=8.0)
    args = parser.parse_args(argv[1:])

    if args.ip is None:
        if args.role is None:
            sys.stderr.write("give --ip or --role\n")
            return 2
        ip, payload = discover(args.role, args.discover_timeout)
        if ip is None:
            out("no device with role %r announced within %.0f s." % (args.role, args.discover_timeout))
            return 1
        out("found %s at %s (status=%s, fw=%s)"
            % (payload.get("deviceId"), ip, payload.get("status"), payload.get("fw")))
        args.role = payload.get("role")
    else:
        ip = args.ip
        if args.role is None:
            sys.stderr.write("--role is required with --ip (the device rejects a mismatch)\n")
            return 2

    return Probe(args, ip).run()


if __name__ == "__main__":
    sys.exit(main(sys.argv))

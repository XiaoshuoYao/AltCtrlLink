#!/usr/bin/env python3
"""Control-plane checks against a real AltCtrl device: dedup, BUSY, and shared-port listening.

Standard library only, Python 3.8+. Run against a real board or the software device.

    python Tools/altctrl_session_probe.py listen
    python Tools/altctrl_session_probe.py dedup --ip 192.168.1.42 --role test_device
    python Tools/altctrl_session_probe.py busy  --ip 192.168.1.42 --role test_device

Each subcommand prints PASS or FAIL and exits 0 or 1, so it can be used in a script.
See Tools/README.md for the pass criteria in prose.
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

FLAG_RELIABLE = 0x01
FLAG_JSON = 0x02
FLAG_RETRANSMIT = 0x04


def out(text):
    sys.stdout.write(text + "\n")
    sys.stdout.flush()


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


def payload_json(data):
    try:
        return json.loads(data[HEADER_SIZE:].decode("utf-8", "replace"))
    except ValueError:
        return {}


class Claimer(object):
    """A second claimer: an ephemeral source port is exactly what makes it 'another instance'."""

    def __init__(self, ip, role, label="py-probe"):
        self.ip = ip
        self.role = role
        self.label = label
        self.sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        self.sock.bind(("", 0))
        self.sock.settimeout(2.0)
        self.unreachable = False

    def close(self):
        self.sock.close()

    def send(self, msg_type, seq, session_id, flags, obj):
        body = json.dumps(obj, separators=(",", ":")).encode("utf-8")
        self.sock.sendto(write_header(msg_type, seq, session_id, flags) + body, (self.ip, PORT))

    def claim(self, seq, retransmit=False):
        flags = FLAG_RELIABLE | FLAG_JSON | (FLAG_RETRANSMIT if retransmit else 0)
        self.send(MSG_CLAIM, seq, 0, flags,
                  {"claimer": self.label, "instance": "0xprobe", "protocol": PROTOCOL_VERSION,
                   "role": self.role})

    def release(self, seq, session_id):
        self.send(MSG_RELEASE, seq, session_id, FLAG_RELIABLE | FLAG_JSON, {"reason": "user"})

    def reply(self, ack_type, ack_seq):
        """Wait for the correlated ACK or BUSY, ignoring concurrent SCHEMA/INPUT/HEARTBEAT."""
        deadline = time.monotonic() + 2.0
        while True:
            remaining = deadline - time.monotonic()
            if remaining <= 0:
                return None
            self.sock.settimeout(remaining)
            try:
                data, addr = self.sock.recvfrom(2048)
            except socket.timeout:
                return None
            except ConnectionResetError:
                self.unreachable = True
                return None
            if addr[0] != self.ip or addr[1] != PORT:
                continue
            header = parse_header(data)
            if header is None or header["type"] not in (MSG_ACK, MSG_BUSY):
                continue
            body = payload_json(data)
            if not isinstance(body, dict) or body.get("ackSeq") != ack_seq:
                continue
            if header["type"] == MSG_ACK and body.get("ackType") != ack_type:
                continue
            if header["type"] == MSG_BUSY and ack_type != MSG_CLAIM:
                continue
            header["json"] = body
            return header


def describe(reply):
    if reply is None:
        return "no reply (timeout)"
    return "type=0x%02X  hdrSession=%d  %s" % (
        reply["type"], reply["session"], json.dumps(reply["json"], separators=(",", ":")))


# ---------------------------------------------------------------- subcommands


def cmd_listen(args):
    """Bind 47600 alongside whatever else is already listening, and print ANNOUNCEs.

    This is the multi-listener check: it proves the discovery socket really does share the port,
    so several Unity instances on one machine each see every device.
    """
    sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    sock.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    try:
        sock.bind(("", PORT))
    except OSError as exc:
        out("FAIL  cannot bind UDP %d: %s" % (PORT, exc))
        out("      Something holds the port without SO_REUSEADDR.")
        return 1
    sock.settimeout(args.timeout)

    out("listening on UDP %d for %d announcement(s)..." % (PORT, args.count))
    seen = 0
    try:
        while seen < args.count:
            try:
                data, addr = sock.recvfrom(2048)
            except socket.timeout:
                out("")
                out("FAIL  nothing arrived within %.1f s." % args.timeout)
                out("      Check: firewall (allow on Private networks), the board is powered,")
                out("      and that this machine shares a subnet with it.")
                return 1
            header = parse_header(data)
            if header is None or header['type'] != MSG_ANNOUNCE:
                continue
            seen += 1
            out("  %-21s %4d bytes  %s" % ("%s:%d" % addr, len(data),
                                           json.dumps(payload_json(data), separators=(",", ":"))))
    finally:
        sock.close()

    out("")
    out("PASS  %d announcement(s) received." % seen)
    out("      Run this WHILE Unity's Device Browser is open: both must keep counting.")
    return 0


def cmd_dedup(args):
    """Retransmitting a CLAIM with the same seq must re-ACK, not create a second session.

    Must be run against an IDLE device. On a claimed one the BUSY branch deliberately records
    nothing in the dedup table, so a retransmit just produces another BUSY.
    """
    probe = Claimer(args.ip, args.role, args.label)
    granted = None          # set once the device hands us a session, so finally can give it back
    try:
        probe.claim(seq=7)
        first = probe.reply(MSG_CLAIM, 7)
        out("first  CLAIM seq=7               -> %s" % describe(first))

        if first is None or first["type"] != MSG_ACK:
            out("")
            out("FAIL  expected an ACK (0x03) to the first CLAIM.")
            if probe.unreachable:
                out("      The host answered with ICMP port-unreachable: nothing is listening on")
                out("      UDP %d there. Wrong IP, or the board is not running the firmware."
                    % PORT)
            if first is not None and first["type"] == MSG_BUSY:
                out("      The device is already claimed. Release it first — this test needs an")
                out("      IDLE device.")
            return 1
        if not first["json"].get("ok", False):
            out("")
            out("FAIL  ACK says ok:false — %s" % first["json"].get("reason", "no reason given"))
            out("      Usually the role does not match the one baked into the firmware.")
            return 1

        session = first["json"].get("sessionId", 0)
        if first["session"] != 0 or not isinstance(session, int) or not 1 <= session <= 65535:
            out("FAIL  malformed CLAIM ACK: expected header session 0 and nonzero JSON sessionId.")
            return 1
        granted = session
        time.sleep(0.3)

        probe.claim(seq=7, retransmit=True)
        second = probe.reply(MSG_CLAIM, 7)
        out("second CLAIM seq=7 + RETRANSMIT -> %s" % describe(second))

        if second is None or second["type"] != MSG_ACK:
            out("")
            out("FAIL  the retransmit was not answered with an ACK.")
            return 1
        second_id = second["json"].get("sessionId", 0)
        if second["session"] != 0 or not second["json"].get("ok", False) or second_id != session:
            out("")
            out("FAIL  sessionId changed: %d -> %d. The retransmit was processed as a new CLAIM."
                % (session, second_id))
            return 1

        out("")
        out("PASS  both replies are ACKs and sessionId is unchanged (%d)." % session)
        out("      The device's serial monitor should show")
        out("        duplicate 0x02 seq=7 ... re-ACK only (session unchanged)")
        out("      for the second one, NOT another 'CLAIM from ...'.")
        return 0
    finally:
        # Hand the device back rather than leaving it to free itself 2.5 s from now.
        if granted is not None:
            probe.release(seq=8, session_id=granted)
            probe.reply(MSG_RELEASE, 8)
        probe.close()


def cmd_busy(args):
    """A CLAIM against a device somebody else holds must return BUSY with hdrSession = 0.

    Run it while your Unity has the device claimed; Unity's session must be unaffected.
    """
    probe = Claimer(args.ip, args.role, args.label)
    try:
        probe.claim(seq=11)
        reply = probe.reply(MSG_CLAIM, 11)
        out("CLAIM seq=11 -> %s" % describe(reply))

        if reply is None:
            out("")
            if probe.unreachable:
                out("FAIL  ICMP port-unreachable: the host answered, but nothing is listening on")
                out("      UDP %d. Wrong IP, or the board is not running the firmware." % PORT)
            else:
                out("FAIL  no reply. Wrong IP, or the device is not reachable.")
            return 1
        if reply["type"] != MSG_BUSY:
            out("")
            out("FAIL  expected BUSY (0x04), got 0x%02X." % reply["type"])
            if reply["type"] == MSG_ACK and reply["json"].get("ok", False):
                out("      The device was IDLE and just granted this probe a session. Claim it")
                out("      from Unity first, then re-run.")
                granted = reply["json"].get("sessionId", 0)
                if isinstance(granted, int) and 1 <= granted <= 65535:
                    probe.release(seq=12, session_id=granted)
                    probe.reply(MSG_RELEASE, 12)
            return 1
        if reply["session"] != 0:
            out("")
            out("FAIL  hdrSession is %d; PROTOCOL.md §6.4 requires 0 in a BUSY."
                % reply["session"])
            return 1

        owner = reply["json"].get("owner", "")
        reason = reply["json"].get("reason", "")
        out("")
        out("PASS  BUSY, hdrSession=0, owner=%r reason=%r." % (owner, reason))
        out("      Check Unity: its session must still read 'claimed #<id>' — a rejected CLAIM")
        out("      from somebody else must not disturb the live owner.")
        return 0
    finally:
        probe.close()


def main(argv):
    parser = argparse.ArgumentParser(description=__doc__,
                                     formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = parser.add_subparsers(dest="command")

    p_listen = sub.add_parser("listen", help="share UDP 47600 and print ANNOUNCEs")
    p_listen.add_argument("--count", type=int, default=5)
    p_listen.add_argument("--timeout", type=float, default=5.0)
    p_listen.set_defaults(func=cmd_listen)

    for name, func, helptext in (("dedup", cmd_dedup, "retransmitted CLAIM must re-ACK only"),
                                 ("busy", cmd_busy, "CLAIM on a held device must return BUSY")):
        p = sub.add_parser(name, help=helptext)
        p.add_argument("--ip", required=True, help="device IPv4, as printed on its serial monitor")
        p.add_argument("--role", required=True, help="must match the role baked into the firmware")
        p.add_argument("--label", default="py-probe", help="the claimer label the device shows")
        p.set_defaults(func=func)

    args = parser.parse_args(argv)
    if not getattr(args, "func", None):
        parser.print_help()
        return 2
    return args.func(args)


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))

using System;
using System.Collections.Generic;
using System.Net;
using System.Text;

namespace AltCtrl.Link
{
    /// <summary>
    /// The retransmit half of PROTOCOL.md §4.3: send a control message with the
    /// <c>RELIABLE</c> flag, retransmit it every <c>ControlRetrySec</c> <b>reusing the same
    /// seq</b> up to <c>ControlMaxRetries</c> times, then give up and report the failure.
    /// <para>
    /// A retransmission flips the <c>RETRANSMIT</c> bit by writing byte 10 of the already-built
    /// packet — the payload is never re-serialised, so every copy is byte-for-byte identical and
    /// the receiver's dedup table (§4.1) can recognise it.
    /// </para>
    /// <para>
    /// ACK matching is by <c>(source IP, ackType, ackSeq)</c>. The source <b>port</b> is
    /// deliberately ignored: the device replies from 47600 today, but tying the match to that
    /// would turn any future firmware that answers from a different socket into a mystery bug,
    /// and IP + type + seq is already unique. BUSY resolves the same pending entry via its
    /// <c>ackSeq</c>.
    /// </para>
    /// <para>
    /// ACKs sent by Unity never go through here: an ACK is never RELIABLE (§4.3), which would
    /// recurse. Owns no socket — sending is injected. Main thread only.
    /// </para>
    /// </summary>
    public sealed class ReliableControlSender
    {
        /// <summary>
        /// Called exactly once per <see cref="Send"/>, when the message is acknowledged,
        /// rejected, refused with BUSY, or abandoned. <paramref name="ack"/> and
        /// <paramref name="busy"/> are null unless the outcome carries one.
        /// </summary>
        public delegate void Completion(ControlSendOutcome outcome, AckPayload ack, BusyPayload busy);

        sealed class Pending
        {
            public IPEndPoint To;
            public AltCtrlMsgType Type;
            public uint Seq;
            public byte[] Packet;
            public int Length;
            public int Attempts;
            public double NextRetrySec;
            public Completion OnDone;
        }

        readonly List<Pending> _pending = new List<Pending>();
        readonly Func<byte[], int, IPEndPoint, bool> _sendFn;

        /// <param name="sendFn">
        /// <c>(buffer, length, to) =&gt; sent?</c> — normally <c>UdpListener.Send</c>. Injected so
        /// this class never touches a socket and stays trivially testable.
        /// </param>
        public ReliableControlSender(Func<byte[], int, IPEndPoint, bool> sendFn)
        {
            if (sendFn == null)
            {
                throw new ArgumentNullException("sendFn");
            }
            _sendFn = sendFn;
        }

        /// <summary>Number of messages waiting for an ACK.</summary>
        public int PendingCount { get { return _pending.Count; } }

        /// <summary>
        /// Builds the packet, transmits it once and starts the retry schedule.
        /// <para>
        /// The return value reports <b>only whether the first transmission left the machine</b>.
        /// The seq belongs to the caller (it stores it in <c>DeviceSession.PendingSeq</c>); the
        /// eventual result arrives through <paramref name="onDone"/>. Even when the first send
        /// fails the entry stays queued, because the retries may well succeed — a transient
        /// SendTo failure is not a reason to abandon a claim.
        /// </para>
        /// </summary>
        public bool Send(IPEndPoint to, AltCtrlMsgType type, ushort sessionId, uint seq,
                         string json, Completion onDone)
        {
            if (to == null)
            {
                if (onDone != null)
                {
                    onDone(ControlSendOutcome.GaveUp, null, null);
                }
                return false;
            }

            byte[] body = Encoding.UTF8.GetBytes(json ?? "{}");
            byte[] packet = new byte[AltCtrlProtocol.HeaderSize + body.Length];
            AltCtrlHeader.Write(packet, type, seq, sessionId,
                                AltCtrlFlags.Json | AltCtrlFlags.Reliable);
            Buffer.BlockCopy(body, 0, packet, AltCtrlProtocol.HeaderSize, body.Length);

            Pending entry = new Pending();
            entry.To = to;
            entry.Type = type;
            entry.Seq = seq;
            entry.Packet = packet;
            entry.Length = packet.Length;
            entry.Attempts = 1;
            entry.NextRetrySec = AltCtrlClock.NowSec + AltCtrlProtocol.ControlRetrySec;
            entry.OnDone = onDone;
            _pending.Add(entry);

            return _sendFn(packet, packet.Length, to);
        }

        /// <summary>
        /// Resolves the pending message matching <c>(fromIp, ackedType, ackedSeq)</c>.
        /// Returns false when nothing matches — which is the normal case for a duplicate ACK or
        /// a stale BUSY, and must stay harmless.
        /// </summary>
        public bool TryComplete(IPAddress fromIp, AltCtrlMsgType ackedType, uint ackedSeq,
                                ControlSendOutcome outcome, AckPayload ack, BusyPayload busy)
        {
            if (fromIp == null)
            {
                return false;
            }

            for (int i = 0; i < _pending.Count; i++)
            {
                Pending entry = _pending[i];
                if (entry.Type != ackedType || entry.Seq != ackedSeq)
                {
                    continue;
                }
                if (!entry.To.Address.Equals(fromIp))
                {
                    continue;
                }

                // Remove BEFORE invoking the callback: the callback may start another Send (the
                // user clicking Claim again out of an OnClaimDone handler, for instance), and
                // mutating the list underneath this loop would be a re-entrancy bug.
                _pending.RemoveAt(i);
                if (entry.OnDone != null)
                {
                    entry.OnDone(outcome, ack, busy);
                }
                return true;
            }

            return false;
        }

        /// <summary>
        /// Drops one pending message <b>without</b> firing its callback. Used by the claim
        /// watchdog, which wants to report its own reason rather than the generic "gave up".
        /// </summary>
        public bool Cancel(IPAddress ip, AltCtrlMsgType type, uint seq)
        {
            if (ip == null)
            {
                return false;
            }
            for (int i = 0; i < _pending.Count; i++)
            {
                if (_pending[i].Type == type && _pending[i].Seq == seq &&
                    _pending[i].To.Address.Equals(ip))
                {
                    _pending.RemoveAt(i);
                    return true;
                }
            }
            return false;
        }

        /// <summary>True while a message of that type to that IP is awaiting an ACK.</summary>
        public bool HasPending(IPAddress ip, AltCtrlMsgType type)
        {
            if (ip == null)
            {
                return false;
            }
            for (int i = 0; i < _pending.Count; i++)
            {
                if (_pending[i].Type == type && _pending[i].To.Address.Equals(ip))
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Drives retransmits and give-ups. Call once per main-thread pump. Iterates backwards
        /// so entries can be removed in place, and collects the give-up callbacks to run after
        /// the loop for the same re-entrancy reason as <see cref="TryComplete"/>.
        /// </summary>
        public void Tick(double nowSec)
        {
            List<Completion> giveUps = null;

            for (int i = _pending.Count - 1; i >= 0; i--)
            {
                Pending entry = _pending[i];
                if (nowSec < entry.NextRetrySec)
                {
                    continue;
                }

                if (entry.Attempts > AltCtrlProtocol.ControlMaxRetries)
                {
                    _pending.RemoveAt(i);
                    if (entry.OnDone != null)
                    {
                        if (giveUps == null)
                        {
                            giveUps = new List<Completion>();
                        }
                        giveUps.Add(entry.OnDone);
                    }
                    continue;
                }

                // Same seq, same bytes, RETRANSMIT bit set (PROTOCOL.md §3.1 / §4.3).
                entry.Packet[10] |= (byte)AltCtrlFlags.Retransmit;
                entry.Attempts++;
                entry.NextRetrySec = nowSec + AltCtrlProtocol.ControlRetrySec;
                _sendFn(entry.Packet, entry.Length, entry.To);
            }

            if (giveUps != null)
            {
                for (int i = 0; i < giveUps.Count; i++)
                {
                    giveUps[i](ControlSendOutcome.GaveUp, null, null);
                }
            }
        }

        /// <summary>
        /// Drops every pending message <b>without</b> invoking its callback. Used on shutdown,
        /// where the callbacks would only touch state that is about to be thrown away.
        /// </summary>
        public void CancelAll()
        {
            _pending.Clear();
        }
    }
}

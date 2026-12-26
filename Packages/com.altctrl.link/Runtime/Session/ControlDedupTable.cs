using System.Net;

namespace AltCtrl.Link
{
    /// <summary>
    /// The control-domain duplicate-detection table of PROTOCOL.md §4.1: the last N
    /// <c>(source endpoint, msgType, seq, sessionId)</c> keys, each remembering the ACK that was sent
    /// for it, so a retransmission can be answered with the same ACK <b>without re-applying the
    /// side effects</b> (§4.3).
    /// <para>
    /// <b>RELIABLE inbound control messages only.</b> This is not optional. HEARTBEAT runs at
    /// 2 Hz with a fresh seq every time; recording it would flush all 8 slots every 4 seconds,
    /// and a CLAIM retransmit arriving after that would be mistaken for a brand new CLAIM —
    /// re-rolling the session ID and kicking the current owner out. Unreliable control messages
    /// (ANNOUNCE / HEARTBEAT / BUSY) neither produce an ACK nor are ever retransmitted, so there
    /// is nothing to gain by recording them either.
    /// </para>
    /// <para>
    /// Entries carry a TTL on top of the specified ring size. The spec only says "the last 8",
    /// but a sender abandons its retransmits after ~1.2 s (§4.3), so 3 s can never miss a real
    /// retransmission — while it does eliminate a false hit after a peer restarts, its control
    /// counter goes back to 1 and the OS happens to hand it the same ephemeral port. That would
    /// otherwise answer a genuine new request with a stale ACK, which is close to undebuggable.
    /// This is a local tightening; it changes nothing on the wire.
    /// </para>
    /// <para>
    /// <b>M2 status: built but idle on the Unity side.</b> The device sends no RELIABLE control
    /// message until SCHEMA arrives in M3, so nothing exercises this table yet. The load-bearing
    /// dedup implementation for M2 is the firmware's (CLAIM / RELEASE retransmits).
    /// </para>
    /// <para>Main thread only; it is only ever touched from <c>SessionService.Pump()</c>.</para>
    /// </summary>
    public sealed class ControlDedupTable
    {
        struct Entry
        {
            public bool Used;
            public string Address;          // source IP, string form (the endpoint's identity)
            public int Port;
            public AltCtrlMsgType Type;
            public uint Seq;
            public ushort SessionId;
            public double AtSec;
            public string AckJson;
            public ushort AckHeaderSession;
        }

        readonly Entry[] _entries;
        readonly double _ttlSec;
        int _next;

        /// <param name="capacity">Ring size; 8 per PROTOCOL.md §4.1.</param>
        /// <param name="ttlSec">Entry lifetime; see the class remarks for why this exists.</param>
        public ControlDedupTable(int capacity = 8, double ttlSec = 3.0)
        {
            if (capacity < 1)
            {
                capacity = 1;
            }
            _entries = new Entry[capacity];
            _ttlSec = ttlSec;
        }

        /// <summary>Ring size.</summary>
        public int Capacity { get { return _entries.Length; } }

        /// <summary>
        /// Looks up a key. On a hit the caller must re-send the returned ACK verbatim and
        /// apply <b>no</b> side effects. Read-only: a hit does not refresh the entry, so a peer
        /// that retransmits forever still ages out after the TTL.
        /// </summary>
        public bool TryGetAck(IPEndPoint from, AltCtrlMsgType type, uint seq, double nowSec,
                              out string ackJson, out ushort ackHeaderSession)
        {
            return TryGetAck(from, type, seq, 0, nowSec, out ackJson, out ackHeaderSession);
        }

        /// <summary>Session-aware lookup for reliable messages belonging to a claimed session.</summary>
        public bool TryGetAck(IPEndPoint from, AltCtrlMsgType type, uint seq, ushort sessionId,
                              double nowSec, out string ackJson, out ushort ackHeaderSession)
        {
            ackJson = null;
            ackHeaderSession = 0;

            if (from == null)
            {
                return false;
            }

            string address = from.Address.ToString();
            for (int i = 0; i < _entries.Length; i++)
            {
                Entry e = _entries[i];
                if (!e.Used)
                {
                    continue;
                }
                if ((nowSec - e.AtSec) >= _ttlSec)
                {
                    continue;
                }
                if (e.Port != from.Port || e.Type != type || e.Seq != seq ||
                    e.SessionId != sessionId)
                {
                    continue;
                }
                if (!string.Equals(e.Address, address, System.StringComparison.Ordinal))
                {
                    continue;
                }

                ackJson = e.AckJson;
                ackHeaderSession = e.AckHeaderSession;
                return true;
            }

            return false;
        }

        /// <summary>
        /// Records a handled RELIABLE message together with the ACK that was sent for it.
        /// Overwrites the oldest slot.
        /// </summary>
        public void Record(IPEndPoint from, AltCtrlMsgType type, uint seq, double nowSec,
                           string ackJson, ushort ackHeaderSession)
        {
            Record(from, type, seq, 0, nowSec, ackJson, ackHeaderSession);
        }

        /// <summary>Session-aware record for reliable messages belonging to a claimed session.</summary>
        public void Record(IPEndPoint from, AltCtrlMsgType type, uint seq, ushort sessionId,
                           double nowSec, string ackJson, ushort ackHeaderSession)
        {
            if (from == null)
            {
                return;
            }

            Entry e;
            e.Used = true;
            e.Address = from.Address.ToString();
            e.Port = from.Port;
            e.Type = type;
            e.Seq = seq;
            e.SessionId = sessionId;
            e.AtSec = nowSec;
            e.AckJson = ackJson ?? string.Empty;
            e.AckHeaderSession = ackHeaderSession;

            _entries[_next] = e;
            _next = (_next + 1) % _entries.Length;
        }

        /// <summary>
        /// Forgets every entry. Note this is <b>not</b> called when a session ends: the table is
        /// keyed by endpoint rather than by session, and a RELEASE retransmit arrives precisely
        /// after the session it belongs to is gone.
        /// </summary>
        public void Clear()
        {
            for (int i = 0; i < _entries.Length; i++)
            {
                _entries[i] = default(Entry);
            }
            _next = 0;
        }
    }
}

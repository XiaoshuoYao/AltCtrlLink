using System;

namespace AltCtrl.Link
{
    /// <summary>
    /// JSON payload of an ANNOUNCE message (PROTOCOL.md §6.1).
    /// <para>
    /// Must stay <c>JsonUtility</c>-compatible: a flat serializable class with public fields, no
    /// dictionaries, no nullable types, no properties. Field names are the wire names.
    /// </para>
    /// <para>
    /// Note there is deliberately no address field — the device's address is taken from the
    /// datagram's source IP, never from self-reported data.
    /// </para>
    /// </summary>
    [Serializable]
    public class AnnouncePayload
    {
        /// <summary>STA MAC, uppercase, colon separated. Display/diagnostics only.</summary>
        public string deviceId;

        /// <summary>The role baked into the firmware — the only matching identity.</summary>
        public string role;

        /// <summary>"idle" or "claimed".</summary>
        public string status;

        /// <summary>Protocol version, 1.</summary>
        public int protocol;

        /// <summary>Firmware version string, display only.</summary>
        public string fw;

        /// <summary>Optional friendly name; empty when unset.</summary>
        public string name;

        /// <summary>Device <c>millis()</c>. A decrease means the device rebooted.</summary>
        public long uptimeMs;

        /// <summary>Owner label while claimed; empty while idle.</summary>
        public string owner;

        /// <summary>Session ID while claimed, 0 while idle. Display only.</summary>
        public int sessionId;
    }

    /// <summary>
    /// JSON payload of a CLAIM message (PROTOCOL.md §6.2). Unity → device, RELIABLE, sent from
    /// the ephemeral session socket. The header <c>sessionId</c> is always 0 — there is no
    /// session yet during the handshake.
    /// </summary>
    [Serializable]
    public class ClaimPayload
    {
        /// <summary>
        /// Human-readable label of the claiming host / editor instance. The device echoes it
        /// back as ANNOUNCE's <c>owner</c>, so it must be printable ASCII, ≤ 24 chars
        /// (PROTOCOL.md §9) — see <c>SessionService.SanitizeLabel</c>.
        /// </summary>
        public string claimer;

        /// <summary>8 hex chars; disambiguates two editors running on one host.</summary>
        public string instance;

        /// <summary>Protocol version, 1.</summary>
        public int protocol;

        /// <summary>The role the claimer expects. The device rejects a mismatch with ok:false.</summary>
        public string role;
    }

    /// <summary>
    /// JSON payload of an ACK (PROTOCOL.md §6.3). Either direction, never RELIABLE.
    /// <para>
    /// The device always writes all five fields. That matters: <c>JsonUtility</c> turns a
    /// missing field into the type default, so an omitted <c>ok</c> would read as "rejected".
    /// </para>
    /// </summary>
    [Serializable]
    public class AckPayload
    {
        /// <summary>The <c>msgType</c> being acknowledged.</summary>
        public int ackType;

        /// <summary>
        /// The <c>seq</c> being acknowledged. On the wire this is a JSON number and the field is
        /// <c>int</c>, while sequence numbers are <c>uint</c> — always compare as
        /// <c>unchecked((uint)ackSeq)</c>, never in the int domain.
        /// </summary>
        public int ackSeq;

        /// <summary>Whether the acknowledged request succeeded.</summary>
        public bool ok;

        /// <summary>Only meaningful in a CLAIM-ACK: the newly created session ID. 0 otherwise.</summary>
        public int sessionId;

        /// <summary>Optional human-readable detail; empty when there is nothing to say.</summary>
        public string msg;
    }

    /// <summary>
    /// JSON payload of a BUSY (PROTOCOL.md §6.4). Device → Unity, unreliable, sent when a CLAIM
    /// arrives from an endpoint other than the current owner. The header <c>sessionId</c> is
    /// always 0, otherwise the claimer (whose own session is still 0) would drop it.
    /// </summary>
    [Serializable]
    public class BusyPayload
    {
        /// <summary>The <c>seq</c> of the CLAIM being rejected. Compare as <c>uint</c>.</summary>
        public int ackSeq;

        /// <summary>Label of the current owner, for the UI ("claimed by PC-A").</summary>
        public string owner;

        /// <summary>"claimed" in v1. Reserved for future rejection reasons.</summary>
        public string reason;
    }

    /// <summary>
    /// JSON payload of a RELEASE (PROTOCOL.md §6.5). Unity → device, RELIABLE, session message:
    /// the header carries the live session ID and the device validates it.
    /// </summary>
    [Serializable]
    public class ReleasePayload
    {
        /// <summary>"user", "quit" or "timeout".</summary>
        public string reason;
    }

    /// <summary>
    /// JSON payload of a HEARTBEAT (PROTOCOL.md §6.7). Both directions, unreliable, every 500 ms
    /// while a session is live. Session message: the header carries the session ID.
    /// <para>
    /// Unity's outgoing heartbeats are assembled on <c>HeartbeatPump</c>'s dedicated thread with
    /// plain string concatenation, because <c>JsonUtility</c> is main-thread only. This class is
    /// declared for decoding inbound heartbeats and for documentation of the shape.
    /// </para>
    /// </summary>
    [Serializable]
    public class HeartbeatPayload
    {
        /// <summary>Sender's local millisecond clock. Diagnostics only.</summary>
        public long t;

        /// <summary>Highest data seq seen from the peer, or 0. Diagnostics only; gates nothing.</summary>
        public int seqAck;
    }

    /// <summary>
    /// One entry of the SCHEMA's <c>inputs</c> / <c>outputs</c> array (PROTOCOL.md §6.6).
    /// <para>
    /// Output entries only carry <c>name</c> and <c>type</c>; the remaining fields take their
    /// defaults, which is exactly what <c>JsonUtility</c> does with a missing field.
    /// </para>
    /// </summary>
    [Serializable]
    public class SchemaFieldPayload
    {
        /// <summary>≤ 16 chars, <c>[A-Za-z0-9_]</c> (PROTOCOL.md §9).</summary>
        public string name;

        /// <summary>One of the §7.2 type names: u8/i8/u16/i16/u32/i32/f32/bool.</summary>
        public string type;

        /// <summary>Declared sampling rate in Hz, ≤ <c>INPUT_MAX_RATE_HZ</c>. Inputs only.</summary>
        public int rate;

        /// <summary>Display range only — deliberately excluded from the schema hash (§7.3).</summary>
        public float min;

        /// <summary>Display range only — deliberately excluded from the schema hash (§7.3).</summary>
        public float max;

        /// <summary>Display only — deliberately excluded from the schema hash (§7.3).</summary>
        public string unit;
    }

    /// <summary>
    /// JSON payload of a SCHEMA (PROTOCOL.md §6.6). Device → Unity, RELIABLE, sent by the device
    /// on its own initiative right after it has ACKed a successful CLAIM. Session message: the
    /// header carries the session ID and Unity validates it.
    /// <para>
    /// The one payload with nested arrays, and still <c>JsonUtility</c>-legal because they are
    /// <b>named fields holding arrays of flat objects</b> (PROTOCOL.md §6.0).
    /// </para>
    /// </summary>
    [Serializable]
    public class SchemaPayload
    {
        /// <summary>As in ANNOUNCE. Display only — the session is keyed by source address.</summary>
        public string deviceId;

        /// <summary>As in ANNOUNCE. Already validated during the CLAIM handshake.</summary>
        public string role;

        /// <summary><c>"0x"</c> + 8 uppercase hex digits — the FNV-1a value defined in §7.3.</summary>
        public string schemaHash;

        /// <summary>Device → Unity fields, in declaration order.</summary>
        public SchemaFieldPayload[] inputs;

        /// <summary>Unity → device fields, in declaration order. Parsed and displayed in M3; not
        /// written to before M4.</summary>
        public SchemaFieldPayload[] outputs;
    }
}

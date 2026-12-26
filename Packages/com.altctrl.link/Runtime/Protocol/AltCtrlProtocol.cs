// Source of truth: /PROTOCOL.md §8 — keep these constants in sync.
// (Changing any timing constant here REQUIRES the identical change in PROTOCOL.md §8
//  and in Firmware/AltCtrlLink/src/AltCtrlProtocol.h)

namespace AltCtrl.Link
{
    /// <summary>Wire constants for AltCtrl protocol v1. See <c>/PROTOCOL.md</c>.</summary>
    public static class AltCtrlProtocol
    {
        // ---- header (PROTOCOL.md §3) ----
        public const byte Magic0 = 0x41;   // 'A'
        public const byte Magic1 = 0x43;   // 'C'
        public const byte Version = 1;
        public const int HeaderSize = 12;

        // ---- sizes (PROTOCOL.md §9) ----
        public const int MaxPacketSize = 1200;

        // ---- ports (PROTOCOL.md §2) ----
        /// <summary>
        /// The device's one and only UDP port, and the destination port for broadcasts.
        /// Unity's discovery socket binds it too, with SO_REUSEADDR, and is receive-only.
        /// </summary>
        public const int DevicePort = 47600;

        /// <summary>
        /// Port to bind for Unity's session socket (M2+): 0 means "let the OS pick an ephemeral
        /// port". Device replies always go back to the source endpoint of the request, which is
        /// how two Unity instances on one machine stay separated — on Windows a unicast datagram
        /// is delivered to only one of several SO_REUSEADDR sockets sharing a port.
        /// </summary>
        public const int SessionPortAny = 0;

        // ---- timing (PROTOCOL.md §8) ----
        // All expressed in seconds as double, matching AltCtrlClock.NowSec, so comparisons never
        // involve an implicit conversion.

        /// <summary>Device broadcast interval. Used from M1.</summary>
        public const double AnnounceIntervalSec = 1.0;

        /// <summary>No announcement for this long ⇒ mark the device offline. Used from M1.</summary>
        public const double OfflineTimeoutSec = 3.0;

        /// <summary>No announcement for this long ⇒ drop the device from the list. Used from M1.</summary>
        public const double ForgetTimeoutSec = 60.0;

        /// <summary>Bidirectional in-session heartbeat interval. Used from M2.</summary>
        public const double HeartbeatIntervalSec = 0.5;

        /// <summary>No peer heartbeat for this long ⇒ the session is lost. Used from M2.</summary>
        public const double SessionTimeoutSec = 2.5;

        /// <summary>Retransmit interval for RELIABLE control messages. Used from M2.</summary>
        public const double ControlRetrySec = 0.2;

        /// <summary>Retransmit cap for RELIABLE control messages. Used from M2.</summary>
        public const int ControlMaxRetries = 5;

        /// <summary>Overall timeout for a CLAIM attempt. Used from M2.</summary>
        public const double ClaimTimeoutSec = 1.5;

        /// <summary>Per-field uplink rate ceiling. Used from M3.</summary>
        public const int InputMaxRateHz = 100;

        // ---- implementation-local (NOT the §8 table) ----
        // These may be tuned without touching PROTOCOL.md or the firmware constants, exactly
        // like the firmware's ALTCTRL_DEDUP_* pair.

        /// <summary>
        /// How long a slot waits for the device's SCHEMA after the CLAIM was ACKed before it
        /// gives up, releases the device and reports the failure.
        /// <para>
        /// <b>Coupled to §8:</b> the device abandons its SCHEMA retransmits after
        /// <c>ControlMaxRetries</c> × <c>ControlRetrySec</c> ≈ 1.2 s, and this timeout must stay
        /// comfortably longer than that. Raising <c>ControlMaxRetries</c> REQUIRES raising this
        /// too, otherwise Unity gives up while the device is still retransmitting.
        /// </para>
        /// </summary>
        public const double SchemaWaitTimeoutSec = 3.0;

        /// <summary>
        /// Ceiling on OUTPUT packets per second per device. Sender-side pacing only: the wire
        /// format is unchanged and a device must accept OUTPUT at any rate.
        /// <para>
        /// 60 Hz because that is one packet per frame at the usual frame rate — a game that
        /// writes an output every frame gets every write through, and one that writes ten times
        /// a frame still sends one packet.
        /// </para>
        /// </summary>
        public const int OutputMaxRateHz = 60;

        /// <summary>
        /// Resend the current OUTPUT state this often even when nothing changed.
        /// <para>
        /// <b>This is not optional.</b> OUTPUT is unreliable and unacknowledged (§4.1): without a
        /// keepalive, a single dropped packet parks the device on a stale value <i>forever</i>,
        /// because "nothing changed since" means nothing is ever sent again. 250 ms bounds that
        /// window at a quarter second and costs 4 packets/s on an otherwise idle link.
        /// </para>
        /// </summary>
        public const double OutputKeepaliveSec = 0.25;

        // ---- limits (PROTOCOL.md §9) ----
        public const int MaxInputs = 32;
        public const int MaxOutputs = 32;
        public const int MaxFieldNameLength = 16;
        public const int MaxRoleLength = 24;
        public const int MaxLabelLength = 24;
        public const int MaxFirmwareVersionLength = 15;

        // ---- schemaHash: FNV-1a 32 (PROTOCOL.md §7.3) ----
        public const uint FnvOffsetBasis = 0x811C9DC5;
        public const uint FnvPrime = 0x01000193;
    }
}

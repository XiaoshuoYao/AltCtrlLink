using System.Net;

namespace AltCtrl.Link
{
    /// <summary>
    /// Everything <see cref="SessionService"/> knows about one device's session.
    /// <para>
    /// <b>Main thread only.</b> <c>HeartbeatPump</c>'s thread must never see an instance of this
    /// class — it receives an immutable <c>Target[]</c> snapshot instead (see that file's
    /// contract).
    /// </para>
    /// <para>
    /// "Do I own this device?" is answered by the presence of a live session in this table,
    /// <b>never</b> by comparing owner label strings: labels are truncated to 24 bytes and two
    /// machines with the same host name would collide.
    /// </para>
    /// </summary>
    public sealed class DeviceSession
    {
        /// <summary>Registry key: the device's MAC address string.</summary>
        public string DeviceId { get; internal set; }

        /// <summary>The role echoed back in the CLAIM payload; the device rejects a mismatch.</summary>
        public string Role { get; internal set; }

        /// <summary>Device IP : 47600, taken from the last ANNOUNCE's source address.</summary>
        public IPEndPoint Endpoint { get; internal set; }

        public AltCtrlSessionState State { get; internal set; }

        /// <summary>Device-generated session ID. 0 unless Claimed/Releasing.</summary>
        public ushort SessionId { get; internal set; }

        /// <summary>seq of the in-flight CLAIM/RELEASE; 0 when nothing is pending.</summary>
        public uint PendingSeq { get; internal set; }

        /// <summary><see cref="AltCtrlClock.NowSec"/> when <see cref="State"/> last changed.</summary>
        public double StateEnteredSec { get; internal set; }

        /// <summary>When the current CLAIM attempt started; drives the ClaimTimeoutSec watchdog.</summary>
        public double ClaimStartedSec { get; internal set; }

        /// <summary>
        /// When the session was granted. Guards the registry cross-check: an ANNOUNCE that was
        /// already in flight before the claim must not be read as evidence about it.
        /// </summary>
        public double ClaimedAtSec { get; internal set; }

        /// <summary>The raw device <c>uptimeMs</c> at claim time, retained for diagnostics.</summary>
        public long DeviceUptimeMsAtClaim { get; internal set; }

        /// <summary>Discovery boot generation captured when the claim was granted.</summary>
        public uint DeviceBootGenerationAtClaim { get; internal set; }

        /// <summary>Last time ANY session packet arrived from the device (heartbeat or ACK).</summary>
        public double LastDeviceTrafficSec { get; internal set; }

        // NOTE: there is deliberately no LastHeartbeatSentSec here. Heartbeat scheduling lives
        // entirely inside HeartbeatPump (its own thread) and must not be shared with the main
        // thread — the two exchange nothing but an immutable target array.

        /// <summary>
        /// When the last OUTPUT went out; drives both the rate cap and the keepalive in
        /// <c>SessionService.PumpOutputs</c>. Unlike heartbeats, OUTPUT is sent from the main
        /// thread inside Pump(), so its schedule can live here.
        /// </summary>
        public double LastOutputSentSec { get; internal set; }

        /// <summary>Why the last attempt failed; empty when there is nothing to report.</summary>
        public string LastFailure { get; internal set; }

        /// <summary>When <see cref="LastFailure"/> was set; the UI hides it after ~10 s.</summary>
        public double LastFailureSec { get; internal set; }

        /// <summary>Owner label from the most recent BUSY. Display only.</summary>
        public string BusyOwner { get; internal set; }

        /// <summary>
        /// The device's validated schema, or null until SCHEMA arrives.
        /// <b>Session scoped:</b> <c>SessionService.SetState</c> clears it when the session
        /// leaves its live states.
        /// </summary>
        public DeviceSchema Schema { get; internal set; }

        /// <summary>
        /// Live values for this session, created together with <see cref="Schema"/> and cleared
        /// with it. Null whenever <see cref="Schema"/> is null.
        /// </summary>
        public AltCtrlBinding Binding { get; internal set; }

        /// <summary>
        /// Why the last SCHEMA was rejected (hash mismatch, illegal field, …), or null.
        /// <para>
        /// <b>Deliberately not <see cref="LastFailure"/>.</b> That field takes part in step (7)
        /// of <c>SessionService.Pump()</c>, which only reaps a record when the state is
        /// <c>None</c> <i>and</i> the failure text is empty. Writing a schema rejection there —
        /// on a session that is still <c>Claimed</c> — would pin a stale failure into the
        /// session list and the Device Browser until the next Claim().
        /// </para>
        /// </summary>
        public string SchemaError { get; internal set; }

        /// <summary>True while a claim is in flight, granted, or being released.</summary>
        public bool IsLive
        {
            get
            {
                return State == AltCtrlSessionState.Claiming ||
                       State == AltCtrlSessionState.Claimed ||
                       State == AltCtrlSessionState.Releasing;
            }
        }

        public override string ToString()
        {
            return (DeviceId ?? "?") + " " + State + (SessionId != 0 ? " #" + SessionId : "");
        }
    }
}

using System;
using System.Collections.Generic;
using System.Net;
using System.Text;
using System.Threading;
using UnityEngine;

namespace AltCtrl.Link
{
    /// <summary>
    /// The claim/session layer: an ephemeral session socket, the reliable control sender, one
    /// state machine per device, heartbeat timeout detection, and the cross-check against what
    /// the device reports in its ANNOUNCE.
    ///
    /// <para>
    /// <b>Deliberately separate from <see cref="DiscoveryService"/>.</b> Discovery must stay free
    /// of side effects, and keeping the two apart makes that a compile-time property rather than
    /// a comment: this class <i>reads</i> <c>DeviceRegistry</c>, and <c>DiscoveryService</c> does
    /// not know this class exists. Their lifetimes differ too — closing the Device Browser stops
    /// discovery (M1 behaviour) but must <b>not</b> stop a live session, or closing a window
    /// would drop the device.
    /// </para>
    ///
    /// <para>
    /// <b>CLAIMING IS ONLY EVER TRIGGERED BY A USER CLICKING THE BUTTON.</b> There is no
    /// auto-claim, no auto-rebind, no auto-reclaim anywhere — not on discovery, not on a registry
    /// event, not from <see cref="Pump"/>, and specifically not after a session is lost. A lost
    /// session waits, visibly, for another click.
    /// </para>
    ///
    /// <para>
    /// Threading: everything here is main thread, except that <see cref="NextSeq"/> and the send
    /// delegate are also called from <see cref="HeartbeatPump"/>'s thread — both are written for
    /// it. See that class for the full contract.
    /// </para>
    /// </summary>
    public sealed class SessionService : IDisposable
    {
        // Raised from 64 with M3. 64 per call only keeps up with 100 Hz x 4 devices while
        // Pump() itself runs at >= 6.25 Hz; an unfocused editor drops below that and the backlog
        // starts getting evicted from UdpListener's queue. Eviction takes the OLDEST packet,
        // which is the right direction for data, but it inflates the drop statistics and hides
        // real problems. Draining more just runs the unpack loop a few more times.
        // UdpListener.MaxQueuedPackets (512) stays as it is — 5 s of slack at 100 Hz.
        const int MaxPacketsPerPump = 256;

        // Log a throttling notice when the editor update loop stalls longer than this while
        // sessions are live. Diagnostic only — heartbeats are unaffected (they run on their own
        // thread); what lags is timeout detection and the UI.
        const double PumpStallWarnSec = 1.0;

        static SessionService s_instance;

        /// <summary>Process-wide instance. One session socket per editor/player instance.</summary>
        public static SessionService Instance
        {
            get
            {
                if (s_instance == null)
                {
                    s_instance = new SessionService();
                }
                return s_instance;
            }
        }

        readonly UdpListener _listener = new UdpListener();
        readonly List<ReceivedPacket> _scratch = new List<ReceivedPacket>(MaxPacketsPerPump);
        readonly Dictionary<string, DeviceSession> _sessions =
            new Dictionary<string, DeviceSession>(StringComparer.Ordinal);
        readonly List<DeviceSession> _sessionList = new List<DeviceSession>();

        // PROTOCOL.md §4.1: this table is for RELIABLE INBOUND control messages. In M2 the device
        // never sends one (its first is SCHEMA, in M3), so the table is wired up and exercised by
        // nothing yet. It is here so M3 does not have to retrofit it — and so the shape of the
        // ACK-caching contract is settled while the protocol is fresh.
        readonly ControlDedupTable _inboundDedup = new ControlDedupTable();

        ReliableControlSender _reliable;
        HeartbeatPump _heartbeat;

        // One control-domain counter per endpoint, i.e. per process (PROTOCOL.md §4.1). Starts at
        // 1 and wraps naturally as uint32, which is exactly what the spec asks for. Interlocked
        // because the heartbeat thread draws from it too.
        int _controlSeqRaw;

        string _claimerLabel;
        string _instanceId;
        string _lastError;
        string _loggedListenerError;
        string _loggedHeartbeatError;
        volatile string _sendError;        // written by the heartbeat thread as well
        string _loggedSendError;
        double _lastPumpSec = double.NegativeInfinity;
        double _lastStallWarnSec = double.NegativeInfinity;
        double _receiveBacklogSinceSec = double.NaN;
        bool _heartbeatTargetsDirty;
        bool _terminalFailureHandled;

        // Reused across every device: TryUnpack writes only the first schema.Inputs.Count
        // elements and AltCtrlBinding.Apply copies out of it element by element, so one
        // grow-only array is safe and saves an allocation per packet.
        AltCtrlFieldValue[] _valueScratch = new AltCtrlFieldValue[0];

        // The same trick in the other direction: CopyOutputsTo writes only the first
        // schema.Outputs.Count elements, and the packet buffer is refilled from scratch for every
        // device it is used for.
        AltCtrlFieldValue[] _outputScratch = new AltCtrlFieldValue[0];
        byte[] _outputPacket = new byte[0];

        // The data-domain seq counter of this endpoint (PROTOCOL.md §4.1) — separate from
        // _controlSeqRaw, and shared by every device, because §4.1 scopes the counter to the
        // endpoint and the receiver only ever compares it against the previous value from the
        // same sender. No Interlocked: unlike the control counter, this one is drawn only from
        // Pump() on the main thread.
        uint _dataSeq;

        /// <summary>Raised whenever any session changes state. Main thread.</summary>
        public event Action<DeviceSession> SessionChanged;

        /// <summary>
        /// Raised after a SCHEMA has been received, validated and ACKed. The session's
        /// <c>Schema</c> and <c>Binding</c> are populated by then. Main thread.
        /// </summary>
        public event Action<DeviceSession> SchemaReceived;

        /// <summary>
        /// Raised when a SCHEMA was received but rejected; the reason is in the session's
        /// <c>SchemaError</c>. The device has been ACKed with <c>ok:false</c> and the session is
        /// still <c>Claimed</c> — it is up to the subscriber (the slot layer) to release it.
        /// Main thread.
        /// </summary>
        public event Action<DeviceSession> SchemaRejected;

        SessionService()
        {
            _instanceId = Guid.NewGuid().ToString("N").Substring(0, 8);

            // PROTOCOL.md §9 requires a printable-ASCII label of at most 24 characters, and the
            // device pastes it verbatim into ANNOUNCE. Environment.MachineName is NOT ASCII on a
            // Chinese (or any localised) Windows, and cutting 15 *chars* off a UTF-8 string can
            // easily exceed 15 *bytes* and split a multi-byte sequence. Sanitising first
            // guarantees 1 char == 1 byte, so the cut is safe. 15 + '#' + 8 = 24.
            string host = SanitizeLabel(SafeMachineName());
            if (host.Length > 15)
            {
                host = host.Substring(0, 15);
            }
            _claimerLabel = host + "#" + _instanceId;
        }

        /// <summary>True once the session socket is bound and the heartbeat thread is up.</summary>
        public bool IsRunning { get { return _listener.IsRunning; } }

        /// <summary>The ephemeral port the OS assigned to the session socket.</summary>
        public int BoundPort { get { return _listener.BoundPort; } }

        /// <summary>Datagrams sent from the session socket (claims, releases, heartbeats).</summary>
        public long PacketsSent { get { return _listener.PacketsSent; } }

        /// <summary>Datagrams received on the session socket.</summary>
        public long PacketsReceived { get { return _listener.PacketsReceived; } }

        /// <summary>Most recent error from binding, sending or the background threads; else null.</summary>
        public string LastError
        {
            get
            {
                string threadError = _listener.LastError;
                if (!string.IsNullOrEmpty(threadError))
                {
                    return threadError;
                }
                return _lastError;
            }
        }

        /// <summary>
        /// This editor instance's claimer label — sanitised host name, cut to 15 chars, plus
        /// '#' and the instance id. The device echoes it back as ANNOUNCE's <c>owner</c>.
        /// </summary>
        public string ClaimerLabel { get { return _claimerLabel; } }

        /// <summary>8 hex chars, regenerated on every domain load (sessions do not survive one).</summary>
        public string InstanceId { get { return _instanceId; } }

        /// <summary>Every session record currently held, live or recently failed.</summary>
        public IReadOnlyList<DeviceSession> Sessions { get { return _sessionList; } }

        /// <summary>
        /// The inbound dedup table (PROTOCOL.md §4.1). Exposed for M3, which adds the first
        /// RELIABLE device→Unity message (SCHEMA) and therefore the first user of this table.
        /// </summary>
        internal ControlDedupTable InboundDedup { get { return _inboundDedup; } }

        public bool TryGetSession(string deviceId, out DeviceSession session)
        {
            if (string.IsNullOrEmpty(deviceId))
            {
                session = null;
                return false;
            }
            return _sessions.TryGetValue(deviceId, out session);
        }

        /// <summary>
        /// Binds the ephemeral session socket and starts the heartbeat thread. Called lazily by
        /// the first <see cref="Claim"/> — nothing is bound and no thread exists just because the
        /// domain loaded. Never throws; returns false with <see cref="LastError"/> set.
        /// </summary>
        public bool Start()
        {
            if (_listener.IsRunning)
            {
                return true;
            }

            _lastError = null;
            _sendError = null;
            _loggedListenerError = null;
            _loggedHeartbeatError = null;
            _loggedSendError = null;
            _terminalFailureHandled = false;
            _receiveBacklogSinceSec = double.NaN;

            // reuseAddress: false — this socket must own its port, so that unicast replies from
            // the device reach this instance and no other (PROTOCOL.md §2.2).
            // enableBroadcast: false — the session socket only ever unicasts.
            if (!_listener.Start(AltCtrlProtocol.SessionPortAny, reuseAddress: false,
                                 enableBroadcast: false))
            {
                _lastError = _listener.LastError ?? "Could not bind an ephemeral session port.";
                AltCtrlLog.Error("Session socket failed to start. " + _lastError);
                return false;
            }

            if (_reliable == null)
            {
                _reliable = new ReliableControlSender(SendRaw);
            }
            if (_heartbeat == null)
            {
                _heartbeat = new HeartbeatPump(SendRaw, NextSeq);
            }
            _heartbeat.Start();

            AltCtrlLog.Info("Session socket bound to 0.0.0.0:" + _listener.BoundPort +
                            " as \"" + _claimerLabel + "\". Heartbeats run on a dedicated thread, " +
                            "so an unfocused editor does not drop sessions.");
            return true;
        }

        /// <summary>
        /// Shuts the session layer down, releasing any live session on a best-effort basis first.
        /// <para>
        /// The order is fixed and matters:
        /// <b>(1)</b> stop the heartbeat thread, so it cannot race the release packets or outlive
        /// the socket; <b>(2)</b> fire a best-effort RELEASE("quit") for every live session;
        /// <b>(3)</b> drop the pending retransmits, whose callbacks would only touch state that
        /// is about to vanish; <b>(4)</b> close the socket; <b>(5)</b> clear the tables.
        /// </para>
        /// <para>
        /// Idempotent, and it swallows everything — it runs on the domain-reload and editor-quit
        /// paths, where an exception would pollute the console or interrupt the reload.
        /// </para>
        /// </summary>
        public void Stop()
        {
            try
            {
                if (_heartbeat != null)
                {
                    _heartbeat.Stop();
                }

                if (_listener.IsRunning)
                {
                    for (int i = 0; i < _sessionList.Count; i++)
                    {
                        DeviceSession session = _sessionList[i];
                        if (session.IsLive && session.SessionId != 0)
                        {
                            SendBestEffortRelease(session, "quit");
                        }
                    }
                }

                if (_reliable != null)
                {
                    _reliable.CancelAll();
                }

                _listener.Stop();
            }
            catch (Exception ex)
            {
                _lastError = "Session shutdown error: " + ex.Message;
            }

            _sessions.Clear();
            _sessionList.Clear();
            _scratch.Clear();
            _heartbeatTargetsDirty = false;
            _receiveBacklogSinceSec = double.NaN;
            if (_heartbeat != null)
            {
                _heartbeat.SetTargets(new HeartbeatPump.Target[0]);
            }
        }

        public void Dispose()
        {
            Stop();
            if (_heartbeat != null)
            {
                _heartbeat.Dispose();
                _heartbeat = null;
            }
            if (ReferenceEquals(s_instance, this))
            {
                s_instance = null;
            }
        }

        /// <summary>
        /// Main-thread work, driven from <c>EditorApplication.update</c>. Cheap and safe to call
        /// while stopped.
        /// <para>
        /// The step order is fixed:
        /// <b>(1)</b> bail out if not started; <b>(2)</b> surface background-thread errors;
        /// <b>(3)</b> drain the socket and handle every packet; <b>(4)</b> tick the retransmits;
        /// <b>(5)</b> tick each session (timeouts, claim watchdog, registry cross-check);
        /// <b>(6)</b> republish the heartbeat targets if the live set changed; <b>(7)</b> reap
        /// finished session records.
        /// </para>
        /// <para>
        /// <b>Step 3 must stay ahead of step 5, and this is load bearing.</b> While the editor is
        /// unfocused the device's heartbeats pile up in <c>UdpListener</c>'s 512-deep queue (at
        /// 2 Hz that is roughly 256 s of slack). Draining them first refreshes
        /// <c>LastDeviceTrafficSec</c> <i>before</i> the 2.5 s timeout is evaluated. Swap the two
        /// steps and every return from an unfocused editor would drop the session — the exact
        /// failure the dedicated heartbeat thread exists to prevent, reintroduced on the receive
        /// side.
        /// </para>
        /// <para>
        /// Note that heartbeat <i>sending</i> is not in this list at all: it lives on
        /// <see cref="HeartbeatPump"/>'s thread.
        /// </para>
        /// <para>
        /// <b>In editor Play mode this is called twice per frame</b> — once by
        /// <c>SessionLifecycleHooks</c> (<c>EditorApplication.update</c>) and once by
        /// <c>AltCtrlRuntime.Update</c>. That is known and harmless: this method drains a queue
        /// and advances timestamps, so a second call in the same frame simply finds nothing to
        /// do. There is deliberately no suppression flag — it would add hidden state about "who
        /// is driving" in exchange for nothing.
        /// </para>
        /// </summary>
        public void Pump()
        {
            // (1)
            if (!_listener.IsRunning)
            {
                HandleTerminalListenerFailure();
                return;
            }

            double now = AltCtrlClock.NowSec;

            // (2)
            ReportThrottledPumpStall(now);
            DrainBackgroundErrors();

            // (3)
            _scratch.Clear();
            _listener.Drain(_scratch, MaxPacketsPerPump);
            for (int i = 0; i < _scratch.Count; i++)
            {
                HandlePacket(_scratch[i]);
            }
            _scratch.Clear();
            bool receiveBacklog = _listener.QueuedCount > 0;
            if (receiveBacklog)
            {
                if (double.IsNaN(_receiveBacklogSinceSec))
                {
                    _receiveBacklogSinceSec = now;
                }
            }
            else
            {
                _receiveBacklogSinceSec = double.NaN;
            }
            bool deferForBacklog = ShouldDeferForBacklog(
                receiveBacklog, _receiveBacklogSinceSec, now);

            // (4)
            _reliable.Tick(now);

            // (5)
            for (int i = _sessionList.Count - 1; i >= 0; i--)
            {
                TickSession(_sessionList[i], now, deferForBacklog);
            }

            // (6)
            if (_heartbeatTargetsDirty)
            {
                RebuildHeartbeatTargets();
            }

            // (7) Records that ended cleanly are dropped. One carrying a failure message is kept
            // so the UI can show it; the next Claim() on that device clears the message, which is
            // when the record is finally reaped.
            for (int i = _sessionList.Count - 1; i >= 0; i--)
            {
                DeviceSession session = _sessionList[i];
                if (session.State == AltCtrlSessionState.None &&
                    string.IsNullOrEmpty(session.LastFailure))
                {
                    _sessionList.RemoveAt(i);
                    _sessions.Remove(session.DeviceId);
                }
            }

            _lastPumpSec = now;
        }

        void HandleTerminalListenerFailure()
        {
            string error = _listener.LastError;
            if (_terminalFailureHandled || string.IsNullOrEmpty(error))
            {
                return;
            }
            _terminalFailureHandled = true;
            _lastError = error;

            if (_heartbeat != null)
            {
                _heartbeat.Stop();
                _heartbeat.SetTargets(new HeartbeatPump.Target[0]);
            }
            if (_reliable != null)
            {
                _reliable.CancelAll();
            }

            double now = AltCtrlClock.NowSec;
            for (int i = _sessionList.Count - 1; i >= 0; i--)
            {
                DeviceSession session = _sessionList[i];
                if (session.State == AltCtrlSessionState.Claimed)
                {
                    EnterLost(session, "session listener failed: " + error, now);
                }
                else if (session.IsLive)
                {
                    session.LastFailure = "session listener failed: " + error;
                    session.LastFailureSec = now;
                    session.SessionId = 0;
                    session.PendingSeq = 0;
                    SetState(session, AltCtrlSessionState.None, now);
                }
            }

            AltCtrlLog.Error("Session listener stopped; active sessions were closed. " + error);
        }

        // ------------------------------------------------------------------
        // user actions
        // ------------------------------------------------------------------

        /// <summary>
        /// Claims <paramref name="device"/>.
        /// <para>
        /// <b>EXPLICIT USER ACTION ONLY.</b> Never call this from discovery, from a registry
        /// event, from <see cref="Pump"/>, from OnGUI layout code or from any timer. The only
        /// caller in M2 is the Device Browser's Claim button.
        /// </para>
        /// <para>
        /// A device already claimed by somebody else is <b>not</b> rejected here: sending the
        /// CLAIM and receiving BUSY is the designed behaviour (PROTOCOL.md §6.2) and the only
        /// path through which the UI can show "claimed by X" from the device's own mouth.
        /// </para>
        /// </summary>
        public bool Claim(DiscoveredDevice device, out string error)
        {
            if (device == null)
            {
                error = "no device";
                return false;
            }
            if (!device.IsOnline)
            {
                error = "device is offline";
                return false;
            }
            if (device.ProtocolMismatch)
            {
                error = "device speaks protocol v" + device.ProtocolVersion +
                        "; this package speaks v" + AltCtrlProtocol.Version;
                return false;
            }
            if (device.Address == null)
            {
                error = "device address is unknown";
                return false;
            }
            if (string.IsNullOrEmpty(device.Role))
            {
                error = "device reports no role; nothing to match on";
                return false;
            }

            DeviceSession existing;
            if (_sessions.TryGetValue(device.DeviceId, out existing) && existing.IsLive)
            {
                error = "a session for this device is already " + existing.State;
                return false;
            }

            if (!Start())
            {
                error = _lastError ?? "could not start the session socket";
                return false;
            }

            DeviceSession session = existing ?? new DeviceSession();
            if (existing == null)
            {
                session.DeviceId = device.DeviceId;
                _sessions.Add(device.DeviceId, session);
                _sessionList.Add(session);
            }

            session.Role = device.Role;
            session.Endpoint = new IPEndPoint(device.Address, AltCtrlProtocol.DevicePort);
            session.SessionId = 0;
            // This is where failure records are reclaimed: a new attempt clears the old verdict.
            session.LastFailure = string.Empty;
            session.LastFailureSec = 0.0;
            session.BusyOwner = string.Empty;

            double now = AltCtrlClock.NowSec;
            session.ClaimStartedSec = now;
            session.LastDeviceTrafficSec = now;
            SetState(session, AltCtrlSessionState.Claiming, now);

            ClaimPayload payload = new ClaimPayload();
            payload.claimer = _claimerLabel;
            payload.instance = _instanceId;
            payload.protocol = AltCtrlProtocol.Version;
            payload.role = device.Role;

            uint seq = NextSeq();
            session.PendingSeq = seq;

            DeviceSession captured = session;
            // CLAIM header sessionId is always 0 — there is no session yet (PROTOCOL.md §4.2).
            _reliable.Send(session.Endpoint, AltCtrlMsgType.Claim, 0, seq,
                           JsonUtility.ToJson(payload),
                           delegate (ControlSendOutcome outcome, AckPayload ack, BusyPayload busy)
                           {
                               OnClaimDone(captured, outcome, ack, busy);
                           });

            AltCtrlLog.Info("CLAIM -> " + session.Endpoint + " role=" + device.Role +
                            " seq=" + seq + " as \"" + _claimerLabel + "\"");

            error = null;
            return true;
        }

        /// <summary>
        /// Releases a claimed device over the reliable path. Explicit user action, same rule as
        /// <see cref="Claim"/>.
        /// </summary>
        public bool Release(string deviceId, string reason, out string error)
        {
            DeviceSession session;
            if (!_sessions.TryGetValue(deviceId ?? string.Empty, out session))
            {
                error = "no session for this device";
                return false;
            }
            if (session.State != AltCtrlSessionState.Claimed)
            {
                error = "session is " + session.State + ", not claimed";
                return false;
            }
            if (!_listener.IsRunning)
            {
                error = "session socket is not running";
                return false;
            }

            ReleasePayload payload = new ReleasePayload();
            payload.reason = string.IsNullOrEmpty(reason) ? "user" : reason;

            uint seq = NextSeq();
            session.PendingSeq = seq;
            ushort sessionId = session.SessionId;
            SetState(session, AltCtrlSessionState.Releasing, AltCtrlClock.NowSec);

            DeviceSession captured = session;
            // RELEASE is a session message: the header carries the live session id (§6.5).
            _reliable.Send(session.Endpoint, AltCtrlMsgType.Release, sessionId, seq,
                           JsonUtility.ToJson(payload),
                           delegate (ControlSendOutcome outcome, AckPayload ack, BusyPayload busy)
                           {
                               OnReleaseDone(captured, outcome, ack, busy);
                           });

            AltCtrlLog.Info("RELEASE -> " + session.Endpoint + " session #" + sessionId +
                            " reason=" + payload.reason);

            error = null;
            return true;
        }

        // ------------------------------------------------------------------
        // completions
        // ------------------------------------------------------------------

        void OnClaimDone(DeviceSession session, ControlSendOutcome outcome, AckPayload ack,
                         BusyPayload busy)
        {
            double now = AltCtrlClock.NowSec;
            session.PendingSeq = 0;

            switch (outcome)
            {
                case ControlSendOutcome.Acked:
                    {
                        ushort granted = ack != null ? unchecked((ushort)ack.sessionId) : (ushort)0;
                        if (granted == 0)
                        {
                            // A session id of 0 would be rejected by the §4.2 mismatch rule on
                            // every subsequent packet. Failing loudly beats a session that is
                            // "established" and then silently deaf.
                            Fail(session, "the device ACKed the claim but returned session id 0 " +
                                          "(firmware bug)", now);
                            return;
                        }

                        session.SessionId = granted;
                        session.ClaimedAtSec = now;
                        session.LastDeviceTrafficSec = now;
                        DiscoveredDevice discovered;
                        if (DiscoveryService.Instance.Registry.TryGet(session.DeviceId, out discovered))
                        {
                            session.DeviceUptimeMsAtClaim = discovered.UptimeMs;
                            session.DeviceBootGenerationAtClaim = discovered.BootGeneration;
                        }
                        SetState(session, AltCtrlSessionState.Claimed, now);
                        AltCtrlLog.Info("Claimed " + session.DeviceId + " -> session #" + granted +
                                        ". Heartbeats every " +
                                        AltCtrlProtocol.HeartbeatIntervalSec.ToString("0.0") + " s.");
                        return;
                    }

                case ControlSendOutcome.Rejected:
                    {
                        string detail = ack != null && !string.IsNullOrEmpty(ack.msg)
                            ? ack.msg
                            : "no reason given";
                        Fail(session, "device rejected the claim: " + detail, now);
                        return;
                    }

                case ControlSendOutcome.Busy:
                    {
                        string owner = busy != null && !string.IsNullOrEmpty(busy.owner)
                            ? busy.owner
                            : "another instance";
                        session.BusyOwner = owner;
                        Fail(session, "BUSY — claimed by " + owner, now);
                        return;
                    }

                default:
                    Fail(session, "no reply after " + AltCtrlProtocol.ControlMaxRetries +
                                  " retries (device offline? firewall blocking the session port?)",
                         now);
                    return;
            }
        }

        void OnReleaseDone(DeviceSession session, ControlSendOutcome outcome, AckPayload ack,
                           BusyPayload busy)
        {
            double now = AltCtrlClock.NowSec;
            session.PendingSeq = 0;

            if (outcome == ControlSendOutcome.Rejected)
            {
                string detail = ack != null && !string.IsNullOrEmpty(ack.msg)
                    ? ack.msg
                    : "no reason given";
                session.LastFailure = "device rejected the release: " + detail;
                session.LastFailureSec = now;
                SetState(session, AltCtrlSessionState.Claimed, now);
                AltCtrlLog.Warn("Release of " + session.DeviceId + " was rejected: " + detail);
                return;
            }

            session.SessionId = 0;

            if (outcome == ControlSendOutcome.Acked)
            {
                SetState(session, AltCtrlSessionState.None, now);
                AltCtrlLog.Info("Released " + session.DeviceId + ".");
            }
            else
            {
                // Not really a user-visible failure: the device drops the session after 2.5 s
                // without heartbeats regardless. Recorded so the UI can say what happened.
                session.LastFailure = "release was not acknowledged; the device will time the " +
                                      "session out within " +
                                      AltCtrlProtocol.SessionTimeoutSec.ToString("0.0") + " s";
                session.LastFailureSec = now;
                SetState(session, AltCtrlSessionState.None, now);
                AltCtrlLog.Warn("Release of " + session.DeviceId + " was not acknowledged (" +
                                outcome + ").");
            }
        }

        void Fail(DeviceSession session, string message, double now)
        {
            session.SessionId = 0;
            session.LastFailure = message;
            session.LastFailureSec = now;
            SetState(session, AltCtrlSessionState.None, now);
            AltCtrlLog.Warn("Claim of " + session.DeviceId + " failed: " + message);
        }

        // ------------------------------------------------------------------
        // inbound packets
        // ------------------------------------------------------------------

        void HandlePacket(in ReceivedPacket packet)
        {
            AltCtrlHeader header;
            string rejectReason;
            if (!AltCtrlHeader.TryRead(packet.Data, packet.Length, out header, out rejectReason))
            {
                AltCtrlLog.WarnThrottled("session-reject:" + rejectReason,
                                         "Ignoring a packet on the session socket from " +
                                         Describe(packet) + ": " + rejectReason);
                return;
            }

            IPAddress fromIp = packet.From != null ? packet.From.Address : null;
            DeviceSession session = FindSessionForPacket(packet.From, header.SessionId);

            switch (header.Type)
            {
                case AltCtrlMsgType.Ack:
                    HandleAck(packet, header, fromIp, session);
                    return;

                case AltCtrlMsgType.Busy:
                    HandleBusy(packet, fromIp, session);
                    return;

                case AltCtrlMsgType.Heartbeat:
                    if (session == null || !session.IsLive ||
                        header.SessionId == 0 || header.SessionId != session.SessionId)
                    {
                        // §4.2: a session message with a mismatched session id is dropped.
                        return;
                    }
                    session.LastDeviceTrafficSec = packet.ArrivalSec;
                    return;

                case AltCtrlMsgType.Announce:
                    // Broadcasts belong on the discovery socket. Seeing one here means something
                    // unicast an ANNOUNCE at us; ignore it, it is never a device list update.
                    AltCtrlLog.WarnThrottled("session-announce",
                                             "An ANNOUNCE arrived on the session socket from " +
                                             Describe(packet) + "; ignored.");
                    return;

                case AltCtrlMsgType.Schema:
                    HandleSchema(packet, header, session);
                    return;

                case AltCtrlMsgType.Input:
                    HandleInput(packet, header, session);
                    return;

                default:
                    // §1: unknown msgTypes must be ignored.
                    return;
            }
        }

        void HandleAck(in ReceivedPacket packet, AltCtrlHeader header, IPAddress fromIp,
                       DeviceSession session)
        {
            AckPayload ack = Decode<AckPayload>(packet, "ACK");
            if (ack == null)
            {
                return;
            }

            AltCtrlMsgType acked = (AltCtrlMsgType)ack.ackType;
            uint ackedSeq = unchecked((uint)ack.ackSeq);   // wire int, compared in the uint domain

            if (acked == AltCtrlMsgType.Claim)
            {
                // §4.2: an ACK for a CLAIM carries header sessionId 0; the granted id travels in
                // the JSON body.
                if (header.SessionId != 0)
                {
                    AltCtrlLog.WarnThrottled("claimack-session",
                                             "Ignoring a CLAIM-ACK from " + Describe(packet) +
                                             " with a non-zero header session id.");
                    return;
                }

                if (session != null)
                {
                    session.LastDeviceTrafficSec = packet.ArrivalSec;
                }

                // A duplicate ACK for a claim that was already resolved simply finds nothing to
                // complete. That must stay silent and harmless — it must never create a session.
                _reliable.TryComplete(fromIp, AltCtrlMsgType.Claim, ackedSeq,
                                      ack.ok ? ControlSendOutcome.Acked : ControlSendOutcome.Rejected,
                                      ack, null);
                return;
            }

            if (acked == AltCtrlMsgType.Release)
            {
                if (session == null || header.SessionId == 0 || header.SessionId != session.SessionId)
                {
                    return;                       // §4.2 mismatch ⇒ drop
                }
                session.LastDeviceTrafficSec = packet.ArrivalSec;
                _reliable.TryComplete(fromIp, AltCtrlMsgType.Release, ackedSeq,
                                      ack.ok ? ControlSendOutcome.Acked : ControlSendOutcome.Rejected,
                                      ack, null);
                return;
            }

            // Unity is the ACK *sender* for SCHEMA (see SendAckFor), not a receiver of one, and
            // CLAIM / RELEASE are the only reliable messages it sends. Any other ackType is
            // therefore something this version does not send; §1 says ignore it.
        }

        /// <summary>
        /// SCHEMA (PROTOCOL.md §6.6) — the device's first, and in v1 only, RELIABLE control
        /// message, so this is where <see cref="_inboundDedup"/> finally earns its keep.
        /// <para>
        /// The step order is the one pinned down by the M2 note in §3.2: the dedup lookup runs
        /// <b>before</b> the session-id check. It matters less here than it does for RELEASE,
        /// but both ends keeping one order is what stops somebody later assuming this case is
        /// special.
        /// </para>
        /// </summary>
        void HandleSchema(in ReceivedPacket packet, AltCtrlHeader header, DeviceSession session)
        {
            double now = packet.ArrivalSec;

            if ((header.Flags & AltCtrlFlags.Reliable) == 0)
            {
                AltCtrlLog.WarnThrottled("schema-unreliable",
                                         "Ignoring SCHEMA without RELIABLE from " + Describe(packet) + ".");
                return;
            }

            // (1) duplicate of an already-handled reliable message ⇒ re-send the cached ACK and
            //     apply NO side effects (§4.1).
            string cachedAck;
            ushort cachedSession;
            if (_inboundDedup.TryGetAck(packet.From, AltCtrlMsgType.Schema, header.Seq,
                                        header.SessionId, now,
                                        out cachedAck, out cachedSession))
            {
                SendControlOnce(packet.From, AltCtrlMsgType.Ack, cachedSession, cachedAck);
                AltCtrlLog.WarnThrottled("schema-duplicate",
                                         "Duplicate SCHEMA from " + Describe(packet) +
                                         "; re-ACK only, schema unchanged.");
                return;
            }

            // (2) §4.2: SCHEMA is a session message.
            if (session == null || session.State != AltCtrlSessionState.Claimed ||
                header.SessionId == 0 || header.SessionId != session.SessionId)
            {
                // Includes the ordering case where SCHEMA overtakes the CLAIM-ACK: the session
                // is still Claiming with id 0, so this copy is dropped and the device's 200 ms
                // retransmit supplies it. That is exactly why SCHEMA is RELIABLE, and it is why
                // there is deliberately no "hold on to it until the session exists" buffer here.
                return;
            }

            // (3) SCHEMA counts as session traffic (§6.7).
            session.LastDeviceTrafficSec = now;

            // (4)
            SchemaPayload payload = Decode<SchemaPayload>(packet, "SCHEMA");
            if (payload == null)
            {
                return;                        // Decode already emitted a throttled warning
            }

            // The device id is taken from the endpoint/session-routed record — the
            // payload's copy is a display field. §6.0 requires tolerating a deviceId mismatch;
            // role is validated below because it is the claimed functional identity.
            if (!string.IsNullOrEmpty(payload.deviceId) &&
                !string.Equals(payload.deviceId, session.DeviceId, StringComparison.Ordinal))
            {
                AltCtrlLog.WarnThrottled("schema-deviceid",
                                         "SCHEMA from " + Describe(packet) + " reports deviceId \"" +
                                         payload.deviceId + "\" but the session was established " +
                                         "with \"" + session.DeviceId + "\"; using the session's.");
            }

            // (5)
            DeviceSchema schema;
            string error;
            if (!SchemaRoleMatches(session.Role, payload.role))
            {
                schema = null;
                error = "SCHEMA role \"" + (payload.role ?? string.Empty) +
                        "\" does not match claimed role \"" + session.Role + "\"";
            }
            else if (!DeviceSchema.TryParse(payload, out schema, out error))
            {
                schema = null;
            }

            if (schema == null)
            {
                // The reason goes into SchemaError, NOT LastFailure — see DeviceSession.
                session.SchemaError = error;

                // The device is ACKed even though we rejected the schema: without an ACK it
                // would burn all 5 retransmits for nothing.
                string rejectAck = SendAckFor(packet.From, AltCtrlMsgType.Schema, header.Seq,
                                              false, session.SessionId, Truncate(error, 48));
                _inboundDedup.Record(packet.From, AltCtrlMsgType.Schema, header.Seq,
                                     header.SessionId, now, rejectAck, session.SessionId);

                AltCtrlLog.Error("Schema from " + session.DeviceId + " rejected: " + error);
                RaiseSchemaEvent(SchemaRejected, session, "SchemaRejected");
                return;
            }

            // (6)
            session.SchemaError = null;
            session.Schema = schema;
            session.Binding = new AltCtrlBinding(session.DeviceId, schema);

            string ack = SendAckFor(packet.From, AltCtrlMsgType.Schema, header.Seq, true,
                                    session.SessionId, string.Empty);
            _inboundDedup.Record(packet.From, AltCtrlMsgType.Schema, header.Seq,
                                 header.SessionId, now, ack, session.SessionId);

            AltCtrlLog.Info("Schema from " + session.DeviceId + ": " + schema.Describe() +
                            " hash " + schema.HashText);
            RaiseSchemaEvent(SchemaReceived, session, "SchemaReceived");
        }

        /// <summary>
        /// Both schema events fire synchronously inside <see cref="Pump"/>'s receive loop, so an
        /// exception escaping a subscriber would abandon the remaining packets and every step
        /// after them (retransmit tick, session tick, heartbeat targets). Same treatment as
        /// <c>SessionChanged</c>.
        /// </summary>
        void RaiseSchemaEvent(Action<DeviceSession> handler, DeviceSession session, string what)
        {
            if (handler == null)
            {
                return;
            }
            try
            {
                handler(session);
            }
            catch (Exception ex)
            {
                AltCtrlLog.Error("A " + what + " handler threw: " + ex);
            }
        }

        internal static bool SchemaRoleMatches(string claimedRole, string schemaRole)
        {
            return !string.IsNullOrEmpty(schemaRole) &&
                   string.Equals(claimedRole, schemaRole, StringComparison.Ordinal);
        }

        /// <summary>
        /// INPUT (PROTOCOL.md §7) — binary, unreliable, never ACKed. Every failure path here
        /// drops the packet silently or with a throttled warning; nothing throws, because this
        /// runs hundreds of times a second.
        /// </summary>
        void HandleInput(in ReceivedPacket packet, AltCtrlHeader header, DeviceSession session)
        {
            // (1) + (2) §4.2. Covers "INPUT from a device we have no session with" too.
            if (session == null || session.State != AltCtrlSessionState.Claimed ||
                header.SessionId == 0 || header.SessionId != session.SessionId)
            {
                return;
            }

            // (3) §6.7 counts "any other session traffic" as keeping the session alive.
            session.LastDeviceTrafficSec = packet.ArrivalSec;

            AltCtrlBinding binding = session.Binding;
            if (binding == null)
            {
                // Normal for the ~1 RTT between the CLAIM-ACK and the SCHEMA, and it persists if
                // the schema was rejected or never arrived. The slot layer reports that; here it
                // is only worth a throttled note.
                AltCtrlLog.WarnThrottled("input-before-schema",
                                         "INPUT from " + session.DeviceId +
                                         " arrived before a valid schema; dropped.");
                return;
            }

            DeviceSchema schema = binding.Schema;
            if (_valueScratch.Length < schema.Inputs.Count)
            {
                _valueScratch = new AltCtrlFieldValue[schema.Inputs.Count];
            }

            string error;
            if (!InputUnpacker.TryUnpack(packet.Data, AltCtrlProtocol.HeaderSize,
                                         packet.Length - AltCtrlProtocol.HeaderSize,
                                         schema, _valueScratch, out error))
            {
                binding.CountDropped();
                AltCtrlLog.WarnThrottled("input-unpack:" + session.DeviceId,
                                         "Dropping INPUT from " + session.DeviceId + ": " + error);
                return;
            }

            // §4.1 data domain. No logging: out-of-order arrival is ordinary on wireless, and a
            // warning per late packet would be its own denial of service.
            if (!binding.AcceptSeq(header.Seq))
            {
                return;
            }

            binding.Apply(_valueScratch, packet.ArrivalSec);
        }

        void HandleBusy(in ReceivedPacket packet, IPAddress fromIp, DeviceSession session)
        {
            BusyPayload busy = Decode<BusyPayload>(packet, "BUSY");
            if (busy == null)
            {
                return;
            }

            uint ackedSeq = unchecked((uint)busy.ackSeq);

            // A BUSY only counts while a CLAIM with that seq is actually pending. A late BUSY
            // answering an earlier attempt must never tear down a session that has since been
            // established.
            if (!_reliable.TryComplete(fromIp, AltCtrlMsgType.Claim, ackedSeq,
                                       ControlSendOutcome.Busy, null, busy))
            {
                AltCtrlLog.WarnThrottled("stale-busy",
                                         "Ignoring a stale BUSY from " + Describe(packet) +
                                         " (ackSeq " + busy.ackSeq + " matches no pending claim).");
                return;
            }

            if (session != null)
            {
                session.LastDeviceTrafficSec = packet.ArrivalSec;
            }
        }

        // ------------------------------------------------------------------
        // per-session timing
        // ------------------------------------------------------------------

        void TickSession(DeviceSession session, double now, bool deferForBacklog)
        {
            if (session.State == AltCtrlSessionState.Claiming)
            {
                // Watchdog only. On the normal path the reliable sender's give-up fires first at
                // ~1.2 s — including when BUSY packets are being lost, because the CLAIM keeps
                // retransmitting and the device answers each one with a fresh BUSY. This 1.5 s
                // timeout exists for the cases where the give-up cannot fire on time: Pump()
                // stalled by a long import or a modal dialog, or retransmit scheduling drift. It
                // stops the UI from sitting on "claiming…" forever.
                if ((now - session.ClaimStartedSec) > AltCtrlProtocol.ClaimTimeoutSec)
                {
                    // Cancel rather than complete: the watchdog reports its own reason instead of
                    // the sender's generic "gave up".
                    _reliable.Cancel(session.Endpoint.Address, AltCtrlMsgType.Claim,
                                     session.PendingSeq);
                    session.PendingSeq = 0;
                    Fail(session, "claim timed out", now);
                }
                return;
            }

            if (session.State != AltCtrlSessionState.Claimed)
            {
                return;
            }

            if (ShouldSessionTimeout(session.LastDeviceTrafficSec, now, deferForBacklog))
            {
                EnterLost(session, "no heartbeat from the device for " +
                                   AltCtrlProtocol.SessionTimeoutSec.ToString("0.0") + " s", now);
                return;
            }

            // Newer INPUT may still be inside the bounded listener backlog. Defer freshness
            // until the queue catches up, for the same reason liveness timeout is deferred.
            if (!deferForBacklog && session.Binding != null)
            {
                session.Binding.UpdateFreshness(now);
            }

            // Before the cross-check below, not after: every branch of it can return early (a
            // device whose ANNOUNCE has not been seen since the claim hits the second one every
            // time), and outputs must keep flowing regardless.
            PumpOutputs(session, now);

            // Cross-check against what the device is broadcasting. Read-only: nothing here ever
            // touches the registry or starts a claim.
            DiscoveredDevice device;
            if (!DiscoveryService.Instance.Registry.TryGet(session.DeviceId, out device))
            {
                return;
            }

            // Only ANNOUNCEs that arrived AFTER the claim may be used as evidence about it.
            if (device.LastSeenSec <= session.ClaimedAtSec)
            {
                return;
            }

            if (device.BootGeneration != session.DeviceBootGenerationAtClaim)
            {
                EnterLost(session, "device rebooted", now);
                return;
            }

            if (device.SessionId != 0 && device.SessionId != session.SessionId)
            {
                EnterLost(session, "device reports session #" + device.SessionId +
                                   " — somebody else claimed it", now);
                return;
            }

            if (string.Equals(device.Status, "idle", StringComparison.Ordinal))
            {
                // One extra announce interval of grace, and only for this condition. The guard
                // above is only milliseconds wide, and an ANNOUNCE that was already in flight
                // before the CLAIM was ACKed can easily be ingested a few milliseconds after it —
                // which would kill a session that was just established. A backwards uptime or a
                // foreign session id cannot come from a pre-claim broadcast, so those two need no
                // grace period.
                if (device.LastSeenSec > session.ClaimedAtSec + AltCtrlProtocol.AnnounceIntervalSec)
                {
                    EnterLost(session, "device reports itself idle", now);
                }
            }
        }

        internal static bool ShouldSessionTimeout(double lastTrafficSec, double nowSec,
                                                  bool deferForBacklog)
        {
            return !deferForBacklog &&
                   (nowSec - lastTrafficSec) > AltCtrlProtocol.SessionTimeoutSec;
        }

        internal static bool ShouldDeferForBacklog(bool receiveBacklog, double backlogSinceSec,
                                                   double nowSec)
        {
            // A post-stall queue normally drains in a few bounded pumps. If another device or
            // hostile sender keeps it permanently non-empty, global deferral must not keep every
            // unrelated session alive forever.
            return receiveBacklog && !double.IsNaN(backlogSinceSec) &&
                   (nowSec - backlogSinceSec) <= AltCtrlProtocol.SessionTimeoutSec;
        }

        /// <summary>
        /// Sends this session's OUTPUT packet when it is due (PROTOCOL.md §7.1, downlink).
        /// <para>
        /// Two gates, in this order. The rate cap comes first and applies to everything: a game
        /// writing an output on every frame of a 200 fps loop must not turn into 200 packets a
        /// second. Then, if nothing has changed, the keepalive decides — see
        /// <see cref="AltCtrlProtocol.OutputKeepaliveSec"/> for why an unreliable downlink cannot
        /// be purely change-driven.
        /// </para>
        /// <para>
        /// Best effort by design: no ACK, no retry, droppable (§4.1). A failed send is not worth
        /// reporting here — the next tick is at most 16 ms away.
        /// </para>
        /// </summary>
        void PumpOutputs(DeviceSession session, double now)
        {
            AltCtrlBinding binding = session.Binding;
            if (binding == null || binding.OutputCount == 0)
            {
                return;
            }

            double since = now - session.LastOutputSentSec;
            if (since < 1.0 / AltCtrlProtocol.OutputMaxRateHz)
            {
                return;
            }
            if (!binding.OutputsDirty && since < AltCtrlProtocol.OutputKeepaliveSec)
            {
                return;
            }

            DeviceSchema schema = binding.Schema;
            int count = schema.Outputs.Count;
            if (_outputScratch.Length < count)
            {
                _outputScratch = new AltCtrlFieldValue[count];
            }
            binding.CopyOutputsTo(_outputScratch);

            int size = AltCtrlProtocol.HeaderSize + schema.OutputPayloadSize;
            if (_outputPacket.Length < size)
            {
                _outputPacket = new byte[size];
            }

            AltCtrlHeader.Write(_outputPacket, AltCtrlMsgType.Output, unchecked(++_dataSeq),
                                session.SessionId, AltCtrlFlags.None);

            string error;
            if (!OutputPacker.TryPack(_outputScratch, schema, _outputPacket,
                                      AltCtrlProtocol.HeaderSize, out error))
            {
                // Unreachable unless schema and binding disagree. Do not mark it sent: dirty
                // state must remain retryable after every local failure.
                AltCtrlLog.WarnThrottled("output-pack:" + session.DeviceId,
                                         "Could not pack OUTPUT for " + session.DeviceId +
                                         ": " + error);
                return;
            }

            RecordOutputSendResult(session, binding, now,
                                   SendRaw(_outputPacket, size, session.Endpoint));
        }

        internal static void RecordOutputSendResult(DeviceSession session, AltCtrlBinding binding,
                                                    double now, bool sent)
        {
            if (sent)
            {
                session.LastOutputSentSec = now;
                binding.MarkOutputsSent();
            }
        }

        void EnterLost(DeviceSession session, string reason, double now)
        {
            session.LastFailure = "lost: " + reason;
            session.LastFailureSec = now;
            ushort dying = session.SessionId;
            SetState(session, AltCtrlSessionState.Lost, now);

            // Stop beating at it immediately...
            RebuildHeartbeatTargets();

            // ...and try to tell the device, because the loss may be one-directional: if only the
            // device→Unity path is broken, the device still sees our heartbeats and would stay
            // CLAIMED forever. If the device already rebooted or re-issued its session id, this
            // packet is discarded by the §4.2 mismatch rule, which is harmless.
            if (dying != 0)
            {
                session.SessionId = dying;
                SendBestEffortRelease(session, "timeout");
                session.SessionId = 0;
            }

            // Lost is only ever entered from Claimed, where nothing is awaiting an ACK, so there
            // is no pending entry to unwind here.
            session.PendingSeq = 0;

            AltCtrlLog.Warn("Session with " + session.DeviceId + " lost: " + reason +
                            ". It will NOT be re-claimed automatically — press Claim again.");
        }

        /// <summary>
        /// Fires a RELEASE without waiting for an ACK: one seq, three back-to-back copies with
        /// the RETRANSMIT bit set on the 2nd and 3rd (the device's dedup table makes the extras
        /// idempotent).
        /// <para>
        /// This is <b>best effort and nothing more</b>. Three datagrams sent back to back share a
        /// send queue and a congestion event, so their losses are strongly correlated and the
        /// real reliability is closer to one attempt than to three. The actual safety net is
        /// always the device's own 2.5 s heartbeat timeout. Used where there is no opportunity to
        /// wait for an ACK: editor quit, domain reload, and entering the Lost state.
        /// </para>
        /// </summary>
        void SendBestEffortRelease(DeviceSession session, string reason)
        {
            if (session == null || session.Endpoint == null || session.SessionId == 0 ||
                !_listener.IsRunning)
            {
                return;
            }

            ReleasePayload payload = new ReleasePayload();
            payload.reason = reason;

            byte[] body = Encoding.UTF8.GetBytes(JsonUtility.ToJson(payload));
            byte[] packet = new byte[AltCtrlProtocol.HeaderSize + body.Length];
            uint seq = NextSeq();
            AltCtrlHeader.Write(packet, AltCtrlMsgType.Release, seq, session.SessionId,
                                AltCtrlFlags.Json | AltCtrlFlags.Reliable);
            Buffer.BlockCopy(body, 0, packet, AltCtrlProtocol.HeaderSize, body.Length);

            SendRaw(packet, packet.Length, session.Endpoint);
            packet[10] |= (byte)AltCtrlFlags.Retransmit;
            SendRaw(packet, packet.Length, session.Endpoint);
            SendRaw(packet, packet.Length, session.Endpoint);
        }

        // ------------------------------------------------------------------
        // plumbing
        // ------------------------------------------------------------------

        /// <summary>
        /// The one control-domain sequence counter of this endpoint (PROTOCOL.md §4.1).
        /// <c>Interlocked</c> because <see cref="HeartbeatPump"/>'s thread draws from it too;
        /// unchecked because uint32 wraparound is exactly the specified behaviour.
        /// </summary>
        internal uint NextSeq()
        {
            return unchecked((uint)Interlocked.Increment(ref _controlSeqRaw));
        }

        /// <summary>
        /// Send adapter handed to <see cref="ReliableControlSender"/> and
        /// <see cref="HeartbeatPump"/>. Called from the main thread AND the heartbeat thread, so
        /// it does nothing but forward and stash the error text in a volatile field for
        /// <see cref="Pump"/> to pick up — no logging, no Unity API.
        /// </summary>
        bool SendRaw(byte[] data, int length, IPEndPoint to)
        {
            string error;
            if (_listener.Send(data, length, to, out error))
            {
                return true;
            }
            _sendError = error;
            return false;
        }

        /// <summary>
        /// Sends one ACK for a message the device sent us (PROTOCOL.md §6.3) and returns the
        /// JSON that went out, so the caller can cache it in the dedup table.
        /// <para>
        /// M3 is the first time Unity is the ACK <b>sender</b>. An ACK is never RELIABLE (§4.3 —
        /// that would recurse), and it always goes back to the source endpoint of the message it
        /// answers (§2.2).
        /// </para>
        /// </summary>
        string SendAckFor(IPEndPoint to, AltCtrlMsgType ackedType, uint ackedSeq, bool ok,
                          ushort headerSession, string msg)
        {
            AckPayload payload = new AckPayload();
            payload.ackType = (int)ackedType;
            payload.ackSeq = unchecked((int)ackedSeq);
            payload.ok = ok;
            payload.sessionId = 0;              // only a CLAIM-ACK carries an id here (§6.3)
            payload.msg = msg ?? string.Empty;

            string json = JsonUtility.ToJson(payload);
            SendControlOnce(to, AltCtrlMsgType.Ack, headerSession, json);
            return json;
        }

        /// <summary>
        /// Sends one unreliable control message: header + UTF-8 JSON body, with <b>no trailing
        /// NUL</b> (§6.0 — the datagram length is the exact JSON byte length).
        /// </summary>
        bool SendControlOnce(IPEndPoint to, AltCtrlMsgType type, ushort headerSession, string json,
                             AltCtrlFlags extraFlags = AltCtrlFlags.None)
        {
            if (to == null || json == null)
            {
                return false;
            }

            byte[] body = Encoding.UTF8.GetBytes(json);
            byte[] datagram = new byte[AltCtrlProtocol.HeaderSize + body.Length];
            AltCtrlHeader.Write(datagram, type, NextSeq(), headerSession,
                                AltCtrlFlags.Json | extraFlags);
            Buffer.BlockCopy(body, 0, datagram, AltCtrlProtocol.HeaderSize, body.Length);

            return SendRaw(datagram, datagram.Length, to);
        }

        /// <summary>
        /// Cuts a diagnostic string down to what fits the device's <c>safeMsg[64]</c> buffer.
        /// Only the copy that travels back to the device is shortened — the console and
        /// <c>session.SchemaError</c> keep the full text, which is the only thing that makes a
        /// canonical-string disagreement diagnosable.
        /// </summary>
        static string Truncate(string text, int max)
        {
            if (string.IsNullOrEmpty(text) || text.Length <= max)
            {
                return text ?? string.Empty;
            }
            return text.Substring(0, max);
        }

        void SetState(DeviceSession session, AltCtrlSessionState state, double now)
        {
            bool wasBeating = IsHeartbeatState(session.State);
            session.State = state;
            session.StateEnteredSec = now;

            // Session-scoped data dies with the session. This must happen BEFORE SessionChanged
            // fires: otherwise a handler processing "Lost" can still see — and keep hold of — a
            // Binding belonging to a dead session. It is also why a device that reboots and gets
            // re-assigned starts its seq filter cleanly.
            if (state == AltCtrlSessionState.None || state == AltCtrlSessionState.Lost)
            {
                session.Schema = null;
                session.Binding = null;
                session.SchemaError = null;
            }
            if (wasBeating != IsHeartbeatState(state))
            {
                _heartbeatTargetsDirty = true;
            }

            if (SessionChanged != null)
            {
                try
                {
                    SessionChanged(session);
                }
                catch (Exception ex)
                {
                    AltCtrlLog.Error("A SessionChanged handler threw: " + ex);
                }
            }
        }

        static bool IsHeartbeatState(AltCtrlSessionState state)
        {
            return state == AltCtrlSessionState.Claimed || state == AltCtrlSessionState.Releasing;
        }

        /// <summary>
        /// Publishes a fresh immutable target array to the heartbeat thread. Always a new array —
        /// the one already published is treated as read-only by both sides.
        /// </summary>
        void RebuildHeartbeatTargets()
        {
            _heartbeatTargetsDirty = false;
            if (_heartbeat == null)
            {
                return;
            }

            int count = 0;
            for (int i = 0; i < _sessionList.Count; i++)
            {
                if (IsHeartbeatState(_sessionList[i].State) && _sessionList[i].SessionId != 0)
                {
                    count++;
                }
            }

            HeartbeatPump.Target[] targets = new HeartbeatPump.Target[count];
            int w = 0;
            for (int i = 0; i < _sessionList.Count && w < count; i++)
            {
                DeviceSession session = _sessionList[i];
                if (!IsHeartbeatState(session.State) || session.SessionId == 0)
                {
                    continue;
                }
                targets[w].To = session.Endpoint;
                targets[w].SessionId = session.SessionId;
                w++;
            }

            // An empty array simply idles the thread; there is no need to stop and restart it.
            _heartbeat.SetTargets(targets);
        }

        DeviceSession FindSessionForPacket(IPEndPoint from, ushort sessionId)
        {
            if (from == null)
            {
                return null;
            }
            for (int i = 0; i < _sessionList.Count; i++)
            {
                DeviceSession session = _sessionList[i];
                if (SessionMatchesPacket(session, from, sessionId))
                {
                    return session;
                }
            }
            return null;
        }

        internal static bool SessionMatchesPacket(DeviceSession session, IPEndPoint from,
                                                  ushort sessionId)
        {
            if (session == null || from == null || session.Endpoint == null ||
                !session.Endpoint.Equals(from))
            {
                return false;
            }

            // CLAIM replies have no session yet. Restrict them to the one pending claim so an
            // old Lost record at a DHCP-reused address cannot capture the packet.
            if (sessionId == 0)
            {
                return session.State == AltCtrlSessionState.Claiming;
            }

            return session.IsLive && session.SessionId == sessionId;
        }

        static T Decode<T>(in ReceivedPacket packet, string what) where T : class
        {
            int payloadLength = packet.Length - AltCtrlProtocol.HeaderSize;
            if (payloadLength <= 0)
            {
                return null;
            }

            try
            {
                // TrimEnd('\0') is defensive: no terminator is transmitted, but JsonUtility throws
                // on a trailing NUL if a firmware ever sends one (PROTOCOL.md §6.0).
                string json = Encoding.UTF8
                    .GetString(packet.Data, AltCtrlProtocol.HeaderSize, payloadLength)
                    .TrimEnd('\0');
                return JsonUtility.FromJson<T>(json);
            }
            catch (Exception ex)
            {
                AltCtrlLog.WarnThrottled("session-json:" + what,
                                         "Malformed " + what + " payload from " +
                                         Describe(packet) + ": " + ex.Message);
                return null;
            }
        }

        void DrainBackgroundErrors()
        {
            string listenerError = _listener.LastError;
            if (!string.IsNullOrEmpty(listenerError) &&
                !string.Equals(listenerError, _loggedListenerError, StringComparison.Ordinal))
            {
                _loggedListenerError = listenerError;
                AltCtrlLog.Warn("Session socket: " + listenerError);
            }

            if (_heartbeat != null)
            {
                string heartbeatError = _heartbeat.LastError;
                if (!string.IsNullOrEmpty(heartbeatError) &&
                    !string.Equals(heartbeatError, _loggedHeartbeatError, StringComparison.Ordinal))
                {
                    _loggedHeartbeatError = heartbeatError;
                    AltCtrlLog.Warn("Heartbeat thread: " + heartbeatError);
                }
            }

            string sendError = _sendError;
            if (!string.IsNullOrEmpty(sendError) &&
                !string.Equals(sendError, _loggedSendError, StringComparison.Ordinal))
            {
                _loggedSendError = sendError;
                _lastError = sendError;
                AltCtrlLog.Warn("Session send failed: " + sendError);
            }
        }

        void ReportThrottledPumpStall(double now)
        {
            if (double.IsNegativeInfinity(_lastPumpSec))
            {
                return;
            }

            double gap = now - _lastPumpSec;
            if (gap <= PumpStallWarnSec || _sessionList.Count == 0)
            {
                return;
            }
            if ((now - _lastStallWarnSec) < 10.0)
            {
                return;
            }

            _lastStallWarnSec = now;
            AltCtrlLog.Info("editor update was throttled for " + gap.ToString("0.0") +
                            " s; session timeout detection and the UI lag behind (heartbeats are " +
                            "unaffected — they run on a dedicated thread).");
        }

        static string Describe(in ReceivedPacket packet)
        {
            return packet.From == null ? "(unknown source)" : packet.From.ToString();
        }

        static string SafeMachineName()
        {
            try
            {
                return Environment.MachineName;
            }
            catch
            {
                return "unity";
            }
        }

        /// <summary>
        /// Reduces a label to <c>[A-Za-z0-9_-]</c>, mapping everything else (CJK characters,
        /// spaces, quotes, backslashes, …) to '_'. Two reasons, both real:
        /// <list type="bullet">
        /// <item>it guarantees one byte per character, so cutting to 15 characters is also a cut
        /// to 15 bytes and cannot split a UTF-8 sequence the device would then truncate again;</item>
        /// <item>the device pastes this string straight into its ANNOUNCE JSON, so a label
        /// containing a quote or a backslash would make that broadcast unparseable — and the
        /// device would vanish from <i>every</i> Unity instance's list, not just this one.</item>
        /// </list>
        /// The firmware sanitises it a second time; neither pass is redundant, because the device
        /// must not trust any client on the LAN.
        /// </summary>
        public static string SanitizeLabel(string raw)
        {
            if (string.IsNullOrEmpty(raw))
            {
                return "unity";
            }

            StringBuilder builder = new StringBuilder(raw.Length);
            for (int i = 0; i < raw.Length; i++)
            {
                char c = raw[i];
                bool keep = (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') ||
                            (c >= '0' && c <= '9') || c == '_' || c == '-';
                builder.Append(keep ? c : '_');
            }
            return builder.ToString();
        }
    }
}

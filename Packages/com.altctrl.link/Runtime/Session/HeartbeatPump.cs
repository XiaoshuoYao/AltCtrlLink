using System;
using System.Net;
using System.Text;
using System.Threading;

namespace AltCtrl.Link
{
    /// <summary>
    /// Sends the 500 ms in-session HEARTBEAT (PROTOCOL.md §6.7) from a dedicated background
    /// thread. This is the <b>only</b> thread M2 adds, and the second in the package after
    /// <c>UdpListener</c>'s receive thread.
    /// <para>
    /// <b>Why a thread and not <c>EditorApplication.update</c>:</b> the editor throttles its
    /// update loop hard when it loses focus, and a 500 ms beat against a 2500 ms timeout has no
    /// slack for that. The M2 acceptance tests make this unavoidable rather than theoretical —
    /// verifying BUSY means driving a second Unity instance or a PowerShell script, which by
    /// definition leaves the first editor unfocused. On the update loop the device would time
    /// the first instance's session out mid-test and BUSY could never be observed.
    /// </para>
    ///
    /// <para><b>THREAD CONTRACT — read this before editing anything below.</b></para>
    /// <list type="number">
    /// <item>Only <c>System.*</c> is allowed here (<c>Encoding</c>, <c>Interlocked</c>,
    /// <c>Volatile</c>, <c>Thread</c>, <c>AutoResetEvent</c>), plus exactly two package members
    /// that are verified pure C#: <c>AltCtrlHeader.Write</c> (byte writes) and
    /// <c>AltCtrlClock.NowSec</c> (a <c>Stopwatch</c> read).</item>
    /// <item><b>Forbidden:</b> <c>JsonUtility</c> (not thread safe — it returns garbage or throws
    /// off the main thread), <c>AltCtrlLog</c> / <c>UnityEngine.Debug</c> (misattributed stacks,
    /// and the editor console can deadlock during domain reload), any <c>UnityEditor</c> API,
    /// <c>DeviceSession</c> objects, and <c>SessionService</c>'s dictionaries. The heartbeat JSON
    /// is 30 bytes; it is concatenated here with plain BCL calls.</item>
    /// <item>The only data crossing the boundary is an <b>immutable</b> <see cref="Target"/>
    /// array. The main thread publishes a brand new array through <see cref="SetTargets"/>
    /// (<c>Volatile.Write</c>); this thread takes the reference with <c>Volatile.Read</c> and
    /// only reads it. Never mutate a published array in place. No locks, no shared mutable
    /// state.</item>
    /// <item>seq numbers come from the injected <c>Func&lt;uint&gt;</c>, which is
    /// <c>SessionService.NextSeq()</c> and is <c>Interlocked</c> precisely because the main
    /// thread draws from the same counter.</item>
    /// <item>Sending goes through the injected send delegate — <c>UdpListener.Send</c>, which is
    /// documented as safe to call while the receive thread is blocked in <c>ReceiveFrom</c>.</item>
    /// <item>The loop wakes every 100 ms, so heartbeat jitter is ≤ 100 ms — irrelevant against a
    /// 500 ms interval and a 2500 ms timeout — and <see cref="Stop"/> can interrupt it at once.</item>
    /// <item><c>IsBackground = true</c> (it must never hold the editor process open) and
    /// <see cref="Stop"/> is idempotent, signals the event and joins with a bound. <b>Stop must
    /// complete inside <c>beforeAssemblyReload</c>.</b> A thread leaked across a domain reload is
    /// the one fatal mistake here: it shows up as the device receiving heartbeats from several
    /// ghost sessions after a few recompiles.</item>
    /// <item>Errors go into the volatile <see cref="LastError"/>; the main thread reads it in
    /// <c>Pump()</c> and decides whether to log.</item>
    /// </list>
    /// </summary>
    public sealed class HeartbeatPump : IDisposable
    {
        /// <summary>One live session to beat at. Immutable once published.</summary>
        public struct Target
        {
            public IPEndPoint To;
            public ushort SessionId;
        }

        // Wake-up granularity. Small enough that a 500 ms beat never drifts noticeably, large
        // enough that the thread costs nothing.
        const int PollMs = 100;

        readonly Func<byte[], int, IPEndPoint, bool> _sendFn;
        readonly Func<uint> _nextSeq;
        readonly AutoResetEvent _stopEvent = new AutoResetEvent(false);

        Target[] _targets = new Target[0];
        Thread _thread;
        volatile bool _running;
        int _runId;
        RunState _runState = new RunState();
        double _lastSendSec = double.NegativeInfinity;

        sealed class RunState
        {
            public volatile string LastError;
            public long PacketsSent;
        }

        public HeartbeatPump(Func<byte[], int, IPEndPoint, bool> sendFn, Func<uint> nextSeq)
        {
            if (sendFn == null)
            {
                throw new ArgumentNullException("sendFn");
            }
            if (nextSeq == null)
            {
                throw new ArgumentNullException("nextSeq");
            }
            _sendFn = sendFn;
            _nextSeq = nextSeq;
        }

        public bool IsRunning { get { return _running; } }

        /// <summary>Last send failure, or null. Written here, read by the main thread.</summary>
        public string LastError { get { return Volatile.Read(ref _runState).LastError; } }

        /// <summary>Heartbeats handed to the socket since <see cref="Start"/>.</summary>
        public long PacketsSent
        {
            get
            {
                RunState runState = Volatile.Read(ref _runState);
                return Interlocked.Read(ref runState.PacketsSent);
            }
        }

        /// <summary>Starts the thread. Idempotent.</summary>
        public void Start()
        {
            if (_running)
            {
                return;
            }

            _lastSendSec = double.NegativeInfinity;
            int runId = Interlocked.Increment(ref _runId);
            RunState runState = new RunState();
            Volatile.Write(ref _runState, runState);
            _running = true;

            _thread = new Thread(() => ThreadLoop(runId, runState))
            {
                IsBackground = true,
                Name = "AltCtrl.HeartbeatPump"
            };
            _thread.Start();
        }

        /// <summary>
        /// Signals the thread and waits for it, bounded. Idempotent, and safe to call from
        /// <c>AssemblyReloadEvents.beforeAssemblyReload</c> — where it is in fact mandatory.
        /// </summary>
        public void Stop()
        {
            _running = false;
            Interlocked.Increment(ref _runId);

            try { _stopEvent.Set(); } catch { }

            Thread thread = _thread;
            _thread = null;
            if (thread != null && thread.IsAlive)
            {
                try { thread.Join(500); } catch { }
            }

            Volatile.Write(ref _targets, new Target[0]);
        }

        /// <summary>
        /// Publishes a new target set. Main thread only. The array is replaced wholesale and
        /// must never be modified afterwards — the pump thread reads it without a lock.
        /// </summary>
        public void SetTargets(Target[] snapshot)
        {
            Volatile.Write(ref _targets, snapshot ?? new Target[0]);
        }

        public void Dispose()
        {
            Stop();
            try { _stopEvent.Close(); } catch { }
        }

        void ThreadLoop(int runId, RunState runState)
        {
            // One global cadence is enough: every live session is beaten on the same tick, so no
            // per-target timer is needed.
            byte[] buffer = new byte[64];

            while (_running && runId == Volatile.Read(ref _runId))
            {
                try
                {
                    Target[] targets = Volatile.Read(ref _targets);
                    double now = AltCtrlClock.NowSec;

                    if (targets != null && targets.Length > 0 &&
                        (now - _lastSendSec) >= AltCtrlProtocol.HeartbeatIntervalSec)
                    {
                        _lastSendSec = now;

                        // PROTOCOL.md §6.7. `t` is the sender's own millisecond clock, for
                        // round-trip/drift diagnostics only; `seqAck` stays 0 until there is a
                        // data domain (M3).
                        //
                        // The string is rebuilt every tick on purpose. The tempting alternative —
                        // pre-encode the packet once and overwrite the digits of `t` in place —
                        // needs fixed-width digits, and {"t":0012} is not valid JSON. At 2 Hz the
                        // cost of a 30-byte concat is not worth that trap.
                        long ms = (long)(now * 1000.0);
                        string json = string.Concat("{\"t\":", ms.ToString(
                                          System.Globalization.CultureInfo.InvariantCulture),
                                      ",\"seqAck\":0}");
                        byte[] body = Encoding.UTF8.GetBytes(json);
                        int length = AltCtrlProtocol.HeaderSize + body.Length;
                        if (length > buffer.Length)
                        {
                            buffer = new byte[length];
                        }
                        Buffer.BlockCopy(body, 0, buffer, AltCtrlProtocol.HeaderSize, body.Length);

                        for (int i = 0; i < targets.Length; i++)
                        {
                            if (runId != Volatile.Read(ref _runId))
                            {
                                return;
                            }

                            if (targets[i].To == null)
                            {
                                continue;
                            }

                            // HEARTBEAT is a session message: the header carries the live session
                            // id and the device validates it (§4.2). Unreliable — no ACK, never
                            // retransmitted.
                            AltCtrlHeader.Write(buffer, AltCtrlMsgType.Heartbeat, _nextSeq(),
                                                targets[i].SessionId, AltCtrlFlags.Json);

                            if (_sendFn(buffer, length, targets[i].To))
                            {
                                Interlocked.Increment(ref runState.PacketsSent);
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    // Must never escape: an unhandled exception here would kill the thread and
                    // every session would silently time out 2.5 s later.
                    runState.LastError = "Heartbeat thread error: " + ex.Message;
                }

                if (runId != Volatile.Read(ref _runId))
                {
                    return;
                }

                _stopEvent.WaitOne(PollMs);
            }
        }
    }
}

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace AltCtrl.Link
{
    /// <summary>
    /// A generic "bind a UDP port and pump datagrams into a queue" background thread.
    /// <para>
    /// This is the <b>only</b> thread in the package. Its single responsibility is to receive
    /// bytes and enqueue copies of them. It never parses a packet, never touches a UnityEngine
    /// API, and never logs — problems are surfaced through <see cref="LastError"/>, which the
    /// main thread reads.
    /// </para>
    /// <para>
    /// M1 uses one instance as the discovery socket (port 47600, <c>reuseAddress: true</c>).
    /// M2 adds a second instance as the session socket (port 0 ⇒ ephemeral,
    /// <c>reuseAddress: false</c>) owned by <c>SessionService</c>, plus the one method the
    /// receive-only discovery socket never uses: <see cref="Send"/>.
    /// </para>
    /// <para>
    /// <b>The discovery socket must never call <see cref="Send"/>.</b> Devices reply to the
    /// source endpoint of whatever they received (PROTOCOL.md §2.2), and on Windows a unicast
    /// datagram addressed to a port shared by several <c>SO_REUSEADDR</c> sockets is delivered
    /// to exactly one of them, unspecified which.
    /// </para>
    /// </summary>
    public sealed class UdpListener : IDisposable
    {
        // Larger than AltCtrlProtocol.MaxPacketSize on purpose: an oversized datagram must be
        // *received and discarded*, not turned into a WSAEMSGSIZE exception that we then have to
        // recover from. A shared LAN carries SSDP / vendor discovery packets bigger than 1200 B.
        const int ReceiveBufferSize = 2048;

        // Bound on the hand-off queue, so an editor that stops pumping (long import, modal
        // dialog, ...) cannot grow it without limit.
        const int MaxQueuedPackets = 512;

        // Give up only after this many *consecutive* unexpected errors. The counter is reset by
        // any successful receive, so an occasional oddity can never accumulate into a shutdown.
        const int ConsecutiveErrorLimit = 50;

        // Windows-only ioctl. Without it, an ICMP "port unreachable" caused by an earlier SendTo
        // makes the *next* ReceiveFrom throw WSAECONNRESET. The M1 discovery socket never sends
        // so it cannot hit this, but M2 reuses this class as the session socket where a device
        // going offline triggers it reliably. Turn it off up front.
        const int SIO_UDP_CONNRESET = unchecked((int)0x9800000C);

        readonly ConcurrentQueue<ReceivedPacket> _queue = new ConcurrentQueue<ReceivedPacket>();

        Socket _socket;
        Thread _thread;
        volatile bool _running;
        volatile string _lastError;
        int _boundPort;
        int _queuedCount;
        long _packetsReceived;
        long _packetsDropped;
        long _packetsSent;

        /// <summary>True between a successful <see cref="Start"/> and <see cref="Stop"/>.</summary>
        public bool IsRunning { get { return _running; } }

        /// <summary>
        /// Last error text, or null. Written by the socket thread, read by the main thread —
        /// which is why it is a <c>volatile</c> string rather than a Unity log call.
        /// </summary>
        public string LastError { get { return _lastError; } }

        /// <summary>The port actually bound. Meaningful after binding port 0.</summary>
        public int BoundPort { get { return _boundPort; } }

        /// <summary>Datagrams accepted into the queue since <see cref="Start"/>.</summary>
        public long PacketsReceived { get { return Interlocked.Read(ref _packetsReceived); } }

        /// <summary>Datagrams discarded: oversized, unreadable, or evicted from a full queue.</summary>
        public long PacketsDropped { get { return Interlocked.Read(ref _packetsDropped); } }

        /// <summary>
        /// Datagrams handed to the socket since <see cref="Start"/>. Surfaced in the Device
        /// Browser toolbar because "did anything actually leave this machine?" is the first
        /// question worth answering when a claim never gets a reply.
        /// </summary>
        public long PacketsSent { get { return Interlocked.Read(ref _packetsSent); } }

        /// <summary>Datagrams currently waiting to be drained by the main thread.</summary>
        public int QueuedCount { get { return Volatile.Read(ref _queuedCount); } }

        /// <summary>
        /// Binds the socket and starts the receive thread.
        /// </summary>
        /// <param name="port">Port to bind, or 0 for an OS-assigned ephemeral port.</param>
        /// <param name="reuseAddress">
        /// True for the discovery socket, so several processes on this machine can share port
        /// 47600 and all receive the same broadcasts. False for a session socket.
        /// </param>
        /// <param name="enableBroadcast">Whether the socket may send to a broadcast address.</param>
        /// <returns>
        /// True on success. On failure this returns false and sets <see cref="LastError"/>; it
        /// never throws, so the UI can display the reason instead of the editor logging an
        /// exception.
        /// </returns>
        public bool Start(int port, bool reuseAddress, bool enableBroadcast)
        {
            if (_running)
            {
                return true;
            }

            // A terminal receive-loop failure leaves IsRunning false. Finish disposing and
            // joining that generation before publishing a replacement socket/thread.
            Stop();

            _lastError = null;
            Interlocked.Exchange(ref _packetsReceived, 0);
            Interlocked.Exchange(ref _packetsDropped, 0);
            Interlocked.Exchange(ref _packetsSent, 0);
            Interlocked.Exchange(ref _queuedCount, 0);
            ClearQueue();

            Socket socket = null;
            try
            {
                socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);

                if (reuseAddress)
                {
                    // Both of these MUST happen before Bind; setting them afterwards throws.
                    // Note: do NOT replace this with `new UdpClient(port)` — UdpClient binds
                    // exclusively, so a second listener on this machine would fail with
                    // AddressAlreadyInUse.
                    socket.ExclusiveAddressUse = false;
                    socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                }

                socket.EnableBroadcast = enableBroadcast;

                // Wake the blocking ReceiveFrom periodically so the thread can observe _running.
                socket.ReceiveTimeout = 500;

                try
                {
                    socket.IOControl(SIO_UDP_CONNRESET, new byte[] { 0, 0, 0, 0 }, null);
                }
                catch
                {
                    // Not supported off Windows. Harmless — the exception handling in the receive
                    // loop covers the same condition.
                }

                socket.Bind(new IPEndPoint(IPAddress.Any, port));

                IPEndPoint local = socket.LocalEndPoint as IPEndPoint;
                _boundPort = local != null ? local.Port : port;
            }
            catch (Exception ex)
            {
                _lastError = "Failed to bind UDP port " + port + ": " + ex.Message;
                if (socket != null)
                {
                    try { socket.Close(); } catch { }
                }
                return false;
            }

            _socket = socket;
            _running = true;

            Socket captured = socket;
            _thread = new Thread(() => ReceiveLoop(captured));
            _thread.IsBackground = true;   // never keeps the editor/player alive
            _thread.Name = "AltCtrl.UdpListener";
            _thread.Start();

            return true;
        }

        /// <summary>
        /// Stops the thread and releases the socket. Idempotent, and safe to call from
        /// <c>AssemblyReloadEvents.beforeAssemblyReload</c>.
        /// </summary>
        public void Stop()
        {
            _running = false;

            Socket socket = _socket;
            _socket = null;
            if (socket != null)
            {
                // Closing the socket unblocks a thread sitting in ReceiveFrom; it then sees
                // ObjectDisposedException (or Interrupted/OperationAborted) and exits.
                try { socket.Close(); } catch { }
            }

            Thread thread = _thread;
            _thread = null;
            if (thread != null && thread.IsAlive)
            {
                // Bounded join: the socket is already released, so even a thread that somehow
                // fails to exit cannot hold the port.
                try { thread.Join(500); } catch { }
            }

            ClearQueue();
            Interlocked.Exchange(ref _queuedCount, 0);
        }

        /// <summary>
        /// Moves up to <paramref name="maxPackets"/> queued datagrams into
        /// <paramref name="into"/>. Main thread only. Returns how many were moved.
        /// </summary>
        public int Drain(List<ReceivedPacket> into, int maxPackets = 64)
        {
            if (into == null || maxPackets <= 0)
            {
                return 0;
            }

            int moved = 0;
            ReceivedPacket packet;
            while (moved < maxPackets && _queue.TryDequeue(out packet))
            {
                Interlocked.Decrement(ref _queuedCount);
                into.Add(packet);
                moved++;
            }
            return moved;
        }

        /// <summary>
        /// Sends <paramref name="length"/> bytes of <paramref name="data"/> from the <b>bound</b>
        /// socket, so the device's replies come back to this very port (PROTOCOL.md §2.2).
        /// Opening a separate send socket would give the packets a different source port and the
        /// replies would land on a port nobody is listening to.
        /// <para>
        /// Callable from the main thread <b>and</b> from <c>HeartbeatPump</c>'s thread while the
        /// receive thread is blocked in <c>ReceiveFrom</c>: .NET permits concurrent
        /// <c>SendTo</c> / <c>ReceiveFrom</c> on a single <see cref="Socket"/>. Nothing here
        /// touches instance state other than the interlocked counter, and the caller's buffer is
        /// only read — the receive buffer is never reused for sending.
        /// </para>
        /// <para>
        /// Never throws. A failure returns false and reports the reason through
        /// <paramref name="error"/> so the UI can show it. <c>Start</c> already disabled
        /// <c>SIO_UDP_CONNRESET</c>, which is what stops the ICMP "port unreachable" from a
        /// device that went offline from killing the receive thread — that only matters for a
        /// socket which sends, i.e. this one.
        /// </para>
        /// </summary>
        public bool Send(byte[] data, int length, IPEndPoint to, out string error)
        {
            // Local copy: Stop() nulls the field, and Send runs concurrently with it on two
            // other threads. Reading the field twice could hand us a null between the checks.
            Socket socket = _socket;

            if (socket == null || !_running)
            {
                error = "session socket is not running";
                return false;
            }
            if (data == null || length <= 0 || length > data.Length)
            {
                error = "invalid buffer";
                return false;
            }
            if (to == null)
            {
                error = "no destination endpoint";
                return false;
            }

            try
            {
                socket.SendTo(data, 0, length, SocketFlags.None, to);
            }
            catch (ObjectDisposedException)
            {
                error = "session socket was closed";
                return false;
            }
            catch (SocketException ex)
            {
                error = "SendTo " + to + " failed (" + ex.SocketErrorCode + "): " + ex.Message;
                return false;
            }
            catch (Exception ex)
            {
                error = "SendTo " + to + " failed: " + ex.Message;
                return false;
            }

            Interlocked.Increment(ref _packetsSent);
            error = null;
            return true;
        }

        public void Dispose()
        {
            Stop();
        }

        void ClearQueue()
        {
            ReceivedPacket discard;
            while (_queue.TryDequeue(out discard))
            {
            }
        }

        void ReceiveLoop(Socket socket)
        {
            byte[] buffer = new byte[ReceiveBufferSize];
            EndPoint remote = new IPEndPoint(IPAddress.Any, 0);
            int consecutiveErrors = 0;

            try
            {
                while (_running)
                {
                    int received;
                    try
                    {
                        received = socket.ReceiveFrom(buffer, 0, buffer.Length, SocketFlags.None, ref remote);
                    }
                    catch (ObjectDisposedException)
                    {
                        // Stop() disposed the socket. This is NOT a SocketException and must be
                        // caught separately, otherwise it escapes and kills the thread noisily.
                        if (_running)
                        {
                            _lastError = "Receive loop stopped because its socket was disposed.";
                        }
                        break;
                    }
                    catch (SocketException ex)
                    {
                        SocketError code = ex.SocketErrorCode;

                    // Normal path: the 500 ms wakeup that lets us re-check _running.
                        if (code == SocketError.TimedOut)
                        {
                            continue;
                        }

                    // Recoverable, per-packet conditions. Dropping the packet and carrying on is
                    // mandatory here: treating any of these as fatal produces the worst possible
                    // failure mode — "it worked for a while and then silently stopped forever".
                        if (code == SocketError.MessageSize ||
                            code == SocketError.ConnectionReset ||
                            code == SocketError.NetworkReset ||
                            code == SocketError.HostUnreachable ||
                            code == SocketError.ConnectionRefused)
                        {
                            Interlocked.Increment(ref _packetsDropped);
                            continue;
                        }

                    // These mean Stop() closed the socket underneath us.
                        if (code == SocketError.Interrupted ||
                            code == SocketError.OperationAborted ||
                            code == SocketError.NotSocket ||
                            code == SocketError.Shutdown)
                        {
                            if (_running)
                            {
                                _lastError = "Receive loop stopped unexpectedly (" + code + ").";
                            }
                            break;
                        }

                        Interlocked.Increment(ref _packetsDropped);
                        consecutiveErrors++;
                        _lastError = "ReceiveFrom failed (" + code + "): " + ex.Message;
                        if (consecutiveErrors >= ConsecutiveErrorLimit)
                        {
                            _lastError = "Receive loop stopped after " + consecutiveErrors +
                                         " consecutive errors; last was " + code + ": " + ex.Message;
                            break;
                        }

                    // Short backoff. Without it, an error that returns immediately would burn the
                    // whole retry budget within a millisecond.
                        Thread.Sleep(10);
                        continue;
                    }
                    catch (Exception ex)
                    {
                        consecutiveErrors++;
                        _lastError = "Receive loop error: " + ex.Message;
                        if (consecutiveErrors >= ConsecutiveErrorLimit)
                        {
                            _lastError = "Receive loop stopped after " + consecutiveErrors +
                                         " consecutive errors; last was: " + ex.Message;
                            break;
                        }
                        Thread.Sleep(10);
                        continue;
                    }

                    // A successful receive clears the error budget, so only a genuinely stuck socket
                    // can ever reach ConsecutiveErrorLimit.
                    consecutiveErrors = 0;

                    if (received <= 0)
                    {
                        continue;
                    }

                    if (received > AltCtrlProtocol.MaxPacketSize)
                    {
                    // Received deliberately (see ReceiveBufferSize) so that we can drop it
                    // cleanly instead of letting the stack raise WSAEMSGSIZE.
                        Interlocked.Increment(ref _packetsDropped);
                        continue;
                    }

                // NOT pooled, and that is a decision rather than an omission (M3).
                //
                // Note this is TWO objects per datagram, not one: the byte[] copy below plus the
                // IPEndPoint a few lines further down. Do the arithmetic before proposing a
                // pool. M3's INPUT packet is 23 bytes and a device streams 30 Hz, i.e. ~690 B/s
                // and 60 objects/s. Saturating the protocol — 100 Hz x 8 devices x 32 f32
                // fields, ~144 B per packet — still only comes to ~115 KB/s, 800 packets/s and
                // 1600 objects/s. For Unity's gen0 that is below noise: a single Debug.Log or
                // string.Concat costs more.
                //
                // Pooling would break this class's current contract — "Data.Length == Length and
                // the main thread may hold the packet for as long as it likes" — and force every
                // consumer into "you must return the buffer". That is complexity traded for a
                // saving that does not exist.
                //
                // Re-evaluate only if either of these becomes true: single packets above ~1 KB,
                // or an aggregate packet rate above ~1 kHz.
                    byte[] copy = new byte[received];
                    Buffer.BlockCopy(buffer, 0, copy, 0, received);

                    IPEndPoint fromEndPoint = remote as IPEndPoint;
                    IPEndPoint from = fromEndPoint != null
                        ? new IPEndPoint(fromEndPoint.Address, fromEndPoint.Port)
                        : null;

                    ReceivedPacket packet;
                    packet.Data = copy;
                    packet.Length = received;
                    packet.From = from;
                    packet.ArrivalSec = AltCtrlClock.NowSec;

                    _queue.Enqueue(packet);
                    Interlocked.Increment(ref _packetsReceived);

                    if (Interlocked.Increment(ref _queuedCount) > MaxQueuedPackets)
                    {
                        ReceivedPacket evicted;
                        if (_queue.TryDequeue(out evicted))
                        {
                            Interlocked.Decrement(ref _queuedCount);
                            Interlocked.Increment(ref _packetsDropped);
                        }
                    }
                }
            }
            finally
            {
                // The receive loop owns this captured socket generation. Terminal failure must
                // release it even when Stop() was never called by the main thread.
                try { socket.Close(); } catch { }
                Socket owned = Interlocked.CompareExchange(ref _socket, null, socket);
                if (ReferenceEquals(owned, socket))
                {
                    _running = false;
                }
            }
        }
    }
}

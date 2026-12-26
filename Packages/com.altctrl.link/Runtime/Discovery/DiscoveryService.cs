using System;
using System.Collections.Generic;

namespace AltCtrl.Link
{
    /// <summary>
    /// Facade over the discovery socket and the device registry.
    /// <para>
    /// Usage from the main thread: <see cref="Start"/> once, <see cref="Pump"/> every frame or
    /// editor update, <see cref="Stop"/> when done.
    /// </para>
    /// <para>
    /// M1 ships no MonoBehaviour driver on purpose — the Device Browser editor window calls
    /// <see cref="Pump"/>, which is what lets discovery work in edit mode with no scene objects
    /// and without entering Play mode. A runtime driver arrives in M3 with the data stream.
    /// </para>
    /// </summary>
    public sealed class DiscoveryService : IDisposable
    {
        const int MaxPacketsPerPump = 64;

        static DiscoveryService s_instance;

        /// <summary>
        /// Process-wide instance. There is exactly one discovery socket per process; several
        /// processes may still share port 47600 thanks to SO_REUSEADDR.
        /// </summary>
        public static DiscoveryService Instance
        {
            get
            {
                if (s_instance == null)
                {
                    s_instance = new DiscoveryService();
                }
                return s_instance;
            }
        }

        readonly UdpListener _discovery = new UdpListener();
        readonly DeviceRegistry _registry = new DeviceRegistry();
        readonly List<ReceivedPacket> _scratch = new List<ReceivedPacket>(MaxPacketsPerPump);
        readonly HashSet<string> _owners = new HashSet<string>(StringComparer.Ordinal);

        // The session layer lives in Session/SessionService.cs — deliberately NOT here. It owns
        // its own ephemeral UdpListener, the retransmit queue and the claim state machine, and it
        // only ever READS this class's registry. Keeping the dependency one-directional is what
        // makes "discovery has no side effects" a compile-time property instead of a comment.
        // The two also have different lifetimes: closing the Device Browser stops discovery, but
        // a claimed session must keep beating.

        string _lastError;

        /// <summary>The live device list.</summary>
        public DeviceRegistry Registry { get { return _registry; } }

        public bool IsRunning { get { return _discovery.IsRunning; } }

        /// <summary>The port the discovery socket actually bound.</summary>
        public int BoundPort { get { return _discovery.BoundPort; } }

        public long PacketsReceived { get { return _discovery.PacketsReceived; } }

        public long PacketsDropped { get { return _discovery.PacketsDropped; } }

        /// <summary>
        /// The most recent error, or null. Covers both a failed <see cref="Start"/> and errors
        /// reported later by the socket thread.
        /// </summary>
        public string LastError
        {
            get
            {
                string threadError = _discovery.LastError;
                return threadError ?? _lastError;
            }
        }

        /// <summary>
        /// Binds the discovery socket and starts listening. Never throws: on failure it returns
        /// false and fills <see cref="LastError"/> so the UI can show the reason.
        /// </summary>
        public bool Start(int port = AltCtrlProtocol.DevicePort)
        {
            if (_discovery.IsRunning)
            {
                return true;
            }

            if (!BitConverter.IsLittleEndian)
            {
                // The wire format is little-endian and both supported ends are little-endian
                // machines, so nothing in this package performs byte swapping.
                _lastError = "This platform is big-endian; AltCtrl protocol v1 assumes little-endian.";
                AltCtrlLog.Error(_lastError);
                return false;
            }

            _lastError = null;

            // reuseAddress: several listeners on this machine must all receive the broadcasts.
            // enableBroadcast: harmless on a receive-only socket, and required once M2 sends.
            if (!_discovery.Start(port, reuseAddress: true, enableBroadcast: true))
            {
                _lastError = _discovery.LastError ?? ("Could not bind UDP port " + port + ".");
                AltCtrlLog.Error("Discovery failed to start. " + _lastError);
                return false;
            }

            AltCtrlLog.Info("Discovery listening on 0.0.0.0:" + _discovery.BoundPort +
                            " (SO_REUSEADDR). Devices are expected to broadcast to port " +
                            AltCtrlProtocol.DevicePort + ".");
            return true;
        }

        /// <summary>
        /// Starts discovery for a named process-local owner. The listener stops when the final
        /// owner releases it, preventing the runtime and editor browser from stopping each other.
        /// </summary>
        public bool Acquire(string owner, int port = AltCtrlProtocol.DevicePort)
        {
            if (string.IsNullOrEmpty(owner))
            {
                throw new ArgumentException("Discovery owner must be non-empty.", "owner");
            }
            _owners.Add(owner);
            return Start(port);
        }

        public void Release(string owner)
        {
            if (string.IsNullOrEmpty(owner) || !_owners.Remove(owner) || _owners.Count != 0)
            {
                return;
            }
            StopListener();
        }

        /// <summary>Stops listening and releases the socket. Idempotent.</summary>
        public void Stop()
        {
            _owners.Clear();
            StopListener();
        }

        void StopListener()
        {
            bool wasRunning = _discovery.IsRunning;
            _discovery.Stop();
            _scratch.Clear();
            if (wasRunning)
            {
                AltCtrlLog.Info("Discovery stopped.");
            }
        }

        /// <summary>
        /// Main-thread work: drain the socket queue, parse the packets, then age the registry.
        /// Cheap and safe to call when stopped. At most <c>MaxPacketsPerPump</c> packets are
        /// handled per call so a backlog can never stall the editor; the rest waits for the next
        /// call.
        /// </summary>
        public void Pump()
        {
            _scratch.Clear();
            _discovery.Drain(_scratch, MaxPacketsPerPump);

            for (int i = 0; i < _scratch.Count; i++)
            {
                _registry.Ingest(_scratch[i]);
            }
            _scratch.Clear();

            _registry.Tick(AltCtrlClock.NowSec);
        }

        /// <summary>Empties the device list. Does not stop listening.</summary>
        public void Clear()
        {
            _registry.Clear();
        }

        public void Dispose()
        {
            Stop();
            _registry.Clear();
            if (ReferenceEquals(s_instance, this))
            {
                s_instance = null;
            }
        }
    }
}

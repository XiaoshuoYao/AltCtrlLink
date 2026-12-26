using System.Net;

namespace AltCtrl.Link
{
    /// <summary>
    /// One device seen on the LAN — a pure presentation record built from ANNOUNCE broadcasts.
    /// <para>
    /// Being listed here carries <b>no</b> relationship to the device: nothing is connected,
    /// claimed or reserved. Claiming is always a separate, explicit, manual user action (M2).
    /// </para>
    /// </summary>
    public sealed class DiscoveredDevice
    {
        /// <summary>MAC address, uppercase colon-separated. The registry key. Display only.</summary>
        public string DeviceId { get; internal set; }

        /// <summary>The role baked into the firmware — the matching identity.</summary>
        public string Role { get; internal set; }

        /// <summary>Optional friendly name; empty when unset.</summary>
        public string Name { get; internal set; }

        /// <summary>"idle" or "claimed", as reported by the device.</summary>
        public string Status { get; internal set; }

        /// <summary>Owner label while claimed; empty while idle.</summary>
        public string Owner { get; internal set; }

        /// <summary>Session ID while claimed, 0 while idle. Display only, never validated.</summary>
        public int SessionId { get; internal set; }

        /// <summary>Protocol version reported by the device.</summary>
        public int ProtocolVersion { get; internal set; }

        /// <summary>Firmware version string, display only.</summary>
        public string FirmwareVersion { get; internal set; }

        /// <summary>Source address of the last ANNOUNCE — never taken from the payload.</summary>
        public IPAddress Address { get; internal set; }

        /// <summary>Source port of the last ANNOUNCE.</summary>
        public int Port { get; internal set; }

        /// <summary>Device <c>millis()</c> from the last ANNOUNCE.</summary>
        public long UptimeMs { get; internal set; }

        /// <summary>Increments when consecutive ANNOUNCE samples prove the device restarted.</summary>
        public uint BootGeneration { get; internal set; }

        internal bool HasRestartCandidate { get; set; }
        internal long RestartCandidateUptimeMs { get; set; }

        /// <summary><see cref="AltCtrlClock.NowSec"/> when the last ANNOUNCE arrived.</summary>
        public double LastSeenSec { get; internal set; }

        /// <summary>False once nothing has been heard for <c>OfflineTimeoutSec</c>.</summary>
        public bool IsOnline { get; internal set; }

        /// <summary>ANNOUNCE packets received since discovery (reset when the device reboots).</summary>
        public int AnnounceCount { get; internal set; }

        /// <summary>True when the device speaks a protocol version this package does not.</summary>
        public bool ProtocolMismatch
        {
            get { return ProtocolVersion != AltCtrlProtocol.Version; }
        }

        /// <summary>Seconds since the last ANNOUNCE, measured on the AltCtrlClock timeline.</summary>
        public double SecondsSinceSeen(double nowSec)
        {
            return nowSec - LastSeenSec;
        }

        /// <summary>"192.168.1.42:47600", or "?" before any packet has arrived.</summary>
        public string EndpointText
        {
            get { return Address == null ? "?" : Address + ":" + Port; }
        }

        public override string ToString()
        {
            return (string.IsNullOrEmpty(Role) ? "(no role)" : Role) + " " + DeviceId + " @ " + EndpointText;
        }
    }
}

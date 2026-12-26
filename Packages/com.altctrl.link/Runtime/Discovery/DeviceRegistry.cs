using System;
using System.Collections.Generic;
using System.Text;
using UnityEngine;

namespace AltCtrl.Link
{
    /// <summary>
    /// The live device list. Parses ANNOUNCE packets and tracks online/offline state.
    /// <para>
    /// <b>Main thread only.</b> <c>JsonUtility</c> is not thread safe and may only be used on the
    /// main thread — that is precisely why the socket thread does nothing but copy bytes, and all
    /// decoding happens here, inside <c>DiscoveryService.Pump()</c>.
    /// </para>
    /// <para>
    /// This class is strictly an observer. Neither <see cref="Ingest"/> nor any of the four
    /// events may ever initiate a connection, a claim or any other binding — discovery must have
    /// no side effects, by project convention.
    /// </para>
    /// </summary>
    public sealed class DeviceRegistry
    {
        // ponytail: fixed cap; add authenticated discovery only if 128 real devices are insufficient.
        const int MaxDevices = 128;

        readonly Dictionary<string, DiscoveredDevice> _byId =
            new Dictionary<string, DiscoveredDevice>(StringComparer.Ordinal);

        readonly List<DiscoveredDevice> _devices = new List<DiscoveredDevice>();

        /// <summary>Every device currently known, online or not.</summary>
        public IReadOnlyList<DiscoveredDevice> Devices { get { return _devices; } }

        /// <summary>Raised the first time a device is seen.</summary>
        public event Action<DiscoveredDevice> DeviceDiscovered;

        /// <summary>Raised for every accepted ANNOUNCE.</summary>
        public event Action<DiscoveredDevice> DeviceUpdated;

        /// <summary>Raised when a device transitions offline ⇒ online.</summary>
        public event Action<DiscoveredDevice> DeviceOnline;

        /// <summary>Raised when a device has been silent for <c>OfflineTimeoutSec</c>.</summary>
        public event Action<DiscoveredDevice> DeviceOffline;

        public bool TryGet(string deviceId, out DiscoveredDevice device)
        {
            if (string.IsNullOrEmpty(deviceId))
            {
                device = null;
                return false;
            }
            return _byId.TryGetValue(deviceId, out device);
        }

        /// <summary>
        /// Parses one received datagram and updates the list. Ignores anything that is not a
        /// well-formed ANNOUNCE.
        /// </summary>
        public void Ingest(in ReceivedPacket packet)
        {
            if (packet.Data == null || packet.Length < AltCtrlProtocol.HeaderSize)
            {
                return;
            }

            AltCtrlHeader header;
            string rejectReason;
            if (!AltCtrlHeader.TryReadAnyVersion(packet.Data, packet.Length, out header,
                                                 out rejectReason))
            {
                // A shared LAN is full of unrelated UDP broadcasts; they must never reach the
                // device list, and they must never flood the console either.
                AltCtrlLog.WarnThrottled(
                    "reject:" + rejectReason,
                    "Ignoring a packet from " + DescribeSource(packet) + ": " + rejectReason);
                return;
            }

            if (header.Type != AltCtrlMsgType.Announce)
            {
                // The discovery socket is receive-only and only ever sees broadcasts. Session
                // traffic (ACK / BUSY / HEARTBEAT / SCHEMA) arrives on the ephemeral session
                // socket owned by Session/SessionService.cs, because devices reply to the source
                // endpoint of the request (PROTOCOL.md §2.2). Anything that is not an ANNOUNCE is
                // ignored here by design — there is nothing to route.
                return;
            }

            // ANNOUNCE seq is used for logging only. It is deliberately NOT used to discard
            // anything — no dedup, no monotonic check. A device that reboots restarts its
            // controlSeq at 1, so a "stale packet" rule would make the rebooted device invisible
            // until the counter wrapped (~4.3 billion packets). NEVER write
            //     if (seq <= lastSeq) return;
            // here. (PROTOCOL.md §4.1)
            //
            // Likewise the header sessionId is always 0 for ANNOUNCE and is not validated
            // (PROTOCOL.md §4.2).

            int payloadLength = packet.Length - AltCtrlProtocol.HeaderSize;
            if (payloadLength <= 0)
            {
                return;
            }

            string json;
            try
            {
                // TrimEnd('\0') is defensive: the protocol says no terminator is transmitted, but
                // JsonUtility throws on a trailing NUL and a one-call guard is far cheaper than
                // debugging that in the field.
                json = Encoding.UTF8
                    .GetString(packet.Data, AltCtrlProtocol.HeaderSize, payloadLength)
                    .TrimEnd('\0');
            }
            catch (Exception ex)
            {
                AltCtrlLog.WarnThrottled("utf8", "ANNOUNCE payload is not valid UTF-8: " + ex.Message);
                return;
            }

            AnnouncePayload payload;
            try
            {
                payload = JsonUtility.FromJson<AnnouncePayload>(json);
            }
            catch (Exception ex)
            {
                AltCtrlLog.WarnThrottled("json", "Malformed ANNOUNCE JSON from " +
                                                 DescribeSource(packet) + ": " + ex.Message);
                return;
            }

            if (payload == null || string.IsNullOrEmpty(payload.deviceId))
            {
                AltCtrlLog.WarnThrottled("noid", "ANNOUNCE from " + DescribeSource(packet) +
                                                 " has no deviceId; ignored.");
                return;
            }

            if (AltCtrlLog.VerboseEnabled)
            {
                AltCtrlLog.Verbose("ANNOUNCE seq=" + header.Seq + " from " + DescribeSource(packet) +
                                   " " + payload.deviceId + " (" + payload.role + ")");
            }

            ApplyAnnounce(payload, packet, header.Version);
        }

        void ApplyAnnounce(AnnouncePayload payload, in ReceivedPacket packet,
                           int headerProtocolVersion)
        {
            DiscoveredDevice device;
            bool isNew = !_byId.TryGetValue(payload.deviceId, out device);
            if (isNew)
            {
                if (_devices.Count >= MaxDevices)
                {
                    AltCtrlLog.WarnThrottled(
                        "device-cap", "Discovery list is full; ignoring new ANNOUNCE.");
                    return;
                }

                device = new DiscoveredDevice();
                device.DeviceId = payload.deviceId;
                device.AnnounceCount = 0;
                device.IsOnline = false;
                _byId.Add(payload.deviceId, device);
                _devices.Add(device);
            }
            bool wasOnline = device.IsOnline;
            if (!isNew)
            {
                bool hasCandidate = device.HasRestartCandidate;
                long candidate = device.RestartCandidateUptimeMs;
                UptimeObservation observation = UptimeCounter.Observe(
                    device.UptimeMs, payload.uptimeMs, ref hasCandidate, ref candidate);
                device.HasRestartCandidate = hasCandidate;
                device.RestartCandidateUptimeMs = candidate;

                if (observation == UptimeObservation.PendingRestart)
                {
                    // Keep liveness current, but do not let one reordered datagram regress
                    // address/session/status data. A second advancing low-uptime sample confirms.
                    device.LastSeenSec = packet.ArrivalSec;
                    device.IsOnline = true;
                    if (!wasOnline)
                    {
                        Raise(DeviceOnline, device);
                    }
                    Raise(DeviceUpdated, device);
                    return;
                }

                if (observation == UptimeObservation.Restart)
                {
                    AltCtrlLog.Info("Device " + payload.deviceId + " (" + payload.role +
                                    ") appears to have rebooted; announcement counter reset.");
                    device.AnnounceCount = 0;
                    device.BootGeneration++;
                }
            }

            device.Role = payload.role ?? string.Empty;
            device.Name = payload.name ?? string.Empty;
            device.Status = string.IsNullOrEmpty(payload.status) ? "idle" : payload.status;
            device.Owner = payload.owner ?? string.Empty;
            device.SessionId = payload.sessionId;
            // Header version is authoritative. Parsing incompatible ANNOUNCE headers is allowed
            // only so the browser can show a useful protocol-mismatch diagnostic.
            device.ProtocolVersion = headerProtocolVersion;
            device.FirmwareVersion = payload.fw ?? string.Empty;
            device.UptimeMs = payload.uptimeMs;

            if (packet.From != null)
            {
                device.Address = packet.From.Address;
                device.Port = packet.From.Port;
            }

            device.LastSeenSec = packet.ArrivalSec;
            device.IsOnline = true;
            device.AnnounceCount++;

            // A device reporting a different protocol version is listed anyway, flagged, so the
            // user can see that the firmware is out of date. Silently dropping it would look
            // exactly like a network failure and be much harder to diagnose.
            if (device.ProtocolMismatch)
            {
                AltCtrlLog.WarnThrottled(
                    "protomismatch:" + device.DeviceId,
                    "Device " + device.DeviceId + " (" + device.Role + ") announces protocol v" +
                    device.ProtocolVersion + " but this package speaks v" + AltCtrlProtocol.Version +
                    ". Reflash the firmware from Firmware/AltCtrlLink.");
            }

            if (isNew)
            {
                AltCtrlLog.Info("Discovered " + device);
                Raise(DeviceDiscovered, device);
                Raise(DeviceOnline, device);
            }
            else if (!wasOnline)
            {
                AltCtrlLog.Info("Device back online: " + device);
                Raise(DeviceOnline, device);
            }

            Raise(DeviceUpdated, device);
        }

        /// <summary>
        /// Ages the list: flips silent devices to offline and forgets long-gone ones.
        /// Call once per main-thread update, after ingesting the packets of that update.
        /// </summary>
        public void Tick(double nowSec)
        {
            for (int i = _devices.Count - 1; i >= 0; i--)
            {
                DiscoveredDevice device = _devices[i];
                double silentFor = device.SecondsSinceSeen(nowSec);

                if (silentFor > AltCtrlProtocol.ForgetTimeoutSec)
                {
                    _devices.RemoveAt(i);
                    _byId.Remove(device.DeviceId);
                    AltCtrlLog.Info("Forgot " + device + " (silent for " +
                                    silentFor.ToString("F0") + " s)");
                    continue;
                }

                bool online = silentFor <= AltCtrlProtocol.OfflineTimeoutSec;
                if (device.IsOnline && !online)
                {
                    device.IsOnline = false;
                    AltCtrlLog.Info("Device offline: " + device);
                    Raise(DeviceOffline, device);
                }
                else
                {
                    device.IsOnline = online;
                }
            }
        }

        /// <summary>Empties the list without raising offline events.</summary>
        public void Clear()
        {
            _devices.Clear();
            _byId.Clear();
        }

        static void Raise(Action<DiscoveredDevice> handler, DiscoveredDevice device)
        {
            if (handler == null)
            {
                return;
            }

            // One misbehaving subscriber must not stop the registry from updating.
            try
            {
                handler(device);
            }
            catch (Exception ex)
            {
                AltCtrlLog.Error("A DeviceRegistry event handler threw: " + ex);
            }
        }

        static string DescribeSource(in ReceivedPacket packet)
        {
            return packet.From == null ? "(unknown source)" : packet.From.ToString();
        }
    }
}

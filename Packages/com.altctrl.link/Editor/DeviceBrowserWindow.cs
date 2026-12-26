using System.Collections.Generic;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using AltCtrl.Link;
using UnityEditor;
using UnityEngine;

namespace AltCtrl.Link.EditorTools
{
    /// <summary>
    /// A view of every AltCtrl device announcing itself on the LAN, plus the Claim / Release
    /// buttons.
    /// <para>
    /// Works in <b>edit mode</b>: the window drives <see cref="DiscoveryService.Pump"/> from
    /// <c>EditorApplication.update</c>, so no scene object and no Play mode are involved. The
    /// <i>session</i> layer is not driven from here — see <c>SessionLifecycleHooks</c> for why
    /// sessions must outlive this window.
    /// </para>
    /// <para>
    /// Apart from those two explicit buttons this window remains a pure observer: it makes no
    /// automatic selection, no automatic claim, and no automatic re-claim of anything, ever.
    /// </para>
    /// </summary>
    public sealed class DeviceBrowserWindow : EditorWindow
    {
        const string DiscoveryOwner = "editor-device-browser";
        const string AutoStartPrefKey = "AltCtrl.Link.AutoStart";
        const string VerbosePrefKey = "AltCtrl.Link.VerboseLogging";

        const double RepaintIntervalSec = 0.1;      // 10 Hz is plenty for a 1 Hz announcement rate
        const double LocalAddressRefreshSec = 10.0; // enumerating adapters is not free

        static readonly float[] ColumnWidths =
        {
            16f,    // online light
            130f,   // role
            110f,   // name
            140f,   // deviceId
            150f,   // ip:port
            70f,    // status
            90f,    // owner
            80f,    // last seen
            70f,    // fw
            50f,    // proto
            120f,   // session
            130f    // actions
        };

        static readonly string[] ColumnHeaders =
        {
            "",
            "Role",
            "Name",
            "Device ID",
            "IP : Port",
            "Status",
            "Owner",
            "Last seen",
            "FW",
            "Proto",
            "Session",
            ""
        };

        const int SessionColumn = 10;
        const int ActionColumn = 11;

        readonly List<DiscoveredDevice> _sorted = new List<DiscoveredDevice>();

        Vector2 _scroll;
        double _lastRepaintSec;
        bool _repaintRequested;

        string _localAddressText = "";
        double _localAddressRefreshedSec = double.NegativeInfinity;
        string _lastMessage = "";

        [MenuItem("Window/AltCtrl/Device Browser")]
        public static void Open()
        {
            DeviceBrowserWindow window = GetWindow<DeviceBrowserWindow>("AltCtrl Devices");
            window.minSize = new Vector2(560f, 220f);
            window.Show();
        }

        void OnEnable()
        {
            EditorApplication.update += OnEditorUpdate;
            AssemblyReloadEvents.beforeAssemblyReload += StopListening;
            EditorApplication.quitting += StopListening;

            AltCtrlLog.VerboseEnabled = EditorPrefs.GetBool(VerbosePrefKey, false);

            DeviceRegistry registry = DiscoveryService.Instance.Registry;
            registry.DeviceDiscovered += OnDeviceEvent;
            registry.DeviceOnline += OnDeviceEvent;
            registry.DeviceOffline += OnDeviceEvent;

            SessionService.Instance.SessionChanged += OnSessionEvent;

            if (EditorPrefs.GetBool(AutoStartPrefKey, true))
            {
                DiscoveryService.Instance.Acquire(DiscoveryOwner);
            }

            RefreshLocalAddresses();
        }

        void OnDisable()
        {
            EditorApplication.update -= OnEditorUpdate;
            AssemblyReloadEvents.beforeAssemblyReload -= StopListening;
            EditorApplication.quitting -= StopListening;

            DeviceRegistry registry = DiscoveryService.Instance.Registry;
            registry.DeviceDiscovered -= OnDeviceEvent;
            registry.DeviceOnline -= OnDeviceEvent;
            registry.DeviceOffline -= OnDeviceEvent;

            SessionService.Instance.SessionChanged -= OnSessionEvent;

            // Closing the window releases this tool's discovery lease. The runtime may keep the
            // shared listener alive through its independent lease.
            StopListening();

            // Sessions are deliberately NOT released here: docking or undocking this window also
            // raises OnDisable, and dropping the device on a panel drag would be absurd. Say so,
            // though, or a user who closed the window has no way back other than killing the
            // process or waiting for the device's 2.5 s timeout.
            int live = 0;
            IReadOnlyList<DeviceSession> sessions = SessionService.Instance.Sessions;
            for (int i = 0; i < sessions.Count; i++)
            {
                if (sessions[i].IsLive)
                {
                    live++;
                }
            }
            if (live > 0)
            {
                AltCtrlLog.Info(live + " session(s) are still running in the background; reopen " +
                                "Window → AltCtrl → Device Browser to release them.");
            }
        }

        static void StopListening()
        {
            DiscoveryService.Instance.Release(DiscoveryOwner);
        }

        void OnDeviceEvent(DiscoveredDevice device)
        {
            _repaintRequested = true;
        }

        void OnSessionEvent(DeviceSession session)
        {
            _repaintRequested = true;
        }

        void OnEditorUpdate()
        {
            // Discovery only. The session layer has its own [InitializeOnLoad] driver
            // (SessionLifecycleHooks) precisely so that it does not depend on this window.
            DiscoveryService.Instance.Pump();

            double now = AltCtrlClock.NowSec;
            if (_repaintRequested || (now - _lastRepaintSec) >= RepaintIntervalSec)
            {
                _repaintRequested = false;
                _lastRepaintSec = now;
                Repaint();
            }
        }

        void OnGUI()
        {
            DiscoveryService discovery = DiscoveryService.Instance;

            DrawToolbar(discovery);
            DrawLocalAddresses();

            EditorGUILayout.Space(2f);

            string error = discovery.LastError;
            if (!string.IsNullOrEmpty(error))
            {
                EditorGUILayout.HelpBox(error, MessageType.Error);
            }

            string sessionError = SessionService.Instance.LastError;
            if (!string.IsNullOrEmpty(sessionError))
            {
                EditorGUILayout.HelpBox("Session socket: " + sessionError, MessageType.Error);
            }

            BuildSortedList(discovery.Registry);

            if (_sorted.Count == 0)
            {
                DrawEmptyHint(discovery);
                return;
            }

            DrawTable();
            DrawSessionMessages();
        }

        /// <summary>
        /// Shows the most recent claim/release failure — BUSY, a rejection, or a timeout — for a
        /// few seconds, plus whatever the last button press reported synchronously.
        /// </summary>
        void DrawSessionMessages()
        {
            if (!string.IsNullOrEmpty(_lastMessage))
            {
                EditorGUILayout.HelpBox(_lastMessage, MessageType.Warning);
            }

            double now = AltCtrlClock.NowSec;
            IReadOnlyList<DeviceSession> sessions = SessionService.Instance.Sessions;
            for (int i = 0; i < sessions.Count; i++)
            {
                DeviceSession session = sessions[i];
                if (string.IsNullOrEmpty(session.LastFailure))
                {
                    continue;
                }
                if ((now - session.LastFailureSec) >= 10.0)
                {
                    continue;
                }
                EditorGUILayout.HelpBox(session.DeviceId + ": " + session.LastFailure,
                                        MessageType.Warning);
            }
        }

        void DrawToolbar(DiscoveryService discovery)
        {
            EditorGUILayout.BeginHorizontal(EditorStyles.toolbar);

            bool running = discovery.IsRunning;
            DrawStatusLight(running ? new Color(0.25f, 0.85f, 0.3f) : new Color(0.85f, 0.25f, 0.25f));

            string portText = running
                ? "Listening on 0.0.0.0:" + discovery.BoundPort
                : "Stopped (port " + AltCtrlProtocol.DevicePort + ")";
            GUILayout.Label(portText, EditorStyles.toolbarButton, GUILayout.Width(200f));

            if (running)
            {
                if (GUILayout.Button("Stop", EditorStyles.toolbarButton, GUILayout.Width(48f)))
                {
                    discovery.Release(DiscoveryOwner);
                    EditorPrefs.SetBool(AutoStartPrefKey, false);
                }
            }
            else
            {
                if (GUILayout.Button("Start", EditorStyles.toolbarButton, GUILayout.Width(48f)))
                {
                    discovery.Acquire(DiscoveryOwner);
                    EditorPrefs.SetBool(AutoStartPrefKey, true);
                }
            }

            if (GUILayout.Button("Clear", EditorStyles.toolbarButton, GUILayout.Width(48f)))
            {
                discovery.Clear();
                AltCtrlLog.ResetThrottles();
            }

            GUILayout.Label("Rx " + discovery.PacketsReceived + "  /  Dropped " + discovery.PacketsDropped,
                            EditorStyles.miniLabel, GUILayout.Width(170f));

            GUILayout.FlexibleSpace();

            // Session socket status. "Did anything actually leave this machine?" is the first
            // question worth answering when a claim gets no reply, so Tx is on screen.
            SessionService session = SessionService.Instance;
            DrawStatusLight(session.IsRunning
                                ? new Color(0.25f, 0.85f, 0.3f)
                                : new Color(0.45f, 0.45f, 0.45f));
            string sessionText = session.IsRunning
                ? "Session :" + session.BoundPort + "  Tx " + session.PacketsSent
                : "Session idle";
            GUILayout.Label(new GUIContent(sessionText,
                                           "Ephemeral UDP port used for CLAIM / RELEASE / " +
                                           "HEARTBEAT. Bound on the first Claim. This editor is " +
                                           "\"" + session.ClaimerLabel + "\"."),
                            EditorStyles.miniLabel, GUILayout.Width(190f));

            bool verbose = GUILayout.Toggle(AltCtrlLog.VerboseEnabled, "Verbose logging",
                                            EditorStyles.toolbarButton, GUILayout.Width(110f));
            if (verbose != AltCtrlLog.VerboseEnabled)
            {
                AltCtrlLog.VerboseEnabled = verbose;
                EditorPrefs.SetBool(VerbosePrefKey, verbose);
            }

            EditorGUILayout.EndHorizontal();
        }

        void DrawLocalAddresses()
        {
            double now = AltCtrlClock.NowSec;
            if ((now - _localAddressRefreshedSec) >= LocalAddressRefreshSec)
            {
                RefreshLocalAddresses();
            }

            EditorGUILayout.LabelField("Local IPv4: " + _localAddressText, EditorStyles.miniLabel);
        }

        // The number one cause of "nothing shows up" is that the PC's active adapter is on a
        // different subnet from the device (Hyper-V / WSL / VMware / Docker / VPN adapters, or
        // Ethernet and Wi-Fi both up). Showing every local address makes that diagnosable at a
        // glance. Cached, because enumerating adapters every OnGUI would be wasteful.
        void RefreshLocalAddresses()
        {
            _localAddressRefreshedSec = AltCtrlClock.NowSec;

            StringBuilder builder = new StringBuilder();
            try
            {
                NetworkInterface[] interfaces = NetworkInterface.GetAllNetworkInterfaces();
                for (int i = 0; i < interfaces.Length; i++)
                {
                    NetworkInterface adapter = interfaces[i];
                    if (adapter.OperationalStatus != OperationalStatus.Up)
                    {
                        continue;
                    }
                    if (adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                    {
                        continue;
                    }

                    UnicastIPAddressInformationCollection unicast = adapter.GetIPProperties().UnicastAddresses;
                    foreach (UnicastIPAddressInformation info in unicast)
                    {
                        IPAddress address = info.Address;
                        if (address.AddressFamily != AddressFamily.InterNetwork)
                        {
                            continue;
                        }
                        if (IPAddress.IsLoopback(address))
                        {
                            continue;
                        }

                        if (builder.Length > 0)
                        {
                            builder.Append(", ");
                        }
                        builder.Append(address).Append(" (").Append(adapter.Name).Append(')');
                    }
                }
            }
            catch (System.Exception ex)
            {
                builder.Length = 0;
                builder.Append("could not enumerate adapters: ").Append(ex.Message);
            }

            _localAddressText = builder.Length > 0 ? builder.ToString() : "none found";
        }

        void BuildSortedList(DeviceRegistry registry)
        {
            _sorted.Clear();
            IReadOnlyList<DiscoveredDevice> devices = registry.Devices;
            for (int i = 0; i < devices.Count; i++)
            {
                _sorted.Add(devices[i]);
            }

            // Online first, then role, then device id — a stable order so rows never jump around
            // while the user is reading them.
            _sorted.Sort(CompareDevices);
        }

        static int CompareDevices(DiscoveredDevice a, DiscoveredDevice b)
        {
            if (a.IsOnline != b.IsOnline)
            {
                return a.IsOnline ? -1 : 1;
            }

            int byRole = string.CompareOrdinal(a.Role ?? "", b.Role ?? "");
            if (byRole != 0)
            {
                return byRole;
            }

            return string.CompareOrdinal(a.DeviceId ?? "", b.DeviceId ?? "");
        }

        void DrawTable()
        {
            double now = AltCtrlClock.NowSec;

            _scroll = EditorGUILayout.BeginScrollView(_scroll);

            EditorGUILayout.BeginHorizontal(EditorStyles.toolbar);
            for (int c = 0; c < ColumnHeaders.Length; c++)
            {
                GUILayout.Label(ColumnHeaders[c], EditorStyles.miniBoldLabel, GUILayout.Width(ColumnWidths[c]));
            }
            EditorGUILayout.EndHorizontal();

            SessionService sessions = SessionService.Instance;

            Color originalColor = GUI.color;
            for (int i = 0; i < _sorted.Count; i++)
            {
                DiscoveredDevice device = _sorted[i];

                DeviceSession session;
                if (!sessions.TryGetSession(device.DeviceId, out session))
                {
                    session = null;
                }

                // "Taken by someone else": the device says it is claimed and it is not us.
                // Ownership is decided by our own session table, never by comparing owner label
                // strings — labels are truncated and two hosts can share a name.
                bool takenByOther = string.Equals(device.Status, "claimed", System.StringComparison.Ordinal) &&
                                    (session == null || !session.IsLive);

                if (device.ProtocolMismatch)
                {
                    GUI.color = new Color(1f, 0.45f, 0.4f);
                }
                else if (!device.IsOnline)
                {
                    GUI.color = Color.gray;
                }
                else if (takenByOther)
                {
                    // Greying out is a VISUAL cue only — the Claim button stays clickable, see
                    // DrawRowActions.
                    GUI.color = new Color(0.62f, 0.62f, 0.62f);
                }
                else
                {
                    GUI.color = originalColor;
                }

                EditorGUILayout.BeginHorizontal();

                Color light = device.IsOnline
                    ? new Color(0.25f, 0.85f, 0.3f)
                    : new Color(0.45f, 0.45f, 0.45f);
                DrawStatusLight(light);

                Label(device.Role, 1);
                Label(device.Name, 2);
                Label(device.DeviceId, 3);
                Label(device.EndpointText, 4);
                Label(device.IsOnline ? device.Status : "offline", 5);
                Label(string.IsNullOrEmpty(device.Owner) ? "-" : device.Owner, 6);
                Label(device.SecondsSinceSeen(now).ToString("F1") + " s", 7);
                Label(device.FirmwareVersion, 8);
                Label(device.ProtocolMismatch
                          ? "v" + device.ProtocolVersion + " !"
                          : "v" + device.ProtocolVersion,
                      9);

                Label(DescribeSession(session, device, takenByOther),
                      session != null && !string.IsNullOrEmpty(session.SchemaError)
                          ? session.SchemaError
                          : null,
                      SessionColumn);
                DrawRowActions(device, session, takenByOther, originalColor);

                EditorGUILayout.EndHorizontal();
            }
            GUI.color = originalColor;

            EditorGUILayout.EndScrollView();
        }

        static string DescribeSession(DeviceSession session, DiscoveredDevice device,
                                      bool takenByOther)
        {
            if (session != null)
            {
                switch (session.State)
                {
                    case AltCtrlSessionState.Claiming:
                        return "claiming…";
                    case AltCtrlSessionState.Claimed:
                        // Schema status, by priority. The "schema rejected" branch is the ONLY
                        // place this is visible when a device was claimed by hand from here and
                        // no slot is assigned to it: nothing subscribes to SchemaRejected in that
                        // case, so the session stays Claimed carrying its SchemaError and never
                        // gets a Binding. That is not a bug — a manual claim is not the slot
                        // layer's business — but it must be diagnosable.
                        if (!string.IsNullOrEmpty(session.SchemaError))
                        {
                            return "claimed #" + session.SessionId + " · schema rejected";
                        }
                        if (session.Schema != null)
                        {
                            return "claimed #" + session.SessionId + " · " + session.Schema.Describe();
                        }
                        return "claimed #" + session.SessionId + " · waiting schema";
                    case AltCtrlSessionState.Releasing:
                        return "releasing…";
                    case AltCtrlSessionState.Lost:
                        return string.IsNullOrEmpty(session.LastFailure)
                            ? "lost"
                            : session.LastFailure;
                    default:
                        break;
                }
            }

            if (takenByOther)
            {
                return "taken by " + (string.IsNullOrEmpty(device.Owner) ? "?" : device.Owner);
            }
            return "-";
        }

        /// <summary>
        /// The Claim / Release buttons.
        /// <para>
        /// A device claimed by somebody else keeps a <b>clickable</b> Claim button on purpose.
        /// Clicking it sends a real CLAIM and the device answers BUSY (PROTOCOL.md §6.2) — that
        /// is exactly what BUSY is for, and it is the only path by which the UI can report
        /// "claimed by X" on the device's own authority. Disabling the button would leave no
        /// route inside Unity that reaches a BUSY at all. Greying the row conveys "this will
        /// probably come back BUSY"; it does not forbid the attempt.
        /// </para>
        /// <para>
        /// The one case that really is disabled is a CLAIM or RELEASE already in flight.
        /// </para>
        /// </summary>
        void DrawRowActions(DiscoveredDevice device, DeviceSession session, bool takenByOther,
                            Color originalColor)
        {
            Color rowColor = GUI.color;
            GUI.color = originalColor;      // buttons keep full contrast even in a greyed row

            float width = ColumnWidths[ActionColumn];

            if (session != null && (session.State == AltCtrlSessionState.Claiming ||
                                    session.State == AltCtrlSessionState.Releasing))
            {
                using (new EditorGUI.DisabledScope(true))
                {
                    GUILayout.Button(new GUIContent("…", "A request is in flight."),
                                     EditorStyles.miniButton, GUILayout.Width(width));
                }
                GUI.color = rowColor;
                return;
            }

            if (session != null && session.State == AltCtrlSessionState.Claimed)
            {
                if (GUILayout.Button(new GUIContent("Release",
                                                    "Send RELEASE and return the device to idle."),
                                     EditorStyles.miniButton, GUILayout.Width(width)))
                {
                    string error;
                    _lastMessage = SessionService.Instance.Release(device.DeviceId, "user", out error)
                        ? string.Empty
                        : "Release failed: " + error;
                }
                GUI.color = rowColor;
                return;
            }

            bool claimable = device.IsOnline && !device.ProtocolMismatch;
            string tooltip = takenByOther
                ? "claimed by " + (string.IsNullOrEmpty(device.Owner) ? "?" : device.Owner) +
                  " — claiming anyway will return BUSY"
                : "Take an exclusive session on this device.";

            using (new EditorGUI.DisabledScope(!claimable))
            {
                if (GUILayout.Button(new GUIContent("Claim", tooltip),
                                     EditorStyles.miniButton, GUILayout.Width(width)))
                {
                    string error;
                    _lastMessage = SessionService.Instance.Claim(device, out error)
                        ? string.Empty
                        : "Claim failed: " + error;
                }
            }

            GUI.color = rowColor;
        }

        static void Label(string text, int column)
        {
            Label(text, null, column);
        }

        /// <param name="tooltip">Falls back to the label text when null.</param>
        static void Label(string text, string tooltip, int column)
        {
            GUIContent content = new GUIContent(text ?? "", tooltip ?? text ?? "");
            GUILayout.Label(content, EditorStyles.label, GUILayout.Width(ColumnWidths[column]));
        }

        static void DrawStatusLight(Color color)
        {
            Rect rect = GUILayoutUtility.GetRect(ColumnWidths[0], 16f, GUILayout.Width(ColumnWidths[0]));
            Rect dot = new Rect(rect.x + 3f, rect.y + 4f, 8f, 8f);
            EditorGUI.DrawRect(dot, color);
        }

        void DrawEmptyHint(DiscoveryService discovery)
        {
            EditorGUILayout.Space(6f);

            if (!discovery.IsRunning)
            {
                EditorGUILayout.HelpBox(
                    "Not listening. Press Start above to bind UDP port " +
                    AltCtrlProtocol.DevicePort + ".",
                    MessageType.Info);
                return;
            }

            EditorGUILayout.HelpBox(
                "No devices.\n\n" +
                "Check:\n" +
                "(1) the ESP32 and one of the local IPv4 addresses listed above are on the same subnet,\n" +
                "(2) Windows Firewall allows Unity on Private networks (the first bind shows a prompt " +
                "that must be accepted),\n" +
                "(3) the router's AP isolation / client isolation / broadcast filtering is off.\n\n" +
                "The device's serial monitor should print one \"ANNOUNCE -> ...\" line per second. " +
                "See Firmware/README.md for the full checklist.\n\n" +
                "Note that Claim/Release/heartbeat traffic uses a SEPARATE (ephemeral) UDP port, " +
                "not 47600. A Windows Firewall rule for Unity.exe blocks that one too, so a device " +
                "that is visible here can still fail to claim.",
                MessageType.Info);
        }
    }
}

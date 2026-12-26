using System.Collections.Generic;
using System.Globalization;
using UnityEngine;

namespace AltCtrl.Link
{
    /// <summary>
    /// The runtime panel: which device fills which slot, live values, every device on the LAN,
    /// and the two buttons that change anything.
    /// <para>
    /// It is <b>both</b> the monitor and the assignment UI. Those were separate at first — an
    /// editor window listing the pool, this panel binding devices to slots — which left a device
    /// whose role matched no slot with nowhere to appear. Since a build has no editor windows,
    /// the pool view has to exist here, and once it does a second one is just drift waiting to
    /// happen. <c>DeviceBrowserWindow</c> remains for edit mode, where Play has not started and
    /// this panel does not exist.
    /// </para>
    /// <para>
    /// <b>Runtime IMGUI, not an editor window,</b> for two reasons. A session does not survive a
    /// domain reload, so a device claimed from an editor window is released the moment you press
    /// Play — the whole chain from "assign" to "values reach game code" has to happen inside
    /// Play mode. And a build has no editor windows at all.
    /// </para>
    /// <para>
    /// IMGUI keeps it to a single file with no prefab, no scene dependency and no UGUI asset
    /// wiring. It also avoids <c>UnityEngine.Input</c> entirely — this project ships only the
    /// new Input System, where the old API throws — so the toggle is an on-screen button rather
    /// than a keyboard shortcut. <c>OnGUI</c> events come from the native event queue and do not
    /// go through either input backend.
    /// </para>
    /// <para>
    /// The panel is a <b>view</b>: it reads <c>DeviceRegistry</c>, <c>SlotRegistry</c> and the
    /// bindings, and the only calls that change state are the Assign and Unassign click
    /// handlers. Nothing else here may touch a session API.
    /// </para>
    /// </summary>
    public sealed class AltCtrlAssignPanel : MonoBehaviour
    {
        const int WindowId = 0x4143;            // 'AC'
        const float ErrorVisibleSec = 10.0f;

        static readonly Color OkColor = new Color(0.45f, 0.9f, 0.5f);
        static readonly Color WarnColor = new Color(0.95f, 0.85f, 0.35f);
        static readonly Color ErrorColor = new Color(1f, 0.45f, 0.4f);
        static readonly Color DimColor = new Color(0.65f, 0.65f, 0.65f);

        readonly List<DiscoveredDevice> _candidates = new List<DiscoveredDevice>();

        Rect _window = new Rect(12f, 40f, 540f, 520f);
        Vector2 _scroll;
        bool _visible = true;
        bool _showPool = true;
        string _message = string.Empty;
        double _messageSec = double.NegativeInfinity;

        /// <summary>Whether the panel body is shown. The small toggle button always is.</summary>
        public bool Visible
        {
            get { return _visible; }
            set { _visible = value; }
        }

        void OnGUI()
        {
            if (GUI.Button(new Rect(10f, 10f, 78f, 22f), _visible ? "AltCtrl ▴" : "AltCtrl ▾"))
            {
                _visible = !_visible;
            }
            if (!_visible)
            {
                return;
            }

            _window = GUILayout.Window(WindowId, _window, DrawWindow, "AltCtrl — devices");
        }

        void DrawWindow(int id)
        {
            DrawHeader();

            _scroll = GUILayout.BeginScrollView(_scroll);

            IReadOnlyList<AltCtrlSlot> slots = SlotRegistry.Instance.Slots;
            if (slots.Count == 0)
            {
                GUILayout.Label("No slots declared. Call AltCtrlLink.DeclareSlot(id, role) from " +
                                "your game code.");
            }
            for (int i = 0; i < slots.Count; i++)
            {
                DrawSlot(slots[i]);
            }

            DrawPool();

            GUILayout.EndScrollView();

            if (!string.IsNullOrEmpty(_message) &&
                (AltCtrlClock.NowSec - _messageSec) < ErrorVisibleSec)
            {
                Colored(ErrorColor, _message);
            }

            GUI.DragWindow(new Rect(0f, 0f, 10000f, 20f));
        }

        void DrawHeader()
        {
            SlotRegistry registry = SlotRegistry.Instance;

            GUILayout.BeginHorizontal();
            if (registry.AllReady && registry.Slots.Count > 0)
            {
                Colored(OkColor, "READY (" + registry.Slots.Count + "/" + registry.Slots.Count + ")");
            }
            else
            {
                int ready = 0;
                for (int i = 0; i < registry.Slots.Count; i++)
                {
                    if (registry.Slots[i].IsReady) { ready++; }
                }
                string missing = registry.MissingText;
                Colored(WarnColor, (string.IsNullOrEmpty(missing) ? "no slots" : missing.ToUpperInvariant()) +
                                   "   (" + ready + "/" + registry.Slots.Count + ")");
            }

            GUILayout.FlexibleSpace();

            SessionService sessions = SessionService.Instance;
            string status = (DiscoveryService.Instance.IsRunning ? "discovery :47600" : "discovery off") +
                            "   " +
                            (sessions.IsRunning ? "session :" + sessions.BoundPort : "session idle") +
                            "   " + sessions.ClaimerLabel;
            Colored(DimColor, status);
            GUILayout.EndHorizontal();

            string discoveryError = DiscoveryService.Instance.LastError;
            if (!string.IsNullOrEmpty(discoveryError))
            {
                Colored(ErrorColor, discoveryError);
            }
        }

        void DrawSlot(AltCtrlSlot slot)
        {
            GUILayout.Space(6f);
            GUILayout.BeginVertical(GUI.skin.box);

            GUILayout.BeginHorizontal();
            GUILayout.Label(slot.Label + "   [" + slot.Role + "]");
            GUILayout.FlexibleSpace();
            GUILayout.Label(slot.State.ToString());
            GUILayout.EndHorizontal();

            switch (slot.State)
            {
                case AltCtrlSlotState.Vacant:
                    DrawCandidates(slot);
                    break;

                case AltCtrlSlotState.Assigning:
                    DrawAssigning(slot);
                    break;

                case AltCtrlSlotState.Ready:
                    DrawReady(slot);
                    break;
            }

            if (!string.IsNullOrEmpty(slot.LastError) &&
                (AltCtrlClock.NowSec - slot.LastErrorSec) < ErrorVisibleSec)
            {
                Colored(ErrorColor, slot.LastError);
            }

            GUILayout.EndVertical();
        }

        /// <summary>
        /// Every device the registry has ever heard from, whether or not its role matches a slot
        /// and whether or not it is still online. This is the monitor half of the panel: it is
        /// the only place a device with a typo in its role, a mismatched protocol version or a
        /// dead WiFi link is visible at all — under the slots such a device simply never appears,
        /// which looks identical to "the board is unplugged".
        /// </summary>
        void DrawPool()
        {
            IReadOnlyList<DiscoveredDevice> devices = DiscoveryService.Instance.Registry.Devices;

            int online = 0;
            for (int i = 0; i < devices.Count; i++)
            {
                if (devices[i].IsOnline) { online++; }
            }

            GUILayout.Space(8f);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button(_showPool ? "▾" : "▸", GUILayout.Width(22f)))
            {
                _showPool = !_showPool;
            }
            GUILayout.Label("Device pool — " + online + " online / " + devices.Count + " seen");
            GUILayout.FlexibleSpace();
            GUILayout.EndHorizontal();

            if (!_showPool)
            {
                return;
            }

            GUILayout.BeginVertical(GUI.skin.box);
            if (devices.Count == 0)
            {
                Colored(DimColor, "nothing has announced itself on :47600 yet");
            }
            for (int i = 0; i < devices.Count; i++)
            {
                DrawPoolRow(devices[i]);
            }
            GUILayout.EndVertical();
        }

        void DrawPoolRow(DiscoveredDevice device)
        {
            SessionService sessions = SessionService.Instance;
            DeviceSession session;
            bool ours = sessions.TryGetSession(device.DeviceId, out session) && session.IsLive;

            // Deliberately four states and not a boolean: "offline" and "claimed by someone else"
            // are the two things a user most often mistakes for each other, and they have
            // opposite fixes — check the board's power vs. go find the other machine.
            Color color;
            string note;
            if (device.ProtocolMismatch)
            {
                color = ErrorColor;
                note = "protocol v" + device.ProtocolVersion + " — this package speaks v" +
                       AltCtrlProtocol.Version;
            }
            else if (!device.IsOnline)
            {
                color = DimColor;
                note = "offline";
            }
            else if (ours)
            {
                color = OkColor;
                note = "ours · session " + session.SessionId;
            }
            else if (string.Equals(device.Status, "claimed", System.StringComparison.Ordinal))
            {
                color = WarnColor;
                note = "claimed by " + (string.IsNullOrEmpty(device.Owner) ? "?" : device.Owner);
            }
            else
            {
                color = OkColor;
                note = "idle";
            }

            GUILayout.BeginHorizontal();
            Colored(color, "■");
            GUILayout.Label(device.Role, GUILayout.Width(110f));
            GUILayout.Label(device.DeviceId, GUILayout.Width(140f));
            GUILayout.Label(device.EndpointText, GUILayout.Width(130f));
            Colored(color, note);
            GUILayout.FlexibleSpace();
            Colored(DimColor, Age(device) + "  fw " +
                              (string.IsNullOrEmpty(device.FirmwareVersion) ? "?" : device.FirmwareVersion));
            GUILayout.EndHorizontal();
        }

        static string Age(DiscoveredDevice device)
        {
            double sec = device.SecondsSinceSeen(AltCtrlClock.NowSec);
            return sec < 999.0
                ? sec.ToString("F1", CultureInfo.InvariantCulture) + "s"
                : "long ago";
        }

        void DrawCandidates(AltCtrlSlot slot)
        {
            BuildCandidates(slot);

            if (_candidates.Count == 0)
            {
                Colored(DimColor, "no idle \"" + slot.Role + "\" device on the LAN");
                return;
            }

            SessionService sessions = SessionService.Instance;
            Color original = GUI.color;

            for (int i = 0; i < _candidates.Count; i++)
            {
                DiscoveredDevice device = _candidates[i];

                DeviceSession session;
                bool ours = sessions.TryGetSession(device.DeviceId, out session) && session.IsLive;
                bool takenByOther = string.Equals(device.Status, "claimed",
                                                  System.StringComparison.Ordinal) && !ours;

                GUILayout.BeginHorizontal();
                GUI.color = takenByOther ? DimColor : original;
                GUILayout.Label(device.Role + " · " +
                                (string.IsNullOrEmpty(device.Name) ? "-" : device.Name) + " · " +
                                device.DeviceId + " · " + device.EndpointText);
                GUI.color = original;
                GUILayout.FlexibleSpace();

                // A device somebody else holds keeps a CLICKABLE button on purpose: the CLAIM
                // comes back BUSY, which is exactly what BUSY is for and the only way the UI can
                // report "claimed by X" on the device's own authority (M2 D14).
                string tooltip = takenByOther
                    ? "claimed by " + (string.IsNullOrEmpty(device.Owner) ? "?" : device.Owner) +
                      " — assigning anyway will return BUSY"
                    : "Claim this device and bind it to this slot.";

                if (GUILayout.Button(new GUIContent("Assign", tooltip), GUILayout.Width(70f)))
                {
                    string error;
                    if (!SlotRegistry.Instance.Assign(slot.SlotId, device, out error))
                    {
                        SetMessage("Assign failed: " + error);
                    }
                    else
                    {
                        SetMessage(string.Empty);
                    }
                }
                GUILayout.EndHorizontal();
            }

            GUI.color = original;
        }

        void DrawAssigning(AltCtrlSlot slot)
        {
            DeviceSession session;
            bool claimed = SessionService.Instance.TryGetSession(slot.DeviceId, out session) &&
                           session.State == AltCtrlSessionState.Claimed;

            GUILayout.BeginHorizontal();
            Colored(WarnColor, claimed ? "waiting for schema…" : "claiming…");
            GUILayout.FlexibleSpace();
            if (GUILayout.Button("Cancel", GUILayout.Width(70f)))
            {
                string error;
                if (!SlotRegistry.Instance.Unassign(slot.SlotId, out error))
                {
                    SetMessage("Cancel failed: " + error);
                }
            }
            GUILayout.EndHorizontal();
        }

        void DrawReady(AltCtrlSlot slot)
        {
            // Risk: a session can die between layout passes, so Ready and Binding != null are
            // not the same thing for one frame.
            AltCtrlBinding binding = slot.Binding;
            if (binding == null)
            {
                Colored(WarnColor, "binding is gone; the slot is about to become vacant");
                return;
            }

            GUILayout.BeginHorizontal();
            GUILayout.Label(binding.DeviceId + " · " + binding.Schema.Describe());
            GUILayout.FlexibleSpace();
            Colored(DimColor, "↑" + binding.MeasuredHz.ToString("F1", CultureInfo.InvariantCulture) +
                              " Hz  " + binding.Freshness + "  drops " + binding.PacketsDropped +
                              "   ↓" + binding.OutputPacketsSent + " sent");
            if (GUILayout.Button("Unassign", GUILayout.Width(70f)))
            {
                string error;
                if (!SlotRegistry.Instance.Unassign(slot.SlotId, out error))
                {
                    SetMessage("Unassign failed: " + error);
                }
            }
            GUILayout.EndHorizontal();

            IReadOnlyList<SchemaField> inputs = binding.Schema.Inputs;
            for (int i = 0; i < inputs.Count; i++)
            {
                AltCtrlFieldValue value;
                bool has = binding.TryGet(i, out value);
                DrawValueRow("↑", inputs[i], has, value);
            }

            if (binding.Freshness == AltCtrlInputFreshness.AwaitingFirstInput)
            {
                Colored(WarnColor, "no INPUT packet received yet");
            }
            else if (binding.Freshness == AltCtrlInputFreshness.Stale)
            {
                Colored(WarnColor, "INPUT stale; session heartbeat is still healthy");
            }

            // Outputs are shown as "what game code last wrote", which is not the same claim as
            // "what the device is doing" — OUTPUT is unacknowledged by design (§7.5). The sent
            // count next to the Unassign row is the honest evidence that anything left the
            // machine at all.
            IReadOnlyList<SchemaField> outputs = binding.Schema.Outputs;
            for (int i = 0; i < outputs.Count; i++)
            {
                AltCtrlFieldValue value;
                bool has = binding.TryGetOutput(i, out value);
                DrawValueRow("↓", outputs[i], has, value);
            }
        }

        void DrawValueRow(string direction, SchemaField field, bool has, AltCtrlFieldValue value)
        {
            string text;
            if (!has)
            {
                text = "-";
            }
            else
            {
                switch (value.Type)
                {
                    case AltCtrlValueType.F32:
                        text = value.Float.ToString("F3", CultureInfo.InvariantCulture);
                        break;
                    case AltCtrlValueType.Bool:
                        text = value.Boolean ? "✓" : "✗";
                        break;
                    default:
                        text = value.Integer.ToString(CultureInfo.InvariantCulture);
                        break;
                }
            }

            GUILayout.BeginHorizontal();
            GUILayout.Label("  " + direction + " " + field.Name + " (" + field.Type.WireName() + ")",
                            GUILayout.Width(180f));
            GUILayout.Label(text, GUILayout.Width(90f));
            if (!string.IsNullOrEmpty(field.Unit))
            {
                Colored(DimColor, field.Unit);
            }
            GUILayout.FlexibleSpace();
            GUILayout.EndHorizontal();
        }

        /// <summary>
        /// Online, protocol-compatible devices whose role matches this slot and that are not
        /// already assigned to another slot. Devices claimed by someone else are still listed —
        /// see the tooltip in <see cref="DrawCandidates"/>.
        /// </summary>
        void BuildCandidates(AltCtrlSlot slot)
        {
            _candidates.Clear();

            IReadOnlyList<AltCtrlSlot> slots = SlotRegistry.Instance.Slots;
            IReadOnlyList<DiscoveredDevice> devices = DiscoveryService.Instance.Registry.Devices;

            for (int i = 0; i < devices.Count; i++)
            {
                DiscoveredDevice device = devices[i];
                if (!device.IsOnline || device.ProtocolMismatch)
                {
                    continue;
                }
                if (!string.Equals(device.Role, slot.Role, System.StringComparison.Ordinal))
                {
                    continue;
                }

                bool taken = false;
                for (int s = 0; s < slots.Count; s++)
                {
                    if (string.Equals(slots[s].DeviceId, device.DeviceId,
                                      System.StringComparison.Ordinal))
                    {
                        taken = true;
                        break;
                    }
                }
                if (!taken)
                {
                    _candidates.Add(device);
                }
            }
        }

        void SetMessage(string text)
        {
            _message = text ?? string.Empty;
            _messageSec = AltCtrlClock.NowSec;
        }

        static void Colored(Color color, string text)
        {
            Color original = GUI.color;
            GUI.color = color;
            GUILayout.Label(text);
            GUI.color = original;
        }
    }
}

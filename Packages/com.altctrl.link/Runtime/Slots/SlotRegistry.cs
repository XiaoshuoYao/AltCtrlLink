using System;
using System.Collections.Generic;
using System.Text;

namespace AltCtrl.Link
{
    /// <summary>
    /// The table of declared slots and the mapping from each of them to a claimed device.
    /// <para>
    /// <b>ASSIGNMENT IS A HUMAN ACTION.</b> Assign means claim, Unassign means release. There is
    /// no auto-matching, no auto-refill, no auto-reclaim — not on discovery, not when a session
    /// is lost, not from <see cref="Tick"/>. When a session ends the slot simply becomes vacant
    /// and says why, and it waits for another click. The only call to
    /// <c>SessionService.Claim</c> that this class makes is inside <see cref="Assign"/>, whose
    /// only caller is the panel's Assign button.
    /// </para>
    /// <para>
    /// Main thread only. The event subscriptions are made once, in the constructor — i.e. on
    /// first access to <see cref="Instance"/>. They must <b>not</b> move into a MonoBehaviour's
    /// Awake/OnEnable: with "Reload Domain" turned off, that is the classic way to accumulate
    /// one extra callback per Play session.
    /// </para>
    /// </summary>
    public sealed class SlotRegistry
    {
        static SlotRegistry s_instance;

        /// <summary>Process-wide slot table.</summary>
        public static SlotRegistry Instance
        {
            get
            {
                if (s_instance == null)
                {
                    s_instance = new SlotRegistry();
                }
                return s_instance;
            }
        }

        readonly List<AltCtrlSlot> _slots = new List<AltCtrlSlot>();
        readonly Dictionary<string, AltCtrlSlot> _byId =
            new Dictionary<string, AltCtrlSlot>(StringComparer.Ordinal);

        SlotRegistry()
        {
            SessionService service = SessionService.Instance;
            service.SessionChanged += OnSessionChanged;
            service.SchemaReceived += OnSchemaReceived;
            service.SchemaRejected += OnSchemaRejected;
        }

        public IReadOnlyList<AltCtrlSlot> Slots { get { return _slots; } }

        /// <summary>Raised on any slot state change (assign, ready, vacate).</summary>
        public event Action<AltCtrlSlot> SlotChanged;

        /// <summary>Raised when a slot becomes <c>Ready</c>.</summary>
        public event Action<AltCtrlSlot> SlotFilled;

        /// <summary>Raised when a slot goes back to <c>Vacant</c>.</summary>
        public event Action<AltCtrlSlot> SlotVacated;

        /// <summary>
        /// Declares a slot, or returns the existing one.
        /// <para>
        /// <b>Idempotent by design.</b> Game code re-declares its slots every time it starts, so
        /// the same <paramref name="slotId"/> with the same <paramref name="role"/> must return
        /// what is already there — including when "Reload Domain" is off and this static table
        /// survives leaving Play mode. The same id with a <i>different</i> role is an error and
        /// keeps the original declaration: quietly changing a role would make an already-ready
        /// slot suddenly mismatch its device.
        /// </para>
        /// </summary>
        public AltCtrlSlot Declare(string slotId, string role, string label = null)
        {
            if (string.IsNullOrEmpty(slotId))
            {
                AltCtrlLog.Error("DeclareSlot needs a non-empty slotId.");
                return null;
            }
            if (string.IsNullOrEmpty(role))
            {
                AltCtrlLog.Error("DeclareSlot(\"" + slotId + "\") needs a non-empty role; the " +
                                 "role is what a device is matched on.");
                return null;
            }

            AltCtrlSlot existing;
            if (_byId.TryGetValue(slotId, out existing))
            {
                if (!string.Equals(existing.Role, role, StringComparison.Ordinal))
                {
                    AltCtrlLog.Error("Slot \"" + slotId + "\" is already declared with role \"" +
                                     existing.Role + "\"; the declaration with role \"" + role +
                                     "\" was ignored. Use a different slotId.");
                }
                return existing;
            }

            AltCtrlSlot slot = new AltCtrlSlot(slotId, role,
                                               string.IsNullOrEmpty(label) ? slotId : label);
            _slots.Add(slot);
            _byId.Add(slotId, slot);
            return slot;
        }

        public bool TryGet(string slotId, out AltCtrlSlot slot)
        {
            if (string.IsNullOrEmpty(slotId))
            {
                slot = null;
                return false;
            }
            return _byId.TryGetValue(slotId, out slot);
        }

        /// <summary>True when every declared slot is <c>Ready</c>. Vacuously true with none.</summary>
        public bool AllReady
        {
            get
            {
                for (int i = 0; i < _slots.Count; i++)
                {
                    if (!_slots[i].IsReady)
                    {
                        return false;
                    }
                }
                return true;
            }
        }

        /// <summary>"missing: pedal_p2 (pedal), wheel (steering_wheel)", or "" when all ready.</summary>
        public string MissingText
        {
            get
            {
                StringBuilder builder = null;
                for (int i = 0; i < _slots.Count; i++)
                {
                    AltCtrlSlot slot = _slots[i];
                    if (slot.IsReady)
                    {
                        continue;
                    }
                    if (builder == null)
                    {
                        builder = new StringBuilder("missing: ");
                    }
                    else
                    {
                        builder.Append(", ");
                    }
                    builder.Append(slot.SlotId).Append(" (").Append(slot.Role).Append(')');
                }
                return builder == null ? string.Empty : builder.ToString();
            }
        }

        /// <summary>
        /// <b>HUMAN ACTION ONLY.</b> The only caller is the Assign button in
        /// <c>AltCtrlAssignPanel</c>. Assigning a device to a slot <i>is</i> claiming it — this
        /// is the one place in the package (besides the Device Browser's own Claim button) that
        /// calls <c>SessionService.Claim</c>. Never call it from a timer, an event handler, or
        /// anything that runs by itself.
        /// </summary>
        public bool Assign(string slotId, DiscoveredDevice device, out string error)
        {
            AltCtrlSlot slot;
            if (!TryGet(slotId, out slot))
            {
                error = "no slot \"" + slotId + "\"";
                return false;
            }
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
            if (!string.Equals(device.Role, slot.Role, StringComparison.Ordinal))
            {
                // Refused locally: sending a CLAIM the device is certain to reject helps nobody.
                error = "role mismatch: slot needs \"" + slot.Role + "\", device is \"" +
                        (device.Role ?? "") + "\"";
                return false;
            }

            for (int i = 0; i < _slots.Count; i++)
            {
                AltCtrlSlot other = _slots[i];
                if (!ReferenceEquals(other, slot) &&
                    string.Equals(other.DeviceId, device.DeviceId, StringComparison.Ordinal))
                {
                    error = "device is already assigned to slot \"" + other.SlotId + "\"";
                    return false;
                }
            }

            if (slot.State != AltCtrlSlotState.Vacant)
            {
                string ignored;
                Unassign(slotId, out ignored);
            }

            SessionService service = SessionService.Instance;
            double now = AltCtrlClock.NowSec;

            DeviceSession session;
            bool alreadyOurs = service.TryGetSession(device.DeviceId, out session) &&
                               session.State == AltCtrlSessionState.Claimed;

            if (!alreadyOurs)
            {
                if (!service.Claim(device, out error))
                {
                    slot.LastError = error;
                    slot.LastErrorSec = now;
                    if (SlotChanged != null) { SlotChanged(slot); }
                    return false;
                }
            }

            slot.DeviceId = device.DeviceId;
            slot.State = AltCtrlSlotState.Assigning;
            slot.AssignedAtSec = now;
            slot.LastError = string.Empty;
            slot.Binding = null;

            // Taking over a session this instance already holds (the user claimed it from the
            // Device Browser first, to troubleshoot). The schema arrived back then and will NOT
            // be sent again, so go straight to Ready instead of waiting three seconds for a
            // packet that is never coming.
            if (alreadyOurs && session.Schema != null)
            {
                MakeReady(slot, session);
            }
            else if (SlotChanged != null)
            {
                SlotChanged(slot);
            }

            error = null;
            return true;
        }

        /// <summary>
        /// <b>HUMAN ACTION ONLY</b> (plus <see cref="VacateAll"/> on shutdown). Releases the
        /// device: a claimed-but-unassigned device is pure overhead in this model. Someone who
        /// wants to hold one anyway can use the Device Browser.
        /// </summary>
        public bool Unassign(string slotId, out string error)
        {
            AltCtrlSlot slot;
            if (!TryGet(slotId, out slot))
            {
                error = "no slot \"" + slotId + "\"";
                return false;
            }
            if (slot.State == AltCtrlSlotState.Vacant)
            {
                error = "slot is already vacant";
                return false;
            }

            string deviceId = slot.DeviceId;
            string ignored;
            // Three-argument signature. A session that is no longer Claimed simply reports an
            // error here, which is fine — the slot is being vacated either way.
            SessionService.Instance.Release(deviceId, "user", out ignored);

            // null == "this is a normal exit", so no red line appears in the panel.
            Vacate(slot, null);

            error = null;
            return true;
        }

        /// <summary>
        /// Releases every assigned device. Called from <c>AltCtrlRuntime.OnDestroy</c>, i.e. on
        /// leaving Play mode and on player shutdown, and nowhere else.
        /// </summary>
        public void VacateAll(string reason)
        {
            for (int i = 0; i < _slots.Count; i++)
            {
                AltCtrlSlot slot = _slots[i];
                if (slot.State == AltCtrlSlotState.Vacant)
                {
                    continue;
                }
                string ignored;
                SessionService.Instance.Release(slot.DeviceId, reason ?? "quit", out ignored);
                Vacate(slot, null);           // a shutdown is not an error either (see Unassign)
            }
        }

        /// <summary>
        /// Invariant enforcement, and it outranks the events: an event can be missed, this
        /// cannot. Called once per frame from <c>AltCtrlRuntime.Update</c>, after
        /// <c>SessionService.Pump()</c>.
        /// <para>
        /// <b>The 1.5 s CLAIM timeout is not implemented here.</b> That belongs to
        /// <c>SessionService.TickSession</c>, which fails the session, drops it to <c>None</c>
        /// and lets <see cref="OnSessionChanged"/> vacate the slot with the real reason
        /// ("claim timed out", "BUSY — claimed by X"). This method only covers two things: a
        /// schema that never turns up, and a session that vanished without the event reaching
        /// us.
        /// </para>
        /// <para>
        /// <b>There is never a Claim() in here.</b>
        /// </para>
        /// </summary>
        public void Tick(double nowSec)
        {
            SessionService service = SessionService.Instance;

            for (int i = 0; i < _slots.Count; i++)
            {
                AltCtrlSlot slot = _slots[i];
                if (slot.State == AltCtrlSlotState.Vacant)
                {
                    continue;
                }

                DeviceSession session;
                if (!service.TryGetSession(slot.DeviceId, out session))
                {
                    Vacate(slot, "session ended");
                    continue;
                }

                if (slot.State == AltCtrlSlotState.Assigning)
                {
                    // (1) Claiming is a LEGITIMATE companion state of Assigning, not "the
                    //     session is gone". Assign() calls Claim(), which puts the session into
                    //     Claiming for up to ClaimTimeoutSec (1.5 s). Writing this branch as a
                    //     single "s.State != Claimed -> Vacate" would throw a just-assigned slot
                    //     back to Vacant — and NOT every time, which is worse: on a LAN with
                    //     2-20 ms RTT the next frame's Pump() has usually already moved the
                    //     session to Claimed. It only bites when the first packet is lost and
                    //     needs the 200 ms retransmit, when the device's WiFi power saving pushes
                    //     RTT past 100 ms, or when the editor drops a frame. The symptom is
                    //     "I pressed Assign, the slot blinked and went vacant, and the error line
                    //     is empty" — squarely on acceptance criterion 3's happy path.
                    if (session.State == AltCtrlSessionState.Claiming)
                    {
                        continue;
                    }

                    if (session.State == AltCtrlSessionState.Claimed)
                    {
                        if (session.Schema != null)
                        {
                            MakeReady(slot, session);       // covers a missed SchemaReceived
                            continue;
                        }

                        // (2) This branch REQUIRES State == Claimed. Calling Release on a
                        //     session that is already None would only return an error, but the
                        //     semantics would be wrong.
                        if ((nowSec - slot.AssignedAtSec) > AltCtrlProtocol.SchemaWaitTimeoutSec)
                        {
                            string ignored;
                            SessionService.Instance.Release(slot.DeviceId, "user", out ignored);
                            Vacate(slot, string.IsNullOrEmpty(session.SchemaError)
                                       ? "device never sent a schema"
                                       : session.SchemaError);
                        }
                        continue;
                    }

                    // None / Lost / Releasing. (3) No RELEASE from here: the session is not
                    // Claimed any more, so Release() would fail anyway, and this keeps the
                    // "Vacate never touches the network" boundary intact.
                    Vacate(slot, string.IsNullOrEmpty(session.LastFailure)
                               ? "session ended"
                               : session.LastFailure);
                    continue;
                }

                // Ready.
                if (session.State != AltCtrlSessionState.Claimed)
                {
                    Vacate(slot, string.IsNullOrEmpty(session.LastFailure)
                               ? "session ended"
                               : session.LastFailure);   // (3) again: no RELEASE
                }
            }
        }

        // ------------------------------------------------------------------
        // session/schema events
        // ------------------------------------------------------------------

        void OnSessionChanged(DeviceSession session)
        {
            AltCtrlSlot slot = FindByDevice(session.DeviceId);
            if (slot == null)
            {
                return;
            }

            if (session.State == AltCtrlSessionState.Claimed && session.Schema != null)
            {
                MakeReady(slot, session);
                return;
            }

            if (session.State == AltCtrlSessionState.None ||
                session.State == AltCtrlSessionState.Lost)
            {
                // IsNullOrEmpty, never ?? — Claim() initialises LastFailure to string.Empty and
                // the successful release path never writes it, so ?? would let an empty string
                // through and paint a blank red line.
                Vacate(slot, string.IsNullOrEmpty(session.LastFailure)
                           ? "session ended"
                           : session.LastFailure);
            }
        }

        void OnSchemaReceived(DeviceSession session)
        {
            AltCtrlSlot slot = FindByDevice(session.DeviceId);
            if (slot != null && slot.State == AltCtrlSlotState.Assigning)
            {
                MakeReady(slot, session);
            }
        }

        /// <summary>
        /// A schema arrived and failed validation. Act <b>immediately</b>: give the device back
        /// and show the real reason. Leaving it to the 3 s timeout would display "device never
        /// sent a schema", which is the exact opposite of what happened — and that text is the
        /// only useful entry point for diagnosing a canonical-string disagreement.
        /// </summary>
        void OnSchemaRejected(DeviceSession session)
        {
            AltCtrlSlot slot = FindByDevice(session.DeviceId);
            if (slot == null)
            {
                // Nobody assigned this device; it was claimed by hand from the Device Browser.
                // Not an error — that window shows "· schema rejected" for exactly this case.
                return;
            }

            string ignored;
            SessionService.Instance.Release(session.DeviceId, "user", out ignored);
            Vacate(slot, string.IsNullOrEmpty(session.SchemaError)
                       ? "the device's schema was rejected"
                       : session.SchemaError);
        }

        // ------------------------------------------------------------------
        // internals
        // ------------------------------------------------------------------

        AltCtrlSlot FindByDevice(string deviceId)
        {
            if (string.IsNullOrEmpty(deviceId))
            {
                return null;
            }
            for (int i = 0; i < _slots.Count; i++)
            {
                if (string.Equals(_slots[i].DeviceId, deviceId, StringComparison.Ordinal))
                {
                    return _slots[i];
                }
            }
            return null;
        }

        void MakeReady(AltCtrlSlot slot, DeviceSession session)
        {
            if (slot.State == AltCtrlSlotState.Ready && ReferenceEquals(slot.Binding, session.Binding))
            {
                return;
            }

            slot.State = AltCtrlSlotState.Ready;
            slot.Binding = session.Binding;
            slot.LastError = string.Empty;

            if (SlotFilled != null) { SlotFilled(slot); }
            if (SlotChanged != null) { SlotChanged(slot); }
        }

        /// <summary>
        /// Clears the slot's own state and nothing else.
        /// <para>
        /// <b>This must never touch the network.</b> It runs from
        /// <see cref="OnSessionChanged"/>, i.e. from inside <c>SessionService.SetState</c>'s
        /// callback stack; calling <c>Release()</c> here would re-enter SessionService and drive
        /// another SetState from within one. RELEASE is sent from exactly three places:
        /// <see cref="Unassign"/>, <see cref="OnSchemaRejected"/>, and the schema-timeout branch
        /// of <see cref="Tick"/>.
        /// </para>
        /// <para>
        /// <paramref name="reason"/> == null means "normal exit": no <c>LastError</c> is
        /// written, so cancelling an assignment on purpose does not show a red line.
        /// </para>
        /// </summary>
        void Vacate(AltCtrlSlot slot, string reason)
        {
            slot.State = AltCtrlSlotState.Vacant;
            slot.DeviceId = string.Empty;
            slot.Binding = null;

            if (!string.IsNullOrEmpty(reason))
            {
                slot.LastError = reason;
                slot.LastErrorSec = AltCtrlClock.NowSec;
            }

            if (SlotVacated != null) { SlotVacated(slot); }
            if (SlotChanged != null) { SlotChanged(slot); }
        }
    }
}

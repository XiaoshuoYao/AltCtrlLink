namespace AltCtrl.Link
{
    /// <summary>What a slot is doing right now.</summary>
    public enum AltCtrlSlotState
    {
        /// <summary>Nothing assigned. The only state a slot can be in without a device.</summary>
        Vacant,

        /// <summary>A device was assigned; the CLAIM and/or the SCHEMA is still in flight.</summary>
        Assigning,

        /// <summary>Claimed, schema validated, values flowing. <c>Binding</c> is non-null.</summary>
        Ready
    }

    /// <summary>
    /// One functional position the game needs a device for — "the steering wheel", "player 2's
    /// pedal". Declared by game code with <c>AltCtrlLink.DeclareSlot</c>, filled by a human
    /// clicking Assign in the runtime panel, and never by anything else.
    /// <para>
    /// A plain record. There are deliberately <b>no</b> typed getters on this level: the cold
    /// path is <c>AltCtrlLink.GetFloat(slotId, field)</c> and the hot path is
    /// <c>slot.Binding.GetFloat(index)</c>. A third same-named forwarding layer would only make
    /// people wonder which one they are supposed to use.
    /// </para>
    /// </summary>
    public sealed class AltCtrlSlot
    {
        internal AltCtrlSlot(string slotId, string role, string label)
        {
            SlotId = slotId;
            Role = role;
            Label = label;
            State = AltCtrlSlotState.Vacant;
            DeviceId = string.Empty;
            LastError = string.Empty;
        }

        /// <summary>Local key used by game code. Never travels on the wire.</summary>
        public string SlotId { get; private set; }

        /// <summary>
        /// The device role this slot needs. Compared with <c>StringComparison.Ordinal</c>
        /// against the role baked into the firmware — the only matching identity (§6.1).
        /// </summary>
        public string Role { get; private set; }

        /// <summary>Human-readable name for the panel; defaults to <see cref="SlotId"/>.</summary>
        public string Label { get; private set; }

        public AltCtrlSlotState State { get; internal set; }

        /// <summary>The assigned device, or an empty string while vacant.</summary>
        public string DeviceId { get; internal set; }

        /// <summary>
        /// Live values, or null unless <see cref="State"/> is <c>Ready</c>.
        /// <b>Always null-check it:</b> a session can die between a UI layout pass and the next
        /// repaint, and the panel reads this from OnGUI.
        /// </summary>
        public AltCtrlBinding Binding { get; internal set; }

        public bool IsReady
        {
            get { return State == AltCtrlSlotState.Ready && Binding != null; }
        }

        /// <summary>
        /// When the slot entered <c>Assigning</c>. The reference point for the schema wait
        /// timeout.
        /// </summary>
        public double AssignedAtSec { get; internal set; }

        /// <summary>
        /// Why the slot last became vacant unexpectedly — BUSY, a rejected schema, a timeout, a
        /// lost session. Empty for a normal Unassign: a user who cancelled on purpose should not
        /// be shown an error.
        /// </summary>
        public string LastError { get; internal set; }

        /// <summary><see cref="AltCtrlClock.NowSec"/> when <see cref="LastError"/> was set.</summary>
        public double LastErrorSec { get; internal set; }

        public override string ToString()
        {
            return SlotId + " (" + Role + ") " + State +
                   (string.IsNullOrEmpty(DeviceId) ? "" : " -> " + DeviceId);
        }
    }
}

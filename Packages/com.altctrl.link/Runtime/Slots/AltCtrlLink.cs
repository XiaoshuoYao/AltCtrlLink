using System;
using System.Collections.Generic;

namespace AltCtrl.Link
{
    /// <summary>
    /// The façade game code talks to. Everything here forwards to <see cref="SlotRegistry"/>,
    /// <see cref="AltCtrlBinding"/> or <c>AltCtrlRuntime</c>.
    /// <para>
    /// Typical use:
    /// <code>
    /// void Start() {
    ///     AltCtrlLink.DeclareSlot("wheel", "steering_wheel", "Steering wheel");
    ///     AltCtrlLink.ShowAssignPanel();          // let the operator assign a device
    /// }
    ///
    /// void Update() {
    ///     float steer = AltCtrlLink.GetFloat("wheel", "angle");   // 0 while nothing is assigned
    ///     bool  horn  = AltCtrlLink.GetBool ("wheel", "button");
    /// }
    /// </code>
    /// For a hot path, cache the binding and the field index instead of looking the name up
    /// every frame:
    /// <code>
    /// AltCtrlSlot slot = AltCtrlLink.Slot("wheel");
    /// int iAngle = slot.Binding.IndexOf("angle");
    /// float v = slot.Binding.GetFloat(iAngle);
    /// </code>
    /// </para>
    /// <para>
    /// Reading a slot that is vacant, or a field that does not exist, returns the fallback and
    /// logs <b>nothing</b>: these are called every frame, and game code has to keep running when
    /// the hardware is not plugged in.
    /// </para>
    /// </summary>
    public static class AltCtrlLink
    {
        /// <summary>
        /// Declares a functional position and the device role that can fill it. Idempotent for
        /// the same id + role, so calling it from <c>Start()</c> every run is correct.
        /// <para>
        /// "One role, N devices" is expressed by declaring N slots with that role — there is no
        /// count parameter and no ScriptableObject, because game code has to name the slot id in
        /// source anyway and a second source of truth would only need keeping in sync.
        /// </para>
        /// </summary>
        public static AltCtrlSlot DeclareSlot(string slotId, string role, string label = null)
        {
            EnsureRuntime();
            return SlotRegistry.Instance.Declare(slotId, role, label);
        }

        /// <summary>The declared slot, or null.</summary>
        public static AltCtrlSlot Slot(string slotId)
        {
            AltCtrlSlot slot;
            return SlotRegistry.Instance.TryGet(slotId, out slot) ? slot : null;
        }

        public static IReadOnlyList<AltCtrlSlot> Slots
        {
            get { return SlotRegistry.Instance.Slots; }
        }

        /// <summary>True when every declared slot has a device with live values.</summary>
        public static bool AllSlotsReady { get { return SlotRegistry.Instance.AllReady; } }

        /// <summary>"missing: pedal_p2 (pedal)", or "" when everything is ready.</summary>
        public static string MissingText { get { return SlotRegistry.Instance.MissingText; } }

        public static float GetFloat(string slotId, string field, float fallback = 0f)
        {
            AltCtrlBinding binding = BindingOf(slotId);
            return binding == null ? fallback : binding.GetFloat(field, fallback);
        }

        public static int GetInt(string slotId, string field, int fallback = 0)
        {
            AltCtrlBinding binding = BindingOf(slotId);
            return binding == null ? fallback : binding.GetInt(field, fallback);
        }

        public static bool GetBool(string slotId, string field, bool fallback = false)
        {
            AltCtrlBinding binding = BindingOf(slotId);
            return binding == null ? fallback : binding.GetBool(field, fallback);
        }

        /// <summary>
        /// Writes an output field on the device filling <paramref name="slotId"/>. Returns false
        /// when the slot is empty or the device declares no such output — the call is a no-op
        /// then, so game code can drive an output unconditionally every frame.
        /// <para>
        /// The value is cached and sent by the runtime at up to
        /// <see cref="AltCtrlProtocol.OutputMaxRateHz"/>; writing the same value repeatedly costs
        /// nothing. Values are converted to the field's declared type and saturated, so 300 into
        /// a <c>u8</c> lands as 255.
        /// </para>
        /// </summary>
        public static bool SetFloat(string slotId, string field, float value)
        {
            AltCtrlBinding binding = BindingOf(slotId);
            return binding != null && binding.SetFloat(field, value);
        }

        /// <summary>
        /// See <see cref="SetFloat"/>. <c>long</c>, not <c>int</c>, so that a <c>u32</c> field —
        /// a packed RGB word, say — can carry its whole range; an <c>int</c> still binds here.
        /// </summary>
        public static bool SetInt(string slotId, string field, long value)
        {
            AltCtrlBinding binding = BindingOf(slotId);
            return binding != null && binding.SetInt(field, value);
        }

        /// <summary>See <see cref="SetFloat"/>.</summary>
        public static bool SetBool(string slotId, string field, bool value)
        {
            AltCtrlBinding binding = BindingOf(slotId);
            return binding != null && binding.SetBool(field, value);
        }

        /// <summary>Raised when a slot becomes ready. Main thread.</summary>
        public static event Action<AltCtrlSlot> SlotFilled
        {
            add { SlotRegistry.Instance.SlotFilled += value; }
            remove { SlotRegistry.Instance.SlotFilled -= value; }
        }

        /// <summary>Raised when a slot goes back to vacant. Main thread.</summary>
        public static event Action<AltCtrlSlot> SlotVacated
        {
            add { SlotRegistry.Instance.SlotVacated += value; }
            remove { SlotRegistry.Instance.SlotVacated -= value; }
        }

        /// <summary>
        /// Shows (or hides) the runtime assignment panel. It works in Play mode and in a build,
        /// which the editor's Device Browser cannot — and assignment has to happen at runtime
        /// because a session does not survive a domain reload.
        /// </summary>
        public static AltCtrlAssignPanel ShowAssignPanel(bool visible = true)
        {
            AltCtrlRuntime runtime = AltCtrlRuntime.Ensure();
            if (runtime == null)
            {
                return null;
            }
            AltCtrlAssignPanel panel = runtime.EnsurePanel();
            if (panel != null)
            {
                panel.Visible = visible;
            }
            return panel;
        }

        /// <summary>
        /// Creates the hidden driver object if it does not exist yet. Called for you by
        /// <see cref="DeclareSlot"/> and <see cref="ShowAssignPanel"/>; exposed for game code
        /// that wants discovery running before it declares anything.
        /// </summary>
        public static void EnsureRuntime()
        {
            AltCtrlRuntime.Ensure();
        }

        static AltCtrlBinding BindingOf(string slotId)
        {
            AltCtrlSlot slot;
            if (!SlotRegistry.Instance.TryGet(slotId, out slot))
            {
                return null;
            }
            return slot.Binding;
        }
    }
}

using System;
using System.Collections.Generic;

namespace AltCtrl.Link
{
    /// <summary>
    /// The live values of one device, for the duration of one session.
    /// <para>
    /// <b>Main thread only.</b> The socket thread only ever enqueues bytes; unpacking, the seq
    /// filter and every event here run inside <c>SessionService.Pump()</c>.
    /// </para>
    /// <para>
    /// <b>Lifetime = one session.</b> <c>SessionService.SetState</c> drops the binding when a
    /// session leaves its live states, so a device that reboots and is re-assigned gets a fresh
    /// one — which is also why its data-domain seq filter starting over is correct rather than a
    /// bug (PROTOCOL.md §4.1: the counter belongs to the endpoint, not the session).
    /// </para>
    /// <para>
    /// Semantics are latest-value-wins (§7.4): no queue, no interpolation, no history. Reading a
    /// field that does not exist returns the caller's fallback and logs nothing — game code is
    /// polled every frame and must survive the hardware not being there.
    /// </para>
    /// </summary>
    public sealed class AltCtrlBinding
    {
        // Smoothing factor for the measured rate. Purely cosmetic — it stops the panel's Hz
        // readout from flickering on individual packet jitter.
        const float RateSmoothing = 0.1f;

        readonly string _deviceId;
        readonly DeviceSchema _schema;
        readonly AltCtrlFieldValue[] _values;
        readonly Dictionary<string, int> _index;
        readonly AltCtrlFieldValue[] _outputs;
        readonly Dictionary<string, int> _outputIndex;

        bool _hasData;
        bool _hasSeq;
        uint _lastSeq;
        double _lastUpdateSec;
        long _packetsAccepted;
        long _packetsDropped;
        float _measuredHz;
        bool _outputsDirty;
        long _outputPacketsSent;
        readonly double _freshnessTimeoutSec;
        AltCtrlInputFreshness _freshness;

        public AltCtrlBinding(string deviceId, DeviceSchema schema)
        {
            if (schema == null)
            {
                throw new ArgumentNullException("schema");
            }

            _deviceId = deviceId ?? string.Empty;
            _schema = schema;
            _freshnessTimeoutSec = AltCtrlInputFreshnessPolicy.TimeoutFor(schema);
            _freshness = schema.StreamRateHz <= 0
                ? AltCtrlInputFreshness.NotApplicable
                : AltCtrlInputFreshness.AwaitingFirstInput;

            // EXACTLY the declared count. Apply() copies `_values.Length` elements out of the
            // caller's (larger, shared) scratch array, so this length is what bounds the copy.
            _values = new AltCtrlFieldValue[schema.Inputs.Count];
            _index = new Dictionary<string, int>(_values.Length, StringComparer.Ordinal);
            for (int i = 0; i < schema.Inputs.Count; i++)
            {
                _values[i] = new AltCtrlFieldValue { Type = schema.Inputs[i].Type };
                _index[schema.Inputs[i].Name] = i;
            }

            _outputs = new AltCtrlFieldValue[schema.Outputs.Count];
            _outputIndex = new Dictionary<string, int>(_outputs.Length, StringComparer.Ordinal);
            for (int i = 0; i < schema.Outputs.Count; i++)
            {
                _outputs[i] = new AltCtrlFieldValue { Type = schema.Outputs[i].Type };
                _outputIndex[schema.Outputs[i].Name] = i;
            }

            // Dirty from the start, so the first OUTPUT this session sends is the all-zero state
            // even if the game never calls Set*. The device keeps whatever the *previous* owner
            // last sent — an LED left on by the last game is not this game's LED.
            _outputsDirty = _outputs.Length > 0;
        }

        public string DeviceId { get { return _deviceId; } }

        public DeviceSchema Schema { get { return _schema; } }

        /// <summary>False until the first INPUT packet has been accepted.</summary>
        public bool HasData { get { return _hasData; } }

        /// <summary>INPUT freshness; session heartbeat health remains on <see cref="DeviceSession"/>.</summary>
        public AltCtrlInputFreshness Freshness { get { return _freshness; } }

        public bool IsFresh { get { return _freshness == AltCtrlInputFreshness.Fresh; } }

        /// <summary>The schema-derived stale timeout used by this binding.</summary>
        public double FreshnessTimeoutSec { get { return _freshnessTimeoutSec; } }

        /// <summary><see cref="AltCtrlClock.NowSec"/> of the last accepted packet.</summary>
        public double LastUpdateSec { get { return _lastUpdateSec; } }

        /// <summary>Data-domain seq of the last accepted packet.</summary>
        public uint LastSeq { get { return _lastSeq; } }

        public long PacketsAccepted { get { return _packetsAccepted; } }

        /// <summary>Packets discarded: stale seq, wrong length, or wrong schemaHash.</summary>
        public long PacketsDropped { get { return _packetsDropped; } }

        /// <summary>Smoothed observed packet rate, for the panel and for troubleshooting.</summary>
        public float MeasuredHz { get { return _measuredHz; } }

        /// <summary>Number of input fields; the valid range for the index-based getters.</summary>
        public int FieldCount { get { return _values.Length; } }

        /// <summary>
        /// Raised once per accepted INPUT packet, on the main thread. There is deliberately no
        /// per-field event: that would need change detection (and a threshold for floats), and
        /// one packet-level event plus polling already covers both usage styles.
        /// </summary>
        public event Action<AltCtrlBinding> ValuesChanged;

        /// <summary>Raised once per freshness transition, on the main thread.</summary>
        public event Action<AltCtrlBinding> FreshnessChanged;

        /// <summary>Index of a field by name, or -1. Cache it for hot paths.</summary>
        public int IndexOf(string field)
        {
            int index;
            if (field != null && _index.TryGetValue(field, out index))
            {
                return index;
            }
            return -1;
        }

        /// <summary>The full value, when the raw integer or the declared type matters.</summary>
        public bool TryGet(int index, out AltCtrlFieldValue value)
        {
            if (index < 0 || index >= _values.Length)
            {
                value = default(AltCtrlFieldValue);
                return false;
            }
            value = _values[index];
            return true;
        }

        public float GetFloat(string field, float fallback = 0f)
        {
            return GetFloat(IndexOf(field), fallback);
        }

        public float GetFloat(int index, float fallback = 0f)
        {
            return (index < 0 || index >= _values.Length) ? fallback : _values[index].Float;
        }

        public int GetInt(string field, int fallback = 0)
        {
            return GetInt(IndexOf(field), fallback);
        }

        public int GetInt(int index, int fallback = 0)
        {
            return (index < 0 || index >= _values.Length)
                ? fallback
                : unchecked((int)_values[index].Integer);
        }

        /// <summary>Integer value without truncating the upper half of a <c>u32</c>.</summary>
        public long GetLong(string field, long fallback = 0L)
        {
            return GetLong(IndexOf(field), fallback);
        }

        public long GetLong(int index, long fallback = 0L)
        {
            return (index < 0 || index >= _values.Length) ? fallback : _values[index].Integer;
        }

        public bool GetBool(string field, bool fallback = false)
        {
            return GetBool(IndexOf(field), fallback);
        }

        public bool GetBool(int index, bool fallback = false)
        {
            return (index < 0 || index >= _values.Length) ? fallback : _values[index].Boolean;
        }

        // ---- outputs (PROTOCOL.md §7.1, downlink) ------------------------

        /// <summary>Number of output fields; the valid range for the index-based setters.</summary>
        public int OutputCount { get { return _outputs.Length; } }

        /// <summary>How many OUTPUT packets this session has sent. Panel / troubleshooting.</summary>
        public long OutputPacketsSent { get { return _outputPacketsSent; } }

        /// <summary>Index of an output field by name, or -1. Cache it for hot paths.</summary>
        public int IndexOfOutput(string field)
        {
            int index;
            if (field != null && _outputIndex.TryGetValue(field, out index))
            {
                return index;
            }
            return -1;
        }

        /// <summary>
        /// Reads back what will next go on the wire — already converted to the field's declared
        /// type, so it can differ from the number that was passed to <c>Set*</c>.
        /// </summary>
        public bool TryGetOutput(int index, out AltCtrlFieldValue value)
        {
            if (index < 0 || index >= _outputs.Length)
            {
                value = default(AltCtrlFieldValue);
                return false;
            }
            value = _outputs[index];
            return true;
        }

        /// <summary>
        /// Sets an output value. Returns false when the device declares no such output — game
        /// code runs every frame and must survive the hardware not being there, so this stays
        /// silent rather than logging or throwing.
        /// <para>
        /// This only writes the local cache. <c>SessionService</c> puts it on the wire on its
        /// next pump, at most <c>OutputMaxRateHz</c> times a second, so calling it every frame
        /// (or several times in one frame) is fine and costs nothing extra.
        /// </para>
        /// </summary>
        public bool SetFloat(string field, float value)
        {
            return SetFloat(IndexOfOutput(field), value);
        }

        public bool SetFloat(int index, float value)
        {
            if (index < 0 || index >= _outputs.Length) { return false; }
            return Store(index, OutputPacker.Make(_outputs[index].Type, value));
        }

        /// <summary>
        /// See <see cref="SetFloat(string, float)"/>. Takes a <c>long</c> so that the top half of
        /// a <c>u32</c> field is reachable; an <c>int</c> argument still binds here.
        /// </summary>
        public bool SetInt(string field, long value)
        {
            return SetInt(IndexOfOutput(field), value);
        }

        public bool SetInt(int index, long value)
        {
            if (index < 0 || index >= _outputs.Length) { return false; }
            return Store(index, OutputPacker.Make(_outputs[index].Type, value));
        }

        public bool SetBool(string field, bool value)
        {
            return SetBool(IndexOfOutput(field), value);
        }

        public bool SetBool(int index, bool value)
        {
            if (index < 0 || index >= _outputs.Length) { return false; }
            return Store(index, OutputPacker.Make(_outputs[index].Type, value));
        }

        bool Store(int index, AltCtrlFieldValue value)
        {
            // Compare after conversion, not before: two different floats that round to the same
            // u8 are the same packet, and re-sending it would burn bandwidth on the device's
            // change detection for nothing.
            if (!SameValue(_outputs[index], value))
            {
                _outputs[index] = value;
                _outputsDirty = true;
            }
            return true;
        }

        static bool SameValue(AltCtrlFieldValue a, AltCtrlFieldValue b)
        {
            switch (a.Type)
            {
                // Equals, not ==, so that NaN compares equal to itself: a field parked at NaN is
                // not "changing" every frame.
                case AltCtrlValueType.F32: return a.Float.Equals(b.Float);
                case AltCtrlValueType.Bool: return a.Boolean == b.Boolean;
                default: return a.Integer == b.Integer;
            }
        }

        /// <summary>True when a <c>Set*</c> has changed a value since the last send.</summary>
        internal bool OutputsDirty { get { return _outputsDirty; } }

        /// <summary>
        /// Copies the current output values into <c>SessionService</c>'s shared scratch array.
        /// Element by element and bounded by <c>_outputs.Length</c>, for the same reason
        /// <see cref="Apply"/> is: the array is shared between devices.
        /// </summary>
        internal void CopyOutputsTo(AltCtrlFieldValue[] into)
        {
            for (int i = 0; i < _outputs.Length; i++)
            {
                into[i] = _outputs[i];
            }
        }

        /// <summary>Called once the packet is actually on the wire, never before.</summary>
        internal void MarkOutputsSent()
        {
            _outputsDirty = false;
            _outputPacketsSent++;
        }

        /// <summary>
        /// The data-domain monotonic rule of PROTOCOL.md §4.1. Signed-difference arithmetic
        /// handles uint32 wraparound by itself.
        /// <para>
        /// The <c>_hasSeq</c> flag is not redundant. The device's counter belongs to the
        /// endpoint and is never reset per session, so a device that had already streamed past
        /// <c>0x80000000</c> would send a first packet satisfying <c>(int)(seq - 0) &lt; 0</c>
        /// and be rejected <i>forever</i>, because <c>_lastSeq</c> would stay at 0 having never
        /// accepted anything. That needs ~278 days of continuous 100 Hz streaming to reach, so
        /// it will not happen — but one bool turns a permanent silent failure into an
        /// impossibility.
        /// </para>
        /// </summary>
        internal bool AcceptSeq(uint seq)
        {
            if (!_hasSeq)
            {
                _hasSeq = true;
                _lastSeq = seq;
                return true;
            }
            if ((int)(seq - _lastSeq) <= 0)
            {
                _packetsDropped++;
                return false;
            }
            _lastSeq = seq;
            return true;
        }

        /// <summary>Counts a packet rejected before the seq check (bad length or hash).</summary>
        internal void CountDropped()
        {
            _packetsDropped++;
        }

        /// <summary>
        /// Copies the unpacked values in and raises <see cref="ValuesChanged"/>.
        /// <para>
        /// <b>Element by element, and it must never keep a reference to
        /// <paramref name="values"/>.</b> That array is <c>SessionService</c>'s shared scratch
        /// buffer; storing the reference would make two devices' INPUT packets overwrite each
        /// other within a single frame, and the symptom — two slots showing each other's
        /// readings at random — is close to undebuggable.
        /// </para>
        /// </summary>
        internal void Apply(AltCtrlFieldValue[] values, double nowSec)
        {
            for (int i = 0; i < _values.Length; i++)
            {
                _values[i] = values[i];
            }

            if (_hasData)
            {
                double dt = nowSec - _lastUpdateSec;
                if (dt > 0.0)
                {
                    float instant = (float)(1.0 / dt);
                    _measuredHz = _measuredHz <= 0f
                        ? instant
                        : _measuredHz + (instant - _measuredHz) * RateSmoothing;
                }
            }

            _hasData = true;
            _lastUpdateSec = nowSec;
            _packetsAccepted++;

            SetFreshness(AltCtrlInputFreshness.Fresh);

            InvokeHandlers(ValuesChanged, "ValuesChanged");
        }

        /// <summary>Advances freshness without coupling it to heartbeat/session liveness.</summary>
        internal void UpdateFreshness(double nowSec)
        {
            if (_freshness != AltCtrlInputFreshness.Fresh)
            {
                return;
            }

            double since = nowSec - _lastUpdateSec;
            if (since > _freshnessTimeoutSec)
            {
                SetFreshness(AltCtrlInputFreshness.Stale);
            }
        }

        void SetFreshness(AltCtrlInputFreshness freshness)
        {
            if (_freshness == freshness)
            {
                return;
            }
            _freshness = freshness;

            InvokeHandlers(FreshnessChanged, "FreshnessChanged");
        }

        void InvokeHandlers(Action<AltCtrlBinding> handlers, string eventName)
        {
            if (handlers == null)
            {
                return;
            }

            foreach (Action<AltCtrlBinding> handler in handlers.GetInvocationList())
            {
                try
                {
                    handler(this);
                }
                catch (Exception ex)
                {
                    AltCtrlLog.Error("A " + eventName + " handler threw: " + ex);
                }
            }
        }
    }
}

namespace AltCtrl.Link
{
    /// <summary>
    /// Turns a cumulative device counter into "how many happened since I last asked".
    /// <para>
    /// INPUT is a latest-value snapshot (§7.4), so a button tap or encoder step that begins and
    /// ends between two packets — or inside a lost one — never reaches Unity as a value. When
    /// every event matters, the firmware declares an integer input and calls <c>add()</c> on it;
    /// the value on the wire is then a running total, and the difference between two reads is
    /// exact no matter how many packets in between were missed.
    /// </para>
    /// <para>
    /// One instance per consumer per field. The first read of each new binding (i.e. each
    /// session) only records a baseline and returns 0 — the device's total carries over from
    /// before the claim, and those counts are not this session's events.
    /// </para>
    /// </summary>
    public sealed class AltCtrlCounter
    {
        AltCtrlBinding _binding;
        bool _hasLast;
        long _last;

        /// <summary>
        /// Events since the previous call (negative for a counter that went down, e.g. an
        /// encoder turned back). 0 when the binding is null, has no data yet, or the field is
        /// missing or not an integer type.
        /// </summary>
        public long Consume(AltCtrlBinding binding, string field)
        {
            return binding == null ? 0L : Consume(binding, binding.IndexOf(field));
        }

        /// <inheritdoc cref="Consume(AltCtrlBinding, string)"/>
        public long Consume(AltCtrlBinding binding, int index)
        {
            if (!ReferenceEquals(binding, _binding))
            {
                _binding = binding;
                _hasLast = false;
            }

            AltCtrlFieldValue value;
            if (binding == null || !binding.HasData || !binding.TryGet(index, out value))
            {
                return 0L;
            }

            if (!_hasLast)
            {
                _hasLast = true;
                _last = value.Integer;
                return 0L;
            }

            long delta = WrapDelta(value.Type, _last, value.Integer);
            _last = value.Integer;
            return delta;
        }

        /// <summary>Forget the baseline; the next <c>Consume</c> returns 0.</summary>
        public void Reset()
        {
            _binding = null;
            _hasLast = false;
        }

        /// <summary>
        /// <paramref name="current"/> − <paramref name="previous"/> modulo the field's wire width,
        /// mapped to the signed range, so a u8 counter going 250 → 4 reads as +10. Correct as long
        /// as fewer than half the range (128 for 8-bit, 32768 for 16-bit) happen between two
        /// accepted packets. 0 for f32 and bool, which are not counters.
        /// </summary>
        public static long WrapDelta(AltCtrlValueType type, long previous, long current)
        {
            int bits;
            switch (type)
            {
                case AltCtrlValueType.U8:
                case AltCtrlValueType.I8:
                    bits = 8;
                    break;
                case AltCtrlValueType.U16:
                case AltCtrlValueType.I16:
                    bits = 16;
                    break;
                case AltCtrlValueType.U32:
                case AltCtrlValueType.I32:
                    bits = 32;
                    break;
                default:
                    return 0L;
            }

            long range = 1L << bits;
            long delta = (current - previous) & (range - 1L);
            return delta >= (range >> 1) ? delta - range : delta;
        }
    }
}

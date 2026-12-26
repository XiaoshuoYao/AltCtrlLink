namespace AltCtrl.Link
{
    /// <summary>
    /// One unpacked field value.
    /// <para>
    /// All three representations are filled in at unpack time, by the field's declared type, so
    /// reading is never ambiguous and never costs a second conversion: <see cref="Float"/> for
    /// analogue use, <see cref="Integer"/> when the raw integer matters (u32 fits), and
    /// <see cref="Boolean"/> for switches.
    /// </para>
    /// </summary>
    public struct AltCtrlFieldValue
    {
        /// <summary>The field's declared wire type.</summary>
        public AltCtrlValueType Type;

        /// <summary>f32 verbatim; integers converted; bool as 0/1.</summary>
        public float Float;

        /// <summary>Integers verbatim (u32 fits in a long); f32 truncated; bool as 0/1.</summary>
        public long Integer;

        /// <summary>Integers: <c>!= 0</c>. f32: <c>!= 0f</c>. bool: as sent.</summary>
        public bool Boolean;

        public override string ToString()
        {
            switch (Type)
            {
                case AltCtrlValueType.F32:
                    return Float.ToString("F3", System.Globalization.CultureInfo.InvariantCulture);
                case AltCtrlValueType.Bool:
                    return Boolean ? "true" : "false";
                default:
                    return Integer.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
        }
    }
}

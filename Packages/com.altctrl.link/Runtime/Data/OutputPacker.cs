using System;

namespace AltCtrl.Link
{
    /// <summary>
    /// Packs an OUTPUT payload (PROTOCOL.md §7.1) — the mirror image of
    /// <see cref="InputUnpacker"/>, under that class's rules: little-endian by definition,
    /// tightly packed in declaration order, a leading <c>uint32 schemaHash</c>, and every field
    /// present in every packet.
    /// <para>
    /// Pure BCL, no Unity API, <b>main thread only</b>: it is driven from
    /// <c>SessionService.Pump()</c> over a shared scratch buffer.
    /// </para>
    /// </summary>
    public static class OutputPacker
    {
        /// <summary>
        /// Builds the field value the wire will carry, saturating rather than wrapping.
        /// <para>
        /// The conversion happens here, at <c>Set*</c> time, not at pack time, so that reading a
        /// value back reports what will actually be sent. Saturating matters: writing 300 to a
        /// <c>u8</c> brightness should light the LED fully, not wrap round to 44.
        /// </para>
        /// <para>Floats destined for an integer field are rounded to nearest, not truncated.</para>
        /// </summary>
        public static AltCtrlFieldValue Make(AltCtrlValueType type, float value)
        {
            AltCtrlFieldValue result;
            result.Type = type;

            if (type == AltCtrlValueType.F32)
            {
                result.Float = value;
                result.Integer = (long)value;
                result.Boolean = value != 0f;
                return result;
            }
            if (type == AltCtrlValueType.Bool)
            {
                result.Boolean = value != 0f;
                result.Integer = result.Boolean ? 1L : 0L;
                result.Float = result.Boolean ? 1f : 0f;
                return result;
            }

            // NaN makes every comparison below false and (long)NaN is undefined, so pin it to 0
            // first. float.MaxValue also overflows a long cast, hence rounding in double.
            double rounded = float.IsNaN(value) ? 0.0 : Math.Round((double)value);
            long clamped = ClampDouble(type, rounded);
            result.Integer = clamped;
            result.Float = clamped;
            result.Boolean = clamped != 0L;
            return result;
        }

        /// <summary>
        /// See <see cref="Make(AltCtrlValueType, float)"/>.
        /// <para>
        /// <c>long</c>, not <c>int</c>, so that the whole range of a <c>u32</c> field is
        /// reachable — a packed RGB word such as <c>0xFFAABBCC</c> is past
        /// <c>int.MaxValue</c> and would otherwise saturate to <c>0x7FFFFFFF</c>. An <c>int</c>
        /// argument still binds here by implicit conversion.
        /// </para>
        /// </summary>
        public static AltCtrlFieldValue Make(AltCtrlValueType type, long value)
        {
            AltCtrlFieldValue result;
            result.Type = type;

            if (type == AltCtrlValueType.F32)
            {
                result.Float = value;
                result.Integer = value;
                result.Boolean = value != 0L;
                return result;
            }
            if (type == AltCtrlValueType.Bool)
            {
                result.Boolean = value != 0L;
                result.Integer = result.Boolean ? 1L : 0L;
                result.Float = result.Boolean ? 1f : 0f;
                return result;
            }

            long clamped = Clamp(type, value);
            result.Integer = clamped;
            result.Float = clamped;
            result.Boolean = clamped != 0L;
            return result;
        }

        /// <summary>See <see cref="Make(AltCtrlValueType, float)"/>.</summary>
        public static AltCtrlFieldValue Make(AltCtrlValueType type, bool value)
        {
            AltCtrlFieldValue result;
            result.Type = type;
            result.Boolean = value;
            result.Integer = value ? 1L : 0L;
            result.Float = value ? 1f : 0f;
            return result;
        }

        /// <summary>
        /// Writes <c>schema.OutputPayloadSize</c> bytes at <paramref name="payloadOffset"/>.
        /// <para>
        /// <b>Contract:</b> reads only <c>values[0 .. schema.Outputs.Count)</c> and requires
        /// <c>values.Length &gt;= schema.Outputs.Count</c> — the same shared-scratch contract
        /// <see cref="InputUnpacker"/> honours in the other direction. Each value is written by
        /// its <i>schema</i> type rather than its stored <c>Type</c>, so the wire layout is
        /// decided by the negotiated schema and nothing else.
        /// </para>
        /// </summary>
        public static bool TryPack(AltCtrlFieldValue[] values, DeviceSchema schema, byte[] data,
                                   int payloadOffset, out string error)
        {
            if (values == null || schema == null || data == null)
            {
                error = "null argument";
                return false;
            }

            int count = schema.Outputs.Count;
            if (values.Length < count)
            {
                error = "source array holds " + values.Length + " values, the schema declares " +
                        count;
                return false;
            }
            if (payloadOffset < 0 || payloadOffset + schema.OutputPayloadSize > data.Length)
            {
                error = "OUTPUT payload does not fit in the buffer";
                return false;
            }

            WriteUInt32(data, payloadOffset, schema.Hash);

            for (int i = 0; i < count; i++)
            {
                SchemaField field = schema.Outputs[i];
                int at = payloadOffset + field.Offset;
                AltCtrlFieldValue value = values[i];

                switch (field.Type)
                {
                    case AltCtrlValueType.U8:
                    case AltCtrlValueType.I8:
                        data[at] = unchecked((byte)value.Integer);
                        break;

                    case AltCtrlValueType.U16:
                    case AltCtrlValueType.I16:
                        data[at] = unchecked((byte)(value.Integer & 0xFF));
                        data[at + 1] = unchecked((byte)((value.Integer >> 8) & 0xFF));
                        break;

                    case AltCtrlValueType.U32:
                    case AltCtrlValueType.I32:
                        WriteUInt32(data, at, unchecked((uint)value.Integer));
                        break;

                    case AltCtrlValueType.F32:
                        // Reinterpret, never convert: the four bytes ARE an IEEE-754 binary32.
                        WriteUInt32(data, at,
                                    unchecked((uint)BitConverter.SingleToInt32Bits(value.Float)));
                        break;

                    case AltCtrlValueType.Bool:
                        // §7.2: send the canonical 0/1, even though any non-zero reads as true.
                        data[at] = value.Boolean ? (byte)1 : (byte)0;
                        break;

                    default:
                        // Unreachable: DeviceSchema.TryParse rejects unknown type names.
                        error = "field \"" + field.Name + "\" has an unpackable type";
                        return false;
                }
            }

            error = null;
            return true;
        }

        static void RangeOf(AltCtrlValueType type, out long min, out long max)
        {
            switch (type)
            {
                case AltCtrlValueType.U8: min = 0L; max = 255L; break;
                case AltCtrlValueType.I8: min = -128L; max = 127L; break;
                case AltCtrlValueType.U16: min = 0L; max = 65535L; break;
                case AltCtrlValueType.I16: min = -32768L; max = 32767L; break;
                case AltCtrlValueType.U32: min = 0L; max = 4294967295L; break;
                default: min = -2147483648L; max = 2147483647L; break;
            }
        }

        static long Clamp(AltCtrlValueType type, long value)
        {
            long min;
            long max;
            RangeOf(type, out min, out max);
            if (value < min) { return min; }
            if (value > max) { return max; }
            return value;
        }

        // Kept separate from the long path rather than casting into it: every bound here is
        // exactly representable as a double, but float.MaxValue is not representable as a long,
        // so the comparison has to happen before the cast.
        static long ClampDouble(AltCtrlValueType type, double value)
        {
            long min;
            long max;
            RangeOf(type, out min, out max);
            if (value < min) { return min; }
            if (value > max) { return max; }
            return (long)value;
        }

        // Hand-written shifts rather than BitConverter.GetBytes: the wire format is little-endian
        // by definition (PROTOCOL.md §3), so this must not depend on the host's endianness — and
        // GetBytes would allocate a throwaway array on every packet.
        static void WriteUInt32(byte[] data, int at, uint value)
        {
            data[at] = (byte)(value & 0xFF);
            data[at + 1] = (byte)((value >> 8) & 0xFF);
            data[at + 2] = (byte)((value >> 16) & 0xFF);
            data[at + 3] = (byte)((value >> 24) & 0xFF);
        }
    }
}

using System;

namespace AltCtrl.Link
{
    /// <summary>
    /// Unpacks an INPUT payload (PROTOCOL.md §7.1) into typed values.
    /// <para>
    /// Pure BCL, no Unity API — but <b>main thread only</b> all the same. The array it writes is
    /// read by main-thread event consumers immediately afterwards, and the caller shares one
    /// scratch array across every device. Do not be tempted to move this onto the socket thread
    /// "to save a copy": the copy is the thing that keeps two devices' readings apart.
    /// </para>
    /// </summary>
    public static class InputUnpacker
    {
        /// <summary>
        /// Validates and unpacks one INPUT payload.
        /// <para>
        /// <b>Contract:</b> this writes only <c>into[0 .. schema.Inputs.Count)</c> and requires
        /// <c>into.Length &gt;= schema.Inputs.Count</c>; elements past that are never touched.
        /// That is precisely what lets the caller keep a single grow-only scratch array shared
        /// between devices — provided the receiving <see cref="AltCtrlBinding"/> copies element
        /// by element rather than storing the reference.
        /// </para>
        /// </summary>
        public static bool TryUnpack(byte[] data, int payloadOffset, int payloadLength,
                                     DeviceSchema schema, AltCtrlFieldValue[] into,
                                     out string error)
        {
            if (data == null || schema == null || into == null)
            {
                error = "null argument";
                return false;
            }

            int count = schema.Inputs.Count;
            if (into.Length < count)
            {
                error = "target array holds " + into.Length + " values, the schema declares " +
                        count;
                return false;
            }

            if (payloadLength != schema.InputPayloadSize)
            {
                error = "INPUT payload is " + payloadLength + " bytes, the schema requires " +
                        schema.InputPayloadSize;
                return false;
            }
            if (payloadOffset < 0 || payloadOffset + payloadLength > data.Length)
            {
                error = "INPUT payload runs past the end of the datagram";
                return false;
            }

            uint hash = ReadUInt32(data, payloadOffset);
            if (hash != schema.Hash)
            {
                // §7.1: this is what stops field offsets from being reinterpreted after somebody
                // reflashes the device with a changed schema mid-session.
                error = "INPUT schemaHash " + SchemaHash.Format(hash) + " does not match the " +
                        "negotiated schema " + schema.HashText;
                return false;
            }

            for (int i = 0; i < count; i++)
            {
                SchemaField field = schema.Inputs[i];
                int at = payloadOffset + field.Offset;

                AltCtrlFieldValue value;
                value.Type = field.Type;

                switch (field.Type)
                {
                    case AltCtrlValueType.U8:
                        value.Integer = data[at];
                        value.Float = value.Integer;
                        value.Boolean = value.Integer != 0L;
                        break;

                    case AltCtrlValueType.I8:
                        value.Integer = unchecked((sbyte)data[at]);
                        value.Float = value.Integer;
                        value.Boolean = value.Integer != 0L;
                        break;

                    case AltCtrlValueType.U16:
                        value.Integer = (ushort)(data[at] | (data[at + 1] << 8));
                        value.Float = value.Integer;
                        value.Boolean = value.Integer != 0L;
                        break;

                    case AltCtrlValueType.I16:
                        value.Integer = unchecked((short)(data[at] | (data[at + 1] << 8)));
                        value.Float = value.Integer;
                        value.Boolean = value.Integer != 0L;
                        break;

                    case AltCtrlValueType.U32:
                        value.Integer = ReadUInt32(data, at);
                        value.Float = value.Integer;
                        value.Boolean = value.Integer != 0L;
                        break;

                    case AltCtrlValueType.I32:
                        value.Integer = unchecked((int)ReadUInt32(data, at));
                        value.Float = value.Integer;
                        value.Boolean = value.Integer != 0L;
                        break;

                    case AltCtrlValueType.F32:
                        // Reinterpret, never convert: the four bytes ARE an IEEE-754 binary32.
                        value.Float = BitConverter.Int32BitsToSingle(
                            unchecked((int)ReadUInt32(data, at)));
                        value.Integer = (long)value.Float;
                        value.Boolean = value.Float != 0f;
                        break;

                    case AltCtrlValueType.Bool:
                        // §7.2: any non-zero byte reads as true.
                        value.Boolean = data[at] != 0;
                        value.Integer = value.Boolean ? 1L : 0L;
                        value.Float = value.Boolean ? 1f : 0f;
                        break;

                    default:
                        // Unreachable: DeviceSchema.TryParse rejects unknown type names.
                        error = "field \"" + field.Name + "\" has an unpackable type";
                        return false;
                }

                into[i] = value;
            }

            error = null;
            return true;
        }

        // Hand-written shifts rather than BitConverter.ToUInt32: the wire format is little-endian
        // by definition (PROTOCOL.md §3), so this must not depend on the host's endianness.
        static uint ReadUInt32(byte[] data, int at)
        {
            return (uint)(data[at] |
                          (data[at + 1] << 8) |
                          (data[at + 2] << 16) |
                          (data[at + 3] << 24));
        }
    }
}

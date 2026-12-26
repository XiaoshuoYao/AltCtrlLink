namespace AltCtrl.Link
{
    /// <summary>
    /// Message types (PROTOCOL.md §5). 0x01–0x0F are control messages with a JSON payload,
    /// 0x10+ are data messages with a binary payload.
    /// </summary>
    public enum AltCtrlMsgType : byte
    {
        /// <summary>Device → broadcast. Unreliable. Implemented in M1.</summary>
        Announce = 0x01,

        /// <summary>Unity → device. Reliable. M2.</summary>
        Claim = 0x02,

        /// <summary>Either direction. Unreliable. M2.</summary>
        Ack = 0x03,

        /// <summary>Device → Unity. Unreliable. M2.</summary>
        Busy = 0x04,

        /// <summary>Unity → device. Reliable. M2.</summary>
        Release = 0x05,

        /// <summary>Device → Unity. Reliable. M3.</summary>
        Schema = 0x06,

        /// <summary>Either direction. Unreliable. M2.</summary>
        Heartbeat = 0x08,

        /// <summary>Device → Unity, binary. Unreliable. M3.</summary>
        Input = 0x10,

        /// <summary>Unity → device, binary. Unreliable. M4.</summary>
        Output = 0x11
    }

    /// <summary>Header flag bits (PROTOCOL.md §3.1).</summary>
    [System.Flags]
    public enum AltCtrlFlags : byte
    {
        None = 0,

        /// <summary>Sender expects an ACK and retransmits with the same seq until it gets one.</summary>
        Reliable = 1 << 0,

        /// <summary>Payload is UTF-8 JSON. Set on every control message.</summary>
        Json = 1 << 1,

        /// <summary>This packet is a retransmission of an earlier one with the same seq.</summary>
        Retransmit = 1 << 2
    }

    /// <summary>
    /// Schema field types (PROTOCOL.md §7.2). The numeric values are part of the wire format:
    /// they are used verbatim as the <c>typeCode</c> in the schema-hash canonical string and they
    /// must match the firmware enum <c>AltCtrlType</c> in
    /// <c>Firmware/AltCtrlLink/src/AltCtrlProtocol.h</c>. Used from M3.
    /// </summary>
    public enum AltCtrlValueType : byte
    {
        U8 = 1,
        I8 = 2,
        U16 = 3,
        I16 = 4,
        U32 = 5,
        I32 = 6,
        F32 = 7,
        Bool = 8
    }

    /// <summary>Helpers for <see cref="AltCtrlValueType"/>. Used from M3.</summary>
    public static class AltCtrlValueTypeExtensions
    {
        /// <summary>Packed wire size in bytes, or 0 for an unknown type.</summary>
        public static int SizeBytes(this AltCtrlValueType type)
        {
            switch (type)
            {
                case AltCtrlValueType.U8:
                case AltCtrlValueType.I8:
                case AltCtrlValueType.Bool:
                    return 1;
                case AltCtrlValueType.U16:
                case AltCtrlValueType.I16:
                    return 2;
                case AltCtrlValueType.U32:
                case AltCtrlValueType.I32:
                case AltCtrlValueType.F32:
                    return 4;
                default:
                    return 0;
            }
        }

        /// <summary>The short name used in the SCHEMA JSON (PROTOCOL.md §7.2).</summary>
        public static string WireName(this AltCtrlValueType type)
        {
            switch (type)
            {
                case AltCtrlValueType.U8: return "u8";
                case AltCtrlValueType.I8: return "i8";
                case AltCtrlValueType.U16: return "u16";
                case AltCtrlValueType.I16: return "i16";
                case AltCtrlValueType.U32: return "u32";
                case AltCtrlValueType.I32: return "i32";
                case AltCtrlValueType.F32: return "f32";
                case AltCtrlValueType.Bool: return "bool";
                default: return "?";
            }
        }

        /// <summary>Parses a wire type name. Returns false for anything unrecognised.</summary>
        public static bool TryParseWireName(string name, out AltCtrlValueType type)
        {
            switch (name)
            {
                case "u8": type = AltCtrlValueType.U8; return true;
                case "i8": type = AltCtrlValueType.I8; return true;
                case "u16": type = AltCtrlValueType.U16; return true;
                case "i16": type = AltCtrlValueType.I16; return true;
                case "u32": type = AltCtrlValueType.U32; return true;
                case "i32": type = AltCtrlValueType.I32; return true;
                case "f32": type = AltCtrlValueType.F32; return true;
                case "bool": type = AltCtrlValueType.Bool; return true;
                default: type = AltCtrlValueType.U8; return false;
            }
        }
    }
}

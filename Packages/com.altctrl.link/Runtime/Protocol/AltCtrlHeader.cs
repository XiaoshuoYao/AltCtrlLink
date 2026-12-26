using System;

namespace AltCtrl.Link
{
    /// <summary>
    /// The fixed 12-byte packet header (PROTOCOL.md §3).
    /// <para>
    /// Layout, all little-endian:
    /// <c>[0..1] magic 'A','C' | [2] version | [3] msgType | [4..7] seq u32 |
    /// [8..9] sessionId u16 | [10] flags | [11] reserved</c>
    /// </para>
    /// <para>
    /// Fields are read and written byte by byte. Do <b>not</b> reach for
    /// <c>Marshal.PtrToStructure</c> or byte-order helpers: the wire format is little-endian and
    /// both ends are little-endian machines, so any conversion would be a bug.
    /// </para>
    /// </summary>
    public struct AltCtrlHeader
    {
        public byte Version;
        public AltCtrlMsgType Type;
        public uint Seq;
        public ushort SessionId;
        public AltCtrlFlags Flags;

        /// <summary>
        /// Validates and parses a header from the front of <paramref name="buf"/>.
        /// Returns false — with a human-readable <paramref name="rejectReason"/> suitable for a
        /// rate-limited warning — when the buffer is too short, the magic is wrong, or the
        /// protocol version does not match. Validation order follows PROTOCOL.md §3.2.
        /// </summary>
        public static bool TryRead(byte[] buf, int len, out AltCtrlHeader header, out string rejectReason)
        {
            if (!TryReadAnyVersion(buf, len, out header, out rejectReason))
            {
                return false;
            }

            if (header.Version != AltCtrlProtocol.Version)
            {
                rejectReason = "protocol version " + header.Version + ", this package speaks " +
                               AltCtrlProtocol.Version;
                return false;
            }

            return true;
        }

        /// <summary>
        /// Parses a valid header without requiring this package's version. Discovery uses this
        /// only to list incompatible ANNOUNCE senders with a useful diagnostic.
        /// </summary>
        internal static bool TryReadAnyVersion(byte[] buf, int len, out AltCtrlHeader header,
                                               out string rejectReason)
        {
            header = default(AltCtrlHeader);

            if (buf == null)
            {
                rejectReason = "null buffer";
                return false;
            }

            if (len < AltCtrlProtocol.HeaderSize || len > buf.Length)
            {
                rejectReason = "too short (" + len + " bytes, need " + AltCtrlProtocol.HeaderSize + ")";
                return false;
            }

            if (buf[0] != AltCtrlProtocol.Magic0 || buf[1] != AltCtrlProtocol.Magic1)
            {
                rejectReason = "bad magic (0x" + buf[0].ToString("X2") + " 0x" + buf[1].ToString("X2") + ")";
                return false;
            }

            header.Version = buf[2];
            header.Type = (AltCtrlMsgType)buf[3];
            header.Seq = (uint)(buf[4] | (buf[5] << 8) | (buf[6] << 16) | (buf[7] << 24));
            header.SessionId = (ushort)(buf[8] | (buf[9] << 8));
            header.Flags = (AltCtrlFlags)buf[10];
            // buf[11] is reserved and deliberately not validated (reserved for v2).

            rejectReason = null;
            return true;
        }

        /// <summary>
        /// Writes 12 header bytes at offset 0 of <paramref name="buf"/> and returns
        /// <see cref="AltCtrlProtocol.HeaderSize"/>. Used from M2 (M1 never sends).
        /// </summary>
        public static int Write(byte[] buf, AltCtrlMsgType type, uint seq, ushort sessionId, AltCtrlFlags flags)
        {
            if (buf == null || buf.Length < AltCtrlProtocol.HeaderSize)
            {
                throw new ArgumentException("buffer must be at least " + AltCtrlProtocol.HeaderSize + " bytes", "buf");
            }

            buf[0] = AltCtrlProtocol.Magic0;
            buf[1] = AltCtrlProtocol.Magic1;
            buf[2] = AltCtrlProtocol.Version;
            buf[3] = (byte)type;
            buf[4] = (byte)(seq & 0xFF);
            buf[5] = (byte)((seq >> 8) & 0xFF);
            buf[6] = (byte)((seq >> 16) & 0xFF);
            buf[7] = (byte)((seq >> 24) & 0xFF);
            buf[8] = (byte)(sessionId & 0xFF);
            buf[9] = (byte)((sessionId >> 8) & 0xFF);
            buf[10] = (byte)flags;
            buf[11] = 0;
            return AltCtrlProtocol.HeaderSize;
        }

        public override string ToString()
        {
            return "type=" + Type + " seq=" + Seq + " session=" + SessionId + " flags=" + Flags;
        }
    }
}

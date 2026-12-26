using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace AltCtrl.Link
{
    /// <summary>
    /// The <c>schemaHash</c> of PROTOCOL.md §7.3: a canonical string plus 32-bit FNV-1a.
    /// <para>
    /// <b>Only <c>role</c>, field names, field types and declaration order participate.</b>
    /// <c>rate</c>, <c>min</c>, <c>max</c> and <c>unit</c> are excluded on purpose — otherwise
    /// nudging a display range on the device would invalidate the hash and tear down a live
    /// session, which is the opposite of what the hash is for. Its job is to detect that the
    /// two ends disagree about field <i>layout</i>, because that is what silently corrupts the
    /// byte offsets in every INPUT packet.
    /// </para>
    /// <para>
    /// Pure BCL, no Unity API. The firmware computes the identical value incrementally in
    /// <c>AltCtrlDevice::schemaHash()</c> and proves it against the same published test vectors
    /// with a <c>static_assert</c>.
    /// </para>
    /// </summary>
    public static class SchemaHash
    {
        /// <summary>
        /// Builds the canonical string: <c>role + "|" + inputsPart + "|" + outputsPart</c>,
        /// where each part joins <c>name + ":" + typeCode</c> with <c>","</c>. Pure ASCII, no
        /// whitespace anywhere, case sensitive. An empty list yields an empty part; both
        /// <c>"|"</c> separators are always present.
        /// </summary>
        public static string CanonicalString(string role, IList<SchemaField> inputs,
                                             IList<SchemaField> outputs)
        {
            StringBuilder builder = new StringBuilder(64);
            builder.Append(role ?? string.Empty);
            builder.Append('|');
            AppendPart(builder, inputs);
            builder.Append('|');
            AppendPart(builder, outputs);
            return builder.ToString();
        }

        static void AppendPart(StringBuilder builder, IList<SchemaField> fields)
        {
            if (fields == null)
            {
                return;
            }
            for (int i = 0; i < fields.Count; i++)
            {
                if (i > 0)
                {
                    builder.Append(',');
                }
                builder.Append(fields[i].Name);
                builder.Append(':');
                builder.Append((int)fields[i].Type);
            }
        }

        /// <summary>FNV-1a 32 over the ASCII bytes of <paramref name="canonical"/>.</summary>
        public static uint Compute(string canonical)
        {
            byte[] bytes = Encoding.ASCII.GetBytes(canonical ?? string.Empty);
            uint hash = AltCtrlProtocol.FnvOffsetBasis;
            unchecked
            {
                for (int i = 0; i < bytes.Length; i++)
                {
                    hash ^= bytes[i];
                    hash *= AltCtrlProtocol.FnvPrime;
                }
            }
            return hash;
        }

        /// <summary>Canonicalise, then hash.</summary>
        public static uint Compute(string role, IList<SchemaField> inputs,
                                   IList<SchemaField> outputs)
        {
            return Compute(CanonicalString(role, inputs, outputs));
        }

        /// <summary>Wire form of the hash: <c>"0x"</c> + 8 uppercase hex digits.</summary>
        public static string Format(uint hash)
        {
            return "0x" + hash.ToString("X8", CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// Parses the SCHEMA JSON's <c>schemaHash</c> string. Accepts <c>0x</c> / <c>0X</c> and
        /// requires exactly 8 hex digits, which is the only form the firmware emits.
        /// </summary>
        public static bool TryParseHashText(string text, out uint hash)
        {
            hash = 0u;
            if (string.IsNullOrEmpty(text) || text.Length != 10)
            {
                return false;
            }
            if (text[0] != '0' || (text[1] != 'x' && text[1] != 'X'))
            {
                return false;
            }
            return uint.TryParse(text.Substring(2), NumberStyles.HexNumber,
                                 CultureInfo.InvariantCulture, out hash);
        }
    }
}

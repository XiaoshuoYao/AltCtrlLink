using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;

namespace AltCtrl.Link
{
    /// <summary>One field of a device schema (PROTOCOL.md §6.6 / §7.1).</summary>
    public sealed class SchemaField
    {
        /// <summary>≤ 16 chars, <c>[A-Za-z0-9_]</c>. Part of the schema hash.</summary>
        public string Name { get; internal set; }

        /// <summary>Wire type. Part of the schema hash.</summary>
        public AltCtrlValueType Type { get; internal set; }

        /// <summary>Declared sampling rate. Display metadata; NOT part of the hash.</summary>
        public int RateHz { get; internal set; }

        /// <summary>Display range. NOT part of the hash.</summary>
        public float Min { get; internal set; }

        /// <summary>Display range. NOT part of the hash.</summary>
        public float Max { get; internal set; }

        /// <summary>Display unit. NOT part of the hash.</summary>
        public string Unit { get; internal set; }

        /// <summary>
        /// Byte offset of this field inside its direction's data payload, i.e. counting from the
        /// payload's first byte, so the first field sits at 4 (the leading <c>schemaHash</c>).
        /// Inputs are offset within INPUT, outputs within OUTPUT; the two directions are packed
        /// independently and each starts over at 4 (PROTOCOL.md §7.1).
        /// </summary>
        public int Offset { get; internal set; }

        /// <summary>Packed size in bytes (PROTOCOL.md §7.2).</summary>
        public int SizeBytes { get; internal set; }

        public override string ToString()
        {
            return Name + " " + Type.WireName();
        }
    }

    /// <summary>
    /// A validated device schema: the parsed SCHEMA payload plus the precomputed byte offsets
    /// that <see cref="InputUnpacker"/> needs.
    /// <para>
    /// Built only by <see cref="TryParse"/>, which re-derives the schema hash locally and
    /// refuses a payload whose declared hash does not match. A disagreement about the canonical
    /// string means the two ends disagree about field names, types or order — unpacking INPUT
    /// under that assumption would be guessing, so failing loudly is the only safe answer.
    /// </para>
    /// </summary>
    public sealed class DeviceSchema
    {
        readonly SchemaField[] _inputs;
        readonly SchemaField[] _outputs;
        readonly ReadOnlyCollection<SchemaField> _inputView;
        readonly ReadOnlyCollection<SchemaField> _outputView;
        readonly Dictionary<string, int> _inputIndex;
        readonly Dictionary<string, int> _outputIndex;

        DeviceSchema(string deviceId, string role, uint hash, string hashText,
                     SchemaField[] inputs, SchemaField[] outputs, int inputPayloadSize,
                     int outputPayloadSize, int streamRateHz)
        {
            DeviceId = deviceId;
            Role = role;
            Hash = hash;
            HashText = hashText;
            _inputs = inputs;
            _outputs = outputs;
            _inputView = new ReadOnlyCollection<SchemaField>(inputs);
            _outputView = new ReadOnlyCollection<SchemaField>(outputs);
            InputPayloadSize = inputPayloadSize;
            OutputPayloadSize = outputPayloadSize;
            StreamRateHz = streamRateHz;

            _inputIndex = new Dictionary<string, int>(inputs.Length, System.StringComparer.Ordinal);
            for (int i = 0; i < inputs.Length; i++)
            {
                _inputIndex[inputs[i].Name] = i;
            }

            _outputIndex = new Dictionary<string, int>(outputs.Length,
                                                      System.StringComparer.Ordinal);
            for (int i = 0; i < outputs.Length; i++)
            {
                _outputIndex[outputs[i].Name] = i;
            }
        }

        /// <summary>As reported by the device. Display only.</summary>
        public string DeviceId { get; private set; }

        /// <summary>As reported by the device; already validated during the CLAIM handshake.</summary>
        public string Role { get; private set; }

        /// <summary>
        /// The authoritative hash once validation passed. The leading 4 bytes of every INPUT
        /// payload must equal it, or the packet is dropped (PROTOCOL.md §7.1).
        /// </summary>
        public uint Hash { get; private set; }

        /// <summary>The hash in its wire form, <c>"0x........"</c>.</summary>
        public string HashText { get; private set; }

        public IReadOnlyList<SchemaField> Inputs { get { return _inputView; } }

        public IReadOnlyList<SchemaField> Outputs { get { return _outputView; } }

        /// <summary>4 (schemaHash) + the sum of every input's packed size.</summary>
        public int InputPayloadSize { get; private set; }

        /// <summary>
        /// 4 (schemaHash) + the sum of every output's packed size — the exact OUTPUT payload
        /// length (PROTOCOL.md §7.1). It is 4, not 0, for a device with no outputs; nothing sends
        /// an OUTPUT to such a device, so that value is never put on the wire.
        /// </summary>
        public int OutputPayloadSize { get; private set; }

        /// <summary>
        /// The device's INPUT packet rate: the maximum of every input's declared <c>rate</c>
        /// (see the note added to PROTOCOL.md §7.1 with M3). 0 means the device sends no INPUT,
        /// which is legal — an output-only device still gets a schema and can fill a slot.
        /// </summary>
        public int StreamRateHz { get; private set; }

        /// <summary>Index of an input by name, or -1.</summary>
        public int IndexOfInput(string name)
        {
            int index;
            if (name != null && _inputIndex.TryGetValue(name, out index))
            {
                return index;
            }
            return -1;
        }

        /// <summary>
        /// Index of an output by name, or -1. Inputs and outputs are separate namespaces: a
        /// device may legitimately declare an input and an output with the same name.
        /// </summary>
        public int IndexOfOutput(string name)
        {
            int index;
            if (name != null && _outputIndex.TryGetValue(name, out index))
            {
                return index;
            }
            return -1;
        }

        /// <summary>"3in/1out @30Hz" — the "@" part is omitted when nothing is streamed.</summary>
        public string Describe()
        {
            string text = _inputs.Length + "in/" + _outputs.Length + "out";
            if (StreamRateHz > 0)
            {
                text += " @" + StreamRateHz.ToString(CultureInfo.InvariantCulture) + "Hz";
            }
            return text;
        }

        /// <summary>
        /// Validates a received SCHEMA payload and builds the schema. Returns false with a
        /// human-readable <paramref name="error"/>; the caller puts a truncated copy into the
        /// ACK's <c>msg</c> and the full text into the session's <c>SchemaError</c>.
        /// </summary>
        public static bool TryParse(SchemaPayload payload, out DeviceSchema schema,
                                    out string error)
        {
            schema = null;

            if (payload == null)
            {
                error = "empty SCHEMA payload";
                return false;
            }
            if (string.IsNullOrEmpty(payload.role))
            {
                error = "SCHEMA has no role";
                return false;
            }

            SchemaFieldPayload[] rawInputs = payload.inputs ?? new SchemaFieldPayload[0];
            SchemaFieldPayload[] rawOutputs = payload.outputs ?? new SchemaFieldPayload[0];

            // PROTOCOL.md §9.
            if (rawInputs.Length > AltCtrlProtocol.MaxInputs)
            {
                error = "SCHEMA declares " + rawInputs.Length + " inputs; the limit is " +
                        AltCtrlProtocol.MaxInputs;
                return false;
            }
            if (rawOutputs.Length > AltCtrlProtocol.MaxOutputs)
            {
                error = "SCHEMA declares " + rawOutputs.Length + " outputs; the limit is " +
                        AltCtrlProtocol.MaxOutputs;
                return false;
            }

            SchemaField[] inputs;
            SchemaField[] outputs;
            if (!ParseFields(rawInputs, "input", out inputs, out error))
            {
                return false;
            }
            if (!ParseFields(rawOutputs, "output", out outputs, out error))
            {
                return false;
            }

            // Offsets start at 4: the payload opens with the uint32 schemaHash (§7.1). The two
            // directions are laid out independently, so outputs restart at 4 rather than
            // continuing after the inputs.
            int inputSize = 4;
            int streamRate = 0;
            for (int i = 0; i < inputs.Length; i++)
            {
                inputs[i].Offset = inputSize;
                inputSize += inputs[i].SizeBytes;
                if (inputs[i].RateHz > streamRate)
                {
                    streamRate = inputs[i].RateHz;
                }
            }

            int outputSize = 4;
            for (int i = 0; i < outputs.Length; i++)
            {
                outputs[i].Offset = outputSize;
                outputSize += outputs[i].SizeBytes;
            }

            if (AltCtrlProtocol.HeaderSize + inputSize > AltCtrlProtocol.MaxPacketSize)
            {
                error = "the INPUT packet for this schema would be " +
                        (AltCtrlProtocol.HeaderSize + inputSize) + " bytes, over the " +
                        AltCtrlProtocol.MaxPacketSize + " byte limit";
                return false;
            }
            if (AltCtrlProtocol.HeaderSize + outputSize > AltCtrlProtocol.MaxPacketSize)
            {
                error = "the OUTPUT packet for this schema would be " +
                        (AltCtrlProtocol.HeaderSize + outputSize) + " bytes, over the " +
                        AltCtrlProtocol.MaxPacketSize + " byte limit";
                return false;
            }

            uint declared;
            if (!SchemaHash.TryParseHashText(payload.schemaHash, out declared))
            {
                error = "SCHEMA hash \"" + (payload.schemaHash ?? "") +
                        "\" is not of the form 0xXXXXXXXX";
                return false;
            }

            string canonical = SchemaHash.CanonicalString(payload.role, inputs, outputs);
            uint computed = SchemaHash.Compute(canonical);
            if (computed != declared)
            {
                // Both hashes AND the local canonical string: this is the only information that
                // makes "the two ends disagree about the schema" diagnosable at all.
                error = "schema hash mismatch: device says " + SchemaHash.Format(declared) +
                        ", this package computes " + SchemaHash.Format(computed) +
                        " (canonical: " + canonical + ")";
                return false;
            }

            schema = new DeviceSchema(payload.deviceId ?? string.Empty, payload.role, computed,
                                      SchemaHash.Format(computed), inputs, outputs, inputSize,
                                      outputSize, streamRate);
            error = null;
            return true;
        }

        static bool ParseFields(SchemaFieldPayload[] raw, string what, out SchemaField[] fields,
                                out string error)
        {
            fields = new SchemaField[raw.Length];
            HashSet<string> seen = new HashSet<string>(System.StringComparer.Ordinal);

            for (int i = 0; i < raw.Length; i++)
            {
                SchemaFieldPayload entry = raw[i];
                if (entry == null)
                {
                    error = what + " #" + i + " is empty";
                    fields = null;
                    return false;
                }
                if (!IsValidFieldName(entry.name))
                {
                    error = what + " #" + i + " has an invalid name \"" + (entry.name ?? "") +
                            "\" (1-" + AltCtrlProtocol.MaxFieldNameLength + " chars, [A-Za-z0-9_])";
                    fields = null;
                    return false;
                }
                if (!seen.Add(entry.name))
                {
                    error = "duplicate " + what + " name \"" + entry.name + "\"";
                    fields = null;
                    return false;
                }

                AltCtrlValueType type;
                if (!AltCtrlValueTypeExtensions.TryParseWireName(entry.type, out type))
                {
                    error = what + " \"" + entry.name + "\" has unknown type \"" +
                            (entry.type ?? "") + "\"";
                    fields = null;
                    return false;
                }

                SchemaField field = new SchemaField();
                field.Name = entry.name;
                field.Type = type;
                // rate is metadata: clamped and recorded, never a reason to reject.
                field.RateHz = entry.rate < 0
                    ? 0
                    : (entry.rate > AltCtrlProtocol.InputMaxRateHz
                        ? AltCtrlProtocol.InputMaxRateHz
                        : entry.rate);
                field.Min = entry.min;
                field.Max = entry.max;
                field.Unit = entry.unit ?? string.Empty;
                field.SizeBytes = type.SizeBytes();
                fields[i] = field;
            }

            error = null;
            return true;
        }

        static bool IsValidFieldName(string name)
        {
            if (string.IsNullOrEmpty(name) || name.Length > AltCtrlProtocol.MaxFieldNameLength)
            {
                return false;
            }
            for (int i = 0; i < name.Length; i++)
            {
                char c = name[i];
                bool ok = (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') ||
                          (c >= '0' && c <= '9') || c == '_';
                if (!ok)
                {
                    return false;
                }
            }
            return true;
        }

        public override string ToString()
        {
            StringBuilder builder = new StringBuilder();
            builder.Append(Role).Append(' ').Append(Describe()).Append(' ').Append(HashText);
            return builder.ToString();
        }
    }
}

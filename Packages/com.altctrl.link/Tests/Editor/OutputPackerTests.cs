using AltCtrl.Link;
using NUnit.Framework;

namespace AltCtrl.Link.Tests
{
    /// <summary>
    /// PROTOCOL.md §7.1 / §7.2 for the downlink, plus the <c>Set*</c> → dirty → send contract of
    /// <see cref="AltCtrlBinding"/>. The expected bytes are written out by hand, for the same
    /// reason <c>InputUnpackerTests</c> does it: the point is to pin the wire layout, not to
    /// round-trip our own writer against itself.
    /// </summary>
    public class OutputPackerTests
    {
        static SchemaFieldPayload FieldPayload(string name, string type)
        {
            SchemaFieldPayload field = new SchemaFieldPayload();
            field.name = name;
            field.type = type;
            field.rate = 30;
            field.unit = string.Empty;
            return field;
        }

        /// <summary>One output of every type in §7.2, in code order, plus one input.</summary>
        static DeviceSchema AllTypesSchema()
        {
            SchemaPayload payload = new SchemaPayload();
            payload.deviceId = "AA:BB:CC:DD:EE:FF";
            payload.role = "alltypes";
            payload.inputs = new[] { FieldPayload("in_f32", "f32") };
            payload.outputs = new[]
            {
                FieldPayload("a_u8", "u8"),
                FieldPayload("b_i8", "i8"),
                FieldPayload("c_u16", "u16"),
                FieldPayload("d_i16", "i16"),
                FieldPayload("e_u32", "u32"),
                FieldPayload("f_i32", "i32"),
                FieldPayload("g_f32", "f32"),
                FieldPayload("h_bool", "bool")
            };
            payload.schemaHash = SchemaHash.Format(SchemaHash.Compute(
                "alltypes|in_f32:7|a_u8:1,b_i8:2,c_u16:3,d_i16:4,e_u32:5,f_i32:6,g_f32:7," +
                "h_bool:8"));

            DeviceSchema schema;
            string error;
            Assert.IsTrue(DeviceSchema.TryParse(payload, out schema, out error), error);
            return schema;
        }

        static uint ReadU32(byte[] buffer, int at)
        {
            return (uint)(buffer[at] | (buffer[at + 1] << 8) |
                          (buffer[at + 2] << 16) | (buffer[at + 3] << 24));
        }

        [Test]
        public void OutputOffsetsRestartAtFourAndIgnoreTheInputs()
        {
            DeviceSchema schema = AllTypesSchema();

            Assert.AreEqual(4, schema.Inputs[0].Offset);
            Assert.AreEqual(8, schema.InputPayloadSize);

            // The two directions are packed independently: the outputs do NOT continue after
            // the input's four bytes.
            Assert.AreEqual(4, schema.Outputs[0].Offset);
            Assert.AreEqual(5, schema.Outputs[1].Offset);
            Assert.AreEqual(6, schema.Outputs[2].Offset);
            Assert.AreEqual(8, schema.Outputs[3].Offset);
            Assert.AreEqual(10, schema.Outputs[4].Offset);
            Assert.AreEqual(14, schema.Outputs[5].Offset);
            Assert.AreEqual(18, schema.Outputs[6].Offset);
            Assert.AreEqual(22, schema.Outputs[7].Offset);
            Assert.AreEqual(23, schema.OutputPayloadSize, "4 + 1+1+2+2+4+4+4+1, no padding");
        }

        [Test]
        public void OutputsAreASeparateNamespaceFromInputs()
        {
            DeviceSchema schema = AllTypesSchema();
            Assert.AreEqual(-1, schema.IndexOfOutput("in_f32"));
            Assert.AreEqual(-1, schema.IndexOfInput("a_u8"));
            Assert.AreEqual(6, schema.IndexOfOutput("g_f32"));
        }

        [Test]
        public void EveryTypeEncodesLittleEndian()
        {
            DeviceSchema schema = AllTypesSchema();
            AltCtrlBinding binding = new AltCtrlBinding("AA", schema);

            Assert.IsTrue(binding.SetInt("a_u8", 254));
            Assert.IsTrue(binding.SetInt("b_i8", -128));
            Assert.IsTrue(binding.SetInt("c_u16", 0x1234));
            Assert.IsTrue(binding.SetInt("d_i16", -2));
            // Deliberately via SetInt: 0xDEADBEEF is past int.MaxValue, and it must survive the
            // trip exactly — float32 has 24 mantissa bits and would round it to 0xDEADBF00.
            Assert.IsTrue(binding.SetInt("e_u32", 0xDEADBEEFL));
            Assert.IsTrue(binding.SetInt("f_i32", -2));
            Assert.IsTrue(binding.SetFloat("g_f32", 1.5f));
            Assert.IsTrue(binding.SetBool("h_bool", true));

            AltCtrlFieldValue[] values = new AltCtrlFieldValue[schema.Outputs.Count];
            binding.CopyOutputsTo(values);

            byte[] data = new byte[AltCtrlProtocol.HeaderSize + schema.OutputPayloadSize];
            string error;
            Assert.IsTrue(OutputPacker.TryPack(values, schema, data, AltCtrlProtocol.HeaderSize,
                                               out error), error);

            int at = AltCtrlProtocol.HeaderSize;
            Assert.AreEqual(schema.Hash, ReadU32(data, at));
            Assert.AreEqual(0xFE, data[at + 4]);
            Assert.AreEqual(0x80, data[at + 5]);
            Assert.AreEqual(0x34, data[at + 6]);
            Assert.AreEqual(0x12, data[at + 7]);
            Assert.AreEqual(0xFE, data[at + 8]);
            Assert.AreEqual(0xFF, data[at + 9]);
            Assert.AreEqual(0xDEADBEEFu, ReadU32(data, at + 10));
            Assert.AreEqual(0xFFFFFFFEu, ReadU32(data, at + 14));
            Assert.AreEqual(0x3FC00000u, ReadU32(data, at + 18), "1.5f");
            Assert.AreEqual(1, data[at + 22], "bool goes out as the canonical 1");
        }

        [Test]
        public void PackedBytesRoundTripThroughTheUnpacker()
        {
            // The device unpacks OUTPUT with the same rules Unity unpacks INPUT with, so an
            // outputs-shaped schema fed through both must survive unchanged.
            SchemaPayload payload = new SchemaPayload();
            payload.deviceId = "AA:BB:CC:DD:EE:FF";
            payload.role = "mirror";
            // The SAME four fields in both directions, so one buffer can be packed by the output
            // path and read back by the input path.
            payload.inputs = new[]
            {
                FieldPayload("a_u8", "u8"), FieldPayload("b_i16", "i16"),
                FieldPayload("c_f32", "f32"), FieldPayload("d_bool", "bool")
            };
            payload.outputs = new[]
            {
                FieldPayload("a_u8", "u8"), FieldPayload("b_i16", "i16"),
                FieldPayload("c_f32", "f32"), FieldPayload("d_bool", "bool")
            };
            payload.schemaHash = SchemaHash.Format(SchemaHash.Compute(
                "mirror|a_u8:1,b_i16:4,c_f32:7,d_bool:8|a_u8:1,b_i16:4,c_f32:7,d_bool:8"));

            DeviceSchema mirrored;
            string error;
            Assert.IsTrue(DeviceSchema.TryParse(payload, out mirrored, out error), error);

            Assert.AreEqual(mirrored.InputPayloadSize, mirrored.OutputPayloadSize);

            AltCtrlFieldValue[] sent = new AltCtrlFieldValue[4];
            sent[0] = OutputPacker.Make(AltCtrlValueType.U8, 200);
            sent[1] = OutputPacker.Make(AltCtrlValueType.I16, -1234);
            sent[2] = OutputPacker.Make(AltCtrlValueType.F32, -0.25f);
            sent[3] = OutputPacker.Make(AltCtrlValueType.Bool, true);

            // Pack as outputs, unpack as inputs: identical layout by §7.1.
            byte[] data = new byte[AltCtrlProtocol.HeaderSize + mirrored.InputPayloadSize];
            Assert.IsTrue(OutputPacker.TryPack(sent, mirrored, data, AltCtrlProtocol.HeaderSize,
                                               out error), error);

            AltCtrlFieldValue[] got = new AltCtrlFieldValue[4];
            Assert.IsTrue(InputUnpacker.TryUnpack(data, AltCtrlProtocol.HeaderSize,
                                                  mirrored.InputPayloadSize, mirrored, got,
                                                  out error), error);

            Assert.AreEqual(200L, got[0].Integer);
            Assert.AreEqual(-1234L, got[1].Integer);
            Assert.AreEqual(-0.25f, got[2].Float, 1e-9f);
            Assert.IsTrue(got[3].Boolean);
        }

        [Test]
        public void ValuesSaturateInsteadOfWrapping()
        {
            Assert.AreEqual(255L, OutputPacker.Make(AltCtrlValueType.U8, 300f).Integer);
            Assert.AreEqual(0L, OutputPacker.Make(AltCtrlValueType.U8, -5f).Integer);
            Assert.AreEqual(127L, OutputPacker.Make(AltCtrlValueType.I8, 1000).Integer);
            Assert.AreEqual(-128L, OutputPacker.Make(AltCtrlValueType.I8, -1000).Integer);
            Assert.AreEqual(65535L, OutputPacker.Make(AltCtrlValueType.U16, float.MaxValue).Integer,
                            "float.MaxValue must not overflow the long cast on the way");
            Assert.AreEqual(0L, OutputPacker.Make(AltCtrlValueType.U8, float.NaN).Integer,
                            "NaN pins to 0 rather than being undefined");

            // f32 is not clamped: it is the one type that carries the caller's value verbatim.
            Assert.AreEqual(1e30f, OutputPacker.Make(AltCtrlValueType.F32, 1e30f).Float, 0f);
        }

        [Test]
        public void TheWholeU32RangeIsReachableThroughTheIntegerSetter()
        {
            // The integer path takes a long precisely so that this is expressible. Via SetFloat
            // the same value would round to 0xDEADBF00, and via an int it could not be written
            // at all — a negative int saturates to 0, not to the bit pattern.
            Assert.AreEqual(0xDEADBEEFL,
                            OutputPacker.Make(AltCtrlValueType.U32, 0xDEADBEEFL).Integer);
            Assert.AreEqual(4294967295L,
                            OutputPacker.Make(AltCtrlValueType.U32, 4294967296L).Integer,
                            "one past the top still saturates");
            Assert.AreEqual(0L, OutputPacker.Make(AltCtrlValueType.U32, -1L).Integer,
                            "a u32 has no negatives to wrap into");
        }

        [Test]
        public void FloatsRoundToNearestForIntegerFields()
        {
            Assert.AreEqual(128L, OutputPacker.Make(AltCtrlValueType.U8, 127.5f).Integer);
            Assert.AreEqual(127L, OutputPacker.Make(AltCtrlValueType.U8, 127.4f).Integer);
            Assert.AreEqual(-3L, OutputPacker.Make(AltCtrlValueType.I8, -2.6f).Integer);
        }

        // ---- the Set* / dirty / send contract ----------------------------

        [Test]
        public void ANewBindingIsDirtySoTheFirstPacketCarriesTheFullState()
        {
            DeviceSchema schema = AllTypesSchema();
            Assert.IsTrue(new AltCtrlBinding("AA", schema).OutputsDirty,
                          "the device still holds whatever the PREVIOUS owner last sent");
        }

        [Test]
        public void ABindingWithNoOutputsIsNeverDirty()
        {
            SchemaPayload payload = new SchemaPayload();
            payload.deviceId = "AA";
            payload.role = "in_only";
            payload.inputs = new[] { FieldPayload("x", "u8") };
            payload.outputs = new SchemaFieldPayload[0];
            payload.schemaHash = SchemaHash.Format(SchemaHash.Compute("in_only|x:1|"));

            DeviceSchema schema;
            string error;
            Assert.IsTrue(DeviceSchema.TryParse(payload, out schema, out error), error);

            AltCtrlBinding binding = new AltCtrlBinding("AA", schema);
            Assert.AreEqual(0, binding.OutputCount);
            Assert.IsFalse(binding.OutputsDirty, "nothing to send, so nothing is ever scheduled");
        }

        [Test]
        public void OnlyARealChangeMarksTheBindingDirty()
        {
            DeviceSchema schema = AllTypesSchema();
            AltCtrlBinding binding = new AltCtrlBinding("AA", schema);
            binding.MarkOutputsSent();
            Assert.IsFalse(binding.OutputsDirty);

            binding.SetInt("a_u8", 0);
            Assert.IsFalse(binding.OutputsDirty, "0 was already the value");

            binding.SetInt("a_u8", 7);
            Assert.IsTrue(binding.OutputsDirty);

            binding.MarkOutputsSent();
            binding.SetInt("a_u8", 7);
            Assert.IsFalse(binding.OutputsDirty, "writing the same value again is not a change");
        }

        [Test]
        public void ChangeDetectionHappensAfterConversion()
        {
            DeviceSchema schema = AllTypesSchema();
            AltCtrlBinding binding = new AltCtrlBinding("AA", schema);
            binding.SetFloat("a_u8", 10f);
            binding.MarkOutputsSent();

            binding.SetFloat("a_u8", 10.2f);
            Assert.IsFalse(binding.OutputsDirty,
                           "10.2 and 10 are the same u8, so they are the same packet");

            binding.SetFloat("a_u8", 10.6f);
            Assert.IsTrue(binding.OutputsDirty, "…but 10.6 rounds to 11");
        }

        [Test]
        public void SettingAnUnknownOrMistypedFieldIsANoOp()
        {
            DeviceSchema schema = AllTypesSchema();
            AltCtrlBinding binding = new AltCtrlBinding("AA", schema);
            binding.MarkOutputsSent();

            Assert.IsFalse(binding.SetFloat("nope", 1f));
            Assert.IsFalse(binding.SetInt(999, 1));
            Assert.IsFalse(binding.SetBool("in_f32", true), "an INPUT is not writable");
            Assert.IsFalse(binding.OutputsDirty, "a rejected write must not schedule a packet");
        }

        [Test]
        public void ReadbackReportsTheConvertedValue()
        {
            DeviceSchema schema = AllTypesSchema();
            AltCtrlBinding binding = new AltCtrlBinding("AA", schema);
            binding.SetFloat("a_u8", 300f);

            AltCtrlFieldValue value;
            Assert.IsTrue(binding.TryGetOutput(binding.IndexOfOutput("a_u8"), out value));
            Assert.AreEqual(255L, value.Integer, "what will actually go on the wire");
            Assert.AreEqual(AltCtrlValueType.U8, value.Type);
        }

        [Test]
        public void CopyOutputsToLeavesTheRestOfASharedScratchArrayAlone()
        {
            DeviceSchema schema = AllTypesSchema();
            AltCtrlBinding first = new AltCtrlBinding("A", schema);
            AltCtrlBinding second = new AltCtrlBinding("B", schema);
            first.SetInt("a_u8", 11);
            second.SetInt("a_u8", 22);

            // One oversized array shared by both — exactly how SessionService drives this.
            AltCtrlFieldValue[] scratch = new AltCtrlFieldValue[32];
            scratch[schema.Outputs.Count].Integer = 12345;

            first.CopyOutputsTo(scratch);
            Assert.AreEqual(11L, scratch[0].Integer);
            second.CopyOutputsTo(scratch);
            Assert.AreEqual(22L, scratch[0].Integer);

            Assert.AreEqual(12345L, scratch[schema.Outputs.Count].Integer,
                            "only the first Outputs.Count elements may be written");
        }

        [Test]
        public void UndersizedSourceIsRejectedRatherThanOverrun()
        {
            DeviceSchema schema = AllTypesSchema();
            byte[] data = new byte[AltCtrlProtocol.HeaderSize + schema.OutputPayloadSize];

            string error;
            Assert.IsFalse(OutputPacker.TryPack(new AltCtrlFieldValue[schema.Outputs.Count - 1],
                                                schema, data, AltCtrlProtocol.HeaderSize,
                                                out error));
            Assert.IsNotNull(error);
        }

        [Test]
        public void UndersizedBufferIsRejectedRatherThanOverrun()
        {
            DeviceSchema schema = AllTypesSchema();
            AltCtrlFieldValue[] values = new AltCtrlFieldValue[schema.Outputs.Count];

            string error;
            Assert.IsFalse(OutputPacker.TryPack(
                values, schema,
                new byte[AltCtrlProtocol.HeaderSize + schema.OutputPayloadSize - 1],
                AltCtrlProtocol.HeaderSize, out error));
            Assert.IsFalse(OutputPacker.TryPack(values, schema, new byte[64], -1, out error));
        }
    }
}

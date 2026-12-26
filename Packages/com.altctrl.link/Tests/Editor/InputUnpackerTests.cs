using AltCtrl.Link;
using NUnit.Framework;

namespace AltCtrl.Link.Tests
{
    /// <summary>
    /// PROTOCOL.md §7.1 / §7.2 (packing, offsets, endianness) and §4.1 (the data-domain
    /// monotonic rule). The packets here are built byte by byte on purpose: the point is to pin
    /// the wire layout, not to round-trip our own writer.
    /// </summary>
    public class InputUnpackerTests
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

        /// <summary>One field of every type in §7.2, in code order.</summary>
        static DeviceSchema AllTypesSchema()
        {
            SchemaPayload payload = new SchemaPayload();
            payload.deviceId = "AA:BB:CC:DD:EE:FF";
            payload.role = "alltypes";
            payload.inputs = new[]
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
            payload.outputs = new SchemaFieldPayload[0];
            payload.schemaHash = SchemaHash.Format(SchemaHash.Compute(
                "alltypes|a_u8:1,b_i8:2,c_u16:3,d_i16:4,e_u32:5,f_i32:6,g_f32:7,h_bool:8|"));

            DeviceSchema schema;
            string error;
            Assert.IsTrue(DeviceSchema.TryParse(payload, out schema, out error), error);
            return schema;
        }

        static void WriteU32(byte[] buffer, int at, uint value)
        {
            buffer[at] = (byte)(value & 0xFF);
            buffer[at + 1] = (byte)((value >> 8) & 0xFF);
            buffer[at + 2] = (byte)((value >> 16) & 0xFF);
            buffer[at + 3] = (byte)((value >> 24) & 0xFF);
        }

        static byte[] AllTypesPacket(DeviceSchema schema)
        {
            byte[] data = new byte[AltCtrlProtocol.HeaderSize + schema.InputPayloadSize];
            AltCtrlHeader.Write(data, AltCtrlMsgType.Input, 7u, 0x1234, AltCtrlFlags.None);

            int at = AltCtrlProtocol.HeaderSize;
            WriteU32(data, at, schema.Hash); at += 4;
            data[at++] = 0xFE;                                    // u8   254
            data[at++] = 0x80;                                    // i8   -128
            data[at++] = 0x34; data[at++] = 0x12;                 // u16  0x1234 LE
            data[at++] = 0xFE; data[at++] = 0xFF;                 // i16  -2
            data[at++] = 0xEF; data[at++] = 0xBE;
            data[at++] = 0xAD; data[at++] = 0xDE;                 // u32  0xDEADBEEF
            data[at++] = 0xFE; data[at++] = 0xFF;
            data[at++] = 0xFF; data[at++] = 0xFF;                 // i32  -2
            data[at++] = 0x00; data[at++] = 0x00;
            data[at++] = 0xC0; data[at++] = 0x3F;                 // f32  1.5 = 0x3FC00000
            data[at] = 0x02;                                      // bool any non-zero is true
            return data;
        }

        [Test]
        public void Offsets_ArePackedTightlyAfterTheLeadingHash()
        {
            DeviceSchema schema = AllTypesSchema();

            Assert.AreEqual(4, schema.Inputs[0].Offset);
            Assert.AreEqual(5, schema.Inputs[1].Offset);
            Assert.AreEqual(6, schema.Inputs[2].Offset);
            Assert.AreEqual(8, schema.Inputs[3].Offset);
            Assert.AreEqual(10, schema.Inputs[4].Offset);
            Assert.AreEqual(14, schema.Inputs[5].Offset);
            Assert.AreEqual(18, schema.Inputs[6].Offset);
            Assert.AreEqual(22, schema.Inputs[7].Offset);
            Assert.AreEqual(23, schema.InputPayloadSize, "4 + 1+1+2+2+4+4+4+1, no padding");
        }

        [Test]
        public void EveryTypeDecodesLittleEndian()
        {
            DeviceSchema schema = AllTypesSchema();
            byte[] data = AllTypesPacket(schema);
            AltCtrlFieldValue[] into = new AltCtrlFieldValue[schema.Inputs.Count];

            string error;
            Assert.IsTrue(InputUnpacker.TryUnpack(data, AltCtrlProtocol.HeaderSize,
                                                  schema.InputPayloadSize, schema, into,
                                                  out error), error);

            Assert.AreEqual(254L, into[0].Integer);
            Assert.AreEqual(-128L, into[1].Integer);
            Assert.AreEqual(4660L, into[2].Integer);
            Assert.AreEqual(-2L, into[3].Integer);
            Assert.AreEqual(3735928559L, into[4].Integer);
            Assert.AreEqual(-2L, into[5].Integer);
            Assert.AreEqual(1.5f, into[6].Float, 1e-6f);
            Assert.IsTrue(into[7].Boolean);
            Assert.AreEqual(1L, into[7].Integer, "bool normalises to 0/1");
        }

        [Test]
        public void ExtraElementsOfASharedScratchArrayAreLeftAlone()
        {
            DeviceSchema schema = AllTypesSchema();
            byte[] data = AllTypesPacket(schema);

            AltCtrlFieldValue[] into = new AltCtrlFieldValue[schema.Inputs.Count + 4];
            into[schema.Inputs.Count].Integer = 12345;

            string error;
            Assert.IsTrue(InputUnpacker.TryUnpack(data, AltCtrlProtocol.HeaderSize,
                                                  schema.InputPayloadSize, schema, into,
                                                  out error), error);
            Assert.AreEqual(12345L, into[schema.Inputs.Count].Integer,
                            "the shared-scratch contract: only the first Inputs.Count elements " +
                            "may be written");
        }

        [Test]
        public void WrongLengthIsRejected()
        {
            DeviceSchema schema = AllTypesSchema();
            byte[] data = AllTypesPacket(schema);
            AltCtrlFieldValue[] into = new AltCtrlFieldValue[schema.Inputs.Count];

            string error;
            Assert.IsFalse(InputUnpacker.TryUnpack(data, AltCtrlProtocol.HeaderSize,
                                                   schema.InputPayloadSize - 1, schema, into,
                                                   out error));
            Assert.IsNotNull(error);
        }

        [Test]
        public void WrongLeadingHashIsRejected()
        {
            DeviceSchema schema = AllTypesSchema();
            byte[] data = AllTypesPacket(schema);
            WriteU32(data, AltCtrlProtocol.HeaderSize, schema.Hash ^ 1u);
            AltCtrlFieldValue[] into = new AltCtrlFieldValue[schema.Inputs.Count];

            string error;
            Assert.IsFalse(InputUnpacker.TryUnpack(data, AltCtrlProtocol.HeaderSize,
                                                   schema.InputPayloadSize, schema, into,
                                                   out error));
            StringAssert.Contains("schemaHash", error);
        }

        [Test]
        public void UndersizedTargetIsRejectedRatherThanOverrun()
        {
            DeviceSchema schema = AllTypesSchema();
            byte[] data = AllTypesPacket(schema);
            AltCtrlFieldValue[] into = new AltCtrlFieldValue[schema.Inputs.Count - 1];

            string error;
            Assert.IsFalse(InputUnpacker.TryUnpack(data, AltCtrlProtocol.HeaderSize,
                                                   schema.InputPayloadSize, schema, into,
                                                   out error));
        }

        // ---- PROTOCOL.md §4.1, data domain -------------------------------

        static AltCtrlBinding NewBinding()
        {
            return new AltCtrlBinding("AA:BB:CC:DD:EE:FF", AllTypesSchema());
        }

        [Test]
        public void FirstPacketIsAlwaysAccepted()
        {
            Assert.IsTrue(NewBinding().AcceptSeq(1u));
            Assert.IsTrue(NewBinding().AcceptSeq(0u));
            Assert.IsTrue(NewBinding().AcceptSeq(0x90000000u),
                          "a first packet above 2^31 must still be accepted — the device's data " +
                          "counter belongs to the endpoint and is never reset per session");
        }

        [Test]
        public void StaleAndDuplicateSeqsAreDroppedAndCounted()
        {
            AltCtrlBinding binding = NewBinding();
            Assert.IsTrue(binding.AcceptSeq(10u));
            Assert.IsFalse(binding.AcceptSeq(10u), "the same seq again");
            Assert.IsFalse(binding.AcceptSeq(9u), "an older seq");
            Assert.AreEqual(2L, binding.PacketsDropped);
            Assert.IsTrue(binding.AcceptSeq(11u), "the stream continues");
        }

        [Test]
        public void WraparoundIsHandledBySignedDifference()
        {
            AltCtrlBinding binding = NewBinding();
            Assert.IsTrue(binding.AcceptSeq(0xFFFFFFFEu));
            Assert.IsTrue(binding.AcceptSeq(0xFFFFFFFFu));
            Assert.IsTrue(binding.AcceptSeq(1u), "0xFFFFFFFF -> 1 is forward, not backward");
            Assert.IsFalse(binding.AcceptSeq(0xFFFFFFFFu), "and the pre-wrap value is now stale");
        }

        [Test]
        public void AJumpOfExactlyHalfTheSpaceReadsAsStale()
        {
            AltCtrlBinding binding = NewBinding();
            Assert.IsTrue(binding.AcceptSeq(10u));
            Assert.IsFalse(binding.AcceptSeq(10u + 0x80000000u));
            Assert.IsTrue(binding.AcceptSeq(10u + 0x7FFFFFFFu));
        }

        [Test]
        public void ApplyCopiesInsteadOfKeepingTheCallersArray()
        {
            DeviceSchema schema = AllTypesSchema();
            AltCtrlBinding first = new AltCtrlBinding("A", schema);
            AltCtrlBinding second = new AltCtrlBinding("B", schema);

            // One oversized array shared by both — exactly how SessionService drives this.
            AltCtrlFieldValue[] scratch = new AltCtrlFieldValue[32];
            for (int i = 0; i < scratch.Length; i++) { scratch[i].Float = 1f; }
            first.Apply(scratch, 1.0);

            for (int i = 0; i < scratch.Length; i++) { scratch[i].Float = 2f; }
            second.Apply(scratch, 1.0);

            Assert.AreEqual(1f, first.GetFloat(0), 1e-6f,
                            "storing the reference would make two devices overwrite each other");
            Assert.AreEqual(2f, second.GetFloat(0), 1e-6f);
        }

        [Test]
        public void ReadingAMissingFieldReturnsTheFallback()
        {
            AltCtrlBinding binding = NewBinding();
            Assert.AreEqual(-1, binding.IndexOf("nope"));
            Assert.AreEqual(0f, binding.GetFloat("nope"), 1e-6f);
            Assert.AreEqual(7, binding.GetInt("nope", 7));
            Assert.IsTrue(binding.GetBool(999, true));
        }
    }
}

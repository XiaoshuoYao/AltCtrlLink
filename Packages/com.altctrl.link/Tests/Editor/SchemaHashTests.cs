using System.Collections.Generic;
using AltCtrl.Link;
using NUnit.Framework;

namespace AltCtrl.Link.Tests
{
    /// <summary>
    /// PROTOCOL.md §7.3. The firmware pins the same two vectors with a <c>static_assert</c>; this
    /// is the Unity half of that agreement.
    /// </summary>
    public class SchemaHashTests
    {
        static SchemaField Field(string name, AltCtrlValueType type)
        {
            SchemaField field = new SchemaField();
            field.Name = name;
            field.Type = type;
            field.Unit = string.Empty;
            field.SizeBytes = type.SizeBytes();
            return field;
        }

        static List<SchemaField> WheelInputs()
        {
            return new List<SchemaField>
            {
                Field("angle", AltCtrlValueType.F32),
                Field("button", AltCtrlValueType.Bool)
            };
        }

        static List<SchemaField> WheelOutputs()
        {
            return new List<SchemaField> { Field("led", AltCtrlValueType.U8) };
        }

        [Test]
        public void Vector1_MatchesTheSpecification()
        {
            Assert.AreEqual(0x0AE8757Cu,
                            SchemaHash.Compute("steering_wheel|angle:7,button:8|led:1"));
        }

        [Test]
        public void Vector2_RoleOnly_MatchesTheSpecification()
        {
            Assert.AreEqual(0xC06C63E8u, SchemaHash.Compute("test_device||"));
        }

        [Test]
        public void CanonicalString_IsAssembledFromFieldLists()
        {
            Assert.AreEqual("steering_wheel|angle:7,button:8|led:1",
                            SchemaHash.CanonicalString("steering_wheel", WheelInputs(),
                                                       WheelOutputs()));
            Assert.AreEqual(0x0AE8757Cu,
                            SchemaHash.Compute("steering_wheel", WheelInputs(), WheelOutputs()));
        }

        [Test]
        public void EmptyLists_StillCarryBothSeparators()
        {
            Assert.AreEqual("test_device||",
                            SchemaHash.CanonicalString("test_device", new List<SchemaField>(),
                                                       new List<SchemaField>()));
            Assert.AreEqual(0xC06C63E8u,
                            SchemaHash.Compute("test_device", new List<SchemaField>(),
                                               new List<SchemaField>()));
        }

        [Test]
        public void DisplayMetadata_DoesNotParticipate()
        {
            List<SchemaField> inputs = WheelInputs();
            uint before = SchemaHash.Compute("steering_wheel", inputs, WheelOutputs());

            inputs[0].RateHz = 5;
            inputs[0].Min = -99f;
            inputs[0].Max = 99f;
            inputs[0].Unit = "deg";

            Assert.AreEqual(before, SchemaHash.Compute("steering_wheel", inputs, WheelOutputs()),
                            "rate/min/max/unit must be excluded — otherwise nudging a display " +
                            "range would tear down a live session");
        }

        [Test]
        public void DeclarationOrder_DoesParticipate()
        {
            List<SchemaField> inputs = WheelInputs();
            List<SchemaField> swapped = new List<SchemaField> { inputs[1], inputs[0] };

            Assert.AreNotEqual(SchemaHash.Compute("steering_wheel", inputs, WheelOutputs()),
                               SchemaHash.Compute("steering_wheel", swapped, WheelOutputs()));
        }

        [Test]
        public void Format_IsEightUppercaseHexDigits()
        {
            Assert.AreEqual("0x0AE8757C", SchemaHash.Format(0x0AE8757Cu));
            Assert.AreEqual("0x00000000", SchemaHash.Format(0u));
            Assert.AreEqual("0xFFFFFFFF", SchemaHash.Format(0xFFFFFFFFu));
        }

        [Test]
        public void TryParseHashText_AcceptsTheWireFormOnly()
        {
            uint hash;
            Assert.IsTrue(SchemaHash.TryParseHashText("0x0AE8757C", out hash));
            Assert.AreEqual(0x0AE8757Cu, hash);

            Assert.IsTrue(SchemaHash.TryParseHashText("0Xdeadbeef", out hash));
            Assert.AreEqual(0xDEADBEEFu, hash);

            Assert.IsFalse(SchemaHash.TryParseHashText("0AE8757C", out hash), "prefix required");
            Assert.IsFalse(SchemaHash.TryParseHashText("0xAE8757C", out hash), "8 digits required");
            Assert.IsFalse(SchemaHash.TryParseHashText("0xZZZZZZZZ", out hash), "hex only");
            Assert.IsFalse(SchemaHash.TryParseHashText(null, out hash));
            Assert.IsFalse(SchemaHash.TryParseHashText("", out hash));
        }

        [Test]
        public void SensorStreamExample_HashesToItsDocumentedValue()
        {
            // examples/SensorStream declares: role test_device, inputs wave(f32) btn(bool)
            // touch(u16), output led(u8).
            Assert.AreEqual("test_device|wave:7,btn:8,touch:3|led:1",
                            SchemaHash.CanonicalString("test_device", new List<SchemaField>
                            {
                                Field("wave", AltCtrlValueType.F32),
                                Field("btn", AltCtrlValueType.Bool),
                                Field("touch", AltCtrlValueType.U16)
                            }, new List<SchemaField> { Field("led", AltCtrlValueType.U8) }));
        }
    }
}

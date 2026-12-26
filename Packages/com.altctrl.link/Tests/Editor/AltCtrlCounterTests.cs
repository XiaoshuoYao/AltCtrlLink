using AltCtrl.Link;
using NUnit.Framework;

namespace AltCtrl.Link.Tests
{
    /// <summary>
    /// The firmware's <c>add()</c> counters wrap modulo their wire width; these pin the reading
    /// side: wrap-safe deltas, a baseline on the first packet of every binding, and nothing
    /// counted before the first packet arrives.
    /// </summary>
    public class AltCtrlCounterTests
    {
        static AltCtrlBinding CounterBinding()
        {
            SchemaFieldPayload field = new SchemaFieldPayload();
            field.name = "presses";
            field.type = "u8";
            field.rate = 30;
            field.unit = string.Empty;

            SchemaPayload payload = new SchemaPayload();
            payload.deviceId = "AA:BB:CC:DD:EE:FF";
            payload.role = "counter";
            payload.inputs = new[] { field };
            payload.outputs = new SchemaFieldPayload[0];
            payload.schemaHash = SchemaHash.Format(SchemaHash.Compute("counter|presses:1|"));

            DeviceSchema schema;
            string error;
            Assert.IsTrue(DeviceSchema.TryParse(payload, out schema, out error), error);
            return new AltCtrlBinding("AA:BB:CC:DD:EE:FF", schema);
        }

        static void Feed(AltCtrlBinding binding, long value)
        {
            AltCtrlFieldValue[] values =
            {
                new AltCtrlFieldValue { Type = AltCtrlValueType.U8, Integer = value, Float = value }
            };
            binding.Apply(values, 1.0);
        }

        [Test]
        public void WrapDeltaHandlesEveryIntegerWidth()
        {
            Assert.AreEqual(10L, AltCtrlCounter.WrapDelta(AltCtrlValueType.U8, 250, 4));
            Assert.AreEqual(-10L, AltCtrlCounter.WrapDelta(AltCtrlValueType.U8, 4, 250));
            Assert.AreEqual(3L, AltCtrlCounter.WrapDelta(AltCtrlValueType.I8, 126, -127));
            Assert.AreEqual(2L, AltCtrlCounter.WrapDelta(AltCtrlValueType.U16, 65535, 1));
            Assert.AreEqual(-2L, AltCtrlCounter.WrapDelta(AltCtrlValueType.I16, 0, -2));
            Assert.AreEqual(5L, AltCtrlCounter.WrapDelta(AltCtrlValueType.U32, 4294967294L, 3));
            Assert.AreEqual(1L, AltCtrlCounter.WrapDelta(AltCtrlValueType.I32, int.MaxValue, int.MinValue));
            Assert.AreEqual(0L, AltCtrlCounter.WrapDelta(AltCtrlValueType.F32, 1, 7));
            Assert.AreEqual(0L, AltCtrlCounter.WrapDelta(AltCtrlValueType.Bool, 0, 1));
        }

        [Test]
        public void FirstPacketIsABaselineAndLaterReadsAreDeltas()
        {
            AltCtrlBinding binding = CounterBinding();
            AltCtrlCounter counter = new AltCtrlCounter();

            Assert.AreEqual(0L, counter.Consume(binding, "presses"), "no data yet");

            Feed(binding, 57);                      // carried over from before the claim
            Assert.AreEqual(0L, counter.Consume(binding, "presses"));

            Feed(binding, 60);
            Assert.AreEqual(3L, counter.Consume(binding, "presses"));
            Assert.AreEqual(0L, counter.Consume(binding, "presses"), "consumed once only");

            Feed(binding, 250);
            counter.Consume(binding, "presses");
            Feed(binding, 2);                       // wrapped, packets in between were missed
            Assert.AreEqual(8L, counter.Consume(binding, "presses"));
        }

        [Test]
        public void NewBindingStartsANewBaseline()
        {
            AltCtrlCounter counter = new AltCtrlCounter();

            AltCtrlBinding first = CounterBinding();
            Feed(first, 10);
            counter.Consume(first, "presses");
            Feed(first, 12);
            Assert.AreEqual(2L, counter.Consume(first, "presses"));

            AltCtrlBinding second = CounterBinding();
            Feed(second, 100);
            Assert.AreEqual(0L, counter.Consume(second, "presses"));
            Feed(second, 101);
            Assert.AreEqual(1L, counter.Consume(second, "presses"));
        }

        [Test]
        public void MissingFieldOrBindingReadsZero()
        {
            AltCtrlCounter counter = new AltCtrlCounter();
            Assert.AreEqual(0L, counter.Consume(null, "presses"));

            AltCtrlBinding binding = CounterBinding();
            Feed(binding, 5);
            Assert.AreEqual(0L, counter.Consume(binding, "nope"));
        }
    }
}

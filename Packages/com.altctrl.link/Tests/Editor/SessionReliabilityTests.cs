using System;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using AltCtrl.Link;
using NUnit.Framework;

namespace AltCtrl.Link.Tests
{
    public class SessionReliabilityTests
    {
        static SchemaFieldPayload Field(string name, string type, int rate)
        {
            return new SchemaFieldPayload
            {
                name = name,
                type = type,
                rate = rate,
                unit = string.Empty
            };
        }

        static DeviceSchema Schema(int rate = 10, bool outputOnly = false)
        {
            SchemaFieldPayload[] inputs = outputOnly
                ? new SchemaFieldPayload[0]
                : new[] { Field("axis", "f32", rate) };
            SchemaFieldPayload[] outputs = outputOnly
                ? new[] { Field("lamp", "bool", 0) }
                : new SchemaFieldPayload[0];

            SchemaPayload payload = new SchemaPayload
            {
                deviceId = "AA:BB:CC:DD:EE:FF",
                role = "test",
                inputs = inputs,
                outputs = outputs
            };
            payload.schemaHash = SchemaHash.Format(SchemaHash.Compute(
                outputOnly ? "test||lamp:8" : "test|axis:7|"));

            DeviceSchema schema;
            string error;
            Assert.IsTrue(DeviceSchema.TryParse(payload, out schema, out error), error);
            return schema;
        }

        static ReceivedPacket Announce(string deviceId)
        {
            byte[] body = Encoding.UTF8.GetBytes("{\"deviceId\":\"" + deviceId + "\"}");
            byte[] data = new byte[AltCtrlProtocol.HeaderSize + body.Length];
            AltCtrlHeader.Write(data, AltCtrlMsgType.Announce, 1, 0, AltCtrlFlags.Json);
            Buffer.BlockCopy(body, 0, data, AltCtrlProtocol.HeaderSize, body.Length);
            return new ReceivedPacket
            {
                Data = data,
                Length = data.Length,
                From = new IPEndPoint(IPAddress.Loopback, AltCtrlProtocol.DevicePort),
                ArrivalSec = 1.0
            };
        }

        [Test]
        public void Freshness_FirstInputStaleAndResume_AreDistinctTransitions()
        {
            AltCtrlBinding binding = new AltCtrlBinding("device", Schema());
            int transitions = 0;
            binding.FreshnessChanged += delegate { transitions++; };

            Assert.AreEqual(AltCtrlInputFreshness.AwaitingFirstInput, binding.Freshness);
            binding.UpdateFreshness(100.0);
            Assert.AreEqual(AltCtrlInputFreshness.AwaitingFirstInput, binding.Freshness);

            AltCtrlFieldValue[] values = { new AltCtrlFieldValue { Type = AltCtrlValueType.F32,
                                                                   Float = 0.75f } };
            binding.Apply(values, 1.0);
            Assert.AreEqual(AltCtrlInputFreshness.Fresh, binding.Freshness);

            binding.UpdateFreshness(1.41);
            Assert.AreEqual(AltCtrlInputFreshness.Stale, binding.Freshness);
            binding.UpdateFreshness(10.0);
            Assert.AreEqual(2, transitions, "stale is reported only once");

            binding.Apply(values, 10.1);
            Assert.AreEqual(AltCtrlInputFreshness.Fresh, binding.Freshness);
            Assert.AreEqual(3, transitions);
        }

        [Test]
        public void Freshness_UsesDeclaredCadence_AndExemptsOutputOnlySchemas()
        {
            AltCtrlBinding slow = new AltCtrlBinding("slow", Schema(1));
            slow.Apply(new[] { new AltCtrlFieldValue { Type = AltCtrlValueType.F32 } }, 2.0);
            slow.UpdateFreshness(5.9);
            Assert.IsTrue(slow.IsFresh, "four 1 Hz periods are allowed");
            slow.UpdateFreshness(6.1);
            Assert.AreEqual(AltCtrlInputFreshness.Stale, slow.Freshness);

            AltCtrlBinding outputOnly = new AltCtrlBinding("output", Schema(outputOnly: true));
            outputOnly.UpdateFreshness(1000.0);
            Assert.AreEqual(AltCtrlInputFreshness.NotApplicable, outputOnly.Freshness);
        }

        [Test]
        public void UptimeOrdering_AllowsWrap_ButDetectsReboot()
        {
            Assert.IsFalse(UptimeCounter.IsRestart(0xFFFFFFF0L, 0x10L));
            Assert.IsFalse(UptimeCounter.IsRestart(100L, 101L));
            Assert.IsTrue(UptimeCounter.IsRestart(100000L, 10L));
            Assert.IsTrue(UptimeCounter.IsRestart(0L, 0x80000000L),
                          "the exactly-half-range boundary is treated as backward");
        }

        [Test]
        public void Discovery_DeviceListHasFixedCap()
        {
            DeviceRegistry registry = new DeviceRegistry();
            for (int i = 0; i <= 128; i++)
            {
                registry.Ingest(Announce("02:00:00:00:00:" + i.ToString("X2")));
            }

            Assert.AreEqual(128, registry.Devices.Count);
            DiscoveredDevice ignored;
            Assert.IsFalse(registry.TryGet("02:00:00:00:00:80", out ignored));
        }

        [Test]
        public void UptimeObservation_IgnoresOneReorderedAnnounce_AndConfirmsReboot()
        {
            bool pending = false;
            long candidate = 0;

            Assert.AreEqual(UptimeObservation.PendingRestart,
                UptimeCounter.Observe(1000, 900, ref pending, ref candidate));
            Assert.AreEqual(UptimeObservation.Forward,
                UptimeCounter.Observe(1000, 1100, ref pending, ref candidate));
            Assert.IsFalse(pending);

            Assert.AreEqual(UptimeObservation.PendingRestart,
                UptimeCounter.Observe(100000, 10, ref pending, ref candidate));
            Assert.AreEqual(UptimeObservation.Restart,
                UptimeCounter.Observe(100000, 1010, ref pending, ref candidate));
            Assert.IsFalse(pending);
        }

        [Test]
        public void DedupKey_IncludesSessionIdentity()
        {
            ControlDedupTable table = new ControlDedupTable();
            IPEndPoint endpoint = new IPEndPoint(IPAddress.Loopback, 47600);
            table.Record(endpoint, AltCtrlMsgType.Schema, 7, 10, 1.0, "ack", 10);

            string ack;
            ushort ackSession;
            Assert.IsTrue(table.TryGetAck(endpoint, AltCtrlMsgType.Schema, 7, 10, 1.1,
                                          out ack, out ackSession));
            Assert.IsFalse(table.TryGetAck(endpoint, AltCtrlMsgType.Schema, 7, 11, 1.1,
                                           out ack, out ackSession));
        }

        [Test]
        public void Routing_RejectsLostRecordAtReusedIp()
        {
            IPEndPoint endpoint = new IPEndPoint(IPAddress.Parse("192.0.2.10"), 47600);
            DeviceSession stale = new DeviceSession
            {
                Endpoint = endpoint,
                State = AltCtrlSessionState.Lost,
                SessionId = 12
            };
            DeviceSession live = new DeviceSession
            {
                Endpoint = endpoint,
                State = AltCtrlSessionState.Claimed,
                SessionId = 34
            };

            Assert.IsFalse(SessionService.SessionMatchesPacket(stale, endpoint, 34));
            Assert.IsTrue(SessionService.SessionMatchesPacket(live, endpoint, 34));
        }

        [Test]
        public void BacklogDefersLivenessTimeoutOnlyUntilQueueCatchesUp()
        {
            Assert.IsFalse(SessionService.ShouldSessionTimeout(0.0, 10.0, true));
            Assert.IsTrue(SessionService.ShouldSessionTimeout(0.0, 10.0, false));
            Assert.IsTrue(SessionService.ShouldDeferForBacklog(true, 9.0, 10.0));
            Assert.IsFalse(SessionService.ShouldDeferForBacklog(true, 5.0, 10.0),
                           "continuous traffic from another device cannot defer forever");
        }

        [Test]
        public void FailedOutputSend_DoesNotClearDirtyOrAdvanceTimestamp()
        {
            AltCtrlBinding binding = new AltCtrlBinding("output", Schema(outputOnly: true));
            DeviceSession session = new DeviceSession { LastOutputSentSec = 3.0 };

            SessionService.RecordOutputSendResult(session, binding, 5.0, false);
            Assert.IsTrue(binding.OutputsDirty);
            Assert.AreEqual(3.0, session.LastOutputSentSec);
            Assert.AreEqual(0, binding.OutputPacketsSent);

            SessionService.RecordOutputSendResult(session, binding, 5.0, true);
            Assert.IsFalse(binding.OutputsDirty);
            Assert.AreEqual(5.0, session.LastOutputSentSec);
            Assert.AreEqual(1, binding.OutputPacketsSent);
        }

        [Test]
        public void SchemaRole_MustMatchClaimedRole()
        {
            Assert.IsTrue(SessionService.SchemaRoleMatches("helm", "helm"));
            Assert.IsFalse(SessionService.SchemaRoleMatches("helm", "pump"));
            Assert.IsFalse(SessionService.SchemaRoleMatches("helm", string.Empty));
        }

        [Test]
        public void Listener_TerminalSocketCloseIsObservable_AndRestartIsClean()
        {
            UdpListener listener = new UdpListener();
            try
            {
                Assert.IsTrue(listener.Start(0, false, false), listener.LastError);
                FieldInfo socketField = typeof(UdpListener).GetField(
                    "_socket", BindingFlags.Instance | BindingFlags.NonPublic);
                Assert.IsNotNull(socketField);
                ((Socket)socketField.GetValue(listener)).Close();

                for (int i = 0; i < 50 && listener.IsRunning; i++)
                {
                    Thread.Sleep(20);
                }

                Assert.IsFalse(listener.IsRunning);
                Assert.IsNotEmpty(listener.LastError);
                Assert.IsTrue(listener.Start(0, false, false), listener.LastError);
                Assert.Greater(listener.BoundPort, 0);
            }
            finally
            {
                listener.Stop();
            }
        }

        [Test]
        public void Heartbeat_StopStart_DoesNotReviveEarlierThread()
        {
            ManualResetEvent firstSend = new ManualResetEvent(false);
            ManualResetEvent releaseFirstSend = new ManualResetEvent(false);
            ManualResetEvent firstSendReturned = new ManualResetEvent(false);
            ManualResetEvent secondSend = new ManualResetEvent(false);
            ManualResetEvent staleTargetSent = new ManualResetEvent(false);
            int firstSendBlocked = 0;
            HeartbeatPump pump = new HeartbeatPump(
                delegate(byte[] data, int length, IPEndPoint endpoint)
                {
                    if (endpoint.Port == 47601 &&
                        Interlocked.CompareExchange(ref firstSendBlocked, 1, 0) == 0)
                    {
                        firstSend.Set();
                        releaseFirstSend.WaitOne();
                        firstSendReturned.Set();
                    }
                    else if (endpoint.Port == 47602)
                    {
                        staleTargetSent.Set();
                    }
                    else
                    {
                        secondSend.Set();
                    }
                    return true;
                },
                delegate { return 1; });
            HeartbeatPump.Target[] targets =
            {
                new HeartbeatPump.Target
                {
                    To = new IPEndPoint(IPAddress.Loopback, 47601),
                    SessionId = 1
                },
                new HeartbeatPump.Target
                {
                    To = new IPEndPoint(IPAddress.Loopback, 47602),
                    SessionId = 2
                }
            };
            HeartbeatPump.Target[] restartTarget =
            {
                new HeartbeatPump.Target
                {
                    To = new IPEndPoint(IPAddress.Loopback, 47601),
                    SessionId = 1
                }
            };

            try
            {
                pump.SetTargets(targets);
                pump.Start();
                Assert.IsTrue(firstSend.WaitOne(1000));

                pump.Stop();
                pump.SetTargets(restartTarget);
                pump.Start();
                Assert.IsTrue(secondSend.WaitOne(1000));

                releaseFirstSend.Set();
                Assert.IsTrue(firstSendReturned.WaitOne(1000));
                Assert.AreEqual(1, pump.PacketsSent);
                Assert.IsFalse(staleTargetSent.WaitOne(300));
            }
            finally
            {
                releaseFirstSend.Set();
                pump.Dispose();
                firstSend.Close();
                releaseFirstSend.Close();
                firstSendReturned.Close();
                secondSend.Close();
                staleTargetSent.Close();
            }
        }
    }
}

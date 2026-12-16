// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using _1RM.Service.Scrcpy.Adb;
using _1RM.Service.Scrcpy.Media;
using _1RM.Service.Scrcpy.Protocol;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace RdpSync.Tests;

[TestClass]
public sealed class ScrcpySilkyV163Tests
{
    private sealed class InMemoryAdbTransport : IAdbTransport
    {
        private readonly string _peerBanner;
        private readonly int? _initialAckWindowBytes;
        private readonly int _ackDelayMs;
        private readonly BlockingCollection<AdbMessage> _inbound = new();
        private int _nextRemoteId = 100;
        private int _closed;

        public ConcurrentQueue<AdbMessage> Outbound { get; } = new();
        public void EnqueueInbound(AdbMessage msg) => _inbound.Add(msg);

        public InMemoryAdbTransport(string peerBanner, int? initialAckWindowBytes, int ackDelayMs = 0)
        {
            _peerBanner = peerBanner;
            _initialAckWindowBytes = initialAckWindowBytes;
            _ackDelayMs = ackDelayMs;
        }

        public AdbMessage ReadMessage()
        {
            while (Volatile.Read(ref _closed) == 0)
            {
                if (_inbound.TryTake(out var msg, 100))
                    return msg;
            }
            throw new IOException("Closed");
        }

        public void WriteMessage(AdbMessage message)
        {
            if (Volatile.Read(ref _closed) != 0) throw new IOException("Closed");
            Outbound.Enqueue(message);

            switch (message.Command)
            {
                case AdbProtocol.A_CNXN:
                    _inbound.Add(new AdbMessage(
                        AdbProtocol.A_CNXN,
                        AdbProtocol.A_VERSION,
                        AdbProtocol.DefaultMaxData,
                        Encoding.UTF8.GetBytes(_peerBanner + "\0")));
                    break;

                case AdbProtocol.A_OPEN:
                {
                    var rid = Interlocked.Increment(ref _nextRemoteId);
                    byte[]? data = null;
                    if (_initialAckWindowBytes.HasValue)
                    {
                        data = new byte[4];
                        BinaryPrimitives.WriteInt32LittleEndian(data, _initialAckWindowBytes.Value);
                    }
                    _inbound.Add(new AdbMessage(AdbProtocol.A_OKAY, rid, message.Arg0, data));
                    break;
                }

                case AdbProtocol.A_WRTE:
                {
                    byte[]? ackData = null;
                    if (_initialAckWindowBytes.HasValue)
                    {
                        ackData = new byte[4];
                        BinaryPrimitives.WriteInt32LittleEndian(ackData, message.Data.Length);
                    }

                    void SendAck()
                    {
                        if (Volatile.Read(ref _closed) == 0)
                            _inbound.Add(new AdbMessage(AdbProtocol.A_OKAY, message.Arg1, message.Arg0, ackData));
                    }

                    if (_ackDelayMs > 0)
                        _ = Task.Delay(_ackDelayMs).ContinueWith(_ => SendAck());
                    else
                        SendAck();
                    break;
                }
            }
        }

        public void Dispose()
        {
            Interlocked.Exchange(ref _closed, 1);
        }
    }

    [TestMethod, Timeout(15_000)]
    public void SlowVideoConsumer_DoesNotBlockControlAndReturnsExactCredit()
    {
        using var kp = AdbKeyPair.Generate("stream@test");
        using var transport = new InMemoryAdbTransport("device::features=shell_v2,delayed_ack", 31);
        using var client = new AdbClient(transport, kp);
        client.Connect();
        using var video = client.OpenLocalAbstract("video");
        using var control = client.OpenLocalAbstract("control", pipelinedWrites: true);
        for (var i = 0; i < 640; i++)
            transport.EnqueueInbound(new AdbMessage(AdbProtocol.A_WRTE, video.RemoteId, video.LocalId,
                Enumerable.Repeat((byte)(i % 256), 1024).ToArray()));
        control.OutputStream.Write(new byte[85], 0, 85);
        Assert.IsTrue(SpinWait.SpinUntil(() => control.AcknowledgedWrites == 3, 2_000));
        CollectionAssert.AreEqual(new[] { 31, 31, 23 }, transport.Outbound
            .Where(m => m.Command == AdbProtocol.A_WRTE && m.Arg0 == control.LocalId)
            .Select(m => m.Data.Length).ToArray());
        int Credit() => transport.Outbound.Where(m => m.Command == AdbProtocol.A_OKAY && m.Arg0 == video.LocalId)
            .Sum(m => BinaryPrimitives.ReadInt32LittleEndian(m.Data));
        Assert.IsTrue(Credit() > 0 && Credit() < 640 * 1024);
        var block = new byte[1024];
        for (var i = 0; i < 640; i++)
        {
            video.ReadFully(block);
            Assert.IsTrue(block.All(b => b == (byte)(i % 256)));
        }
        Assert.AreEqual(640 * 1024, Credit());
        transport.EnqueueInbound(new AdbMessage(AdbProtocol.A_CLSE, video.RemoteId, video.LocalId));
        Assert.AreEqual(-1, video.InputStream.ReadByte());
    }

    [TestMethod, Timeout(10_000)]
    public void LegacyReader_WithholdsOnlyOneStreamsCreditAndPreservesEof()
    {
        using var kp = AdbKeyPair.Generate("stream@test");
        using var transport = new InMemoryAdbTransport("device::features=shell_v2", null);
        using var client = new AdbClient(transport, kp);
        client.Connect();
        using var video = client.OpenLocalAbstract("video");
        transport.EnqueueInbound(new AdbMessage(AdbProtocol.A_WRTE, video.RemoteId, video.LocalId, new byte[600_000]));
        using var other = client.OpenLocalAbstract("other");
        Assert.IsFalse(transport.Outbound.Any(m => m.Command == AdbProtocol.A_OKAY));
        video.ReadFully(new byte[600_000]);
        Assert.AreEqual(1, transport.Outbound.Count(m => m.Command == AdbProtocol.A_OKAY && m.Data.Length == 0));
        transport.EnqueueInbound(new AdbMessage(AdbProtocol.A_CLSE, other.RemoteId, other.LocalId));
        Assert.AreEqual(-1, other.InputStream.ReadByte());
    }

    [TestMethod]
    public void AdbClient_NegotiatesDelayedAckAndFallsBackToLegacy()
    {
        using var kp = AdbKeyPair.Generate("v163@rdpsync");

        // 1. Peer advertising delayed_ack with 4B LE initial send window
        using (var transport = new InMemoryAdbTransport(
                   "device::ro.product.name=test;features=shell_v2,delayed_ack",
                   initialAckWindowBytes: 4 * 1024 * 1024))
        using (var client = new AdbClient(transport, kp))
        {
            client.Connect();
            Assert.IsTrue(client.PeerSupportsDelayedAck);
            Assert.AreEqual(AdbProtocol.DefaultMaxData, client.PeerMaxData);
            using var stream = client.OpenLocalAbstract("scrcpy_test", pipelinedWrites: true);
            Assert.IsTrue(stream.UseDelayedAck);
            var openMsg = transport.Outbound.First(m => m.Command == AdbProtocol.A_OPEN);
            using var media = client.OpenStream("localabstract:media", receiveCredit: 96 * 1024);
            Assert.AreEqual(96 * 1024, transport.Outbound.Last(m => m.Command == AdbProtocol.A_OPEN).Arg1);
            int[] Grants() => transport.Outbound.Where(m => m.Command == AdbProtocol.A_OKAY && m.Arg0 == media.LocalId)
                .Select(m => BinaryPrimitives.ReadInt32LittleEndian(m.Data)).ToArray();
            media.LimitVideoCredit(24 * 1024);
            media.OnWrite(new byte[48 * 1024]);
            Assert.AreEqual(0, Grants().Length);
            media.OnWrite(new byte[48 * 1024]);
            CollectionAssert.AreEqual(new[] { 24 * 1024 }, Grants());
            media.LimitVideoCredit(512 * 1024);
            media.OnWrite(new byte[8]);
            CollectionAssert.AreEqual(new[] { 24 * 1024, 72 * 1024 + 8 }, Grants());
            Assert.AreEqual(96 * 1024 + 8, Grants().Sum());
            Assert.AreEqual(AdbProtocol.InitialDelayedAckBytes, openMsg.Arg1);
            stream.OutputStream.Write(new byte[64], 0, 64);
        }

        // 2. Legacy peer without delayed_ack -> arg1 == 0 and legacy flow control
        using (var transport = new InMemoryAdbTransport(
                   "device::ro.product.name=legacy;features=shell_v2,cmd",
                   initialAckWindowBytes: null))
        using (var client = new AdbClient(transport, kp))
        {
            client.Connect();
            Assert.IsFalse(client.PeerSupportsDelayedAck);
            using var stream = client.OpenLocalAbstract("scrcpy_legacy", pipelinedWrites: false);
            Assert.IsFalse(stream.UseDelayedAck);
            var openMsg = transport.Outbound.First(m => m.Command == AdbProtocol.A_OPEN);
            Assert.AreEqual(0, openMsg.Arg1);
            stream.OutputStream.Write(new byte[32], 0, 32);
        }
    }

    [TestMethod]
    public void AdbClient_LegacyControlPipeliningSends16PacketsWithout16SequentialRtts()
    {
        using var kp = AdbKeyPair.Generate("v163-pipe@rdpsync");
        using var transport = new InMemoryAdbTransport(
            "device::ro.product.name=legacy;features=shell_v2,cmd",
            initialAckWindowBytes: null,
            ackDelayMs: 40);
        using var client = new AdbClient(transport, kp);
        client.Connect();
        Assert.IsFalse(client.PeerSupportsDelayedAck);

        using var stream = client.OpenLocalAbstract("scrcpy_ctrl", pipelinedWrites: true);
        var sw = Stopwatch.StartNew();
        var pkt = new byte[32];
        for (var i = 0; i < 16; i++)
            stream.OutputStream.Write(pkt, 0, pkt.Length);
        sw.Stop();

        Assert.IsTrue(
            sw.ElapsedMilliseconds < 300,
            $"Expected 16 pipelined control writes in <300ms (was {sw.ElapsedMilliseconds}ms).");
    }

    [TestMethod]
    public void ControlDispatcher_MovePacingAndZeroMsBarrierWakeup()
    {
        using var upWritten = new ManualResetEventSlim(false);
        using var dispatcher = new ScrcpyControlDispatcher(
            (buf, off, len) =>
            {
                for (var pos = off; pos + 32 <= off + len; pos += 32)
                {
                    if (buf[pos] == ScrcpyControlWriter.TypeInjectTouchEvent && buf[pos + 1] == 1)
                        upWritten.Set();
                }
            },
            peerMaxData: 4096,
            moveMinIntervalMs: 60);

        dispatcher.EnqueueTouchMove(1L, ScrcpyControlWriter.EncodeInjectTouchEvent(2, 1L, 10, 10, 720, 1280, 1.0f));
        dispatcher.Flush(1000);

        dispatcher.EnqueueTouchMove(1L, ScrcpyControlWriter.EncodeInjectTouchEvent(2, 1L, 50, 50, 720, 1280, 1.0f));
        var sw = Stopwatch.StartNew();
        dispatcher.EnqueueControl(ScrcpyControlWriter.EncodeInjectTouchEvent(1, 1L, 50, 50, 720, 1280, 0.0f));
        Assert.IsTrue(upWritten.Wait(TimeSpan.FromSeconds(1)), "ACTION_UP barrier must wake pacing immediately.");
        sw.Stop();

        Assert.IsTrue(
            sw.ElapsedMilliseconds < 45,
            $"Expected barrier flush < 45ms (bypassing 60ms move pacing), got {sw.ElapsedMilliseconds}ms.");
    }

    [DataTestMethod]
    [DataRow(500, 60)]
    [DataRow(3000, 22)]
    public void RuntimeAdaptiveMonitor_AntiThrashingAndInteractiveDeferral(int sampleMs, int windows)
    {
        // Same production constrained ladder as Android. Include both the actual cadence
        // and the old sparse fixture, without counting delayed wall time as healthy video.
        var ladder = ScrcpyAdaptivePolicy.SoftwareConstrainedTiers;
        var monitor = new ScrcpyRuntimeAdaptiveMonitor(0, ladder.Count, ladder);

        // 1. VFR 0 FPS or 5 FPS interactive with normal RTT must NEVER downgrade
        for (var i = 1; i <= 10; i++)
        {
            var fps = (i % 2 == 0) ? 0.0 : 5.0;
            var dec = monitor.Evaluate(new AdaptiveSample(
                TimestampMs: i * 3_000L,
                VideoFps: fps,
                TargetFps: 30.0,
                ControlRttMs: 120,
                DecodeLatencyMs: 10.0,
                BytesPerSec: 120_000,
                IsStaticScreen: false,
                IsInteractiveActive: true,
                CurrentTierMaxRttMs: 160));
            Assert.AreEqual(AdaptiveActionKind.Hold, dec.Action);
        }
        Assert.AreEqual(0, monitor.CurrentTierIndex);

        // 2. RTT >= 350ms for 6 windows while user is actively interacting -> MUST defer
        long nowMs = 30_000;
        for (var i = 1; i <= 6; i++)
        {
            nowMs += 3_000;
            var dec = monitor.Evaluate(new AdaptiveSample(
                TimestampMs: nowMs,
                VideoFps: 15.0,
                TargetFps: 30.0,
                ControlRttMs: 420,
                DecodeLatencyMs: 12.0,
                BytesPerSec: 150_000,
                IsStaticScreen: false,
                IsInteractiveActive: true,
                CurrentTierMaxRttMs: 160));
            Assert.AreEqual(AdaptiveActionKind.Hold, dec.Action);
        }
        Assert.AreEqual(0, monitor.CurrentTierIndex);

        // 3. Once interaction ends -> downgrades immediately
        nowMs += 3_000;
        var down = monitor.Evaluate(new AdaptiveSample(
            TimestampMs: nowMs,
            VideoFps: 15.0,
            TargetFps: 30.0,
            ControlRttMs: 420,
            DecodeLatencyMs: 12.0,
            BytesPerSec: 150_000,
            IsStaticScreen: false,
            IsInteractiveActive: false,
            CurrentTierMaxRttMs: 160));
        Assert.AreEqual(AdaptiveActionKind.Downgrade, down.Action);
        Assert.AreEqual(1, down.TargetTierIndex);
        var downAtMs = nowMs;

        // 4. Upgrade requires 12 healthy windows + 30s cooldown
        var upgraded = false;
        for (var i = 1; i <= windows; i++)
        {
            nowMs += sampleMs;
            var dec = monitor.Evaluate(new AdaptiveSample(
                TimestampMs: nowMs,
                VideoFps: 25.0,
                TargetFps: 25.0,
                ControlRttMs: 35,
                DecodeLatencyMs: 8.0,
                BytesPerSec: 250_000, Traffic: new(0, 0, 2_000_000, 12),
                IsStaticScreen: false,
                IsInteractiveActive: false,
                CurrentTierMaxRttMs: 280));
            if (dec.Action == AdaptiveActionKind.Upgrade)
            {
                Assert.IsTrue(nowMs - downAtMs >= ScrcpyRuntimeAdaptiveMonitor.UpgradeCooldownMs);
                Assert.AreEqual(0, dec.TargetTierIndex);
                upgraded = true;
                break;
            }
        }
        Assert.IsTrue(upgraded);
    }

    [TestMethod]
    public void ResolutionPlanner_Enforces480Floor680kBudget16pxAlignmentAndNewDisplaySpec()
    {
        var metrics = new ScrcpyDisplayMetrics(1080, 2400, 440);
        var swProbe = new ScrcpyDeviceProbe("redroid", false, 2, new[] { "OMX.google.h264.encoder" }, 60);

        Assert.AreEqual(480, ScrcpyResolutionPlanner.MinDimension);
        Assert.AreEqual(680_000, ScrcpyResolutionPlanner.ConstrainedSoftwareMaxPixels);

        var swPlan = ScrcpyResolutionPlanner.Plan(2560, 1440, swProbe, tierMaxSize: 1280, metrics, useVirtualDisplay: true);
        Assert.IsNotNull(swPlan);
        Assert.IsTrue(swPlan.Width * swPlan.Height <= 680_000);
        Assert.AreEqual(0, swPlan.Width % 16);
        Assert.AreEqual(0, swPlan.Height % 16);
        Assert.IsTrue(swPlan.Width >= 480 && swPlan.Height >= 480);
        Assert.AreEqual($"{swPlan.Width}x{swPlan.Height}/{swPlan.Dpi}", swPlan.Spec);
        Assert.IsTrue(swPlan.UseVirtualDisplay);

        var hwProbe = new ScrcpyDeviceProbe("qcom", false, 8, new[] { "c2.qti.avc.encoder" }, 15);
        var tinyPlan = ScrcpyResolutionPlanner.Plan(300, 400, hwProbe, tierMaxSize: 1920, metrics, useVirtualDisplay: true);
        Assert.IsNotNull(tinyPlan);
        Assert.IsTrue(tinyPlan.Width >= 480 && tinyPlan.Height >= 480);
        Assert.AreEqual(0, tinyPlan.Width % 16);
        Assert.AreEqual(0, tinyPlan.Height % 16);
    }

    [TestMethod]
    public void MediaFoundationDecoder_ConvertNv12ToBgra32_HandlesPaddedStrideAndUvPlaneHeight()
    {
        // Simulate 720x1280 display inside a 768x1296 macroblock-padded NV12 buffer
        const int dispW = 720;
        const int dispH = 1280;
        const int yStride = 768;
        const int codedH = 1296;

        var nv12 = new byte[yStride * codedH + yStride * (codedH / 2)];
        // Fill padding regions with distinct poison values to prove they are never sampled
        Array.Fill(nv12, (byte)0x00);

        // Fill active Y plane (dispW x dispH) with studio white (Y=235)
        for (var y = 0; y < dispH; y++)
        {
            for (var x = 0; x < dispW; x++)
                nv12[y * yStride + x] = 235;
        }

        // Fill active UV plane starting at yStride * codedH with neutral chroma (U=128, V=128)
        var uvBase = yStride * codedH;
        for (var y = 0; y < dispH / 2; y++)
        {
            for (var x = 0; x < dispW; x++)
                nv12[uvBase + y * yStride + x] = 128;
        }

        var bgra = new byte[dispW * dispH * 4];
        MediaFoundationVideoDecoder.ConvertNv12ToBgra32(nv12, dispW, dispH, yStride, bgra, uvPlaneHeight: codedH);

        // Verify top-left, center, and bottom-right pixels are pure white (B=255, G=255, R=255, A=255)
        int[] sampleCoords = { 0, (dispH / 2) * dispW + (dispW / 2), dispH * dispW - 1 };
        foreach (var pxIdx in sampleCoords)
        {
            var o = pxIdx * 4;
            Assert.AreEqual((byte)255, bgra[o + 0], $"B mismatch at pixel {pxIdx}");
            Assert.AreEqual((byte)255, bgra[o + 1], $"G mismatch at pixel {pxIdx}");
            Assert.AreEqual((byte)255, bgra[o + 2], $"R mismatch at pixel {pxIdx}");
            Assert.AreEqual((byte)255, bgra[o + 3], $"A mismatch at pixel {pxIdx}");
        }
    }

    [TestMethod]
    public void AdbClient_DelayedAckPartialCoalescedAndPerStreamLegacyFallback()
    {
        using var kp = AdbKeyPair.Generate("v163-partial@rdpsync");

        // (a) Partial split ACKs (two 50B A_OKAYs for one 100B A_WRTE) and coalesced ACKs (one 128B A_OKAY for two 64B A_WRTEs)
        using (var transport = new ManualDelayedAckTransport())
        using (var client = new AdbClient(transport, kp))
        {
            client.Connect();
            Assert.IsTrue(client.PeerSupportsDelayedAck);
            using var stream = client.OpenLocalAbstract("scrcpy_partial", pipelinedWrites: true);
            Assert.IsTrue(stream.UseDelayedAck);

            // 1. One 100B write acknowledged by two 50B partial A_OKAYs
            stream.OutputStream.Write(new byte[100], 0, 100);
            var ack50 = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(ack50, 50);
            transport.EnqueueInbound(new AdbMessage(AdbProtocol.A_OKAY, stream.RemoteId, stream.LocalId, ack50));
            Thread.Sleep(50);
            Assert.AreEqual(-1L, stream.EwmaWriteRttMs, "Partial 50/100 ACK must not complete pending write yet.");

            transport.EnqueueInbound(new AdbMessage(AdbProtocol.A_OKAY, stream.RemoteId, stream.LocalId, ack50));
            var sw = Stopwatch.StartNew();
            while (stream.EwmaWriteRttMs < 0 && sw.ElapsedMilliseconds < 2000)
                Thread.Sleep(10);
            Assert.IsTrue(stream.EwmaWriteRttMs >= 1L, "Second 50B ACK must complete 100B write and update EWMA RTT.");

            // 2. Two 64B writes acknowledged by one coalesced 128B A_OKAY
            stream.OutputStream.Write(new byte[64], 0, 64);
            stream.OutputStream.Write(new byte[64], 0, 64);
            var ack128 = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(ack128, 128);
            transport.EnqueueInbound(new AdbMessage(AdbProtocol.A_OKAY, stream.RemoteId, stream.LocalId, ack128));
            Thread.Sleep(50);
            Assert.IsTrue(stream.EwmaWriteRttMs >= 1L, "Coalesced 128B ACK must keep EWMA RTT valid.");
        }

        // (b) Per-stream legacy fallback: peer banner advertises delayed_ack,
        //     but A_OPEN's A_OKAY has empty payload -> inbound A_WRTE must get empty 0-byte A_OKAY
        using (var transport = new InMemoryAdbTransport(
                   "device::ro.product.name=mixed;features=shell_v2,delayed_ack",
                   initialAckWindowBytes: null))
        using (var client = new AdbClient(transport, kp))
        {
            client.Connect();
            Assert.IsTrue(client.PeerSupportsDelayedAck);
            using var stream = client.OpenLocalAbstract("scrcpy_fallback", pipelinedWrites: false);
            Assert.IsFalse(stream.UseDelayedAck, "Empty A_OKAY payload on A_OPEN must disable UseDelayedAck.");

            transport.EnqueueInbound(new AdbMessage(AdbProtocol.A_WRTE, stream.RemoteId, stream.LocalId, new byte[] { 1, 2, 3, 4 }));
            var sw = Stopwatch.StartNew();
            AdbMessage? replyOkay = null;
            while (replyOkay is null && sw.ElapsedMilliseconds < 2000)
            {
                replyOkay = transport.Outbound.FirstOrDefault(m => m.Command == AdbProtocol.A_OKAY && m.Arg0 == stream.LocalId);
                if (replyOkay is null) Thread.Sleep(10);
            }
            Assert.IsNotNull(replyOkay, "Client must reply with A_OKAY for inbound A_WRTE.");
            Assert.AreEqual(0, replyOkay.Data.Length, "Fallback stream must send empty 0-byte A_OKAY, not 4-byte delayed_ack.");
        }
    }

    private sealed class ManualDelayedAckTransport : IAdbTransport
    {
        private readonly BlockingCollection<AdbMessage> _inbound = new();
        private int _nextRemoteId = 200;
        private int _closed;

        public void EnqueueInbound(AdbMessage msg) => _inbound.Add(msg);

        public AdbMessage ReadMessage()
        {
            while (Volatile.Read(ref _closed) == 0)
            {
                if (_inbound.TryTake(out var msg, 100))
                    return msg;
            }
            throw new IOException("Closed");
        }

        public void WriteMessage(AdbMessage message)
        {
            if (Volatile.Read(ref _closed) != 0) throw new IOException("Closed");
            if (message.Command == AdbProtocol.A_CNXN)
            {
                _inbound.Add(new AdbMessage(
                    AdbProtocol.A_CNXN,
                    AdbProtocol.A_VERSION,
                    AdbProtocol.DefaultMaxData,
                    Encoding.UTF8.GetBytes("device::ro.product.name=test;features=shell_v2,delayed_ack\0")));
            }
            else if (message.Command == AdbProtocol.A_OPEN)
            {
                var rid = Interlocked.Increment(ref _nextRemoteId);
                var win = new byte[4];
                BinaryPrimitives.WriteInt32LittleEndian(win, 4 * 1024 * 1024);
                _inbound.Add(new AdbMessage(AdbProtocol.A_OKAY, rid, message.Arg0, win));
            }
        }

        public void Dispose() => Interlocked.Exchange(ref _closed, 1);
    }
}

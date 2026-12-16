// SPDX-License-Identifier: GPL-3.0-only
using Concentus;
using _1RM.Service.Scrcpy;
using _1RM.Service.Scrcpy.Media;
using _1RM.Service.Scrcpy.Protocol;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace RdpSync.Tests;

[TestClass]
public sealed class ScrcpyPressureTests
{
    [TestMethod]
    public void SparseSamplesDoNotInventHealthyTimeWhileRateIsRecovering()
    {
        var monitor = new ScrcpyRuntimeAdaptiveMonitor(0, 3);
        for (int i = 1; i <= 5; i++)
            monitor.Evaluate(new AdaptiveSample(3_000L * i, 12, 30, 400, 15, 200_000));
        Assert.AreEqual(1, monitor.CurrentTierIndex);
        int useful = 0;
        for (int i = 1; i <= 30; i++)
        {
            var decision = monitor.Evaluate(new AdaptiveSample(15_000L + 3_000L * i, 25, 25, 25, 8, 250_000,
                Traffic: new(0, 0, 2_000_000, 12)));
            if (monitor.BitRate == 900_000 || decision.Action == AdaptiveActionKind.Upgrade) useful++;
            if (useful < 12) Assert.AreEqual(AdaptiveActionKind.Hold, decision.Action);
            else
            {
                Assert.AreEqual(AdaptiveActionKind.Upgrade, decision.Action);
                return;
            }
        }
        Assert.Fail("Did not recover after twelve healthy full-rate windows.");
    }

    private static ScrcpyRuntimeAdaptiveMonitor Monitor(int tier) =>
        new(tier, ScrcpyAdaptivePolicy.HardwareTiers.Count, ScrcpyAdaptivePolicy.HardwareTiers);

    private static AdaptiveSample Tick(long time, long rtt = -1, long pending = 0, bool touching = false,
        ScrcpyStreamPressure.Window traffic = default, bool recent = false) =>
        new(time, 24, 30, rtt, 5, traffic.ReceivedBps / 8, IsInteractiveActive: touching,
            PendingMs: pending, Traffic: traffic, RecentInput: recent);

    [TestMethod]
    public void RecordingPauseKeepsAppliedRateUntilRecoveryIsMeasured()
    {
        var m = Monitor(0);
        m.Reset(0, 1000, 600_000);
        for (int i = 0; i < 6; i++) m.Evaluate(Tick(1500 + 500L * i, 25));
        Assert.AreEqual(600_000, m.BitRate);
        var moving = new ScrcpyStreamPressure.Window(0, 0, 550_000, 12);
        for (int i = 0; i < 4; i++) m.Evaluate(Tick(4500 + 500L * i, 25, traffic: moving));
        Assert.AreEqual(675_000, m.BitRate);
        Assert.AreEqual(0, m.CurrentTierIndex);
    }

    [TestMethod]
    public void AutoDisplayAloneGetsTheLiveEncoder()
    {
        foreach (var quality in System.Enum.GetValues<ScrcpyQualityPreset>())
        foreach (var source in System.Enum.GetValues<ScrcpyVideoSource>())
        {
            var asset = ScrcpyServerOptions.ServerFor(new ScrcpyProfile { Name = "Test", QualityPreset = quality, VideoSource = source });
            var auto = quality == ScrcpyQualityPreset.Auto && source == ScrcpyVideoSource.Display;
            Assert.AreEqual(auto ? "rdpsync-video-5.1-v1.jar" : "scrcpy-server.jar", asset.FileName);
            Assert.AreEqual("/data/local/tmp/" + asset.FileName, asset.RemotePath);
            Assert.AreEqual(auto ? 221228L : 734514L, asset.Size);
            Assert.AreEqual(auto ? "85edc0315270b7210769a81aa8306a33067492044401a347357497c29fb591f3" : ScrcpyServerOptions.ServerSha256, asset.Sha256);
        }
        Assert.AreEqual(48 * 1024, ScrcpyStreamPressure.OpeningVideoCredit(24 * 1024, true, true));
        Assert.AreEqual(96 * 1024, ScrcpyStreamPressure.OpeningVideoCredit(150000, true, true));
        Assert.AreEqual(256 * 1024, ScrcpyStreamPressure.OpeningVideoCredit(150000, true, false));
        Assert.AreEqual(150000, ScrcpyStreamPressure.OpeningVideoCredit(150000, false, true));
    }

    [TestMethod]
    public void ExtendedDragOnCollapsedUplinkReducesRateWithoutResetAndRecovers()
    {
        var m = Monitor(0);
        for (int i = 1; i <= 12; i++)
        {
            int before = m.BitRate;
            var busy = new ScrcpyStreamPressure.Window(350L * i, 350, 600_000, 10);
            Assert.AreEqual(AdaptiveActionKind.Hold, m.Evaluate(Tick(500L * i, 210, touching: true, traffic: busy)).Action);
            Assert.IsTrue(m.BitRate <= before);
        }
        Assert.AreEqual(0, m.CurrentTierIndex);
        var floor = m.BitRate;
        Assert.IsTrue(floor is >= 300_000 and <= 510_000);
        var clean = new ScrcpyStreamPressure.Window(0, 0, 8_000_000, 22);
        for (int i = 13; i <= 16; i++) m.Evaluate(Tick(500L * i, 20, touching: true, traffic: clean));
        m.Evaluate(Tick(8500, 20, traffic: clean));
        Assert.AreEqual(0, m.CurrentTierIndex);
        Assert.IsTrue(m.BitRate > floor);
    }

    [TestMethod]
    public void FastAckAloneCannotUpgradeThinVideoAndHealthyProbeRampsGradually()
    {
        var m = Monitor(4);
        for (int i = 1; i <= 90; i++) m.Evaluate(Tick(500L * i, 15, traffic: new(0, 0, 120_000, 12)));
        Assert.AreEqual(4, m.CurrentTierIndex);
        for (int i = 91; i <= 102; i++) m.Evaluate(Tick(500L * i, 15, traffic: new(0, 0, 850_000, 12)));
        Assert.AreEqual(3, m.CurrentTierIndex);
        Assert.AreEqual(1_125_000, m.BitRate);
        for (int i = 103; i <= 128; i++) m.Evaluate(Tick(500L * i, 15, traffic: new(0, 0, 1_720_000, 12)));
        Assert.AreEqual(1_800_000, m.BitRate);
    }

    [TestMethod]
    public void LiveRateChangesKeepTouchAndFormatUntilPressurePersists()
    {
        var m = Monitor(2);
        for (var i = 1; i <= 3; i++)
        {
            var sample = Tick(i * 500, 40, touching: true, traffic: new(210 + i * 20, 20, 3_000_000, 12));
            Assert.AreEqual(AdaptiveActionKind.Hold, m.Evaluate(sample).Action);
            if (i < 3) Assert.AreEqual(3_500_000, m.BitRate);
        }
        var cut = m.BitRate;
        Assert.AreEqual(2_870_000, cut);
        for (var i = 4; i <= 8; i++) m.Evaluate(Tick(i * 500));
        Assert.AreEqual(cut, m.BitRate);
        for (var i = 9; i <= 12; i++) m.Evaluate(Tick(i * 500, 40, traffic: new(0, -10, 2_700_000, 12)));
        Assert.IsTrue(m.BitRate > cut && m.BitRate <= 3_500_000);
        Assert.AreEqual(2, m.CurrentTierIndex);
        for (var i = 13; i <= 20; i++)
            m.Evaluate(Tick(i * 500, 40, touching: true, traffic: new(420, 0, 1_800_000, 12)));
        Assert.AreEqual(2, m.CurrentTierIndex);
        Assert.IsTrue(m.BitRate < cut);
        Assert.AreEqual(AdaptiveActionKind.Downgrade, m.Evaluate(Tick(10_500)).Action);
    }

    [TestMethod]
    public void VideoTuneUsesTheSameWireFormatOnBothClients()
    {
        CollectionAssert.AreEqual(new byte[] { 0x70, 0, 15, 66, 64, 0, 0, 0 },
            ScrcpyControlWriter.EncodeVideoTune(1_000_000));
        CollectionAssert.AreEqual(new byte[] { 0x70, 0, 15, 66, 64, 3, 192, 24 },
            ScrcpyControlWriter.EncodeVideoTune(1_000_000, 960, 24));
    }

    [TestMethod]
    public void OnlyReconnectsOnTheSameAutoProfileReuseRecentPressure()
    {
        var hints = new ScrcpyReconnectHints();
        var p = new ScrcpyProfile { Name = "A", ConnectionMode = ScrcpyConnectionMode.Tcp };
        var fast = new ScrcpyDeviceProbe("phone", false, 8, System.Array.Empty<string>(), 10);
        var active = hints.Resolve(p, fast, 0);
        hints.Remember(p, fast, 3, 100);
        Assert.AreEqual(0, active.TierIndex);
        Assert.AreEqual(3, hints.Resolve(p, fast, 101).TierIndex);
        Assert.AreEqual(0, hints.Resolve(p with { Id = "other" }, fast, 102).TierIndex);
        Assert.AreEqual(0, hints.Resolve(p with { ConnectionMode = ScrcpyConnectionMode.Usb }, fast, 103).TierIndex);
        Assert.AreEqual(0, hints.Resolve(p, fast with { IsQemu = true }, 104).TierIndex);
        Assert.IsTrue(hints.Resolve(p, fast with { RttMs = 900 }, 105).TierIndex > 3);
        var manual = p with { QualityPreset = ScrcpyQualityPreset.Custom };
        Assert.AreEqual(manual, hints.Resolve(manual, fast, 106).EffectiveProfile);
        Assert.AreEqual(active, hints.Resolve(p, fast, 300_100));
        hints.Remember(p, fast, 2, 400_000);
        hints.Remember(p, fast, 0, 400_100);
        Assert.AreEqual(active, hints.Resolve(p, fast, 400_200));
    }

    [TestMethod]
    public void FrozenAckCounterTriggersBeforeTheDeadlineButNeverCutsADrag()
    {
        var m = Monitor(1);
        for (var i = 1; i <= 7; i++)
            Assert.AreEqual(AdaptiveActionKind.Hold, m.Evaluate(Tick(i * 500, pending: i * 500, touching: true)).Action);
        Assert.AreEqual(3, m.Evaluate(Tick(4000, recent: true)).TargetTierIndex);
        Assert.AreEqual(AdaptiveActionKind.Hold, m.Evaluate(Tick(4500, pending: 1700)).Action);
    }

    [TestMethod]
    public void VariableFrameRateAndClockChangesDoNotLookLikeAQueue()
    {
        var p = new ScrcpyStreamPressure();
        p.Received(1000, 123_456_000, 1000);
        p.Received(5700, 128_156_000, 1000);
        Assert.AreEqual(0L, p.Sample(4700).BacklogMs);
        p.Received(6200, 128_256_000, 1000);
        Assert.AreEqual(400L, p.Sample(500).GrowthMs);
        p.Received(6250, 128_706_000, 1000);
        Assert.AreEqual(0L, p.Sample(50).BacklogMs);
        p.Received(6300, 0, 1000);
        Assert.AreEqual(0L, p.Sample(50).BacklogMs);
        p.ResetVideo();
        Assert.AreEqual(0, p.Sample(500).Frames);
    }

    [TestMethod]
    public void SaturatedSharedTransportSkipsTiersThenRecoversOneAtATime()
    {
        var p = new ScrcpyStreamPressure();
        var m = Monitor(1);
        p.Received(0, 0, 0);
        for (var i = 1; i <= 3; i++)
        {
            p.Received(i * 500, i * 125_000, 93_750);
            var window = p.Sample(500);
            Assert.AreEqual(1_500_000L, window.ReceivedBps);
            m.Evaluate(Tick(i * 500, traffic: window));
        }
        Assert.AreEqual(900_000, ScrcpyAdaptivePolicy.HardwareTiers[m.CurrentTierIndex].BitRate);
        for (var i = 4; i <= 70; i++) m.Evaluate(Tick(i * 500));
        Assert.AreEqual(4, m.CurrentTierIndex);
        for (var i = 71; i <= 99; i++) m.Evaluate(Tick(i * 500, 25, traffic: new(0, 0, 900_000, 12), recent: true));
        Assert.AreEqual(4, m.CurrentTierIndex);
        m.Evaluate(Tick(50_000, 25));
        Assert.AreEqual(3, m.CurrentTierIndex);
        for (var i = 101; i <= 130; i++) m.Evaluate(Tick(i * 500, 25));
        Assert.AreEqual(3, m.CurrentTierIndex);
    }

    [TestMethod]
    public void TransientSpikeIdleAndRepeatedStaleDataAreNotEvidence()
    {
        var m = Monitor(2);
        m.Evaluate(Tick(6000, 450, 800, traffic: new(700, 700, 400_000, 2)));
        for (var i = 13; i <= 180; i++) m.Evaluate(Tick(i * 500, traffic: new(700, 0, 0, 0)));
        Assert.AreEqual(2, m.CurrentTierIndex);
        var floor = Monitor(5);
        for (var i = 0; i < 20; i++) floor.Evaluate(Tick(i * 500, pending: 1800));
        Assert.AreEqual(5, floor.CurrentTierIndex);
    }

    [TestMethod]
    public void FailedProbeBacksOffUntilThereIsSustainedHeadroom()
    {
        var m = Monitor(4);
        var load = new ScrcpyStreamPressure.Window(0, 0, 900_000, 12);
        for (var i = 1; i <= 60; i++) m.Evaluate(Tick(i * 500, 25, traffic: load, recent: i < 60));
        Assert.AreEqual(3, m.CurrentTierIndex);
        for (var i = 61; i <= 68; i++) m.Evaluate(Tick(i * 500, 750));
        Assert.AreEqual(4, m.CurrentTierIndex);
        for (var i = 69; i <= 180; i++) m.Evaluate(Tick(i * 500, 25, traffic: load));
        Assert.AreEqual(4, m.CurrentTierIndex);
        for (var i = 181; i <= 190; i++) m.Evaluate(Tick(i * 500, 25, traffic: load));
        Assert.AreEqual(3, m.CurrentTierIndex);
    }

    [TestMethod]
    public void ColdStartProbesOnlyAfterLoadAndOutsideTouch()
    {
        var m = Monitor(3);
        var load = new ScrcpyStreamPressure.Window(10, 0, 1_600_000, 14);
        for (int i = 1; i <= 15; i++) m.Evaluate(Tick(i * 500, 65, traffic: load));
        Assert.AreEqual(3, m.CurrentTierIndex);
        m.Evaluate(Tick(8000, 65, touching: true, traffic: load));
        Assert.AreEqual(3, m.CurrentTierIndex);
        m.Evaluate(Tick(8500, 65, traffic: load));
        Assert.AreEqual(2, m.CurrentTierIndex);
        Assert.AreEqual(2_250_000, m.BitRate);
        var constrained = new ScrcpyRuntimeAdaptiveMonitor(3, ScrcpyAdaptivePolicy.HardwareTiers.Count,
            ScrcpyAdaptivePolicy.HardwareTiers, recentPressure: true);
        for (int i = 1; i <= 59; i++) constrained.Evaluate(Tick(i * 500, 65, traffic: load));
        Assert.AreEqual(3, constrained.CurrentTierIndex);
        constrained.Evaluate(Tick(30_000, 65, traffic: load));
        Assert.AreEqual(2, constrained.CurrentTierIndex);
    }

    [TestMethod]
    public void ShortSwipesPauseDuringReadingAndResumeRateRecovery()
    {
        var m = Monitor(3);
        for (int i = 0; i < 32; i++)
        {
            var phase = i % 8;
            var t = phase < 2 ? new ScrcpyStreamPressure.Window(0, 0, 1_500_000, 14) : default;
            m.Evaluate(Tick((i + 1) * 500, phase < 2 ? 65 : -1, touching: phase < 2, traffic: t,
                recent: phase < 6) with { IsStaticScreen = phase >= 2, VideoFps = phase < 2 ? 28 : 0 });
            if (i < 30) Assert.AreEqual(3, m.CurrentTierIndex);
        }
        Assert.AreEqual(2, m.CurrentTierIndex);
        var start = m.BitRate;
        for (int i = 32; i <= 41; i++)
        {
            if (i % 8 < 2) m.Evaluate(Tick((i + 1) * 500, 65, traffic: new(0, 0, 2_000_000, 14)));
            else m.Evaluate(Tick((i + 1) * 500) with { IsStaticScreen = true, VideoFps = 0 });
        }
        Assert.IsTrue(m.BitRate > start);
    }

    [TestMethod]
    public void StaleVideoAndFastAcksDoNotProveCapacity()
    {
        var m = Monitor(3);
        var load = new ScrcpyStreamPressure.Window(10, 0, 1_600_000, 14);
        for (int i = 1; i <= 7; i++) m.Evaluate(Tick(i * 500, 65, traffic: load));
        for (int i = 8; i <= 55; i++) m.Evaluate(Tick(i * 500, 10));
        m.Evaluate(Tick(28_000, 65, traffic: load));
        Assert.AreEqual(3, m.CurrentTierIndex);
        var blocked = Monitor(1);
        for (int i = 1; i <= 75; i++) blocked.Evaluate(Tick(i * 500, 65, traffic: load with { ReceivedBps = 5_600_000 }));
        Assert.AreEqual(1, blocked.CurrentTierIndex);
        var latency = MediaFoundationVideoDecoder.SmoothLatency(8, 70);
        Assert.IsTrue(latency < 25);
        for (int n = 0; n < 20; n++) latency = MediaFoundationVideoDecoder.SmoothLatency(latency, 55);
        Assert.IsTrue(latency > 45);
    }

    [TestMethod]
    public void CreditContractAndRecoveryAreIndependentOfTierChanges()
    {
        var b = new ScrcpyVideoBudget(6_000_000, 120, true, false, 0);
        Assert.AreEqual(96 * 1024, b.Opening);
        var jam = new ScrcpyStreamPressure.Window(400, 200, 600_000, 8);
        Assert.AreEqual(24 * 1024, b.Observe(500, 6_000_000, 900, 600, jam));
        for (int i = 0; i < 5; i++) b.Observe(1000 + i * 500, 600_000, 450, 200, jam);
        Assert.IsTrue(b.Weak);
        var clean = new ScrcpyStreamPressure.Window(0, 0, 6_000_000, 24);
        for (int i = 0; i < 2; i++) b.Observe(3500 + i * 500, 6_000_000, 120, 0, clean);
        Assert.AreEqual(24 * 1024, b.Current);
        for (int i = 0; i < 16; i++) b.Observe(4500 + i * 500, 6_000_000, 120, 0, clean);
        Assert.IsFalse(b.Weak);
        Assert.AreEqual(b.Opening, b.Current);
        Assert.IsTrue(new ScrcpyVideoBudget(1_800_000, 120, true, false, b.Proven).Opening is > 98304 and <= 196608);
        Assert.IsTrue(new ScrcpyVideoBudget(1_800_000, 120, true, true, b.Proven).Opening <= 48 * 1024);
    }

    [TestMethod]
    public void ConstrainedTrafficCanReopenWithoutImaginaryThroughput()
    {
        var b = new ScrcpyVideoBudget(6_000_000, 120, true, false, 0);
        var idle = new ScrcpyStreamPressure.Window(0, 0, 100_000, 8);
        b.Observe(0, 6_000_000, 650, 500, idle with { BacklogMs = 600 });
        for (int i = 0; i < 6; i++) b.Observe(500L * (i + 1), 6_000_000, 120, 0, idle);
        Assert.AreEqual(24 * 1024, b.Current);
        for (int i = 0; i < 24; i++)
        {
            var bps = System.Math.Min(6_000_000L, b.Current * 8000L / 150L);
            b.Observe(3500L + i * 500L, 6_000_000, 120, 0, idle with { ReceivedBps = bps });
            if (i < 2) Assert.AreEqual(24 * 1024, b.Current);
        }
        Assert.AreEqual(b.Opening, b.Current);
        Assert.IsTrue(b.Proven is >= 3_000_000 and <= 5_242_880);
        Assert.AreEqual(96 * 1024, new ScrcpyVideoBudget(6_000_000, 120, true, false, 3_000_000).Opening);
    }

    [TestMethod]
    public void WeakOpusHintIsLocalScopedAndExpiresWithoutOverwritingManualAudio()
    {
        var p = new ScrcpyProfile { Name = "Phone", ConnectionMode = ScrcpyConnectionMode.SshTunnel, AudioEnabled = true };
        var device = new ScrcpyDeviceProbe("phone", false, 8, System.Array.Empty<string>(), 65);
        var hints = new ScrcpyReconnectHints();
        hints.Remember(p, device, 4, 0, weak: true);
        Assert.AreEqual(64_000, hints.Resolve(p, device, 10).EffectiveProfile.AudioBitRate);
        Assert.AreEqual(96_000, hints.Resolve(p with { AudioBitRate = 96_000 }, device, 20).EffectiveProfile.AudioBitRate);
        var fast = device with { RttMs = 12 };
        Assert.AreEqual(ScrcpyAdaptivePolicy.Resolve(p, fast), hints.Resolve(p, fast, 30));
        Assert.AreEqual(128_000, hints.Resolve(p, device, 300_000).EffectiveProfile.AudioBitRate);
        Assert.AreEqual(128_000, p.AudioBitRate);
    }

    [TestMethod]
    public void VirtualViewportMatchesAndroidUnderEachCap()
    {
        var hw = new ScrcpyDeviceProbe("qcom", false, 8, new[] { "c2.qti.avc.encoder" }, 15);
        var sw = new ScrcpyDeviceProbe("redroid", false, 2, new[] { "OMX.google.h264.encoder" }, 50);
        Assert.AreEqual("640x960/249", ScrcpyResolutionPlanner.Plan(640, 960, hw, 1920, null, true)!.Spec);
        Assert.AreEqual("480x960/200", ScrcpyResolutionPlanner.Plan(480, 3000, sw, 960, null, true)!.Spec);
        Assert.AreEqual("720x480/200", ScrcpyResolutionPlanner.Plan(3000, 480, sw, 720, null, true)!.Spec);
    }

    [TestMethod]
    public void LiveTrafficGetsBoundedGraceAndCreditIsBounded()
    {
        var p = new ScrcpyStreamPressure();
        Assert.IsFalse(p.ControlTimedOut(9500, 9500, 0));
        Assert.IsTrue(p.ControlTimedOut(10_000, 10_000, 0));
        p.Received(10_100, 0, 800);
        Assert.IsFalse(p.ControlTimedOut(10_500, 10_500, 0));
        Assert.IsTrue(p.ControlTimedOut(12_000, 12_000, 0));
        Assert.IsFalse(p.ControlTimedOut(13_000, 13_000, 1));
        Assert.IsTrue(p.ControlTimedOut(16_000, 16_000, 2));
        Assert.IsFalse(p.ControlTimedOut(60_000, 0, 2));
        Assert.AreEqual(24 * 1024, ScrcpyStreamPressure.VideoCredit(500_000, 50));
        Assert.AreEqual(24 * 1024, ScrcpyStreamPressure.VideoCredit(900_000, 90));
        Assert.AreEqual(40_500, ScrcpyStreamPressure.VideoCredit(1_800_000, 90));
        Assert.AreEqual(12 * 1024, ScrcpyStreamPressure.AudioCredit(128_000, 90));
        Assert.AreEqual(76_800, ScrcpyStreamPressure.AudioCredit(1_536_000, 200));
        Assert.AreEqual(150_000, ScrcpyStreamPressure.VideoCredit(6_000_000, 100));
        Assert.AreEqual(256 * 1024, ScrcpyStreamPressure.VideoCredit(100_000_000, 9999));
    }

    [TestMethod]
    public void DecodeTwentyMillisecondsOfOpusWithoutAnAudioDevice()
    {
        using var decoder = OpusCodecFactory.CreateDecoder(48000, 2);
        byte[] silence = { 0xf8, 0xff, 0xfe };
        var decoded = ScrcpyAudioPlayer.DecodeOpus(decoder, silence);
        Assert.AreEqual(960 * 2 * sizeof(short), decoded.Length);
    }
}

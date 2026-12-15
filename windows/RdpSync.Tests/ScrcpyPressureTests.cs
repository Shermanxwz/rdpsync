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
    private static ScrcpyRuntimeAdaptiveMonitor Monitor(int tier) =>
        new(tier, ScrcpyAdaptivePolicy.HardwareTiers.Count, ScrcpyAdaptivePolicy.HardwareTiers);

    private static AdaptiveSample Tick(long time, long rtt = -1, long pending = 0, bool touching = false,
        ScrcpyStreamPressure.Window traffic = default, bool recent = false) =>
        new(time, 24, 30, rtt, 5, traffic.ReceivedBps / 8, IsInteractiveActive: touching,
            PendingMs: pending, Traffic: traffic, RecentInput: recent);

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
    public void StockStreamBoundsBackpressureAndRecoversFullCredit()
    {
        Assert.AreEqual(75_000, ScrcpyStreamPressure.LiveCredit(100_000, 4_000_000, 500_000));
        Assert.AreEqual(80_000, ScrcpyStreamPressure.LiveCredit(100_000, 4_000_000, 3_200_000));
        Assert.AreEqual(100_000, ScrcpyStreamPressure.LiveCredit(100_000, 4_000_000, 8_000_000));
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
        for (var i = 71; i <= 99; i++) m.Evaluate(Tick(i * 500, 25, recent: true));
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
        for (var i = 1; i <= 60; i++) m.Evaluate(Tick(i * 500, 25));
        Assert.AreEqual(3, m.CurrentTierIndex);
        for (var i = 61; i <= 68; i++) m.Evaluate(Tick(i * 500, 750));
        Assert.AreEqual(4, m.CurrentTierIndex);
        for (var i = 69; i <= 180; i++) m.Evaluate(Tick(i * 500, 25));
        Assert.AreEqual(4, m.CurrentTierIndex);
        for (var i = 181; i <= 190; i++) m.Evaluate(Tick(i * 500, 25));
        Assert.AreEqual(3, m.CurrentTierIndex);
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

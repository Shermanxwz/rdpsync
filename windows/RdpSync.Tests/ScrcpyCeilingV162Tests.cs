// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Buffers.Binary;
using System.IO;
using System.Threading;
using _1RM.Service.Scrcpy;
using _1RM.Service.Scrcpy.Protocol;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace RdpSync.Tests;

[TestClass]
public class ScrcpyCeilingV162Tests
{
    [TestMethod]
    public void ControlDispatcher_CoalescesTrailingMovesAndPreservesBarriers()
    {
        using var gate = new ManualResetEventSlim(false);
        using var firstWriteStarted = new ManualResetEventSlim(false);
        var captured = new MemoryStream();
        var batchCalls = 0;

        using (var dispatcher = new ScrcpyControlDispatcher(
                   (buf, off, len) =>
                   {
                       if (Interlocked.Increment(ref batchCalls) == 1)
                       {
                           firstWriteStarted.Set();
                           gate.Wait(TimeSpan.FromSeconds(3));
                       }
                       lock (captured)
                       {
                           captured.Write(buf, off, len);
                       }
                   },
                   peerMaxData: 4096))
        {
            dispatcher.EnqueueControl(ScrcpyControlWriter.EncodeRotateDevice());
            Assert.IsTrue(firstWriteStarted.Wait(TimeSpan.FromSeconds(3)));
            Assert.IsFalse(dispatcher.Flush(25), "An in-progress write is not flushed.");

            dispatcher.EnqueueControl(ScrcpyControlWriter.EncodeInjectTouchEvent(0, 1L, 10, 10, 720, 1280, 1.0f));
            dispatcher.EnqueueTouchMove(1L, ScrcpyControlWriter.EncodeInjectTouchEvent(2, 1L, 20, 20, 720, 1280, 1.0f));
            dispatcher.EnqueueTouchMove(1L, ScrcpyControlWriter.EncodeInjectTouchEvent(2, 1L, 30, 30, 720, 1280, 1.0f));
            dispatcher.EnqueueTouchMove(1L, ScrcpyControlWriter.EncodeInjectTouchEvent(2, 1L, 40, 40, 720, 1280, 1.0f));
            dispatcher.EnqueueTouchMove(2L, ScrcpyControlWriter.EncodeInjectTouchEvent(2, 2L, 100, 200, 720, 1280, 1.0f));
            dispatcher.EnqueueTouchMove(2L, ScrcpyControlWriter.EncodeInjectTouchEvent(2, 2L, 150, 250, 720, 1280, 1.0f));
            dispatcher.EnqueueControl(ScrcpyControlWriter.EncodeInjectTouchEvent(1, 1L, 40, 40, 720, 1280, 0.0f));

            gate.Set();
            Assert.IsTrue(dispatcher.Flush(3000));
            Assert.IsTrue(dispatcher.MovesCoalesced >= 3, $"Expected >=3 coalesced moves, got {dispatcher.MovesCoalesced}");
        }

        var bytes = captured.ToArray();
        // 1B rotate + 4 * 32B touch events (DOWN, latest MOVE p1, latest MOVE p2, UP) = 129B
        Assert.AreEqual(1 + 4 * 32, bytes.Length);
        Assert.AreEqual(ScrcpyControlWriter.TypeRotateDevice, bytes[0]);

        // Event 0: DOWN p1 x=10
        Assert.AreEqual(ScrcpyControlWriter.TypeInjectTouchEvent, bytes[1]);
        Assert.AreEqual(0, bytes[2]);
        Assert.AreEqual(1L, BinaryPrimitives.ReadInt64BigEndian(bytes.AsSpan(3, 8)));
        Assert.AreEqual(10, BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(11, 4)));

        // Event 1: latest MOVE p1 x=40
        Assert.AreEqual(2, bytes[1 + 32 + 1]);
        Assert.AreEqual(1L, BinaryPrimitives.ReadInt64BigEndian(bytes.AsSpan(1 + 32 + 2, 8)));
        Assert.AreEqual(40, BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(1 + 32 + 10, 4)));

        // Event 2: latest MOVE p2 x=150
        Assert.AreEqual(2, bytes[1 + 64 + 1]);
        Assert.AreEqual(2L, BinaryPrimitives.ReadInt64BigEndian(bytes.AsSpan(1 + 64 + 2, 8)));
        Assert.AreEqual(150, BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(1 + 64 + 10, 4)));

        // Event 3: UP p1 pressure=0
        Assert.AreEqual(1, bytes[1 + 96 + 1]);
        Assert.AreEqual((ushort)0, BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(1 + 96 + 22, 2)));
    }

    [TestMethod]
    public void AdaptiveProbe_ParsesUhidAndWmMetrics_AndServerOptionsIncludeLowLatencyFlags()
    {
        const string rawProbe =
            "qcom\n__SEP__\n0\n__SEP__\n8\n__SEP__\nc2.qti.avc.encoder\n__SEP__\n1\n__SEP__\n"
            + "Physical size: 1080x2400\nOverride size: 720x1600\n__WM__\nPhysical density: 440\nOverride density: 320\n";

        var probe = ScrcpyAdaptivePolicy.ParseProbeOutput(rawProbe, rttMs: 18);
        Assert.IsTrue(probe.UhidAvailable);
        Assert.IsFalse(probe.IsSoftwareOnly);
        Assert.IsNotNull(probe.DisplayMetrics);
        Assert.AreEqual(1080, probe.DisplayMetrics.PhysicalWidth);
        Assert.AreEqual(2400, probe.DisplayMetrics.PhysicalHeight);
        Assert.AreEqual(720, probe.DisplayMetrics.OverrideWidth);
        Assert.AreEqual(1600, probe.DisplayMetrics.OverrideHeight);
        Assert.AreEqual(440, probe.DisplayMetrics.PhysicalDpi);
        Assert.AreEqual(320, probe.DisplayMetrics.OverrideDpi);

        var noUhid = ScrcpyAdaptivePolicy.ParseProbeOutput(
            "redroid\n__SEP__\n0\n__SEP__\n2\n__SEP__\nOMX.google.h264.encoder\n__SEP__\n0\n__SEP__\n",
            rttMs: 45);
        Assert.IsFalse(noUhid.UhidAvailable);
        Assert.IsTrue(noUhid.IsSoftwareOnly);

        var profile = new ScrcpyProfile { Name = "Test", VideoSource = ScrcpyVideoSource.Display };
        var cmd = ScrcpyServerOptions.BuildLaunchCommand(profile, scid: "1234abcd");
        StringAssert.Contains(cmd, "downsize_on_error=true");
        StringAssert.Contains(cmd, "video_codec_options=i-frame-interval=2");
        Assert.IsFalse(cmd.Contains("flex_display=true", StringComparison.Ordinal));

        var virtualProfile = profile with { NewDisplayEnabled = true, NewDisplaySpec = "720x1280/320" };
        var virtualCmd = ScrcpyServerOptions.BuildLaunchCommand(virtualProfile, scid: "1234abcd");
        StringAssert.Contains(virtualCmd, "new_display=720x1280/320");
        StringAssert.Contains(virtualCmd, "flex_display=true");
    }

    [DataTestMethod]
    [DataRow(500, 60)]
    [DataRow(3000, 22)]
    public void RuntimeAdaptiveMonitor_RespectsStaticGuardDowngradeAndUpgradeCooldown(int sampleMs, int windows)
    {
        // Same production constrained ladder as Android. Include both the actual cadence
        // and the old sparse fixture, without counting delayed wall time as healthy video.
        var ladder = ScrcpyAdaptivePolicy.SoftwareConstrainedTiers;
        var monitor = new ScrcpyRuntimeAdaptiveMonitor(0, ladder.Count, ladder);

        // 1. Static screen (0 FPS, <8KB/s, normal RTT) must NEVER trigger downgrade
        for (var i = 1; i <= 6; i++)
        {
            var dec = monitor.Evaluate(new AdaptiveSample(i * 2000L, VideoFps: 0.0, TargetFps: 30.0, ControlRttMs: 25, DecodeLatencyMs: 0.0, BytesPerSec: 1200));
            Assert.AreEqual(AdaptiveActionKind.Hold, dec.Action);
        }
        Assert.AreEqual(0, monitor.CurrentTierIndex);

        // 2. Five consecutive RTT-congested windows (>= 350ms) -> downgrade to tier 1
        long downTs = 0;
        AdaptiveMonitorDecision down = new(AdaptiveActionKind.Hold, 0, string.Empty);
        for (var i = 1; i <= 5; i++)
        {
            downTs = 18_000L + i * 3_000L;
            down = monitor.Evaluate(new AdaptiveSample(downTs, 12, 30, 400, 15, 200_000));
            if (i < 5) Assert.AreEqual(AdaptiveActionKind.Hold, down.Action);
        }
        Assert.AreEqual(AdaptiveActionKind.Downgrade, down.Action);
        Assert.AreEqual(1, down.TargetTierIndex);

        // 3. Sustained healthy windows + 30s cooldown -> upgrade back to tier 0
        var upgraded = false;
        for (var i = 1; i <= windows; i++)
        {
            var ts = downTs + i * (long)sampleMs;
            var dec = monitor.Evaluate(new AdaptiveSample(ts, VideoFps: 25, TargetFps: 25, ControlRttMs: 25, DecodeLatencyMs: 8.0, BytesPerSec: 250_000, Traffic: new(0, 0, 2_000_000, 12)));
            if (dec.Action == AdaptiveActionKind.Upgrade)
            {
                Assert.IsTrue(ts - downTs >= ScrcpyRuntimeAdaptiveMonitor.UpgradeCooldownMs);
                Assert.AreEqual(0, dec.TargetTierIndex);
                upgraded = true;
                break;
            }
        }
        Assert.IsTrue(upgraded, "Expected upgrade back to tier 0 after sustained healthy windows + cooldown.");
    }

    [TestMethod]
    public void ResolutionPlanner_RespectsAspectRatioPixelBudgetAlignmentAndLosslessRestore()
    {
        var metrics = new ScrcpyDisplayMetrics(1080, 2400, 440);
        var swProbe = new ScrcpyDeviceProbe("redroid", false, 2, new[] { "OMX.google.h264.encoder" }, 50);
        var swPlan = ScrcpyResolutionPlanner.Plan(2560, 1440, swProbe, tierMaxSize: 1280, metrics, useVirtualDisplay: false);
        Assert.IsNotNull(swPlan);
        Assert.AreEqual(0, swPlan.Width % 16);
        Assert.AreEqual(0, swPlan.Height % 16);
        Assert.IsTrue(swPlan.Width * swPlan.Height <= ScrcpyResolutionPlanner.ConstrainedSoftwareMaxPixels);
        Assert.IsTrue(swPlan.Dpi is >= ScrcpyResolutionPlanner.MinDpi and <= ScrcpyResolutionPlanner.MaxDpi);
        Assert.IsTrue(swPlan.Width > swPlan.Height);

        var hwProbe = new ScrcpyDeviceProbe("qcom", false, 8, new[] { "c2.qti.avc.encoder" }, 10);
        var hwPlan = ScrcpyResolutionPlanner.Plan(3840, 2160, hwProbe, tierMaxSize: 1920, metrics, useVirtualDisplay: true);
        Assert.IsNotNull(hwPlan);
        Assert.AreEqual(1920, hwPlan.Width);
        Assert.AreEqual(0, hwPlan.Width % 16);
        Assert.AreEqual(0, hwPlan.Height % 16);
        Assert.IsTrue(hwPlan.UseVirtualDisplay);

        // Lossless restore without prior override -> reset
        var resetCmd = ScrcpyResolutionPlanner.BuildRestoreWmCommand(metrics);
        StringAssert.Contains(resetCmd, "wm size reset");
        StringAssert.Contains(resetCmd, "wm density reset");

        // Lossless restore with prior override -> restore exact prior override
        var withOverride = metrics with { OverrideWidth = 900, OverrideHeight = 1600, OverrideDpi = 300 };
        var restoreCmd = ScrcpyResolutionPlanner.BuildRestoreWmCommand(withOverride);
        StringAssert.Contains(restoreCmd, "wm size 900x1600");
        StringAssert.Contains(restoreCmd, "wm density 300");
    }

    [TestMethod]
    public void ProfileCodec_RoundTripsAdaptiveResolution_AndDefaultsFalseForLegacyJson()
    {
        var profile = new ScrcpyProfile
        {
            Name = "Cloud Phone",
            ConnectionMode = ScrcpyConnectionMode.SshTunnel,
            SshHost = "example.invalid",
            SshUsername = "admin",
            QualityPreset = ScrcpyQualityPreset.Auto,
            AdaptiveResolution = true,
        };
        var encoded = ScrcpyProfileCodec.Encode(new[] { profile });
        StringAssert.Contains(encoded, "\"adaptiveResolution\":true");

        var decoded = ScrcpyProfileCodec.Decode(encoded);
        Assert.AreEqual(1, decoded.Count);
        Assert.IsTrue(decoded[0].AdaptiveResolution);

        var legacyJson = encoded.Replace(",\"adaptiveResolution\":true", string.Empty, StringComparison.Ordinal);
        var legacyDecoded = ScrcpyProfileCodec.Decode(legacyJson);
        Assert.AreEqual(1, legacyDecoded.Count);
        Assert.IsFalse(legacyDecoded[0].AdaptiveResolution);
    }
}

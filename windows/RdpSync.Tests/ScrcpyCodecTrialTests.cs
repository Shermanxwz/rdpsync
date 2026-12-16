// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.IO;
using _1RM.Service.Scrcpy;
using _1RM.Service.Scrcpy.Media;
using _1RM.Service.Scrcpy.Protocol;
using static _1RM.Service.Scrcpy.Protocol.ScrcpyCodecTrial;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace RdpSync.Tests;

[TestClass]
public sealed class ScrcpyCodecTrialTests
{
    private readonly ScrcpyProfile _profile = new() { Name = "test" };
    private readonly ScrcpyDeviceProbe _probe = new("test", false, 8, new[] { "c2.vendor.hevc.encoder" }, 95,
        DisplayMetrics: new ScrcpyDisplayMetrics(1080, 1920, 400));

    [TestMethod]
    public void AdvertisedHevcOnlyEnablesMeasurement()
    {
        var target = GetTarget(_profile, _probe, _profile)!;
        Assert.AreEqual(1080, target.Width);
        Assert.IsNull(GetTarget(_profile, _probe with { IsQemu = true }, _profile));
        Assert.IsNull(GetTarget(_profile, _probe with { VideoEncoders = new[] { "c2.android.hevc.encoder" } }, _profile));
        Assert.IsNull(GetTarget(_profile with { QualityPreset = ScrcpyQualityPreset.Custom }, _probe, _profile));
        var history = new History();
        Assert.IsFalse(history.Approved(target, 0));
        Assert.IsTrue(history.Reserve(target, 1));
        Assert.IsFalse(history.Reserve(target, 2));
        history.Accept(target, 1);
        Assert.IsTrue(history.Approved(target, 3));
        Assert.IsFalse(history.Approved(target with { Id = "other" }, 3));
        Assert.IsFalse(history.Approved(target with { Height = 1280 }, 3));
        Assert.IsFalse(history.Approved(target, 1_800_001));
        history.Reject(target, 5);
        history.Accept(target, 1);
        Assert.IsFalse(history.Approved(target, 6));
    }

    [TestMethod]
    public void OneSlowComponentOrLongTailVetoesHevc()
    {
        var baseline = new Timing(5500, 8000);
        Assert.IsTrue(Qualifies(baseline, baseline, baseline, new Timing(6000, 9000)));
        Assert.IsFalse(Qualifies(baseline, baseline, new Timing(8000, 9000), new Timing(2000, 3000)));
        Assert.IsFalse(Qualifies(baseline, baseline, baseline, new Timing(5100, 22000)));
        Assert.IsFalse(Qualifies(baseline, baseline, new Timing(0, 0), baseline));
        var slow = new Timing(11000, 11500);
        Assert.IsFalse(Qualifies(slow, slow, slow, slow));
    }

    [TestMethod]
    public void DecodeActualSampleAndExcludeMissingHardware()
    {
        var text = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "codec-vectors.txt"));
        var target = new Target("fixture", "test", 480, 800);
        var clips = Parse(text, target)!;
        Assert.AreEqual(2, clips.Length);
        Assert.IsNull(Parse(text.Replace("hevc 1", "hevc 0"), target));
        Assert.IsNull(Parse(text.Replace("480", "640"), target));
        Assert.IsNull(Parse(text + text, target));
        Assert.IsNull(Parse(new string('x', 70001), target));
        Assert.IsNull(ScrcpyCodecSampler.Decode(target, clips[0], () => false));
        var avc = ScrcpyCodecSampler.Decode(target, clips[0], () => true);
        Assert.IsNotNull(avc, "The production AVC decoder must emit the synthetic sample.");
        Console.WriteLine($"AVC timing: {avc}");
        if (!MediaFoundationVideoDecoder.HasHardwareHevcDecoder())
        {
            Console.WriteLine("HEVC hardware unavailable. AUTO stays on AVC.");
            return;
        }
        Assert.IsTrue(MediaFoundationVideoDecoder.IsHevcDecoderAvailable());
        var hevc = ScrcpyCodecSampler.Decode(target, clips[1], () => true);
        Assert.IsNotNull(hevc);
        Console.WriteLine($"HEVC timing: {hevc}");
    }
}

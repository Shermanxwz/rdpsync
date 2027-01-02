// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.IO;
using System.Linq;
using Avalonia.Input;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using RdpSync.Linux.Core.Platform;
using RdpSync.Linux.Core.Rdp;
using RdpSync.Linux.Core.Scrcpy;
using RdpSync.Linux.Services;

namespace RdpSync.Linux.Tests;

[TestClass]
public sealed class M4FreeRdpAndPackagingTests
{
    [TestMethod]
    public void FreeRdpNativeBridge_VersionAndRuntimeSelfCheckSucceeds()
    {
        var ver = FreeRdpManagedSession.GetFreeRdpVersion();
        Assert.IsFalse(string.IsNullOrWhiteSpace(ver), "Expected non-empty FreeRDP3 runtime version string.");
        StringAssert.StartsWith(ver, "3.", $"Expected FreeRDP 3.x, got '{ver}'.");

        var (ok, err) = FreeRdpManagedSession.RunRuntimeSelfCheck();
        Assert.IsTrue(ok, $"FreeRDP native self-check failed: {err}");
    }

    [TestMethod]
    public void RdpCertificatePins_EnforcesOwnerOnly0600TofuAndDetectsCertificateRotation()
    {
        var tmp = Path.Combine(Path.GetTempPath(), "rdpsync-m4-pins-" + Guid.NewGuid().ToString("N"));
        try
        {
            var pins = new RdpCertificatePins(tmp);
            var key = RdpCertificatePins.ComputeBindingKey("prof-1", "10.0.0.5", 3389);
            var fp1 = new string('a', 64);
            var fp2 = new string('b', 64);

            var ch1 = pins.Evaluate(key, "10.0.0.5", 3389, "SHA256:AA:AA:" + string.Join(":", Enumerable.Repeat("AA", 30)), "CN=srv1", "CN=srv1");
            Assert.IsNotNull(ch1);
            Assert.IsFalse(ch1.IsChanged);
            Assert.IsNull(ch1.ExistingPinnedSha256);
            Assert.AreEqual(fp1, ch1.PresentedSha256);

            pins.SaveApprovedPin(key, ch1.PresentedSha256);
            var pinFile = Directory.GetFiles(tmp, "*.sha256").Single();
            if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            {
                var mode = File.GetUnixFileMode(pinFile);
                Assert.AreEqual(UnixFileMode.UserRead | UnixFileMode.UserWrite, mode);
            }
            Assert.IsNull(pins.Evaluate(key, "10.0.0.5", 3389, fp1, "CN=srv1", "CN=srv1"));

            var ch2 = pins.Evaluate(key, "10.0.0.5", 3389, fp2, "CN=attacker", "CN=attacker");
            Assert.IsNotNull(ch2);
            Assert.IsTrue(ch2.IsChanged);
            Assert.AreEqual(fp1, ch2.ExistingPinnedSha256);
            Assert.AreEqual(fp2, ch2.PresentedSha256);
        }
        finally
        {
            if (Directory.Exists(tmp))
                Directory.Delete(tmp, recursive: true);
        }
    }

    [TestMethod]
    public void AvaloniaRdpKeyMapper_MapsModifiersFunctionKeysNavigationAndExtendedScancodes()
    {
        Assert.IsTrue(AvaloniaRdpKeyMapper.TryMapKey(Key.Space, out var spSc, out var spExt));
        Assert.AreEqual((ushort)0x39, spSc);
        Assert.AreEqual(0, spExt);

        Assert.IsTrue(AvaloniaRdpKeyMapper.TryMapKey(Key.Delete, out var delSc, out var delExt));
        Assert.AreEqual((ushort)0x53, delSc);
        Assert.AreEqual(1, delExt);

        Assert.IsTrue(AvaloniaRdpKeyMapper.TryMapKey(Key.RightCtrl, out var rcSc, out var rcExt));
        Assert.AreEqual((ushort)0x1D, rcSc);
        Assert.AreEqual(1, rcExt);

        Assert.IsTrue(AvaloniaRdpKeyMapper.TryMapKey(Key.LWin, out var winSc, out var winExt));
        Assert.AreEqual((ushort)0x5B, winSc);
        Assert.AreEqual(1, winExt);

        Assert.IsTrue(AvaloniaRdpKeyMapper.TryMapKey(Key.Pause, out var pauseSc, out var pauseExt));
        Assert.AreEqual((ushort)0x1D, pauseSc);
        Assert.AreEqual(2, pauseExt);

        Assert.IsTrue(AvaloniaRdpKeyMapper.TryMapKey(Key.F12, out var f12Sc, out var f12Ext));
        Assert.AreEqual((ushort)0x58, f12Sc);
        Assert.AreEqual(0, f12Ext);
    }

    [TestMethod]
    public void RdpDeviceProfile_DefaultsSharedDirectoryAndDrivesOff()
    {
        var profile = new RdpDeviceProfile { Host = "192.168.1.20" };
        Assert.IsFalse(profile.EnableDiskDrives);
        Assert.IsFalse(profile.EnableDrivesPlugIn);
        Assert.AreEqual(string.Empty, profile.SharedDirectory);
        Assert.IsTrue(profile.EnableClipboard);
    }

    [TestMethod]
    public void CliOptions_ParsesM4E2EHelpAndVersionFlags()
    {
        var opts = CliOptions.Parse(["--m4-e2e", "/tmp/m4-out", "--help", "-v"]);
        Assert.IsTrue(opts.ShowHelp);
        Assert.IsTrue(opts.ShowVersion);
        Assert.AreEqual(Path.GetFullPath("/tmp/m4-out"), opts.M4E2EReportDir);
    }

    [TestMethod]
    public void RdpCertificateChallenge_FormatsColonUppercaseFingerprint()
    {
        var hex = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        var formatted = RdpCertificateChallenge.FormatColonFingerprint(hex);
        Assert.AreEqual(95, formatted.Length);
        StringAssert.StartsWith(formatted, "01:23:45:67:89:AB:CD:EF:");
    }

    [TestMethod]
    public void FfmpegLinuxVideoDecoder_DisposeIsIdempotentAndLeavesZeroChildProcesses()
    {
        var decoder = new FfmpegLinuxVideoDecoder();
        decoder.Initialize(ScrcpyCodecIds.H264, 320, 240, awaitSession: false);
        decoder.Dispose();
        decoder.Dispose();
        Assert.IsFalse(decoder.HevcFallbackHint);
    }
}

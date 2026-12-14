// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.IO;
using System.Linq;
using _1RM.Service.Scrcpy;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace RdpSync.Tests;

[TestClass]
public sealed class ScrcpyProfileCodecTests
{
    private static readonly string IdA = "11111111-1111-1111-1111-111111111111";
    private static readonly string IdB = "22222222-2222-2222-2222-222222222222";
    private static readonly string LinkedSshId = "33333333-3333-3333-3333-333333333333";

    [TestMethod]
    public void RoundTrip_AllModesAndAndroidWave1JsonContract()
    {
        var sshProfile = new ScrcpyProfile
        {
            Id = IdB,
            Name = "Cloud Android (Redroid)",
            Group = "Cloud",
            SortOrder = 1,
            ConnectionMode = ScrcpyConnectionMode.SshTunnel,
            LinkedSshProfileId = LinkedSshId,
            RemoteAdbHost = "127.0.0.1",
            RemoteAdbPort = 5555,
            VideoSource = ScrcpyVideoSource.Display,
            QualityPreset = ScrcpyQualityPreset.Balanced1080p,
            VideoCodec = ScrcpyVideoCodec.H264,
            NewDisplayEnabled = true,
            NewDisplaySpec = "1280x720/240",
            AudioEnabled = true,
            AudioCodec = ScrcpyAudioCodec.Opus,
            AudioSource = ScrcpyAudioSource.Output,
            InputMode = ScrcpyInputMode.Uhid,
            DisplayScaleMode = ScrcpyDisplayScaleMode.Fill,
        };

        var cameraTcpProfile = new ScrcpyProfile
        {
            Id = IdA,
            Name = "Pixel Back Cam",
            Group = "Local",
            SortOrder = 0,
            ConnectionMode = ScrcpyConnectionMode.Tcp,
            AdbHost = "192.168.1.42",
            AdbPort = 5555,
            VideoSource = ScrcpyVideoSource.Camera,
            QualityPreset = ScrcpyQualityPreset.Custom,
            VideoCodec = ScrcpyVideoCodec.H265,
            MaxSize = 1920,
            MaxFps = 30,
            VideoBitRate = 6_000_000,
            CameraFacing = ScrcpyCameraFacing.Back,
            CameraId = "0",
            CameraSize = "1920x1080",
            CameraFps = 30,
            CameraHighSpeed = false,
            AudioEnabled = true,
            AudioCodec = ScrcpyAudioCodec.Raw,
            AudioSource = ScrcpyAudioSource.Mic,
        };

        var json = ScrcpyProfileCodec.Encode(new[] { sshProfile, cameraTcpProfile });
        Assert.IsTrue(json.Contains("\"format\":\"rdpsync-scrcpy-profiles\"", StringComparison.Ordinal));
        Assert.IsTrue(json.Contains("\"schema\":1", StringComparison.Ordinal));
        Assert.IsTrue(json.Contains("\"connectionMode\":\"ssh_tunnel\"", StringComparison.Ordinal));
        Assert.IsTrue(json.Contains("\"videoSource\":\"camera\"", StringComparison.Ordinal));

        var decoded = ScrcpyProfileCodec.Decode(json);
        Assert.AreEqual(2, decoded.Count);
        // Canonical sort by (SortOrder, Id)
        Assert.AreEqual(IdA, decoded[0].Id);
        Assert.AreEqual(IdB, decoded[1].Id);
        Assert.AreEqual(cameraTcpProfile, decoded[0]);
        Assert.AreEqual(sshProfile, decoded[1]);
    }

    [TestMethod]
    public void Decode_RejectsDuplicateKeysAndInvalidSchema()
    {
        var dupJson = "{\"format\":\"rdpsync-scrcpy-profiles\",\"format\":\"rdpsync-scrcpy-profiles\",\"schema\":1,\"profiles\":[]}";
        Assert.ThrowsException<FormatException>(() => ScrcpyProfileCodec.Decode(dupJson));

        var badSchema = "{\"format\":\"rdpsync-scrcpy-profiles\",\"schema\":99,\"profiles\":[]}";
        Assert.ThrowsException<FormatException>(() => ScrcpyProfileCodec.Decode(badSchema));
    }

    [TestMethod]
    public void LocalScrcpyProfiles_AtomicUpsertAndDelete()
    {
        var dir = Path.Combine(Path.GetTempPath(), "rdpsync-scrcpy-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new LocalScrcpyProfiles(dir);
            Assert.AreEqual(0, store.LoadAll().Count);

            var p1 = new ScrcpyProfile
            {
                Id = IdA,
                Name = "Phone USB",
                ConnectionMode = ScrcpyConnectionMode.Usb,
                UsbSerial = "R5CT123456A",
            };
            store.Upsert(p1);
            Assert.AreEqual(1, store.LoadAll().Count);
            Assert.AreEqual("R5CT123456A", store.LoadAll()[0].UsbSerial);

            store.Delete(IdA);
            Assert.AreEqual(0, store.LoadAll().Count);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }
}

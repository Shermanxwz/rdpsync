// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.IO;
using System.Text.RegularExpressions;
using _1RM.Service.Scrcpy;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;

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
            AdbHost = "127.0.0.1",
            AdbPort = 5555,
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
            TurnScreenOff = true,
            Remembered = true,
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
            RemoteAdbHost = "192.168.1.42",
            RemoteAdbPort = 5555,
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
        Assert.IsTrue(json.Contains("\"turnScreenOff\":true", StringComparison.Ordinal));
        Assert.IsTrue(json.Contains("\"remembered\":true", StringComparison.Ordinal));

        var decoded = ScrcpyProfileCodec.Decode(json);
        Assert.AreEqual(2, decoded.Count);
        Assert.AreEqual(IdA, decoded[0].Id);
        Assert.AreEqual(IdB, decoded[1].Id);
        Assert.AreEqual(cameraTcpProfile, decoded[0]);
        Assert.AreEqual(sshProfile, decoded[1]);
        foreach (var flag in new[] { true, false })
        {
            var old = JObject.Parse(json);
            old["profiles"]![1]!["localImeTakeover"] = flag;
            var upgraded = ScrcpyProfileCodec.Decode(old.ToString());
            Assert.AreEqual(sshProfile, upgraded[1]);
            Assert.IsFalse(ScrcpyProfileCodec.Encode(upgraded).Contains("localImeTakeover", StringComparison.Ordinal));
        }
    }

    [TestMethod]
    public void CrossPlatform_AndroidGoldenFixture_DecodesAndReEncodesStrictlyForAndroid()
    {
        // Authentic Android ScrcpyProfileWire.kt JSON (no group, no remoteAdbHost, no empty optional strings)
        const string androidGoldenJson = """
            {
              "format": "rdpsync-scrcpy-profiles",
              "schema": 1,
              "profiles": [
                {
                  "id": "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee",
                  "name": "OVH Redroid 13",
                  "sortOrder": 0,
                  "connectionMode": "ssh_tunnel",
                  "adbHost": "127.0.0.1",
                  "adbPort": 5555,
                  "linkedSshProfileId": "33333333-3333-3333-3333-333333333333",
                  "sshPort": 22,
                  "sshAuthMethod": "password",
                  "videoSource": "display",
                  "qualityPreset": "balanced_1080p",
                  "videoCodec": "h264",
                  "maxSize": 1920,
                  "videoBitRate": 8000000,
                  "maxFps": 60,
                  "displayId": 0,
                  "newDisplayEnabled": false,
                  "cameraFacing": "back",
                  "cameraHighSpeed": false,
                  "audioEnabled": true,
                  "audioCodec": "opus",
                  "audioSource": "output",
                  "audioDup": false,
                  "audioBitRate": 128000,
                  "clipboardAutosync": true,
                  "stayAwake": true,
                  "turnScreenOff": true,
                  "powerOffOnClose": false,
                  "showTouches": false,
                  "inputMode": "inject",
                  "displayScaleMode": "fit",
                  "remembered": true
                },
                {
                  "id": "bbbbbbbb-cccc-dddd-eeee-ffffffffffff",
                  "name": "USB Pixel 9",
                  "sortOrder": 1,
                  "connectionMode": "usb",
                  "adbHost": "127.0.0.1",
                  "adbPort": 5555,
                  "usbSerial": "R5CT999999X",
                  "sshPort": 22,
                  "sshAuthMethod": "password",
                  "videoSource": "display",
                  "qualityPreset": "original",
                  "videoCodec": "h265",
                  "maxSize": 0,
                  "videoBitRate": 16000000,
                  "maxFps": 60,
                  "displayId": 0,
                  "newDisplayEnabled": true,
                  "newDisplaySpec": "1280x720/240",
                  "cameraFacing": "back",
                  "cameraHighSpeed": false,
                  "audioEnabled": true,
                  "audioCodec": "opus",
                  "audioSource": "playback",
                  "audioDup": true,
                  "audioBitRate": 128000,
                  "clipboardAutosync": true,
                  "stayAwake": true,
                  "turnScreenOff": false,
                  "powerOffOnClose": true,
                  "showTouches": true,
                  "inputMode": "uhid",
                  "displayScaleMode": "fill",
                  "remembered": false
                }
              ]
            }
            """;

        var decoded = ScrcpyProfileCodec.Decode(androidGoldenJson);
        Assert.AreEqual(2, decoded.Count);
        Assert.AreEqual("OVH Redroid 13", decoded[0].Name);
        Assert.AreEqual("127.0.0.1", decoded[0].AdbHost);
        Assert.AreEqual("127.0.0.1", decoded[0].RemoteAdbHost);
        Assert.IsTrue(decoded[0].TurnScreenOff);
        Assert.IsTrue(decoded[0].Remembered);
        Assert.AreEqual("R5CT999999X", decoded[1].UsbSerial);
        Assert.IsTrue(decoded[1].AudioDup);

        // Re-encode from Windows and verify every Android ScrcpyProfileWire.kt regex & omission rule
        var exported = ScrcpyProfileCodec.Encode(decoded);
        var root = JObject.Parse(exported);
        var arr = (JArray)root["profiles"]!;
        var uuidRegex = new Regex(@"^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$");
        var hostRegex = new Regex(@"^[A-Za-z0-9:.\-]{1,253}$");
        var displaySpecRegex = new Regex(@"^[0-9]{2,4}x[0-9]{2,4}(?:/[0-9]{2,4})?$");

        foreach (JObject row in arr)
        {
            Assert.IsTrue(uuidRegex.IsMatch(row["id"]!.Value<string>()!));
            Assert.IsTrue(hostRegex.IsMatch(row["adbHost"]!.Value<string>()!), "adbHost must satisfy Android hostRegex");
            Assert.IsNull(row["remoteAdbHost"], "remoteAdbHost must not be emitted on wire");
            // Optional string fields must be omitted rather than serialized as ""
            foreach (var optKey in new[] { "usbSerial", "linkedSshProfileId", "sshHost", "sshUsername", "newDisplaySpec", "cameraId", "cameraSize", "group" })
            {
                if (row.TryGetValue(optKey, out var tok))
                    Assert.IsFalse(string.IsNullOrEmpty(tok.Value<string>()), $"Optional field '{optKey}' must not be empty string.");
            }
            if (row.TryGetValue("newDisplaySpec", out var specTok))
                Assert.IsTrue(displaySpecRegex.IsMatch(specTok.Value<string>()!));
        }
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

    [TestMethod]
    public void QualityPresetAuto_RoundTripsCleanlyOnWire()
    {
        var autoProfile = new ScrcpyProfile
        {
            Id = IdA,
            Name = "Auto Phone",
            ConnectionMode = ScrcpyConnectionMode.Tcp,
            AdbHost = "10.0.0.5",
            QualityPreset = ScrcpyQualityPreset.Auto,
        };
        var json = ScrcpyProfileCodec.Encode(new[] { autoProfile });
        Assert.IsTrue(json.Contains("\"qualityPreset\":\"auto\"", StringComparison.Ordinal));
        var decoded = ScrcpyProfileCodec.Decode(json);
        Assert.AreEqual(1, decoded.Count);
        Assert.AreEqual(ScrcpyQualityPreset.Auto, decoded[0].QualityPreset);
    }
}

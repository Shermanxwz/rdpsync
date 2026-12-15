// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Buffers.Binary;
using System.IO;
using System.Text;
using _1RM.Service.Scrcpy;
using _1RM.Service.Scrcpy.Protocol;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace RdpSync.Tests;

[TestClass]
public sealed class ScrcpyProtocolV51Tests
{
    [TestMethod]
    public void LargerTextUsesOnePasteAndClipboardAccountsForUtf8Bytes()
    {
        using var memory = new MemoryStream();
        var writer = new ScrcpyControlWriter(memory);
        var shortText = new string('a', ScrcpyControlWriter.MaxInjectTextBytes);
        Assert.IsFalse(writer.InjectTextOrUnicode(shortText));
        Assert.AreEqual(ScrcpyControlWriter.TypeInjectText, memory.ToArray()[0]);
        memory.SetLength(0);
        var longText = shortText + "Z";
        Assert.IsTrue(writer.InjectTextOrUnicode(longText));
        var paste = memory.ToArray();
        Assert.AreEqual(ScrcpyControlWriter.TypeSetClipboard, paste[0]);
        Assert.AreEqual((byte)1, paste[9]);
        Assert.AreEqual(longText, Encoding.UTF8.GetString(paste, 14, paste.Length - 14));
        var boundary = "中😊" + new string('a', ScrcpyControlWriter.MaxClipboardBytes - 7);
        Assert.IsTrue(ScrcpyControlWriter.FitsClipboard(boundary));
        Assert.IsFalse(ScrcpyControlWriter.FitsClipboard(boundary + "a"));
    }

    [TestMethod]
    public void ServerOptions_CameraModeKeepsControlTrue()
    {
        var profile = new ScrcpyProfile
        {
            Id = "66666666-6666-6666-6666-666666666666",
            Name = "Back Camera",
            ConnectionMode = ScrcpyConnectionMode.Tcp,
            AdbHost = "192.168.1.9",
            VideoSource = ScrcpyVideoSource.Camera,
            CameraFacing = ScrcpyCameraFacing.Back,
            CameraSize = "1920x1080",
            CameraFps = 30,
            AudioEnabled = true,
            AudioCodec = ScrcpyAudioCodec.Raw,
            AudioSource = ScrcpyAudioSource.Mic,
        };
        var cmd = ScrcpyServerOptions.BuildLaunchCommand(profile, "1a2b3c4d", controlEnabled: true);
        Assert.IsTrue(cmd.Contains("com.genymobile.scrcpy.Server 5.1", StringComparison.Ordinal));
        Assert.IsTrue(cmd.Contains("cleanup=false", StringComparison.Ordinal));
        Assert.IsFalse(cmd.Contains("send_codec_meta=", StringComparison.Ordinal));
        Assert.IsTrue(cmd.Contains("video_source=camera", StringComparison.Ordinal));
        Assert.IsTrue(cmd.Contains("control=true", StringComparison.Ordinal));
        Assert.IsTrue(cmd.Contains("camera_facing=back", StringComparison.Ordinal));
        Assert.IsTrue(cmd.Contains("camera_size=1920x1080", StringComparison.Ordinal));

        var queryCmd = ScrcpyServerOptions.BuildQueryCommand("list_apps");
        Assert.IsTrue(queryCmd.Contains("cleanup=false", StringComparison.Ordinal));
        Assert.IsTrue(queryCmd.Contains("list_apps=true", StringComparison.Ordinal));
    }

    [TestMethod]
    public void PacketReader_ParsesSessionNoPayloadConfigAndKeyframe()
    {
        using var ms = new MemoryStream();

        // 1. v5.1 Session Change Header (12 bytes total, NO payload): bit 31 = session, bit 0 = isClientResize
        var sess = new byte[12];
        BinaryPrimitives.WriteInt32BigEndian(sess.AsSpan(0, 4), unchecked((int)0x80000001));
        BinaryPrimitives.WriteInt32BigEndian(sess.AsSpan(4, 4), 1080);
        BinaryPrimitives.WriteInt32BigEndian(sess.AsSpan(8, 4), 2400);
        ms.Write(sess);

        // 2. Config packet
        var cfgPayload = new byte[] { 0x00, 0x00, 0x00, 0x01, 0x67, 0x42 };
        var cfgHdr = new byte[12];
        BinaryPrimitives.WriteUInt64BigEndian(cfgHdr.AsSpan(0, 8), ScrcpyPacketReader.PacketFlagConfig);
        BinaryPrimitives.WriteInt32BigEndian(cfgHdr.AsSpan(8, 4), cfgPayload.Length);
        ms.Write(cfgHdr);
        ms.Write(cfgPayload);

        // 3. KeyFrame packet with PTS = 123456 us
        var framePayload = new byte[] { 0x00, 0x00, 0x00, 0x01, 0x65, 0x88, 0x84 };
        var frameHdr = new byte[12];
        BinaryPrimitives.WriteUInt64BigEndian(frameHdr.AsSpan(0, 8), ScrcpyPacketReader.PacketFlagKeyFrame | 123456UL);
        BinaryPrimitives.WriteInt32BigEndian(frameHdr.AsSpan(8, 4), framePayload.Length);
        ms.Write(frameHdr);
        ms.Write(framePayload);

        ms.Position = 0;
        var reader = new ScrcpyPacketReader(ms);

        var p1 = reader.ReadNext() as ScrcpyPacket.Session;
        Assert.IsNotNull(p1);
        Assert.IsTrue(p1.IsClientResize);
        Assert.AreEqual(1080, p1.Width);
        Assert.AreEqual(2400, p1.Height);

        var p2 = reader.ReadNext() as ScrcpyPacket.Config;
        Assert.IsNotNull(p2);
        CollectionAssert.AreEqual(cfgPayload, p2.Data);

        var p3 = reader.ReadNext() as ScrcpyPacket.Frame;
        Assert.IsNotNull(p3);
        Assert.IsTrue(p3.IsKeyFrame);
        Assert.AreEqual(123456L, p3.PtsUs);
        CollectionAssert.AreEqual(framePayload, p3.Data);

        Assert.IsNull(reader.ReadNext());
    }

    [TestMethod]
    public void ControlWriter_SerializesV51MessagesByteExact()
    {
        // ResizeDisplay: strictly 5 bytes (1B type=21 + 2B uint16 w + 2B uint16 h)
        using (var ms = new MemoryStream())
        {
            var writer = new ScrcpyControlWriter(ms);
            writer.ResizeDisplay(1280, 720);
            var bytes = ms.ToArray();
            Assert.AreEqual(5, bytes.Length);
            Assert.AreEqual(ScrcpyControlWriter.TypeResizeDisplay, bytes[0]);
            Assert.AreEqual((ushort)1280, BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(1, 2)));
            Assert.AreEqual((ushort)720, BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(3, 2)));
        }

        // InjectScrollEvent: [-16, 16] / 16 -> signed 16-bit fixed point
        using (var ms = new MemoryStream())
        {
            var writer = new ScrcpyControlWriter(ms);
            writer.InjectScrollEvent(500, 800, 1080, 2400, hScroll: 0f, vScroll: -8f);
            var bytes = ms.ToArray();
            Assert.AreEqual(21, bytes.Length);
            Assert.AreEqual(ScrcpyControlWriter.TypeInjectScrollEvent, bytes[0]);
            Assert.AreEqual((short)0, BinaryPrimitives.ReadInt16BigEndian(bytes.AsSpan(13, 2)));
            Assert.AreEqual((short)-16384, BinaryPrimitives.ReadInt16BigEndian(bytes.AsSpan(15, 2)));
        }

        // StartApp: 1-byte UTF-8 length prefix
        using (var ms = new MemoryStream())
        {
            var writer = new ScrcpyControlWriter(ms);
            writer.StartApp("com.android.settings");
            var bytes = ms.ToArray();
            Assert.AreEqual(2 + "com.android.settings".Length, bytes.Length);
            Assert.AreEqual(ScrcpyControlWriter.TypeStartApp, bytes[0]);
            Assert.AreEqual((byte)"com.android.settings".Length, bytes[1]);
        }

        // InjectTextOrUnicode: ASCII -> INJECT_TEXT, Chinese -> SET_CLIPBOARD(paste=true)
        using (var msAscii = new MemoryStream())
        using (var msUni = new MemoryStream())
        {
            var wAscii = new ScrcpyControlWriter(msAscii);
            Assert.IsFalse(wAscii.InjectTextOrUnicode("Hello 123"));
            Assert.AreEqual(ScrcpyControlWriter.TypeInjectText, msAscii.ToArray()[0]);

            var wUni = new ScrcpyControlWriter(msUni);
            Assert.IsTrue(wUni.InjectTextOrUnicode("你好 Android 🚀", sequence: 77L));
            var uniBytes = msUni.ToArray();
            Assert.AreEqual(ScrcpyControlWriter.TypeSetClipboard, uniBytes[0]);
            Assert.AreEqual(77L, BinaryPrimitives.ReadInt64BigEndian(uniBytes.AsSpan(1, 8)));
            Assert.AreEqual((byte)1, uniBytes[9]); // paste = true
        }
    }

    [TestMethod]
    public void DeviceMessageReader_AndInfoParsers_WorkCorrectly()
    {
        using var ms = new MemoryStream();
        var textBytes = Encoding.UTF8.GetBytes("synced-clip");
        ms.WriteByte(ScrcpyDeviceMessageReader.TypeClipboard);
        var lenBuf = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(lenBuf, textBytes.Length);
        ms.Write(lenBuf);
        ms.Write(textBytes);
        ms.Position = 0;

        var reader = new ScrcpyDeviceMessageReader(ms);
        var clip = reader.ReadNext() as ScrcpyDeviceMessage.Clipboard;
        Assert.IsNotNull(clip);
        Assert.AreEqual("synced-clip", clip.Text);

        var cams = ScrcpyInfoParsers.ParseCameras("    --camera-id=0 (back, 1920x1080, fps=[30, 60])");
        Assert.AreEqual(1, cams.Count);
        Assert.AreEqual("0", cams[0].Id);
        Assert.AreEqual("back", cams[0].Facing);
        Assert.AreEqual(2, cams[0].Fps.Count);

        var apps = ScrcpyInfoParsers.ParseApps(" * Settings           com.android.settings\n - Termux             com.termux");
        Assert.AreEqual(2, apps.Count);
        Assert.IsTrue(apps[0].IsSystem);
        Assert.AreEqual("com.termux", apps[1].PackageName);
    }

    [TestMethod]
    public void AdaptivePolicy_ResolvesRedroidSoftEncoderAndPhysicalHardwareTiers()
    {
        var autoProfile = new ScrcpyProfile
        {
            Id = "77777777-7777-7777-7777-777777777777",
            Name = "OVH Redroid 13",
            ConnectionMode = ScrcpyConnectionMode.SshTunnel,
            SshHost = "hk.example.test",
            SshUsername = "root",
            QualityPreset = ScrcpyQualityPreset.Auto,
            VideoCodec = ScrcpyVideoCodec.H265,
            AudioEnabled = true,
        };

        // 1. Authentic OVH 2-core redroid13 probe output -> H.264, 1280 cap, 30fps, 3Mbps, audio disabled
        const string redroidProbe =
            "redroid\n__SEP__\n\n__SEP__\n2\n__SEP__\n"
            + "/vendor/etc/media_codecs.xml:OMX.redroid.h264.encoder\n"
            + "/vendor/etc/media_codecs_google_audio.xml:OMX.google.aac.encoder\n"
            + "/vendor/etc/media_codecs_google_video.xml:OMX.google.h264.decoder\n"
            + "/vendor/etc/media_codecs_google_video.xml:OMX.google.h264.encoder\n";
        var dRedroid = ScrcpyAdaptivePolicy.Resolve(autoProfile, redroidProbe, rttMs: 52);
        Assert.IsTrue(dRedroid.IsAdaptiveApplied);
        Assert.IsTrue(dRedroid.IsSoftwareOnly);
        Assert.AreEqual(ScrcpyVideoCodec.H264, dRedroid.EffectiveProfile.VideoCodec);
        Assert.AreEqual(1280, dRedroid.EffectiveProfile.MaxSize);
        Assert.AreEqual(30, dRedroid.EffectiveProfile.MaxFps);
        Assert.AreEqual(2_500_000, dRedroid.EffectiveProfile.VideoBitRate);
        Assert.IsFalse(dRedroid.EffectiveProfile.AudioEnabled);

        // 2. Physical phone with Qualcomm hardware encoder on LAN (8ms) -> 1920, 60fps, 10Mbps, audio preserved
        const string hwPhoneProbe =
            "qcom\n__SEP__\n0\n__SEP__\n8\n__SEP__\n"
            + "c2.qti.avc.encoder\n"
            + "c2.android.avc.encoder\n";
        var dLan = ScrcpyAdaptivePolicy.Resolve(autoProfile, hwPhoneProbe, rttMs: 8);
        Assert.IsTrue(dLan.IsAdaptiveApplied);
        Assert.IsFalse(dLan.IsSoftwareOnly);
        Assert.AreEqual(1920, dLan.EffectiveProfile.MaxSize);
        Assert.AreEqual(60, dLan.EffectiveProfile.MaxFps);
        Assert.AreEqual(10_000_000, dLan.EffectiveProfile.VideoBitRate);
        Assert.IsTrue(dLan.EffectiveProfile.AudioEnabled);

        // 3. Physical phone on HK-SG WAN (50ms) -> 1280, 45fps, 3.5Mbps
        var dWan = ScrcpyAdaptivePolicy.Resolve(autoProfile, hwPhoneProbe, rttMs: 50);
        Assert.AreEqual(1280, dWan.EffectiveProfile.MaxSize);
        Assert.AreEqual(45, dWan.EffectiveProfile.MaxFps);
        Assert.AreEqual(3_500_000, dWan.EffectiveProfile.VideoBitRate);

        // 4. Physical phone on high-latency cellular (120ms) -> 960, 30fps, 1.8Mbps
        var dHighRtt = ScrcpyAdaptivePolicy.Resolve(autoProfile, hwPhoneProbe, rttMs: 120);
        Assert.AreEqual(960, dHighRtt.EffectiveProfile.MaxSize);
        Assert.AreEqual(30, dHighRtt.EffectiveProfile.MaxFps);
        Assert.AreEqual(1_800_000, dHighRtt.EffectiveProfile.VideoBitRate);

        // 5. Explicit Custom preset bypasses Auto adaptation completely
        var customProfile = autoProfile with { QualityPreset = ScrcpyQualityPreset.Custom, MaxFps = 45, VideoBitRate = 5_000_000 };
        var dCustom = ScrcpyAdaptivePolicy.Resolve(customProfile, redroidProbe, rttMs: 52);
        Assert.IsFalse(dCustom.IsAdaptiveApplied);
        Assert.AreEqual(45, dCustom.EffectiveProfile.MaxFps);
        Assert.AreEqual(5_000_000, dCustom.EffectiveProfile.VideoBitRate);
    }
}

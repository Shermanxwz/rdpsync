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
}

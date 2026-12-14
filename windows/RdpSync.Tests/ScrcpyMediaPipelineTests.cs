// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.IO;
using System.Text;
using _1RM.Service.Scrcpy.Media;
using _1RM.Service.Scrcpy.Protocol;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace RdpSync.Tests;

[TestClass]
public sealed class ScrcpyMediaPipelineTests
{
    [TestMethod]
    public void ConvertNv12ToBgra32_ProducesExpectedWhiteAndBlackPixels()
    {
        const int w = 4;
        const int h = 2;
        var nv12 = new byte[w * h + w * (h / 2)];
        // Pure studio-swing white: Y=235, U=128, V=128
        for (var i = 0; i < w * h; i++) nv12[i] = 235;
        for (var i = w * h; i < nv12.Length; i++) nv12[i] = 128;

        var bgra = new byte[w * h * 4];
        MediaFoundationVideoDecoder.ConvertNv12ToBgra32(nv12, w, h, w, bgra);

        for (var p = 0; p < w * h; p++)
        {
            Assert.IsTrue(bgra[p * 4 + 0] >= 250, "B channel should be near 255");
            Assert.IsTrue(bgra[p * 4 + 1] >= 250, "G channel should be near 255");
            Assert.IsTrue(bgra[p * 4 + 2] >= 250, "R channel should be near 255");
            Assert.AreEqual((byte)255, bgra[p * 4 + 3]);
        }

        // Studio-swing black: Y=16, U=128, V=128
        for (var i = 0; i < w * h; i++) nv12[i] = 16;
        MediaFoundationVideoDecoder.ConvertNv12ToBgra32(nv12, w, h, w, bgra);
        Assert.AreEqual((byte)0, bgra[0]);
        Assert.AreEqual((byte)0, bgra[1]);
        Assert.AreEqual((byte)0, bgra[2]);
        Assert.AreEqual((byte)255, bgra[3]);
    }

    [TestMethod]
    public void Mp4Recorder_SplitsAnnexBAndWritesValidFtypMdatMoovContainer()
    {
        var path = Path.Combine(Path.GetTempPath(), $"rdpsync-mp4-test-{Guid.NewGuid():N}.mp4");
        try
        {
            var spsPps = new byte[]
            {
                0x00, 0x00, 0x00, 0x01, 0x67, 0x42, 0xC0, 0x1F, 0xDA, 0x01,
                0x00, 0x00, 0x00, 0x01, 0x68, 0xCE, 0x3C, 0x80,
            };
            var nals = ScrcpyMp4Recorder.SplitAnnexBNalUnits(spsPps);
            Assert.AreEqual(2, nals.Count);
            Assert.AreEqual((byte)0x67, nals[0][0]);
            Assert.AreEqual((byte)0x68, nals[1][0]);

            var idr = new byte[] { 0x00, 0x00, 0x00, 0x01, 0x65, 0x88, 0x84, 0x21, 0xA0 };
            var pFrame = new byte[] { 0x00, 0x00, 0x01, 0x41, 0x9A, 0x22, 0x33 };

            using (var recorder = new ScrcpyMp4Recorder(path, 1080, 1920, ScrcpyCodecIds.H264))
            {
                recorder.Start();
                recorder.WriteConfig(spsPps);
                recorder.WriteFrame(new ScrcpyPacket.Frame(0L, true, idr));
                recorder.WriteFrame(new ScrcpyPacket.Frame(33_333L, false, pFrame));
                Assert.AreEqual(2, recorder.FrameCount);
                recorder.Finish();
            }

            Assert.IsTrue(File.Exists(path));
            var bytes = File.ReadAllBytes(path);
            Assert.IsTrue(bytes.Length > 200);
            var ascii = Encoding.ASCII.GetString(bytes);
            Assert.IsTrue(ascii.Contains("ftyp", StringComparison.Ordinal));
            Assert.IsTrue(ascii.Contains("mdat", StringComparison.Ordinal));
            Assert.IsTrue(ascii.Contains("moov", StringComparison.Ordinal));
            Assert.IsTrue(ascii.Contains("avcC", StringComparison.Ordinal));
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [TestMethod]
    public void AudioPlayer_MuteToggleAndDisposeAreSafe()
    {
        using var player = new ScrcpyAudioPlayer();
        Assert.IsFalse(player.IsMuted);
        player.IsMuted = true;
        Assert.IsTrue(player.IsMuted);
        // Safe no-op if not started or on headless CI runner without audio device
        player.WritePcm16(new byte[1920]);
    }
}

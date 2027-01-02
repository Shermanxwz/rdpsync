// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Concentus;
using Concentus.Enums;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using RdpSync.Linux.Core.Platform;
using RdpSync.Linux.Core.Scrcpy;
using RdpSync.Linux.Core.Security;

namespace RdpSync.Linux.Tests;

[TestClass]
public sealed class M3ScrcpyAndMediaTests
{
    [TestMethod]
    public void AdbProtocol_HeaderEncodingChecksumDelayedAckAndSmartSocketFraming()
    {
        var payload = Encoding.UTF8.GetBytes("host::features=shell_v2,delayed_ack\0");
        var msg = new AdbMessage(AdbProtocol.A_CNXN, AdbProtocol.A_VERSION, AdbProtocol.DefaultMaxData, payload);
        var hdrBytes = msg.EncodeHeader();
        Assert.AreEqual(24, hdrBytes.Length);

        var parsed = AdbProtocol.ParseHeader(hdrBytes);
        Assert.AreEqual(AdbProtocol.A_CNXN, parsed.Command);
        Assert.AreEqual(AdbProtocol.A_VERSION, parsed.Arg0);
        Assert.AreEqual(AdbProtocol.DefaultMaxData, parsed.Arg1);
        Assert.AreEqual(payload.Length, parsed.DataLength);
        Assert.AreEqual(AdbProtocol.Checksum(payload), parsed.DataCrc32);
        Assert.AreEqual(unchecked(AdbProtocol.A_CNXN ^ -1), parsed.Magic);

        Assert.IsTrue(AdbProtocol.ParsePeerSupportsDelayedAck("device::features=shell_v2,stat_v2,delayed_ack;prop=1"));
        Assert.IsFalse(AdbProtocol.ParsePeerSupportsDelayedAck("device::features=shell_v2"));

        var smart = AdbHostBridgeClient.FormatSmartSocketRequest("host:transport:R5CT12345");
        Assert.AreEqual("0018host:transport:R5CT12345", Encoding.ASCII.GetString(smart));

        var devs = AdbHostBridgeClient.ParseDevicesOutput(
            "List of devices attached\n" +
            "R5CT12345   device usb:1-2 product:dm3q model:SM_S9180 device:dm3q transport_id:4\n" +
            "192.168.1.8:5555 unauthorized transport_id:7\n");
        Assert.AreEqual(2, devs.Count);
        Assert.AreEqual("R5CT12345", devs[0].Serial);
        Assert.AreEqual("device", devs[0].State);
        Assert.AreEqual("SM_S9180", devs[0].Model);
        Assert.AreEqual("unauthorized", devs[1].State);
    }

    [TestMethod]
    public void AdbKeyStore_PersistsEncryptedRsa2048AndSignsAospAuthTokens()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "rdpsync-adbkey-" + Guid.NewGuid().ToString("N"));
        try
        {
            var paths = RdpSyncPaths.Create(tempRoot);
            var protector = new LinuxSecretProtector(paths, allowLibSecret: false);
            var store = new AdbKeyStore(paths, protector);

            byte[] pub1;
            var token = new byte[20];
            RandomNumberGenerator.Fill(token);
            byte[] sig1;

            using (var kp1 = store.GetOrCreate("linux@rdpsync"))
            {
                pub1 = kp1.AdbPublicKeyPayload();
                sig1 = kp1.SignAuthToken(token);
                Assert.IsTrue(kp1.VerifyAuthTokenSignature(token, sig1));
            }

            Assert.IsTrue(File.Exists(store.KeyFilePath));
            var rawOnDisk = Encoding.Latin1.GetString(File.ReadAllBytes(store.KeyFilePath));
            Assert.IsFalse(rawOnDisk.Contains("linux@rdpsync", StringComparison.Ordinal));

            using (var kp2 = store.GetOrCreate("linux@rdpsync"))
            {
                CollectionAssert.AreEqual(pub1, kp2.AdbPublicKeyPayload());
                Assert.IsTrue(kp2.VerifyAuthTokenSignature(token, sig1));
            }
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    [TestMethod]
    public void ScrcpyPacketReaderAndDeviceMessageReader_ParsesSessionConfigFrameClipboardAndAck()
    {
        using var videoStream = new MemoryStream();
        var buf12 = new byte[12];

        // 1. Session change packet (bit 63 set => 12 bytes, no payload)
        BinaryPrimitives.WriteInt32BigEndian(buf12.AsSpan(0, 4), unchecked((int)0x80000001));
        BinaryPrimitives.WriteInt32BigEndian(buf12.AsSpan(4, 4), 816);
        BinaryPrimitives.WriteInt32BigEndian(buf12.AsSpan(8, 4), 544);
        videoStream.Write(buf12);

        // 2. Config packet (bit 62 set)
        var spsPps = new byte[] { 0, 0, 0, 1, 0x67, 0x42, 0, 0, 0, 1, 0x68, 0xCE };
        BinaryPrimitives.WriteUInt64BigEndian(buf12.AsSpan(0, 8), ScrcpyPacketReader.PacketFlagConfig);
        BinaryPrimitives.WriteInt32BigEndian(buf12.AsSpan(8, 4), spsPps.Length);
        videoStream.Write(buf12);
        videoStream.Write(spsPps);

        // 3. Keyframe packet (bit 61 set + pts = 33333)
        var idr = new byte[] { 0, 0, 0, 1, 0x65, 0x88, 0x84 };
        BinaryPrimitives.WriteUInt64BigEndian(buf12.AsSpan(0, 8), ScrcpyPacketReader.PacketFlagKeyFrame | 33333UL);
        BinaryPrimitives.WriteInt32BigEndian(buf12.AsSpan(8, 4), idr.Length);
        videoStream.Write(buf12);
        videoStream.Write(idr);

        videoStream.Position = 0;
        var reader = new ScrcpyPacketReader(videoStream);

        var p1 = reader.ReadNext() as ScrcpyPacket.Session;
        Assert.IsNotNull(p1);
        Assert.IsTrue(p1.IsClientResize);
        Assert.AreEqual(816, p1.Width);
        Assert.AreEqual(544, p1.Height);

        var p2 = reader.ReadNext() as ScrcpyPacket.Config;
        Assert.IsNotNull(p2);
        CollectionAssert.AreEqual(spsPps, p2.Data);

        var p3 = reader.ReadNext() as ScrcpyPacket.Frame;
        Assert.IsNotNull(p3);
        Assert.IsTrue(p3.IsKeyFrame);
        Assert.AreEqual(33333L, p3.PtsUs);
        CollectionAssert.AreEqual(idr, p3.Data);
        Assert.IsNull(reader.ReadNext());

        // Device message reader: Clipboard + AckClipboard
        using var devStream = new MemoryStream();
        var clipBytes = Encoding.UTF8.GetBytes("远端手机剪贴板");
        devStream.WriteByte(ScrcpyDeviceMessageReader.TypeClipboard);
        var lenBuf = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(lenBuf, clipBytes.Length);
        devStream.Write(lenBuf);
        devStream.Write(clipBytes);

        devStream.WriteByte(ScrcpyDeviceMessageReader.TypeAckClipboard);
        var seqBuf = new byte[8];
        BinaryPrimitives.WriteInt64BigEndian(seqBuf, 42L);
        devStream.Write(seqBuf);

        devStream.Position = 0;
        var devReader = new ScrcpyDeviceMessageReader(devStream);
        var m1 = devReader.ReadNext() as ScrcpyDeviceMessage.Clipboard;
        Assert.IsNotNull(m1);
        Assert.AreEqual("远端手机剪贴板", m1.Text);
        var m2 = devReader.ReadNext() as ScrcpyDeviceMessage.AckClipboard;
        Assert.IsNotNull(m2);
        Assert.AreEqual(42L, m2.Sequence);
    }

    [TestMethod]
    public void ScrcpyControlWriterAndDispatcher_EncodesV51ControlsVideoTuneAndCoalescesTouchMovesAcrossBarriers()
    {
        var touchDown = ScrcpyControlWriter.EncodeInjectTouchEvent(0, -1L, 240, 480, 480, 968, 1.0f, 1, 1);
        Assert.AreEqual(32, touchDown.Length);
        Assert.AreEqual(ScrcpyControlWriter.TypeInjectTouchEvent, touchDown[0]);

        var keyEnter = ScrcpyControlWriter.EncodeInjectKeycode(0, 66, 0, 0);
        Assert.AreEqual(14, keyEnter.Length);
        Assert.AreEqual(66, BinaryPrimitives.ReadInt32BigEndian(keyEnter.AsSpan(2, 4)));

        var tune = ScrcpyControlWriter.EncodeVideoTune(2_500_000, 1280, 30);
        Assert.AreEqual(8, tune.Length);
        Assert.AreEqual(0x70, tune[0]);
        Assert.AreEqual(2_500_000, BinaryPrimitives.ReadInt32BigEndian(tune.AsSpan(1, 4)));
        Assert.AreEqual(1280, BinaryPrimitives.ReadUInt16BigEndian(tune.AsSpan(5, 2)));
        Assert.AreEqual(30, tune[7]);

        // Test move coalescing vs barrier preservation in ScrcpyControlDispatcher
        var flushed = new List<byte>();
        var holdGate = new System.Threading.ManualResetEventSlim(false);
        int callIdx = 0;

        using (var dispatcher = new ScrcpyControlDispatcher((buf, off, cnt) =>
        {
            if (callIdx++ == 0)
                holdGate.Wait(1000);
            lock (flushed)
                flushed.AddRange(buf.AsSpan(off, cnt).ToArray());
        }, moveMinIntervalMs: 50))
        {
            // Trigger initial barrier write that holds worker briefly while we enqueue moves + UP barrier
            dispatcher.EnqueueControl(touchDown);
            for (int y = 450; y >= 250; y -= 50)
            {
                dispatcher.EnqueueTouchMove(-1L,
                    ScrcpyControlWriter.EncodeInjectTouchEvent(2, -1L, 240, y, 480, 968, 1.0f, 0, 1));
            }
            var touchUp = ScrcpyControlWriter.EncodeInjectTouchEvent(1, -1L, 240, 200, 480, 968, 0.0f, 1, 0);
            dispatcher.EnqueueControl(touchUp);

            holdGate.Set();
            Assert.IsTrue(dispatcher.Flush(1500));
            Assert.IsTrue(dispatcher.MovesCoalesced >= 3);
        }

        // Exactly 3 touch packets must have been delivered in order: DOWN (480) -> latest MOVE (250) -> UP (200)
        Assert.AreEqual(32 * 3, flushed.Count);
        Assert.AreEqual(0, flushed[1]); // DOWN
        Assert.AreEqual(2, flushed[32 + 1]); // Coalesced MOVE
        Assert.AreEqual(250, BinaryPrimitives.ReadInt32BigEndian(flushed.ToArray().AsSpan(32 + 14, 4)));
        Assert.AreEqual(1, flushed[64 + 1]); // UP barrier
    }

    [TestMethod]
    public void ScrcpyAdaptivePolicyAndRuntimeMonitor_ResolvesTiersAndCutsBitRateOnCongestion()
    {
        var probeRaw = string.Join("\n", [
            "redroid",
            ScrcpyAdaptivePolicy.ProbeSeparator,
            "0",
            ScrcpyAdaptivePolicy.ProbeSeparator,
            "4",
            ScrcpyAdaptivePolicy.ProbeSeparator,
            "c2.android.avc.encoder",
            ScrcpyAdaptivePolicy.ProbeSeparator,
            "0",
            ScrcpyAdaptivePolicy.ProbeSeparator,
            "Physical size: 1080x2400\n__WM__\nPhysical density: 420",
        ]);
        var probe = ScrcpyAdaptivePolicy.ParseProbeOutput(probeRaw, rttMs: 95);
        Assert.IsTrue(probe.IsRedroid);
        Assert.IsTrue(probe.IsSoftwareOnly);
        Assert.IsNotNull(probe.DisplayMetrics);
        Assert.AreEqual(1080, probe.DisplayMetrics.PhysicalWidth);

        var profile = new ScrcpyProfile
        {
            Name = "Cloud Phone",
            QualityPreset = ScrcpyQualityPreset.Auto,
            ConnectionMode = ScrcpyConnectionMode.SshTunnel,
        };
        var decision = ScrcpyAdaptivePolicy.Resolve(profile, probe);
        Assert.IsTrue(decision.IsAdaptiveApplied);
        Assert.IsFalse(decision.EffectiveProfile.AudioEnabled); // Redroid auto-mutes unsupported audio

        var ladder = ScrcpyAdaptivePolicy.GetLadder(probe);
        var monitor = new ScrcpyRuntimeAdaptiveMonitor(decision.TierIndex, ladder.Count, ladder);
        int initialRate = monitor.BitRate;

        // Simulate severe growing video backlog -> immediate live bitrate cut + tier downgrade
        AdaptiveMonitorDecision lastDecision = new(AdaptiveActionKind.Hold, monitor.CurrentTierIndex, "");
        for (int step = 1; step <= 8; step++)
        {
            lastDecision = monitor.Evaluate(new AdaptiveSample(
                TimestampMs: step * 1000L,
                VideoFps: 14,
                TargetFps: 30,
                ControlRttMs: 420,
                DecodeLatencyMs: 8,
                BytesPerSec: 180_000,
                PendingMs: 650,
                Traffic: new ScrcpyStreamPressure.Window(BacklogMs: 480, GrowthMs: 85, ReceivedBps: 1_200_000, Frames: 10, ElapsedMs: 500)));
            if (lastDecision.Action == AdaptiveActionKind.Downgrade)
                break;
        }

        Assert.IsTrue(monitor.BitRate < initialRate);
        Assert.AreEqual(AdaptiveActionKind.Downgrade, lastDecision.Action);
    }

    [TestMethod]
    public void FfmpegLinuxVideoDecoder_DecodesRealH264StreamAndHandlesPortraitToLandscapeRotation()
    {
        var ffmpegExe = FfmpegLinuxVideoDecoder.ResolveFfmpegExecutable();
        Assert.IsNotNull(ffmpegExe, "FFmpeg executable must be available in Linux test environment.");

        var portraitPackets = EncodeAnnexBTestPackets(ffmpegExe, 480, 968, frameCount: 6);
        var landscapePackets = EncodeAnnexBTestPackets(ffmpegExe, 816, 544, frameCount: 6);

        var decodedFrames = new List<(int Width, int Height, int DistinctColors)>();
        using var decoder = new FfmpegLinuxVideoDecoder();
        decoder.Initialize(ScrcpyCodecIds.H264, awaitSession: true);
        decoder.FrameDecoded += frame =>
        {
            var colors = new HashSet<uint>();
            for (int i = 0; i + 3 < frame.Bgra32Buffer.Length; i += 64)
            {
                uint px = BinaryPrimitives.ReadUInt32LittleEndian(frame.Bgra32Buffer.AsSpan(i, 4));
                colors.Add(px);
            }
            decodedFrames.Add((frame.Width, frame.Height, colors.Count));
        };

        // 1. Portrait 480x968 segment
        decoder.HandleSessionChange(480, 968);
        decoder.HandleConfig(portraitPackets.Config);
        foreach (var frm in portraitPackets.Frames)
            Assert.IsTrue(decoder.DecodeFrame(frm));

        // 2. Live rotation to Landscape 816x544 segment
        decoder.HandleSessionChange(816, 544);
        decoder.HandleConfig(landscapePackets.Config);
        foreach (var frm in landscapePackets.Frames)
            Assert.IsTrue(decoder.DecodeFrame(frm));

        Assert.AreEqual(12, decodedFrames.Count);
        Assert.AreEqual((480, 968), (decodedFrames[0].Width, decodedFrames[0].Height));
        Assert.IsTrue(decodedFrames[0].DistinctColors > 50, $"Expected colorful testsrc2 frame, got {decodedFrames[0].DistinctColors} colors.");
        Assert.AreEqual((816, 544), (decodedFrames[^1].Width, decodedFrames[^1].Height));
        Assert.IsTrue(decodedFrames[^1].DistinctColors > 50);
        Assert.AreEqual(12L, decoder.Telemetry.FramesDecoded);
        Assert.AreEqual("h264", decoder.Telemetry.CodecName);
    }

    [TestMethod]
    public void FfmpegLinuxVideoDecoder_CliFallbackStreamingPipeDecodesMultiFrameIdrAndPFramesAcrossRotation()
    {
        var ffmpegExe = FfmpegLinuxVideoDecoder.ResolveFfmpegExecutable();
        Assert.IsNotNull(ffmpegExe, "FFmpeg executable must be available in Linux test environment.");

        var portraitPackets = EncodeAnnexBTestPackets(ffmpegExe, 480, 968, frameCount: 6);
        var landscapePackets = EncodeAnnexBTestPackets(ffmpegExe, 816, 544, frameCount: 6);
        Assert.IsTrue(portraitPackets.Frames[0].IsKeyFrame);
        Assert.IsTrue(portraitPackets.Frames.Skip(1).All(f => !f.IsKeyFrame), "Frames 1..5 must be P-frames.");
        Assert.IsTrue(landscapePackets.Frames[0].IsKeyFrame);
        Assert.IsTrue(landscapePackets.Frames.Skip(1).All(f => !f.IsKeyFrame), "Frames 1..5 must be P-frames.");

        var decodedFrames = new List<(int Width, int Height, int DistinctColors)>();
        int portraitPid;
        int landscapePid;

        var decoder = new FfmpegLinuxVideoDecoder(forceCliFallback: true);
        try
        {
            decoder.Initialize(ScrcpyCodecIds.H264, awaitSession: true);
            decoder.FrameDecoded += frame =>
            {
                var colors = new HashSet<uint>();
                for (int i = 0; i + 3 < frame.Bgra32Buffer.Length; i += 64)
                {
                    uint px = BinaryPrimitives.ReadUInt32LittleEndian(frame.Bgra32Buffer.AsSpan(i, 4));
                    colors.Add(px);
                }
                decodedFrames.Add((frame.Width, frame.Height, colors.Count));
            };

            // 1. Portrait 480x968 segment (1 IDR + 5 P-frames through one persistent ffmpeg pipe)
            decoder.HandleSessionChange(480, 968);
            Assert.IsTrue(decoder.IsUsingCliFallback);
            decoder.HandleConfig(portraitPackets.Config);

            Assert.IsTrue(decoder.DecodeFrame(portraitPackets.Frames[0]));
            Assert.IsNotNull(decoder.ActiveCliProcessId);
            portraitPid = decoder.ActiveCliProcessId.Value;

            for (int i = 1; i < portraitPackets.Frames.Count; i++)
            {
                Assert.IsTrue(decoder.DecodeFrame(portraitPackets.Frames[i]), $"CLI fallback failed on portrait P-frame {i}.");
                Assert.AreEqual(portraitPid, decoder.ActiveCliProcessId, "Persistent CLI pipe PID must remain stable across frames.");
            }

            // 2. Live rotation to Landscape 816x544 segment tears down portrait pipe and spawns landscape pipe
            decoder.HandleSessionChange(816, 544);
            Assert.IsFalse(Directory.Exists($"/proc/{portraitPid}"), $"Portrait ffmpeg child process {portraitPid} should have exited on rotation.");
            decoder.HandleConfig(landscapePackets.Config);

            Assert.IsTrue(decoder.DecodeFrame(landscapePackets.Frames[0]));
            Assert.IsNotNull(decoder.ActiveCliProcessId);
            landscapePid = decoder.ActiveCliProcessId.Value;
            Assert.AreNotEqual(portraitPid, landscapePid);

            for (int i = 1; i < landscapePackets.Frames.Count; i++)
            {
                Assert.IsTrue(decoder.DecodeFrame(landscapePackets.Frames[i]), $"CLI fallback failed on landscape P-frame {i}.");
                Assert.AreEqual(landscapePid, decoder.ActiveCliProcessId, "Persistent CLI pipe PID must remain stable across landscape frames.");
            }

            Assert.AreEqual(12, decodedFrames.Count);
            for (int i = 0; i < 6; i++)
            {
                Assert.AreEqual((480, 968), (decodedFrames[i].Width, decodedFrames[i].Height));
                Assert.IsTrue(decodedFrames[i].DistinctColors > 50, $"Portrait frame {i} lacked expected color detail ({decodedFrames[i].DistinctColors}).");
            }
            for (int i = 6; i < 12; i++)
            {
                Assert.AreEqual((816, 544), (decodedFrames[i].Width, decodedFrames[i].Height));
                Assert.IsTrue(decodedFrames[i].DistinctColors > 50, $"Landscape frame {i} lacked expected color detail ({decodedFrames[i].DistinctColors}).");
            }
            Assert.AreEqual(12L, decoder.Telemetry.FramesDecoded);
        }
        finally
        {
            decoder.Dispose();
        }

        Assert.IsNull(decoder.ActiveCliProcessId);
        Assert.IsFalse(Directory.Exists($"/proc/{portraitPid}"), $"Portrait ffmpeg PID {portraitPid} leaked after Dispose.");
        Assert.IsFalse(Directory.Exists($"/proc/{landscapePid}"), $"Landscape ffmpeg PID {landscapePid} leaked after Dispose.");
        Assert.AreEqual(0, CountChildFfmpegProcesses(Environment.ProcessId), "Zero child ffmpeg processes may remain after decoder Dispose.");
    }

    private static int CountChildFfmpegProcesses(int parentPid)
    {
        if (!Directory.Exists("/proc"))
            return 0;

        int count = 0;
        foreach (var dir in Directory.EnumerateDirectories("/proc"))
        {
            var name = Path.GetFileName(dir);
            if (!int.TryParse(name, out _))
                continue;

            try
            {
                var stat = File.ReadAllText(Path.Combine(dir, "stat"));
                int openParen = stat.IndexOf('(');
                int closeParen = stat.LastIndexOf(')');
                if (openParen < 0 || closeParen <= openParen)
                    continue;

                var comm = stat.Substring(openParen + 1, closeParen - openParen - 1);
                if (!string.Equals(comm, "ffmpeg", StringComparison.Ordinal))
                    continue;

                var rest = stat[(closeParen + 2)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (rest.Length >= 2 && int.TryParse(rest[1], out int ppid) && ppid == parentPid)
                    count++;
            }
            catch
            {
                // Process exited concurrently while scanning /proc.
            }
        }
        return count;
    }

    [TestMethod]
    public void LinuxPulseAudioPlayer_ConcentusOpusDecodeAndHeadlessGracefulFallback()
    {
        // Encode a 20 ms 48 kHz stereo 440 Hz tone using Concentus
        const int sampleRate = 48_000;
        const int channels = 2;
        const int frameSamples = 960; // 20 ms @ 48 kHz

        var pcmIn = new short[frameSamples * channels];
        for (int i = 0; i < frameSamples; i++)
        {
            short sample = (short)(Math.Sin(2.0 * Math.PI * 440.0 * i / sampleRate) * 14000);
            pcmIn[i * 2] = sample;
            pcmIn[i * 2 + 1] = sample;
        }

        using var encoder = OpusCodecFactory.CreateEncoder(sampleRate, channels, OpusApplication.OPUS_APPLICATION_AUDIO);
        var opusPacket = new byte[512];
        int encodedLen = encoder.Encode(pcmIn, frameSamples, opusPacket, opusPacket.Length);
        Assert.IsTrue(encodedLen > 0);
        var packetSlice = opusPacket.AsSpan(0, encodedLen).ToArray();

        // Verify direct DecodeOpus reconstructs non-zero stereo PCM
        using (var dec = OpusCodecFactory.CreateDecoder(sampleRate, channels))
        {
            var rawPcm = LinuxPulseAudioPlayer.DecodeOpus(dec, packetSlice);
            Assert.AreEqual(frameSamples * channels * 2, rawPcm.Length);
            Assert.IsTrue(rawPcm.Any(b => b != 0));
        }

        // Verify headless audio player degrades gracefully without throwing when PulseAudio is absent
        using var player = new LinuxPulseAudioPlayer();
        bool opened = player.Start(ScrcpyCodecIds.Opus, sampleRate, channels, forceHeadless: true);
        Assert.IsFalse(opened);
        Assert.IsFalse(player.IsDeviceOpen);
        Assert.IsTrue(player.IsHeadlessFallback);

        player.WriteAudioPacket(new ScrcpyPacket.Frame(0, true, packetSlice));
        player.IsMuted = true;
        player.WriteAudioPacket(new ScrcpyPacket.Frame(20_000, true, packetSlice));

        Assert.AreEqual(2L, player.PacketsProcessed);
        Assert.AreEqual(2L * frameSamples * channels * 2, player.DecodedPcmBytes);
    }

    private static (byte[] Config, List<ScrcpyPacket.Frame> Frames) EncodeAnnexBTestPackets(
        string ffmpegExe,
        int width,
        int height,
        int frameCount)
    {
        var psi = new ProcessStartInfo(ffmpegExe)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var arg in new[]
        {
            "-loglevel", "error", "-f", "lavfi", "-i",
            $"testsrc2=size={width}x{height}:rate=30", "-frames:v", frameCount.ToString(),
            "-threads", "1", "-c:v", "libx264", "-preset", "ultrafast",
            "-tune", "zerolatency", "-profile:v", "baseline",
            "-x264-params", "keyint=30:aud=1:repeat-headers=1",
            "-pix_fmt", "yuv420p", "-f", "h264", "pipe:1",
        })
        {
            psi.ArgumentList.Add(arg);
        }

        using var proc = Process.Start(psi)!;
        using var ms = new MemoryStream();
        proc.StandardOutput.BaseStream.CopyTo(ms);
        proc.WaitForExit(10_000);
        Assert.AreEqual(0, proc.ExitCode);

        var nals = ScrcpyMp4Recorder.SplitAnnexBNalUnits(ms.ToArray());
        using var cfgMs = new MemoryStream();
        var frames = new List<ScrcpyPacket.Frame>();
        var startCode = new byte[] { 0, 0, 0, 1 };

        foreach (var nal in nals)
        {
            if (nal.Length == 0) continue;
            int kind = nal[0] & 0x1F;
            if (kind is 7 or 8)
            {
                cfgMs.Write(startCode);
                cfgMs.Write(nal);
            }
            else if (kind is 1 or 5)
            {
                var au = new byte[4 + nal.Length];
                Buffer.BlockCopy(startCode, 0, au, 0, 4);
                Buffer.BlockCopy(nal, 0, au, 4, nal.Length);
                frames.Add(new ScrcpyPacket.Frame(frames.Count * 33_333L, kind == 5, au));
            }
        }

        Assert.AreEqual(frameCount, frames.Count);
        return (cfgMs.ToArray(), frames);
    }
}

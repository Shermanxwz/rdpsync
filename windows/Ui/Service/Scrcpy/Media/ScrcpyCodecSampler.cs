// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.Versioning;
using _1RM.Service.Scrcpy.Protocol;
using static _1RM.Service.Scrcpy.Protocol.ScrcpyCodecTrial;

namespace _1RM.Service.Scrcpy.Media;

[SupportedOSPlatform("windows")]
internal static class ScrcpyCodecSampler
{
    internal static bool Measure(string sample, Target target, Func<bool> idle)
    {
        var clips = Parse(sample, target);
        if (clips == null) return false;
        var avc = Decode(target, clips[0], idle);
        if (avc == null) return false;
        var hevc = Decode(target, clips[1], idle);
        return hevc != null && idle() && Qualifies(clips[0].Encode, avc, clips[1].Encode, hevc);
    }

    /// <summary>Time the production decoder through BGRA output. Account for delayed output,
    /// not just the cost of submitting the most recent compressed sample.</summary>
    internal static Timing? Decode(Target target, Clip clip, Func<bool> idle)
    {
        if (!idle()) return null;
        using var decoder = new MediaFoundationVideoDecoder();
        decoder.Initialize(clip.Codec == "hevc" ? ScrcpyCodecIds.H265 : ScrcpyCodecIds.H264, awaitSession: true);
        decoder.HandleSessionChange(target.Width, target.Height);
        decoder.HandleConfig(clip.Config);
        var times = new List<int>();
        var started = new Dictionary<long, long>();
        long submitted = 0;
        decoder.FrameDecoded += frame =>
        {
            if (frame.Width != target.Width || frame.Height != target.Height ||
                !started.Remove(frame.PtsUs, out var tick) || frame.PtsUs <= 2 * 16_667L) return;
            long extra = Math.Max(0, submitted - frame.PtsUs);
            times.Add((int)Math.Clamp(Stopwatch.GetElapsedTime(tick).TotalMicroseconds + extra, 1, 1_000_000));
        };
        for (int i = 0; i < clip.Frames.Length; i++)
        {
            if (!idle()) return null;
            submitted = (i + 1) * 16_667L;
            started[submitted] = Stopwatch.GetTimestamp();
            decoder.DecodeFrame(new ScrcpyPacket.Frame(submitted, i == 0, clip.Frames[i]));
        }
        if (times.Count < 4) return null;
        times.Sort();
        return new Timing(times[times.Count / 2], times[^1]);
    }
}

// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;

namespace _1RM.Service.Scrcpy.Protocol;

/// <summary>An encoder name enables measurement, never automatic selection on its own.</summary>
internal static class ScrcpyCodecTrial
{
    internal sealed record Target(string Id, string Hardware, int Width, int Height);
    internal sealed record Timing(int MedianUs, int TailUs);
    internal sealed record Clip(string Codec, Timing Encode, byte[] Config, byte[][] Frames);

    internal static Target? GetTarget(ScrcpyProfile profile, ScrcpyDeviceProbe probe, ScrcpyProfile launch)
    {
        if (profile.QualityPreset != ScrcpyQualityPreset.Auto || profile.VideoSource != ScrcpyVideoSource.Display ||
            profile.VideoCodec != ScrcpyVideoCodec.H264 || profile.DisplayId != 0 || probe.IsSoftwareOnly ||
            !probe.VideoEncoders.Any(name => ScrcpyAdaptivePolicy.IsHardwareVideoEncoderName(name) &&
                (name.Contains("hevc", StringComparison.OrdinalIgnoreCase) || name.Contains("h265", StringComparison.OrdinalIgnoreCase)))) return null;
        int w, h;
        if (launch.NewDisplayEnabled)
        {
            var parts = launch.NewDisplaySpec?.Split('/')[0].Split('x');
            if (parts?.Length != 2 || !int.TryParse(parts[0], out w) || !int.TryParse(parts[1], out h)) return null;
        }
        else if (probe.DisplayMetrics is { } metrics)
        {
            w = metrics.EffectiveWidth;
            h = metrics.EffectiveHeight;
        }
        else return null;
        if (w is < 160 or > 16384 || h is < 160 or > 16384) return null;
        var scale = Math.Min(1.0, 1920.0 / Math.Max(w, h));
        var width = (int)(w * scale) / 8 * 8;
        var height = (int)(h * scale) / 8 * 8;
        if (Math.Min(width, height) < 160 || width * height > 1920 * 1440) return null;
        return new Target(profile.Id, probe.Hardware, width, height);
    }

    internal static Clip[]? Parse(string text, Target target)
    {
        if (text.Length is < 1 or > 70_000) return null;
        var rows = text.Split('\n').Where(x => x.StartsWith("RDC1 ", StringComparison.Ordinal)).ToArray();
        if (rows.Length != 2) return null;
        var clips = new Clip[2];
        for (int i = 0; i < rows.Length; i++)
        {
            var fields = rows[i].TrimEnd().Split(' ', 17);
            if (fields.Length != 16 || fields[1] != (i == 0 ? "avc" : "hevc") || fields[2] != "1" ||
                !int.TryParse(fields[3], out int width) || width != target.Width ||
                !int.TryParse(fields[4], out int height) || height != target.Height ||
                !int.TryParse(fields[5], out int median) || median is < 1 or > 50_000 ||
                !int.TryParse(fields[6], out int tail) || tail < median || tail > 100_000) return null;
            byte[][] data;
            try { data = fields.Skip(7).Select(Convert.FromBase64String).ToArray(); }
            catch (FormatException) { return null; }
            if (data.Any(packet => packet.Length == 0) || data.Sum(packet => packet.Length) > 24 * 1024) return null;
            clips[i] = new Clip(fields[1], new Timing(median, tail), data[0], data[1..]);
        }
        return clips;
    }

    internal static bool Qualifies(Timing avcEnc, Timing avcDec, Timing hevcEnc, Timing hevcDec)
    {
        if (new[] { avcEnc, avcDec, hevcEnc, hevcDec }.Any(t =>
            t.MedianUs is < 1 or > 50_000 || t.TailUs < t.MedianUs || t.TailUs > 100_000)) return false;
        var total = hevcEnc.MedianUs + hevcDec.MedianUs;
        return total <= 16_667 && total <= avcEnc.MedianUs + avcDec.MedianUs + 1000 &&
            hevcEnc.MedianUs <= avcEnc.MedianUs + 1500 && hevcDec.MedianUs <= avcDec.MedianUs + 1500 &&
            hevcEnc.TailUs + hevcDec.TailUs <= 33_333 &&
            hevcEnc.TailUs + hevcDec.TailUs <= avcEnc.TailUs + avcDec.TailUs + 4000;
    }

    internal sealed class History
    {
        private readonly Dictionary<Target, (long At, bool Passed)> _entries = new();
        private bool Current(Target key, long now) =>
            _entries.TryGetValue(key, out var result) && now - result.At is >= 0 and < 1_800_000;
        internal bool Approved(Target key, long now)
        {
            lock (_entries) return Current(key, now) && _entries[key].Passed;
        }
        internal bool Reserve(Target key, long now)
        {
            lock (_entries)
            {
                if (Current(key, now)) return false;
                Reject(key, now);
                return true;
            }
        }
        internal void Accept(Target key, long reservedAt)
        {
            lock (_entries)
                if (_entries.TryGetValue(key, out var result) && result.At == reservedAt)
                    _entries[key] = (reservedAt, true);
        }
        internal void Reject(Target key, long now)
        {
            lock (_entries)
            {
                _entries.Remove(key);
                if (_entries.Count >= 32) _entries.Remove(_entries.MinBy(e => e.Value.At).Key);
                _entries[key] = (now, false);
            }
        }
    }
}

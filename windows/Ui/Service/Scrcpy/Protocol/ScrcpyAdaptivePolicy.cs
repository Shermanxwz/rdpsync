// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace _1RM.Service.Scrcpy.Protocol;

public sealed record ScrcpyDeviceProbe(
    string Hardware,
    bool IsQemu,
    int CpuCount,
    IReadOnlyList<string> VideoEncoders,
    long RttMs)
{
    public bool IsRedroid =>
        Hardware.Contains("redroid", StringComparison.OrdinalIgnoreCase);

    public bool HasHardwareVideoEncoder =>
        VideoEncoders.Any(ScrcpyAdaptivePolicy.IsHardwareVideoEncoderName);

    public bool IsSoftwareOnly =>
        IsRedroid
        || IsQemu
        || Hardware.Contains("ranchu", StringComparison.OrdinalIgnoreCase)
        || Hardware.Contains("goldfish", StringComparison.OrdinalIgnoreCase)
        || Hardware.Contains("cutf", StringComparison.OrdinalIgnoreCase)
        || (VideoEncoders.Count > 0 && !HasHardwareVideoEncoder);
}

public sealed record ScrcpyAdaptiveDecision(
    ScrcpyProfile EffectiveProfile,
    bool IsAdaptiveApplied,
    bool IsSoftwareOnly,
    long RttMs,
    string NoticeText);

/// <summary>
/// Probes remote Android device encoder capabilities and live ADB tunnel RTT in one lightweight shell call,
/// then selects optimal Scrcpy v5.1 stream parameters for <see cref="ScrcpyQualityPreset.Auto"/> without
/// mutating the user's saved profile.
/// </summary>
public static class ScrcpyAdaptivePolicy
{
    public const string ProbeSeparator = "__SEP__";

    public const string ProbeCommand =
        "getprop ro.hardware; echo \"__SEP__\"; "
        + "getprop ro.kernel.qemu; echo \"__SEP__\"; "
        + "nproc 2>/dev/null || grep -c ^processor /proc/cpuinfo 2>/dev/null || echo 0; echo \"__SEP__\"; "
        + "grep -hoE '(c2|OMX)\\.[A-Za-z0-9._-]+' /vendor/etc/media_codecs*.xml /etc/media_codecs*.xml 2>/dev/null "
        + "| grep -iE 'avc|h264|hevc|h265|enc' | sort -u | head -n 40";

    private static readonly string[] SoftwareEncoderPrefixes =
    {
        "omx.google.",
        "c2.android.",
        "omx.redroid.",
        "c2.redroid.",
        "c2.goldfish.",
        "omx.ffmpeg.",
    };

    private static readonly string[] AudioCodecMarkers =
    {
        ".aac", ".amr", ".flac", ".opus", ".vorbis", ".mp3", ".raw", ".g711", ".audio",
    };

    public static bool IsVideoEncoderName(string rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName)) return false;
        var name = StripFilePrefix(rawName).Trim().ToLowerInvariant();
        if (!(name.StartsWith("omx.", StringComparison.Ordinal) || name.StartsWith("c2.", StringComparison.Ordinal)))
            return false;
        if (name.Contains("dec", StringComparison.Ordinal))
            return false;
        if (!name.Contains("enc", StringComparison.Ordinal))
            return false;
        foreach (var marker in AudioCodecMarkers)
        {
            if (name.Contains(marker, StringComparison.Ordinal))
                return false;
        }
        return name.Contains("avc", StringComparison.Ordinal)
               || name.Contains("h264", StringComparison.Ordinal)
               || name.Contains("hevc", StringComparison.Ordinal)
               || name.Contains("h265", StringComparison.Ordinal)
               || name.Contains("vp8", StringComparison.Ordinal)
               || name.Contains("vp9", StringComparison.Ordinal)
               || name.Contains("av1", StringComparison.Ordinal)
               || name.Contains("video", StringComparison.Ordinal);
    }

    public static bool IsHardwareVideoEncoderName(string rawName)
    {
        if (!IsVideoEncoderName(rawName)) return false;
        var name = StripFilePrefix(rawName).Trim().ToLowerInvariant();
        foreach (var prefix in SoftwareEncoderPrefixes)
        {
            if (name.StartsWith(prefix, StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    public static ScrcpyDeviceProbe ParseProbeOutput(string? stdout, long rttMs)
    {
        var safeRtt = Math.Max(0L, rttMs);
        if (string.IsNullOrWhiteSpace(stdout))
            return new ScrcpyDeviceProbe(string.Empty, false, 0, Array.Empty<string>(), safeRtt);

        var sections = stdout.Split(new[] { ProbeSeparator }, StringSplitOptions.None);
        var hardware = sections.Length > 0 ? FirstNonEmptyLine(sections[0]) : string.Empty;
        var qemuText = sections.Length > 1 ? FirstNonEmptyLine(sections[1]) : string.Empty;
        var cpuText = sections.Length > 2 ? FirstNonEmptyLine(sections[2]) : string.Empty;
        var encodersSection = sections.Length > 3 ? sections[3] : string.Empty;

        var isQemu = string.Equals(qemuText, "1", StringComparison.OrdinalIgnoreCase)
                     || string.Equals(qemuText, "true", StringComparison.OrdinalIgnoreCase);
        var cpuCount = int.TryParse(cpuText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedCpu) && parsedCpu > 0
            ? parsedCpu
            : 0;

        var encoders = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rawLine in encodersSection.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var cleaned = StripFilePrefix(rawLine).Trim();
            if (IsVideoEncoderName(cleaned) && seen.Add(cleaned))
                encoders.Add(cleaned);
        }

        return new ScrcpyDeviceProbe(hardware, isQemu, cpuCount, encoders, safeRtt);
    }

    public static ScrcpyAdaptiveDecision Resolve(ScrcpyProfile profile, string? probeOutput, long rttMs) =>
        Resolve(profile, ParseProbeOutput(probeOutput, rttMs));

    public static ScrcpyAdaptiveDecision Resolve(ScrcpyProfile profile, ScrcpyDeviceProbe probe)
    {
        if (profile is null) throw new ArgumentNullException(nameof(profile));
        if (profile.QualityPreset != ScrcpyQualityPreset.Auto || profile.VideoSource != ScrcpyVideoSource.Display)
        {
            return new ScrcpyAdaptiveDecision(profile, false, false, probe.RttMs, string.Empty);
        }

        if (probe.IsSoftwareOnly)
        {
            var constrained = (probe.CpuCount > 0 && probe.CpuCount <= 2) || probe.RttMs >= 70;
            var maxSize = 1280;
            var maxFps = constrained ? 30 : 45;
            var bitRate = constrained ? 3_000_000 : 4_000_000;
            var audioEnabled = probe.IsRedroid ? false : profile.AudioEnabled;

            var effective = profile with
            {
                QualityPreset = ScrcpyQualityPreset.Custom,
                VideoCodec = ScrcpyVideoCodec.H264,
                MaxSize = maxSize,
                MaxFps = maxFps,
                VideoBitRate = bitRate,
                AudioEnabled = audioEnabled,
            };
            var notice = $"智能自适应：软编设备 · {maxFps}fps · {bitRate / 1_000_000}Mbps"
                         + (probe.RttMs > 0 ? $" ({probe.RttMs}ms)" : string.Empty);
            return new ScrcpyAdaptiveDecision(effective, true, true, probe.RttMs, notice);
        }

        int hwMaxSize;
        int hwMaxFps;
        int hwBitRate;
        string tierLabel;
        if (probe.RttMs < 25)
        {
            hwMaxSize = 1920;
            hwMaxFps = 60;
            hwBitRate = 10_000_000;
            tierLabel = "硬编高速";
        }
        else if (probe.RttMs < 80)
        {
            hwMaxSize = 1920;
            hwMaxFps = 60;
            hwBitRate = 6_000_000;
            tierLabel = "硬编均衡";
        }
        else
        {
            hwMaxSize = 1280;
            hwMaxFps = 30;
            hwBitRate = 3_000_000;
            tierLabel = "高延迟省流";
        }

        var hwEffective = profile with
        {
            QualityPreset = ScrcpyQualityPreset.Custom,
            MaxSize = hwMaxSize,
            MaxFps = hwMaxFps,
            VideoBitRate = hwBitRate,
        };
        var hwNotice = $"智能自适应：{tierLabel} · {hwMaxFps}fps · {hwBitRate / 1_000_000}Mbps"
                       + (probe.RttMs > 0 ? $" ({probe.RttMs}ms)" : string.Empty);
        return new ScrcpyAdaptiveDecision(hwEffective, true, false, probe.RttMs, hwNotice);
    }

    private static string StripFilePrefix(string text)
    {
        var idx = text.LastIndexOf(':');
        return idx >= 0 && idx + 1 < text.Length ? text.Substring(idx + 1) : text;
    }

    private static string FirstNonEmptyLine(string section)
    {
        foreach (var line in section.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = line.Trim();
            if (!string.IsNullOrEmpty(trimmed)) return trimmed;
        }
        return string.Empty;
    }
}

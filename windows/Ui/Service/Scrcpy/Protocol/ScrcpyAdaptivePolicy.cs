// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace _1RM.Service.Scrcpy.Protocol;

public sealed record AdaptiveTier(
    int MaxSize,
    int MaxFps,
    int BitRate,
    string Label,
    long MaxControlRttMs = 200L);

public sealed record ScrcpyDeviceProbe(
    string Hardware,
    bool IsQemu,
    int CpuCount,
    IReadOnlyList<string> VideoEncoders,
    long RttMs,
    bool UhidAvailable = false,
    ScrcpyDisplayMetrics? DisplayMetrics = null)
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
    string NoticeText,
    int TierIndex = 0,
    int TierCount = 1,
    ScrcpyDeviceProbe? Probe = null,
    bool RecentPressure = false,
    int ProvenRate = 0);

/// <summary>
/// Stage-1 device &amp; link capability probe + WAN-friendly multi-tier quality ladder for <see cref="ScrcpyQualityPreset.Auto"/>.
/// Probes encoder capabilities, <c>/dev/uhid</c> read/write permission, and <c>wm size/density</c> in one shell call.
/// </summary>
public static class ScrcpyAdaptivePolicy
{
    public const string ProbeSeparator = "__SEP__";

    public const string ProbeCommand =
        "getprop ro.hardware; echo \"__SEP__\"; "
        + "getprop ro.kernel.qemu; echo \"__SEP__\"; "
        + "nproc 2>/dev/null || grep -c ^processor /proc/cpuinfo 2>/dev/null || echo 0; echo \"__SEP__\"; "
        + "grep -hoE '(c2|OMX)\\.[A-Za-z0-9._-]+' /vendor/etc/media_codecs*.xml /etc/media_codecs*.xml 2>/dev/null "
        + "| grep -iE 'avc|h264|hevc|h265|enc' | sort -u | head -n 40; echo \"__SEP__\"; "
        + "test -r /dev/uhid -a -w /dev/uhid && echo 1 || echo 0; echo \"__SEP__\"; "
        + "wm size 2>/dev/null; echo \"__WM__\"; wm density 2>/dev/null";

    public static readonly IReadOnlyList<AdaptiveTier> SoftwareConstrainedTiers = new[]
    {
        new AdaptiveTier(1280, 30, 2_500_000, "软编均衡", 160L),
        new AdaptiveTier(960, 28, 1_600_000, "软编流畅", 280L),
        new AdaptiveTier(720, 24, 900_000, "软编省流", 520L),
        new AdaptiveTier(544, 18, 500_000, "弱网", long.MaxValue),
    };

    public static readonly IReadOnlyList<AdaptiveTier> SoftwareStandardTiers = new[]
    {
        new AdaptiveTier(1280, 45, 4_000_000, "软编高帧", 120L),
        new AdaptiveTier(1280, 30, 2_500_000, "软编均衡", 240L),
        new AdaptiveTier(960, 25, 1_500_000, "软编省流", 360L),
        new AdaptiveTier(720, 24, 900_000, "省流", 520L),
        new AdaptiveTier(544, 18, 500_000, "弱网", long.MaxValue),
    };

    public static readonly IReadOnlyList<AdaptiveTier> HardwareTiers = new[]
    {
        new AdaptiveTier(1920, 60, 10_000_000, "硬编高速", 40L),
        new AdaptiveTier(1920, 60, 6_000_000, "硬编均衡", 120L),
        new AdaptiveTier(1280, 45, 3_500_000, "硬编高延迟", 240L),
        new AdaptiveTier(960, 30, 1_800_000, "硬编省流", 360L),
        new AdaptiveTier(720, 24, 900_000, "省流", 520L),
        new AdaptiveTier(544, 18, 500_000, "弱网", long.MaxValue),
    };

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
            return new ScrcpyDeviceProbe(string.Empty, false, 0, Array.Empty<string>(), safeRtt, UhidAvailable: false, DisplayMetrics: null);

        var sections = stdout.Split(new[] { ProbeSeparator }, StringSplitOptions.None);
        var hardware = sections.Length > 0 ? FirstNonEmptyLine(sections[0]) : string.Empty;
        var qemuText = sections.Length > 1 ? FirstNonEmptyLine(sections[1]) : string.Empty;
        var cpuText = sections.Length > 2 ? FirstNonEmptyLine(sections[2]) : string.Empty;
        var encodersSection = sections.Length > 3 ? sections[3] : string.Empty;
        var uhidText = sections.Length > 4 ? FirstNonEmptyLine(sections[4]) : string.Empty;
        var wmSection = sections.Length > 5 ? sections[5] : string.Empty;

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

        var uhidAvailable = string.Equals(uhidText, "1", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(uhidText, "true", StringComparison.OrdinalIgnoreCase);
        var displayMetrics = ScrcpyResolutionPlanner.ParseWmOutput(wmSection);

        return new ScrcpyDeviceProbe(hardware, isQemu, cpuCount, encoders, safeRtt, uhidAvailable, displayMetrics);
    }

    public static IReadOnlyList<AdaptiveTier> GetLadder(ScrcpyDeviceProbe probe)
    {
        if (probe is null) throw new ArgumentNullException(nameof(probe));
        if (!probe.IsSoftwareOnly) return HardwareTiers;
        var isConstrained = probe.CpuCount < 4;
        return isConstrained ? SoftwareConstrainedTiers : SoftwareStandardTiers;
    }

    public static int ResolveInitialTierIndex(ScrcpyDeviceProbe probe)
    {
        if (probe is null) throw new ArgumentNullException(nameof(probe));
        var ladder = GetLadder(probe);
        for (var i = 0; i < ladder.Count; i++)
        {
            if (probe.RttMs < ladder[i].MaxControlRttMs)
                return i;
        }
        return ladder.Count - 1;
    }

    public static ScrcpyAdaptiveDecision Resolve(ScrcpyProfile profile, string? probeOutput, long rttMs) =>
        Resolve(profile, ParseProbeOutput(probeOutput, rttMs));

    public static ScrcpyAdaptiveDecision Resolve(ScrcpyProfile profile, ScrcpyDeviceProbe probe)
    {
        if (profile is null) throw new ArgumentNullException(nameof(profile));
        if (probe is null) throw new ArgumentNullException(nameof(probe));
        if (profile.QualityPreset != ScrcpyQualityPreset.Auto || profile.VideoSource != ScrcpyVideoSource.Display)
        {
            return new ScrcpyAdaptiveDecision(profile, false, probe.IsSoftwareOnly, probe.RttMs, string.Empty, 0, 1, probe);
        }

        // A fast SSH open is not evidence of sustained uplink capacity.
        var initialIndex = ResolveInitialTierIndex(probe);
        if (profile.ConnectionMode == ScrcpyConnectionMode.SshTunnel && !probe.IsSoftwareOnly &&
            probe.RttMs is not (>= 1 and <= 24))
            initialIndex = Math.Max(initialIndex, probe.RttMs is >= 25 and <= 59 ? 2 : 3);
        return ResolveTier(profile, probe, initialIndex);
    }

    public static ScrcpyAdaptiveDecision ResolveTier(ScrcpyProfile profile, ScrcpyDeviceProbe probe, int tierIndex,
        int? liveBitRate = null, int? fixedSize = null)
    {
        if (profile is null) throw new ArgumentNullException(nameof(profile));
        if (probe is null) throw new ArgumentNullException(nameof(probe));

        var ladder = GetLadder(probe);
        var idx = Math.Clamp(tierIndex, 0, ladder.Count - 1);
        var nominal = ladder[idx];
        var tier = nominal with { BitRate = liveBitRate ?? nominal.BitRate, MaxSize = fixedSize ?? nominal.MaxSize };

        var effective = probe.IsSoftwareOnly
            ? profile with
            {
                QualityPreset = ScrcpyQualityPreset.Custom,
                VideoCodec = ScrcpyVideoCodec.H264,
                MaxSize = tier.MaxSize,
                MaxFps = tier.MaxFps,
                VideoBitRate = tier.BitRate,
                AudioEnabled = probe.IsRedroid ? false : profile.AudioEnabled,
            }
            : profile with
            {
                QualityPreset = ScrcpyQualityPreset.Custom,
                MaxSize = tier.MaxSize,
                MaxFps = tier.MaxFps,
                VideoBitRate = tier.BitRate,
            };

        var mbpsText = (tier.BitRate / 1_000_000.0).ToString("0.#", CultureInfo.InvariantCulture);
        var notice = $"智能自适应：{tier.Label} · {tier.MaxSize}p · {tier.MaxFps}fps · {mbpsText}Mbps"
                     + (probe.RttMs > 0 ? $" ({probe.RttMs}ms)" : string.Empty);

        return new ScrcpyAdaptiveDecision(
            EffectiveProfile: effective,
            IsAdaptiveApplied: true,
            IsSoftwareOnly: probe.IsSoftwareOnly,
            RttMs: probe.RttMs,
            NoticeText: notice,
            TierIndex: idx,
            TierCount: ladder.Count,
            Probe: probe);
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

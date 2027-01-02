// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace RdpSync.Linux.Core.Scrcpy;

// --- Source: ScrcpyAdaptivePolicy.cs ---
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


// --- Source: ScrcpyCodecTrial.cs ---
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


// --- Source: ScrcpyControlDispatcher.cs ---
/// <summary>
/// Single-thread FIFO coalescing batch control dispatcher for <c>scrcpy-server v5.1</c>.
/// Guarantees zero UI-thread blocking, strict FIFO ordering around non-MOVE barriers,
/// trailing <c>ACTION_MOVE</c> coalescing per <c>pointerId</c>, 12 ms move pacing with 0 ms
/// immediate barrier flush, bounded batch writes (<c>&lt;= min(64 KiB, peerMaxData)</c>),
/// and true ADB RTT telemetry.
/// </summary>
public sealed class ScrcpyControlDispatcher : IDisposable
{
    public const int DefaultMaxBatchBytes = 64 * 1024;
    public const int MinMaxBatchBytes = 1024;
    public const int DefaultMoveMinIntervalMs = 12;

    private readonly struct QueuedItem
    {
        public readonly bool IsMove;
        public readonly long PointerId;
        public readonly byte[] Payload;

        public QueuedItem(bool isMove, long pointerId, byte[] payload)
        {
            IsMove = isMove;
            PointerId = pointerId;
            Payload = payload;
        }
    }

    private readonly Action<byte[], int, int> _writeBatch;
    private readonly int _maxBatchBytes;
    private readonly int _moveMinIntervalMs;
    private readonly Func<long>? _externalRttProvider;
    private readonly object _queueLock = new();
    private readonly List<QueuedItem> _queue = new(64);
    private readonly Thread _worker;

    private bool _closed;
    private bool _writing;
    private bool _disposed;
    private double _ewmaWriteMs;
    private bool _hasEwma;
    private long _lastWriteDurationMs;
    private long _lastMoveSendTicks;
    private long _batchesSent;
    private long _messagesSent;
    private long _movesCoalesced;

    public ScrcpyControlDispatcher(
        ScrcpyControlWriter writer,
        int peerMaxData = DefaultMaxBatchBytes,
        int moveMinIntervalMs = DefaultMoveMinIntervalMs,
        Func<long>? externalRttProvider = null)
        : this(
            (buf, offset, count) =>
            {
                if (writer is null) throw new ArgumentNullException(nameof(writer));
                writer.WriteRawBatch(buf, offset, count);
            },
            peerMaxData,
            moveMinIntervalMs,
            externalRttProvider)
    {
    }

    internal ScrcpyControlDispatcher(
        Action<byte[], int, int> writeBatch,
        int peerMaxData = DefaultMaxBatchBytes,
        int moveMinIntervalMs = DefaultMoveMinIntervalMs,
        Func<long>? externalRttProvider = null)
    {
        _writeBatch = writeBatch ?? throw new ArgumentNullException(nameof(writeBatch));
        _maxBatchBytes = Math.Clamp(peerMaxData > 0 ? peerMaxData : DefaultMaxBatchBytes, MinMaxBatchBytes, DefaultMaxBatchBytes);
        _moveMinIntervalMs = Math.Max(0, moveMinIntervalMs);
        _externalRttProvider = externalRttProvider;
        _worker = new Thread(RunLoop)
        {
            Name = "ScrcpyControlDispatcher",
            IsBackground = true,
        };
        _worker.Start();
    }

    public int MaxBatchBytes => _maxBatchBytes;
    public int MoveMinIntervalMs => _moveMinIntervalMs;
    public long ControlRttMs
    {
        get
        {
            if (_externalRttProvider is not null)
            {
                var ext = _externalRttProvider();
                if (ext >= 0) return ext;
            }
            return (long)Math.Round(Volatile.Read(ref _ewmaWriteMs));
        }
    }
    public long LastWriteDurationMs => Interlocked.Read(ref _lastWriteDurationMs);
    public long BatchesSent => Interlocked.Read(ref _batchesSent);
    public long MessagesSent => Interlocked.Read(ref _messagesSent);
    public long MovesCoalesced => Interlocked.Read(ref _movesCoalesced);

    public event Action<Exception>? DispatchError;

    /// <summary>
    /// Enqueues a non-coalesceable control message (barrier: DOWN, UP, KEY, SCROLL, RESIZE, UHID, etc.).
    /// Never blocks the caller and immediately wakes any move-pacing wait (0 ms barrier delay).
    /// </summary>
    public bool EnqueueControl(byte[] payload)
    {
        if (payload is null || payload.Length == 0) return false;
        lock (_queueLock)
        {
            if (_closed) return false;
            _queue.Add(new QueuedItem(isMove: false, pointerId: 0L, payload: payload));
            Monitor.PulseAll(_queueLock);
            return true;
        }
    }

    /// <summary>
    /// Enqueues a touch <c>ACTION_MOVE</c> packet. If an earlier MOVE for the same <paramref name="pointerId"/>
    /// already exists after the last non-MOVE barrier, it is replaced in-place so stale moves are dropped
    /// without violating ordering against barriers.
    /// </summary>
    public bool EnqueueTouchMove(long pointerId, byte[] payload)
    {
        if (payload is null || payload.Length == 0) return false;
        lock (_queueLock)
        {
            if (_closed) return false;
            for (var i = _queue.Count - 1; i >= 0; i--)
            {
                var existing = _queue[i];
                if (!existing.IsMove)
                    break; // Barrier: never coalesce across non-MOVE events
                if (existing.PointerId == pointerId)
                {
                    _queue[i] = new QueuedItem(isMove: true, pointerId: pointerId, payload: payload);
                    Interlocked.Increment(ref _movesCoalesced);
                    return true;
                }
            }
            _queue.Add(new QueuedItem(isMove: true, pointerId: pointerId, payload: payload));
            Monitor.PulseAll(_queueLock);
            return true;
        }
    }

    /// <summary>
    /// Waits briefly for pending items to flush (primarily for graceful shutdown and unit tests).
    /// </summary>
    public bool Flush(int timeoutMs = 1500)
    {
        var deadline = Stopwatch.GetTimestamp() + (long)(timeoutMs * (Stopwatch.Frequency / 1000.0));
        lock (_queueLock)
        {
            while (!_closed && (_queue.Count > 0 || _writing))
            {
                var remainingMs = (int)((deadline - Stopwatch.GetTimestamp()) * 1000.0 / Stopwatch.Frequency);
                if (remainingMs <= 0) return false;
                Monitor.Wait(_queueLock, remainingMs);
            }
            return !_closed;
        }
    }

    private void RunLoop()
    {
        var batchBuffer = new byte[_maxBatchBytes];
        var batchItems = new List<byte[]>(32);

        while (true)
        {
            batchItems.Clear();
            var totalBytes = 0;
            var batchHasMove = false;

            lock (_queueLock)
            {
                while (true)
                {
                    while (_queue.Count == 0 && !_closed)
                    {
                        Monitor.Wait(_queueLock);
                    }

                    if (_queue.Count == 0 && _closed)
                        return;

                    // If queue contains only MOVE events, pace them at >= _moveMinIntervalMs (~83 Hz).
                    // Any non-MOVE barrier immediately bypasses pacing (0 ms flush).
                    if (!_closed && _moveMinIntervalMs > 0 && _lastMoveSendTicks > 0 && !HasBarrierLocked())
                    {
                        var elapsedMs = (Stopwatch.GetTimestamp() - _lastMoveSendTicks) * 1000.0 / Stopwatch.Frequency;
                        var waitMs = (int)Math.Ceiling(_moveMinIntervalMs - elapsedMs);
                        if (waitMs > 0)
                        {
                            Monitor.Wait(_queueLock, waitMs);
                            continue;
                        }
                    }

                    break;
                }

                var takeCount = 0;
                for (var i = 0; i < _queue.Count; i++)
                {
                    var queued = _queue[i];
                    var payload = queued.Payload;
                    if (takeCount > 0 && totalBytes + payload.Length > _maxBatchBytes)
                        break;
                    batchItems.Add(payload);
                    if (queued.IsMove) batchHasMove = true;
                    totalBytes += payload.Length;
                    takeCount++;
                    if (totalBytes >= _maxBatchBytes)
                        break;
                }

                if (takeCount > 0)
                {
                    _queue.RemoveRange(0, takeCount);
                    _writing = true;
                }
            }

            if (batchItems.Count == 0)
                continue;

            try
            {
                var sw = Stopwatch.StartNew();
                if (batchItems.Count == 1)
                {
                    var single = batchItems[0];
                    _writeBatch(single, 0, single.Length);
                }
                else
                {
                    if (totalBytes > batchBuffer.Length)
                        batchBuffer = new byte[totalBytes];
                    var offset = 0;
                    for (var i = 0; i < batchItems.Count; i++)
                    {
                        var item = batchItems[i];
                        Buffer.BlockCopy(item, 0, batchBuffer, offset, item.Length);
                        offset += item.Length;
                    }
                    _writeBatch(batchBuffer, 0, offset);
                }
                sw.Stop();

                if (batchHasMove)
                    _lastMoveSendTicks = Stopwatch.GetTimestamp();

                var elapsedMs = sw.Elapsed.TotalMilliseconds;
                Interlocked.Exchange(ref _lastWriteDurationMs, sw.ElapsedMilliseconds);
                var nextEwma = _hasEwma ? (_ewmaWriteMs * 0.75 + elapsedMs * 0.25) : elapsedMs;
                _hasEwma = true;
                Volatile.Write(ref _ewmaWriteMs, nextEwma);
                Interlocked.Increment(ref _batchesSent);
                Interlocked.Add(ref _messagesSent, batchItems.Count);
            }
            catch (Exception ex)
            {
                lock (_queueLock)
                {
                    if (_closed) return;
                    _closed = true;
                    _queue.Clear();
                }
                DispatchError?.Invoke(ex);
                return;
            }
            finally
            {
                lock (_queueLock)
                {
                    _writing = false;
                    if (_queue.Count == 0) Monitor.PulseAll(_queueLock);
                }
            }
        }
    }

    private bool HasBarrierLocked()
    {
        for (var i = 0; i < _queue.Count; i++)
        {
            if (!_queue[i].IsMove)
                return true;
        }
        return false;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_queueLock)
        {
            _closed = true;
            Monitor.PulseAll(_queueLock);
        }
        if (Thread.CurrentThread != _worker && _worker.IsAlive)
        {
            _worker.Join(500);
        }
    }
}


// --- Source: ScrcpyControlWriter.cs ---
/// <summary>
/// Big-endian control message serializer for <c>scrcpy-server v5.1</c> with the RdpSync video tuning extension.
/// Exposes static <c>Encode*</c> builders and <see cref="WriteRawBatch"/> for single-thread coalescing dispatch.
/// </summary>
public sealed class ScrcpyControlWriter
{
    public const byte TypeInjectKeycode = 0;
    public const byte TypeInjectText = 1;
    public const byte TypeInjectTouchEvent = 2;
    public const byte TypeInjectScrollEvent = 3;
    public const byte TypeBackOrScreenOn = 4;
    public const byte TypeExpandNotificationPanel = 5;
    public const byte TypeExpandSettingsPanel = 6;
    public const byte TypeCollapsePanels = 7;
    public const byte TypeGetClipboard = 8;
    public const byte TypeSetClipboard = 9;
    public const byte TypeSetDisplayPower = 10;
    public const byte TypeRotateDevice = 11;
    public const byte TypeUhidCreate = 12;
    public const byte TypeUhidInput = 13;
    public const byte TypeUhidDestroy = 14;
    public const byte TypeStartApp = 16;
    public const byte TypeResetVideo = 17;
    public const byte TypeCameraSetTorch = 18;
    public const byte TypeCameraZoomIn = 19;
    public const byte TypeCameraZoomOut = 20;
    public const byte TypeResizeDisplay = 21;
    public const byte TypeScanFile = 22;
    public const byte TypeVideoTune = 0x70;

    public const int CopyKeyNone = 0;
    public const int CopyKeyCopy = 1;
    public const int CopyKeyCut = 2;

    public const int MaxInjectTextBytes = 300;
    public const int MaxClipboardBytes = 256 * 1024 - 14;
    public const float ScrollUnitsScale = 16f;

    private readonly Stream _output;
    private readonly object _writeLock = new();
    private long _clipboardSeq;

    public ScrcpyControlWriter(Stream output)
    {
        _output = output ?? throw new ArgumentNullException(nameof(output));
    }

    public long NextClipboardSequence() => Interlocked.Increment(ref _clipboardSeq);

    public void WriteRawBatch(byte[] buffer, int offset, int count)
    {
        if (buffer is null) throw new ArgumentNullException(nameof(buffer));
        if (count <= 0) return;
        lock (_writeLock)
        {
            _output.Write(buffer, offset, count);
            _output.Flush();
        }
    }

    public void InjectKeycode(int action, int keycode, int repeat = 0, int metastate = 0) =>
        Send(EncodeInjectKeycode(action, keycode, repeat, metastate));

    public void InjectText(string text) => Send(EncodeInjectText(text));

    /// <summary>
    /// Routes pure printable ASCII to <c>INJECT_TEXT</c> and any Unicode/Chinese/Emoji string
    /// to <c>SET_CLIPBOARD(paste = true)</c>. Returns <c>true</c> if routed via clipboard paste.
    /// </summary>
    public bool InjectTextOrUnicode(string text, long? sequence = null)
    {
        if (CanInjectText(text))
        {
            InjectText(text);
            return false;
        }
        var seq = sequence ?? NextClipboardSequence();
        SetClipboard(seq, text, paste: true);
        return true;
    }

    public void InjectTouchEvent(
        int action,
        long pointerId,
        int x,
        int y,
        int screenWidth,
        int screenHeight,
        float pressure = 1.0f,
        int actionButton = 0,
        int buttons = 0) =>
        Send(EncodeInjectTouchEvent(action, pointerId, x, y, screenWidth, screenHeight, pressure, actionButton, buttons));

    /// <summary>
    /// Encodes scroll deltas in natural <c>[-16f, 16f]</c> units scaled by <c>/ 16f</c> into signed 16-bit fixed point.
    /// </summary>
    public void InjectScrollEvent(
        int x,
        int y,
        int screenWidth,
        int screenHeight,
        float hScroll,
        float vScroll,
        int buttons = 0) =>
        Send(EncodeInjectScrollEvent(x, y, screenWidth, screenHeight, hScroll, vScroll, buttons));

    public void BackOrScreenOn(int action) => Send(EncodeBackOrScreenOn(action));
    public void ExpandNotificationPanel() => Send(EncodeExpandNotificationPanel());
    public void ExpandSettingsPanel() => Send(EncodeExpandSettingsPanel());
    public void CollapsePanels() => Send(EncodeCollapsePanels());
    public void GetClipboard(int copyKey = CopyKeyNone) => Send(EncodeGetClipboard(copyKey));
    public void SetClipboard(long sequence, string text, bool paste = false) => Send(EncodeSetClipboard(sequence, text, paste));
    public void SetDisplayPower(bool on) => Send(EncodeSetDisplayPower(on));
    public void RotateDevice() => Send(EncodeRotateDevice());
    public void UhidCreate(int id, int vendorId, int productId, string name, byte[] reportDesc) => Send(EncodeUhidCreate(id, vendorId, productId, name, reportDesc));
    public void UhidInput(int id, byte[] data) => Send(EncodeUhidInput(id, data));
    public void UhidDestroy(int id) => Send(EncodeUhidDestroy(id));
    public void StartApp(string name) => Send(EncodeStartApp(name));
    public void ResetVideo() => Send(EncodeResetVideo());
    public void CameraSetTorch(bool enabled) => Send(EncodeCameraSetTorch(enabled));
    public void CameraZoomIn() => Send(EncodeCameraZoomIn());
    public void CameraZoomOut() => Send(EncodeCameraZoomOut());

    /// <summary>
    /// <c>scrcpy-server v5.1</c> <c>TYPE_RESIZE_DISPLAY</c>: strictly 5 bytes (<c>1B type + 2B uint16 width + 2B uint16 height</c>).
    /// </summary>
    public void ResizeDisplay(int width, int height) => Send(EncodeResizeDisplay(width, height));

    public void ScanFile(string path) => Send(EncodeScanFile(path));

    // --- Pure static encoders for non-blocking coalescing dispatch ---

    public static byte[] EncodeInjectKeycode(int action, int keycode, int repeat = 0, int metastate = 0)
    {
        var buf = new byte[14];
        buf[0] = TypeInjectKeycode;
        buf[1] = unchecked((byte)action);
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(2, 4), keycode);
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(6, 4), repeat);
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(10, 4), metastate);
        return buf;
    }

    public static byte[] EncodeInjectText(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        if (bytes.Length > MaxInjectTextBytes)
            throw new ArgumentException($"Text too long for INJECT_TEXT: {bytes.Length} bytes.", nameof(text));
        var buf = new byte[5 + bytes.Length];
        buf[0] = TypeInjectText;
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(1, 4), bytes.Length);
        Buffer.BlockCopy(bytes, 0, buf, 5, bytes.Length);
        return buf;
    }

    public static byte[] EncodeInjectTouchEvent(
        int action,
        long pointerId,
        int x,
        int y,
        int screenWidth,
        int screenHeight,
        float pressure = 1.0f,
        int actionButton = 0,
        int buttons = 0)
    {
        var clampedPressure = Math.Clamp(pressure, 0f, 1f);
        var u16Pressure = (ushort)Math.Clamp((int)MathF.Round(clampedPressure * 65535f), 0, 65535);
        var buf = new byte[32];
        buf[0] = TypeInjectTouchEvent;
        buf[1] = unchecked((byte)action);
        BinaryPrimitives.WriteInt64BigEndian(buf.AsSpan(2, 8), pointerId);
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(10, 4), x);
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(14, 4), y);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(18, 2), unchecked((ushort)screenWidth));
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(20, 2), unchecked((ushort)screenHeight));
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(22, 2), u16Pressure);
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(24, 4), actionButton);
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(28, 4), buttons);
        return buf;
    }

    public static byte[] EncodeInjectScrollEvent(
        int x,
        int y,
        int screenWidth,
        int screenHeight,
        float hScroll,
        float vScroll,
        int buttons = 0)
    {
        var hFixed = FloatToSignedFixed16(Math.Clamp(hScroll / ScrollUnitsScale, -1f, 1f));
        var vFixed = FloatToSignedFixed16(Math.Clamp(vScroll / ScrollUnitsScale, -1f, 1f));
        var buf = new byte[21];
        buf[0] = TypeInjectScrollEvent;
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(1, 4), x);
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(5, 4), y);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(9, 2), unchecked((ushort)screenWidth));
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(11, 2), unchecked((ushort)screenHeight));
        BinaryPrimitives.WriteInt16BigEndian(buf.AsSpan(13, 2), hFixed);
        BinaryPrimitives.WriteInt16BigEndian(buf.AsSpan(15, 2), vFixed);
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(17, 4), buttons);
        return buf;
    }

    public static byte[] EncodeBackOrScreenOn(int action) => new[] { TypeBackOrScreenOn, unchecked((byte)action) };
    public static byte[] EncodeExpandNotificationPanel() => new[] { TypeExpandNotificationPanel };
    public static byte[] EncodeExpandSettingsPanel() => new[] { TypeExpandSettingsPanel };
    public static byte[] EncodeCollapsePanels() => new[] { TypeCollapsePanels };
    public static byte[] EncodeGetClipboard(int copyKey = CopyKeyNone) => new[] { TypeGetClipboard, unchecked((byte)copyKey) };

    public static byte[] EncodeSetClipboard(long sequence, string text, bool paste = false)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        if (bytes.Length > MaxClipboardBytes)
            throw new ArgumentException($"Clipboard payload too large: {bytes.Length} bytes.", nameof(text));
        var buf = new byte[14 + bytes.Length];
        buf[0] = TypeSetClipboard;
        BinaryPrimitives.WriteInt64BigEndian(buf.AsSpan(1, 8), sequence);
        buf[9] = paste ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(10, 4), bytes.Length);
        Buffer.BlockCopy(bytes, 0, buf, 14, bytes.Length);
        return buf;
    }

    public static byte[] EncodeSetDisplayPower(bool on) => new[] { TypeSetDisplayPower, on ? (byte)1 : (byte)0 };
    public static byte[] EncodeRotateDevice() => new[] { TypeRotateDevice };

    public static byte[] EncodeUhidCreate(int id, int vendorId, int productId, string name, byte[] reportDesc)
    {
        var nameBytes = Encoding.UTF8.GetBytes(name);
        if (nameBytes.Length > 127) throw new ArgumentException("UHID name exceeds 127 bytes.", nameof(name));
        if (reportDesc.Length > 4096) throw new ArgumentException("UHID report descriptor too large.", nameof(reportDesc));

        var buf = new byte[1 + 2 + 2 + 2 + 1 + nameBytes.Length + 2 + reportDesc.Length];
        var offset = 0;
        buf[offset++] = TypeUhidCreate;
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(offset, 2), unchecked((ushort)id)); offset += 2;
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(offset, 2), unchecked((ushort)vendorId)); offset += 2;
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(offset, 2), unchecked((ushort)productId)); offset += 2;
        buf[offset++] = (byte)nameBytes.Length;
        Buffer.BlockCopy(nameBytes, 0, buf, offset, nameBytes.Length); offset += nameBytes.Length;
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(offset, 2), unchecked((ushort)reportDesc.Length)); offset += 2;
        Buffer.BlockCopy(reportDesc, 0, buf, offset, reportDesc.Length);
        return buf;
    }

    public static byte[] EncodeUhidInput(int id, byte[] data)
    {
        if (data.Length > 4096) throw new ArgumentException("UHID input payload too large.", nameof(data));
        var buf = new byte[5 + data.Length];
        buf[0] = TypeUhidInput;
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(1, 2), unchecked((ushort)id));
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(3, 2), unchecked((ushort)data.Length));
        Buffer.BlockCopy(data, 0, buf, 5, data.Length);
        return buf;
    }

    public static byte[] EncodeUhidDestroy(int id)
    {
        var buf = new byte[3];
        buf[0] = TypeUhidDestroy;
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(1, 2), unchecked((ushort)id));
        return buf;
    }

    public static byte[] EncodeStartApp(string name)
    {
        var bytes = Encoding.UTF8.GetBytes(name);
        if (bytes.Length > 255) throw new ArgumentException($"App name too long: {bytes.Length} bytes.", nameof(name));
        var buf = new byte[2 + bytes.Length];
        buf[0] = TypeStartApp;
        buf[1] = (byte)bytes.Length;
        Buffer.BlockCopy(bytes, 0, buf, 2, bytes.Length);
        return buf;
    }

    public static byte[] EncodeResetVideo() => new[] { TypeResetVideo };
    public static byte[] EncodeCameraSetTorch(bool enabled) => new[] { TypeCameraSetTorch, enabled ? (byte)1 : (byte)0 };
    public static byte[] EncodeCameraZoomIn() => new[] { TypeCameraZoomIn };
    public static byte[] EncodeCameraZoomOut() => new[] { TypeCameraZoomOut };

    // RdpSync live video. Zero size and fps leave the running encoder in place.
    public static byte[] EncodeVideoTune(int bitRate, int maxSize = 0, int maxFps = 0)
    {
        if (bitRate is < 100_000 or > 50_000_000) throw new ArgumentOutOfRangeException(nameof(bitRate));
        if ((maxSize != 0 || maxFps != 0) && (maxSize is < 256 or > 4096 || maxFps is < 5 or > 120))
            throw new ArgumentException("Invalid video limits.");
        var packet = new byte[8];
        packet[0] = TypeVideoTune;
        BinaryPrimitives.WriteInt32BigEndian(packet.AsSpan(1), bitRate);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(5), (ushort)maxSize);
        packet[7] = (byte)maxFps;
        return packet;
    }

    public static byte[] EncodeResizeDisplay(int width, int height)
    {
        if (width is < 1 or > 65535 || height is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(width), "Display resize requires 1..65535 dimensions.");
        var buf = new byte[5];
        buf[0] = TypeResizeDisplay;
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(1, 2), (ushort)width);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(3, 2), (ushort)height);
        return buf;
    }

    public static byte[] EncodeScanFile(string path)
    {
        var bytes = Encoding.UTF8.GetBytes(path);
        if (bytes.Length > 4096) throw new ArgumentException("Scan file path too long.", nameof(path));
        var buf = new byte[5 + bytes.Length];
        buf[0] = TypeScanFile;
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(1, 4), bytes.Length);
        Buffer.BlockCopy(bytes, 0, buf, 5, bytes.Length);
        return buf;
    }

    private void Send(byte[] bytes) => WriteRawBatch(bytes, 0, bytes.Length);

    public static bool CanInjectText(string text) =>
        text.Length <= MaxInjectTextBytes && IsPurePrintableAscii(text);

    public static bool FitsClipboard(string text) =>
        text.Length <= MaxClipboardBytes && Encoding.UTF8.GetByteCount(text) <= MaxClipboardBytes;

    public static bool IsPurePrintableAscii(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        foreach (var ch in text)
        {
            if (ch < 0x20 || ch > 0x7E) return false;
        }
        return true;
    }

    internal static short FloatToSignedFixed16(float value)
    {
        var clamped = Math.Clamp(value, -1f, 1f);
        var scaled = (int)MathF.Round(clamped * 32768f);
        return (short)Math.Clamp(scaled, short.MinValue, short.MaxValue);
    }
}


// --- Source: ScrcpyDeviceMessageReader.cs ---
public abstract record ScrcpyDeviceMessage
{
    public sealed record Clipboard(string Text) : ScrcpyDeviceMessage;
    public sealed record AckClipboard(long Sequence) : ScrcpyDeviceMessage;
    public sealed record UhidOutput(int Id, byte[] Data) : ScrcpyDeviceMessage;
}

/// <summary>
/// Reads device-to-client messages on the <c>scrcpy-server v5.1</c> control socket.
/// </summary>
public sealed class ScrcpyDeviceMessageReader
{
    public const int TypeClipboard = 0;
    public const int TypeAckClipboard = 1;
    public const int TypeUhidOutput = 2;
    public const int MaxMessageBytes = 1024 * 1024;

    private readonly Stream _input;

    public ScrcpyDeviceMessageReader(Stream input)
    {
        _input = input ?? throw new ArgumentNullException(nameof(input));
    }

    public ScrcpyDeviceMessage? ReadNext()
    {
        var type = _input.ReadByte();
        if (type < 0) return null;

        switch (type)
        {
            case TypeClipboard:
            {
                var len = ReadInt32BE();
                if (len < 0 || len > MaxMessageBytes)
                    throw new IOException($"Invalid clipboard length: {len}");
                var bytes = new byte[len];
                ReadFully(bytes);
                return new ScrcpyDeviceMessage.Clipboard(Encoding.UTF8.GetString(bytes));
            }
            case TypeAckClipboard:
                return new ScrcpyDeviceMessage.AckClipboard(ReadInt64BE());

            case TypeUhidOutput:
            {
                var id = ReadUInt16BE();
                var size = ReadUInt16BE();
                var data = new byte[size];
                ReadFully(data);
                return new ScrcpyDeviceMessage.UhidOutput(id, data);
            }
            default:
                throw new IOException($"Unknown scrcpy device message type: {type}");
        }
    }

    private int ReadUInt16BE()
    {
        var buf = new byte[2];
        ReadFully(buf);
        return BinaryPrimitives.ReadUInt16BigEndian(buf);
    }

    private int ReadInt32BE()
    {
        var buf = new byte[4];
        ReadFully(buf);
        return BinaryPrimitives.ReadInt32BigEndian(buf);
    }

    private long ReadInt64BE()
    {
        var buf = new byte[8];
        ReadFully(buf);
        return BinaryPrimitives.ReadInt64BigEndian(buf);
    }

    private void ReadFully(byte[] buf)
    {
        var pos = 0;
        while (pos < buf.Length)
        {
            var n = _input.Read(buf, pos, buf.Length - pos);
            if (n <= 0)
                throw new EndOfStreamException("scrcpy control socket closed mid-message.");
            pos += n;
        }
    }
}


// --- Source: ScrcpyInfoParsers.cs ---
public sealed record ScrcpyCameraInfo(string Id, string Facing, string Size, IReadOnlyList<int> Fps);
public sealed record ScrcpyDisplayInfo(int Id, int Width, int Height);
public sealed record ScrcpyAppInfo(bool IsSystem, string Name, string PackageName);
public sealed record ScrcpyEncoderInfo(string MediaType, string Codec, string EncoderName, string Attributes);

/// <summary>
/// Parsers for <c>scrcpy-server v5.1</c> query mode outputs
/// (<c>list_cameras</c>, <c>list_displays</c>, <c>list_apps</c>, <c>list_encoders</c>).
/// </summary>
public static class ScrcpyInfoParsers
{
    private static readonly Regex CameraRegex = new(
        @"--camera-id=(\S+)\s+\((\w+),\s*(\d+x\d+),\s*fps=\[([^\]]*)\]\)",
        RegexOptions.Compiled);

    private static readonly Regex DisplayRegex = new(
        @"--display-id=(\d+)\s+\((\d+)x(\d+)\)",
        RegexOptions.Compiled);

    private static readonly Regex AppRegex = new(
        @"^\s*([*-])\s+(.+?)\s{2,}([A-Za-z0-9_.]+)\s*$",
        RegexOptions.Compiled);

    private static readonly Regex EncoderRegex = new(
        @"--(video|audio)-codec=([a-z0-9_]+)\s+--(video|audio)-encoder='?([^'\s]+)'?\s*(?:\(([^)]*)\))?",
        RegexOptions.Compiled);

    public static IReadOnlyList<ScrcpyCameraInfo> ParseCameras(string output)
    {
        var list = new List<ScrcpyCameraInfo>();
        if (string.IsNullOrEmpty(output)) return list;
        using var reader = new StringReader(output);
        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            var m = CameraRegex.Match(line);
            if (!m.Success) continue;
            var fpsList = new List<int>();
            foreach (var part in m.Groups[4].Value.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                if (int.TryParse(part.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var fps))
                    fpsList.Add(fps);
            }
            list.Add(new ScrcpyCameraInfo(m.Groups[1].Value, m.Groups[2].Value, m.Groups[3].Value, fpsList));
        }
        return list;
    }

    public static IReadOnlyList<ScrcpyDisplayInfo> ParseDisplays(string output)
    {
        var list = new List<ScrcpyDisplayInfo>();
        if (string.IsNullOrEmpty(output)) return list;
        using var reader = new StringReader(output);
        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            var m = DisplayRegex.Match(line);
            if (!m.Success) continue;
            list.Add(new ScrcpyDisplayInfo(
                int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture),
                int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture),
                int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture)));
        }
        return list;
    }

    public static IReadOnlyList<ScrcpyAppInfo> ParseApps(string output)
    {
        var list = new List<ScrcpyAppInfo>();
        if (string.IsNullOrEmpty(output)) return list;
        using var reader = new StringReader(output);
        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith("package:", StringComparison.Ordinal))
            {
                var pkg = trimmed["package:".Length..].Trim();
                if (!string.IsNullOrEmpty(pkg))
                {
                    var shortLabel = pkg.Contains('.') ? pkg[(pkg.LastIndexOf('.') + 1)..] : pkg;
                    list.Add(new ScrcpyAppInfo(IsSystem: false, Name: shortLabel, PackageName: pkg));
                }
                continue;
            }
            var m = AppRegex.Match(line);
            if (!m.Success) continue;
            list.Add(new ScrcpyAppInfo(
                IsSystem: m.Groups[1].Value == "*",
                Name: m.Groups[2].Value.Trim(),
                PackageName: m.Groups[3].Value.Trim()));
        }
        return list;
    }

    public static IReadOnlyList<ScrcpyEncoderInfo> ParseEncoders(string output)
    {
        var list = new List<ScrcpyEncoderInfo>();
        if (string.IsNullOrEmpty(output)) return list;
        using var reader = new StringReader(output);
        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            var m = EncoderRegex.Match(line);
            if (!m.Success) continue;
            list.Add(new ScrcpyEncoderInfo(
                MediaType: m.Groups[1].Value,
                Codec: m.Groups[2].Value,
                EncoderName: m.Groups[4].Value,
                Attributes: m.Groups[5].Value.Trim()));
        }
        return list;
    }
}


// --- Source: ScrcpyPacketReader.cs ---
public static class ScrcpyCodecIds
{
    // Video
    public const int H264 = 0x68323634; // "h264"
    public const int H265 = 0x68323635; // "h265"
    public const int Av1 = 0x00617631;  // "\0av1"

    // Audio
    public const int Opus = 0x6f707573; // "opus"
    public const int Aac = 0x00616163;  // "\0aac"
    public const int Flac = 0x666c6163; // "flac"
    public const int Raw = 0x00726177;  // "\0raw"

    // Special status codes
    public const int Disabled = 0;
    public const int Error = 1;

    public static string NameOf(int codecId) => codecId switch
    {
        H264 => "h264",
        H265 => "h265",
        Av1 => "av1",
        Opus => "opus",
        Aac => "aac",
        Flac => "flac",
        Raw => "raw",
        Disabled => "disabled",
        Error => "error",
        _ => $"0x{(uint)codecId:x8}",
    };
}

public abstract record ScrcpyPacket
{
    /// <summary>
    /// <c>scrcpy-server v5.1</c> Session Change Header (12 bytes total, NO trailing payload):
    /// <c>int32 flags</c> (bit 31 = PACKET_FLAG_SESSION; bit 0 = isClientResize) + <c>int32 width</c> + <c>int32 height</c>.
    /// </summary>
    public sealed record Session(int Flags, bool IsClientResize, int Width, int Height) : ScrcpyPacket;

    public sealed record Config(byte[] Data) : ScrcpyPacket;

    public sealed record Frame(long PtsUs, bool IsKeyFrame, byte[] Data) : ScrcpyPacket;
}

/// <summary>
/// Parses <c>scrcpy-server v5.1</c> 12-byte big-endian session/config/frame headers and payloads.
/// </summary>
public sealed class ScrcpyPacketReader
{
    public const ulong PacketFlagSession = 1UL << 63;
    public const ulong PacketFlagConfig = 1UL << 62;
    public const ulong PacketFlagKeyFrame = 1UL << 61;
    public const ulong FlagsMask = 7UL << 61;
    public const int SessionFlagClientResize = 1;
    public const int MaxPacketBytes = 16 * 1024 * 1024;

    private readonly Stream _input;
    private readonly byte[] _headerBuf = new byte[12];

    public ScrcpyPacketReader(Stream input)
    {
        _input = input ?? throw new ArgumentNullException(nameof(input));
    }

    public ScrcpyPacket? ReadNext()
    {
        if (!ReadFullyOrEof(_headerBuf))
            return null;

        var ptsAndFlags = BinaryPrimitives.ReadUInt64BigEndian(_headerBuf.AsSpan(0, 8));
        var sizeOrHeight = BinaryPrimitives.ReadInt32BigEndian(_headerBuf.AsSpan(8, 4));

        if ((ptsAndFlags & PacketFlagSession) != 0UL)
        {
            // v5.1: NO payload! Reinterpret the 12 header bytes as (int32 flags, int32 width, int32 height).
            var flags = BinaryPrimitives.ReadInt32BigEndian(_headerBuf.AsSpan(0, 4));
            var width = BinaryPrimitives.ReadInt32BigEndian(_headerBuf.AsSpan(4, 4));
            var height = sizeOrHeight;
            var isClientResize = (flags & SessionFlagClientResize) != 0;
            return new ScrcpyPacket.Session(flags, isClientResize, width, height);
        }

        if (sizeOrHeight < 0 || sizeOrHeight > MaxPacketBytes)
            throw new IOException($"Invalid scrcpy packet size: {sizeOrHeight}");

        var payload = new byte[sizeOrHeight];
        ReadFullyExact(payload);

        if ((ptsAndFlags & PacketFlagConfig) != 0UL)
            return new ScrcpyPacket.Config(payload);

        var isKeyFrame = (ptsAndFlags & PacketFlagKeyFrame) != 0UL;
        var ptsUs = (long)(ptsAndFlags & ~FlagsMask);
        return new ScrcpyPacket.Frame(ptsUs, isKeyFrame, payload);
    }

    private bool ReadFullyOrEof(byte[] buf)
    {
        var pos = 0;
        while (pos < buf.Length)
        {
            var n = _input.Read(buf, pos, buf.Length - pos);
            if (n <= 0)
            {
                if (pos == 0) return false;
                throw new EndOfStreamException($"Truncated scrcpy packet header ({pos}/{buf.Length} bytes).");
            }
            pos += n;
        }
        return true;
    }

    private void ReadFullyExact(byte[] buf)
    {
        var pos = 0;
        while (pos < buf.Length)
        {
            var n = _input.Read(buf, pos, buf.Length - pos);
            if (n <= 0)
                throw new EndOfStreamException($"Truncated scrcpy packet payload ({pos}/{buf.Length} bytes).");
            pos += n;
        }
    }
}

/// <summary>
/// Manages an active <c>scrcpy-server v5.1</c> protocol session over ADB (direct TCP/SSH <see cref="AdbClient"/>
/// or USB <see cref="AdbHostBridgeClient"/> smart-socket):
/// launches <c>app_process</c>, drains the server shell stdout/stderr stream in a background thread so
/// <c>scrcpy-server</c> never stalls on pipe backpressure, connects Video/Audio/Control
/// <c>localabstract:scrcpy_&lt;scid&gt;</c> sockets with exponential backoff, consumes the <c>tunnel_forward</c>
/// dummy byte, reads the 64-byte device name and 4-byte codec headers, and gracefully degrades audio.
/// </summary>
public sealed class ScrcpyProtocolSession : IDisposable
{
    public const int DeviceNameBytes = 64;
    private const int ShellLogCapacity = 4096;

    private readonly IDisposable _serverShellResource;
    private readonly IDisposable _videoResource;
    private readonly IDisposable? _audioResource;
    private readonly IDisposable? _controlResource;
    private readonly object _logLock = new();
    private readonly byte[] _shellLogRing = new byte[ShellLogCapacity];
    private int _shellLogPos;
    private int _shellLogLen;
    private int _disposed;

    public string Scid { get; }
    public string DeviceName { get; }
    public int VideoCodecId { get; }
    public int AudioCodecId { get; }
    public bool AudioDegraded { get; }

    public bool HasAudio => AudioReader is not null;

    public ScrcpyStreamPressure Pressure { get; } = new();
    public ScrcpyPacketReader VideoReader { get; }
    public ScrcpyPacketReader? AudioReader { get; }
    public ScrcpyControlWriter? ControlWriter { get; }
    public ScrcpyDeviceMessageReader? DeviceMessageReader { get; }
    internal AdbStream? VideoAdbStream => _videoResource as AdbStream;
    public AdbStream? ControlAdbStream { get; }

    private ScrcpyProtocolSession(
        string scid,
        string deviceName,
        int videoCodecId,
        int audioCodecId,
        bool audioDegraded,
        IDisposable serverShellResource,
        Stream? serverShellInput,
        IDisposable videoResource,
        Stream videoInput,
        IDisposable? audioResource,
        Stream? audioInput,
        IDisposable? controlResource,
        Stream? controlInput,
        Stream? controlOutput,
        AdbStream? controlAdbStream)
    {
        Scid = scid;
        DeviceName = deviceName;
        VideoCodecId = videoCodecId;
        AudioCodecId = audioCodecId;
        AudioDegraded = audioDegraded;
        _serverShellResource = serverShellResource;
        _videoResource = videoResource;
        _audioResource = audioResource;
        _controlResource = controlResource;
        ControlAdbStream = controlAdbStream;

        VideoReader = new ScrcpyPacketReader(videoInput);
        AudioReader = audioInput is null ? null : new ScrcpyPacketReader(audioInput);
        ControlWriter = controlOutput is null ? null : new ScrcpyControlWriter(controlOutput);
        DeviceMessageReader = controlInput is null ? null : new ScrcpyDeviceMessageReader(controlInput);

        if (serverShellInput is not null)
            StartShellDrainThread(serverShellInput);
    }

    public string RecentServerLog()
    {
        lock (_logLock)
        {
            if (_shellLogLen == 0) return string.Empty;
            var outBuf = new byte[_shellLogLen];
            var start = (_shellLogPos - _shellLogLen + ShellLogCapacity) % ShellLogCapacity;
            var first = Math.Min(_shellLogLen, ShellLogCapacity - start);
            Buffer.BlockCopy(_shellLogRing, start, outBuf, 0, first);
            if (_shellLogLen > first)
                Buffer.BlockCopy(_shellLogRing, 0, outBuf, first, _shellLogLen - first);
            return Encoding.UTF8.GetString(outBuf);
        }
    }

    private void StartShellDrainThread(Stream shellInput)
    {
        var thread = new Thread(() =>
        {
            var buf = new byte[1024];
            try
            {
                while (Volatile.Read(ref _disposed) == 0)
                {
                    var n = shellInput.Read(buf, 0, buf.Length);
                    if (n <= 0) break;
                    lock (_logLock)
                    {
                        for (var i = 0; i < n; i++)
                        {
                            _shellLogRing[_shellLogPos] = buf[i];
                            _shellLogPos = (_shellLogPos + 1) % ShellLogCapacity;
                            if (_shellLogLen < ShellLogCapacity) _shellLogLen++;
                        }
                    }
                }
            }
            catch
            {
                // Expected on session close
            }
        })
        {
            IsBackground = true,
            Name = "rdpsync-scrcpy-shell-drain",
        };
        thread.Start();
    }

    private sealed class AudioEncoderFatalException : IOException
    {
        public AudioEncoderFatalException() : base("scrcpy audio encoder reported fatal error (codecId=1).") { }
    }

    public static ScrcpyProtocolSession Start(
        AdbClient adbClient,
        ScrcpyProfile profile,
        string? scid = null,
        bool controlEnabled = true,
        int connectTimeoutMs = 4_000,
        string serverPath = ScrcpyServerOptions.RemoteServerPath, ScrcpyVideoBudget? budget = null)
    {
        try
        {
            return StartOnce(adbClient, profile, scid, controlEnabled, connectTimeoutMs, serverPath, budget, forceAudioDegraded: false);
        }
        catch (AudioEncoderFatalException) when (profile.AudioEnabled)
        {
            if (profile.AudioCodec != ScrcpyAudioCodec.Raw)
            {
                try
                {
                    return StartOnce(
                        adbClient,
                        profile with { AudioCodec = ScrcpyAudioCodec.Raw },
                        scid: null,
                        controlEnabled,
                        connectTimeoutMs,
                        serverPath,
                        budget, forceAudioDegraded: false);
                }
                catch (AudioEncoderFatalException)
                {
                    // Fall through to video-only mode
                }
            }

            return StartOnce(
                adbClient,
                profile with { AudioEnabled = false },
                scid: null,
                controlEnabled,
                connectTimeoutMs,
                serverPath,
                budget, forceAudioDegraded: true);
        }
    }

    private static ScrcpyProtocolSession StartOnce(
        AdbClient adbClient,
        ScrcpyProfile profile,
        string? scid,
        bool controlEnabled,
        int connectTimeoutMs,
        string serverPath,
        ScrcpyVideoBudget? budget,
        bool forceAudioDegraded)
    {
        var effectiveScid = scid ?? ScrcpyServerOptions.GenerateScid();
        var launchCmd = ScrcpyServerOptions.BuildLaunchCommand(profile, effectiveScid, controlEnabled, serverPath);
        var shellStream = adbClient.OpenShell(launchCmd);

        AdbStream? videoStream = null;
        AdbStream? audioStream = null;
        AdbStream? controlStream = null;
        try
        {
            var socketName = $"scrcpy_{effectiveScid}";

            // 1. Connect Video socket and consume the 1-byte tunnel_forward dummy byte
            var credit = ScrcpyStreamPressure.VideoCredit(ScrcpyServerOptions.EffectiveVideoBitRate(profile), adbClient.LastOpenRttMs);
            var opening = budget?.Opening ?? ScrcpyStreamPressure.OpeningVideoCredit(credit,
                serverPath != ScrcpyServerOptions.RemoteServerPath, profile.ConnectionMode == ScrcpyConnectionMode.SshTunnel);
            videoStream = ConnectWithBackoff(() => adbClient.OpenStream($"localabstract:{socketName}", connectTimeoutMs,
                receiveCredit: opening), socketName, connectTimeoutMs);
            videoStream.LimitVideoCredit(budget?.Current ?? credit);
            videoStream.ReadTimeoutMs = Math.Max(8_000, connectTimeoutMs);
            var dummy = videoStream.InputStream.ReadByte();
            if (dummy != 0)
                throw new IOException($"Expected scrcpy dummy byte 0x00, got {dummy}.");

            // 2. Connect Audio socket (if enabled) before reading device/codec metadata
            if (profile.AudioEnabled)
            {
                var audioCredit = profile.AudioCodec == ScrcpyAudioCodec.Raw ? 96 * 1024
                    : ScrcpyStreamPressure.AudioCredit(profile.AudioBitRate, adbClient.LastOpenRttMs);
                audioStream = ConnectWithBackoff(() => adbClient.OpenStream($"localabstract:{socketName}", connectTimeoutMs,
                    receiveCredit: audioCredit), socketName, connectTimeoutMs);
            }

            // 3. Connect Control socket (if enabled) with pipelinedWrites enabled for WAN responsiveness
            if (controlEnabled)
            {
                controlStream = ConnectWithBackoff(
                    () => adbClient.OpenStream($"localabstract:{socketName}", connectTimeoutMs, pipelinedWrites: true),
                    socketName,
                    connectTimeoutMs);
            }

            // 4. Read 64-byte device name + 4-byte Video codec header on the first socket
            var nameBytes = new byte[DeviceNameBytes];
            ReadExact(videoStream.InputStream, nameBytes);
            var deviceName = DecodeNullPaddedUtf8(nameBytes);
            var videoCodecId = ReadInt32BE(videoStream.InputStream);
            if (videoCodecId == ScrcpyCodecIds.Disabled || videoCodecId == ScrcpyCodecIds.Error)
                throw new IOException($"scrcpy video stream failed to initialize (codecId={videoCodecId}).");

            // 5. Read 4-byte Audio codec header; codecId == 0 degrades cleanly, codecId == 1 triggers RAW/video-only retry.
            var audioCodecId = ScrcpyCodecIds.Disabled;
            var audioDegraded = forceAudioDegraded;
            if (audioStream is not null)
            {
                audioStream.ReadTimeoutMs = Math.Max(8_000, connectTimeoutMs);
                audioCodecId = ReadInt32BE(audioStream.InputStream);
                audioStream.ReadTimeoutMs = 0;
                if (audioCodecId == ScrcpyCodecIds.Disabled)
                {
                    audioDegraded = true;
                    try { audioStream.Dispose(); } catch { }
                    audioStream = null;
                }
                else if (audioCodecId == ScrcpyCodecIds.Error)
                {
                    try { audioStream.Dispose(); } catch { }
                    audioStream = null;
                    throw new AudioEncoderFatalException();
                }
            }

            videoStream.ReadTimeoutMs = 0;
            return new ScrcpyProtocolSession(
                effectiveScid,
                deviceName,
                videoCodecId,
                audioCodecId,
                audioDegraded,
                shellStream,
                shellStream.InputStream,
                videoStream,
                videoStream.InputStream,
                audioStream,
                audioStream?.InputStream,
                controlStream,
                controlStream?.InputStream,
                controlStream?.OutputStream,
                controlStream);
        }
        catch
        {
            try { controlStream?.Dispose(); } catch { }
            try { audioStream?.Dispose(); } catch { }
            try { videoStream?.Dispose(); } catch { }
            try { shellStream.Dispose(); } catch { }
            throw;
        }
    }

    /// <summary>
    /// Starts a <c>scrcpy-server v5.1</c> session over the local ADB host daemon smart-socket
    /// (<c>127.0.0.1:5037</c>, <c>host:transport:&lt;serial&gt;</c>) for USB-connected Android devices.
    /// </summary>
    public static ScrcpyProtocolSession StartUsb(
        AdbHostBridgeClient bridge,
        string serial,
        ScrcpyProfile profile,
        string? scid = null,
        bool controlEnabled = true,
        int connectTimeoutMs = 4_000,
        string serverPath = ScrcpyServerOptions.RemoteServerPath,
        CancellationToken ct = default)
    {
        try
        {
            return StartUsbOnce(bridge, serial, profile, scid, controlEnabled, connectTimeoutMs, serverPath, forceAudioDegraded: false, ct);
        }
        catch (AudioEncoderFatalException) when (profile.AudioEnabled)
        {
            if (profile.AudioCodec != ScrcpyAudioCodec.Raw)
            {
                try
                {
                    return StartUsbOnce(
                        bridge,
                        serial,
                        profile with { AudioCodec = ScrcpyAudioCodec.Raw },
                        scid: null,
                        controlEnabled,
                        connectTimeoutMs,
                        serverPath,
                        forceAudioDegraded: false,
                        ct);
                }
                catch (AudioEncoderFatalException)
                {
                    // Fall through to video-only mode
                }
            }

            return StartUsbOnce(
                bridge,
                serial,
                profile with { AudioEnabled = false },
                scid: null,
                controlEnabled,
                connectTimeoutMs,
                serverPath,
                forceAudioDegraded: true,
                ct);
        }
    }

    private static ScrcpyProtocolSession StartUsbOnce(
        AdbHostBridgeClient bridge,
        string serial,
        ScrcpyProfile profile,
        string? scid,
        bool controlEnabled,
        int connectTimeoutMs,
        string serverPath,
        bool forceAudioDegraded,
        CancellationToken ct)
    {
        if (bridge is null) throw new ArgumentNullException(nameof(bridge));
        if (string.IsNullOrWhiteSpace(serial)) throw new ArgumentException("USB serial is required.", nameof(serial));

        var effectiveScid = scid ?? ScrcpyServerOptions.GenerateScid();
        var launchCmd = ScrcpyServerOptions.BuildLaunchCommand(profile, effectiveScid, controlEnabled, serverPath);
        var shellTcp = bridge.OpenServerServiceAsync(serial, $"shell:{launchCmd}", ct).GetAwaiter().GetResult();

        TcpClient? videoTcp = null;
        TcpClient? audioTcp = null;
        TcpClient? controlTcp = null;
        try
        {
            var socketName = $"scrcpy_{effectiveScid}";
            var service = $"localabstract:{socketName}";

            videoTcp = ConnectWithBackoff(() => bridge.OpenServerServiceAsync(serial, service, ct).GetAwaiter().GetResult(), socketName, connectTimeoutMs);
            var videoStream = videoTcp.GetStream();
            videoStream.ReadTimeout = Math.Max(8_000, connectTimeoutMs);
            var dummy = videoStream.ReadByte();
            if (dummy != 0)
                throw new IOException($"Expected scrcpy dummy byte 0x00, got {dummy}.");

            NetworkStream? audioStream = null;
            if (profile.AudioEnabled)
            {
                audioTcp = ConnectWithBackoff(() => bridge.OpenServerServiceAsync(serial, service, ct).GetAwaiter().GetResult(), socketName, connectTimeoutMs);
                audioStream = audioTcp.GetStream();
            }

            NetworkStream? controlStream = null;
            if (controlEnabled)
            {
                controlTcp = ConnectWithBackoff(() => bridge.OpenServerServiceAsync(serial, service, ct).GetAwaiter().GetResult(), socketName, connectTimeoutMs);
                controlStream = controlTcp.GetStream();
            }

            var nameBytes = new byte[DeviceNameBytes];
            ReadExact(videoStream, nameBytes);
            var deviceName = DecodeNullPaddedUtf8(nameBytes);
            var videoCodecId = ReadInt32BE(videoStream);
            if (videoCodecId == ScrcpyCodecIds.Disabled || videoCodecId == ScrcpyCodecIds.Error)
                throw new IOException($"scrcpy video stream failed to initialize (codecId={videoCodecId}).");

            var audioCodecId = ScrcpyCodecIds.Disabled;
            var audioDegraded = forceAudioDegraded;
            if (audioStream is not null)
            {
                audioStream.ReadTimeout = Math.Max(8_000, connectTimeoutMs);
                audioCodecId = ReadInt32BE(audioStream);
                audioStream.ReadTimeout = -1;
                if (audioCodecId == ScrcpyCodecIds.Disabled)
                {
                    audioDegraded = true;
                    try { audioTcp?.Dispose(); } catch { }
                    audioTcp = null;
                    audioStream = null;
                }
                else if (audioCodecId == ScrcpyCodecIds.Error)
                {
                    try { audioTcp?.Dispose(); } catch { }
                    audioTcp = null;
                    throw new AudioEncoderFatalException();
                }
            }

            videoStream.ReadTimeout = -1;
            return new ScrcpyProtocolSession(
                effectiveScid,
                deviceName,
                videoCodecId,
                audioCodecId,
                audioDegraded,
                shellTcp,
                shellTcp.GetStream(),
                videoTcp,
                videoStream,
                audioTcp,
                audioStream,
                controlTcp,
                controlStream,
                controlStream,
                controlAdbStream: null);
        }
        catch
        {
            try { controlTcp?.Dispose(); } catch { }
            try { audioTcp?.Dispose(); } catch { }
            try { videoTcp?.Dispose(); } catch { }
            try { shellTcp.Dispose(); } catch { }
            throw;
        }
    }

    private static T ConnectWithBackoff<T>(Func<T> connect, string socketName, int timeoutMs)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        var delayMs = 50;
        Exception? lastError = null;
        while (true)
        {
            try
            {
                return connect();
            }
            catch (Exception ex)
            {
                lastError = ex;
                if (Environment.TickCount64 >= deadline)
                    throw new IOException($"Timed out connecting to localabstract:{socketName}.", lastError);
                Thread.Sleep(delayMs);
                delayMs = Math.Min(delayMs + 50, 200);
            }
        }
    }

    private static void ReadExact(Stream input, byte[] buffer)
    {
        var pos = 0;
        while (pos < buffer.Length)
        {
            var n = input.Read(buffer, pos, buffer.Length - pos);
            if (n <= 0) throw new EndOfStreamException($"Stream closed after {pos}/{buffer.Length} bytes.");
            pos += n;
        }
    }

    private static int ReadInt32BE(Stream input)
    {
        var buf = new byte[4];
        ReadExact(input, buf);
        return BinaryPrimitives.ReadInt32BigEndian(buf);
    }

    private static string DecodeNullPaddedUtf8(byte[] bytes)
    {
        var end = Array.IndexOf(bytes, (byte)0);
        if (end < 0) end = bytes.Length;
        return Encoding.UTF8.GetString(bytes, 0, end);
    }

    public void Dispose()
    {
        Interlocked.Exchange(ref _disposed, 1);
        try { _controlResource?.Dispose(); } catch { }
        try { _audioResource?.Dispose(); } catch { }
        try { _videoResource.Dispose(); } catch { }
        try { _serverShellResource.Dispose(); } catch { }
    }
}


// --- Source: ScrcpyPlaybackHealth.cs ---
// Arrival and decode run on the reader. The watchdog never holds the decoder's lock.
public sealed class ScrcpyPlaybackHealth
{
    public enum Action { Hold, ResetVideo, RetryConnection }
    private readonly object _gate = new();
    private long _pendingSince = -1, _lastReset = -1;
    private int _outstanding, _attempts, _consecutiveOutputs;
    private bool _damaged, _waitingAfterReset, _needsFirstOutput;
    private long _firstWatchMs = -1;

    private void ClearBacklog()
    {
        _pendingSince = -1;
        _outstanding = 0;
        _damaged = false;
    }

    public void SessionChanged()
    {
        lock (_gate)
        {
            ClearBacklog();
            _needsFirstOutput = true;
        }
    }

    public void Received(long nowMs)
    {
        lock (_gate)
        {
            if (_pendingSince < 0) _pendingSince = nowMs;
            _outstanding++;
        }
    }

    public void Presented()
    {
        lock (_gate)
        {
            ClearBacklog();
            _needsFirstOutput = _waitingAfterReset = false;
            _firstWatchMs = -1;
            if (++_consecutiveOutputs >= 8) _attempts = 0;
        }
    }

    public void ReferencesLost()
    {
        lock (_gate)
        {
            _damaged = true;
            _consecutiveOutputs = 0;
        }
    }

    public Action Evaluate(long nowMs, bool enabled)
    {
        lock (_gate)
        {
            if (!enabled)
            {
                ClearBacklog();
                _waitingAfterReset = false;
                _firstWatchMs = -1;
                return Action.Hold;
            }
            // Static screens send no frames. Silence is not evidence of a stall.
            if (_needsFirstOutput && _firstWatchMs < 0) _firstWatchMs = nowMs;
            var firstTimedOut = _needsFirstOutput && nowMs - _firstWatchMs >= 4_000;
            var stalled = _outstanding >= 4 && nowMs - _pendingSince >= 1_400;
            var resetTimedOut = _waitingAfterReset && nowMs - _lastReset >= 5_000;
            if (!stalled && !_damaged && !resetTimedOut && !firstTimedOut) return Action.Hold;
            if (_lastReset >= 0 && nowMs - _lastReset < 5_000) return Action.Hold;
            if (_attempts >= 2) return Action.RetryConnection;
            _lastReset = nowMs;
            _consecutiveOutputs = 0;
            _attempts++;
            SessionChanged();
            _firstWatchMs = nowMs;
            _waitingAfterReset = true;
            return Action.ResetVideo;
        }
    }
}


// --- Source: ScrcpyReconnectHints.cs ---
/// <summary>Only constrain the next AUTO launch. No credentials, disk or WebDAV state.</summary>
internal sealed class ScrcpyReconnectHints
{
    private readonly record struct Key(string Id, ScrcpyConnectionMode Mode, AdaptiveTier EncoderTier);
    private readonly Dictionary<Key, (int Tier, long ObservedAt, long Rtt, int Proven, bool Weak)> _hints = new();

    private static Key Identify(ScrcpyProfile profile, ScrcpyDeviceProbe probe) =>
        new(profile.Id, profile.ConnectionMode, ScrcpyAdaptivePolicy.GetLadder(probe)[0]);

    internal void Remember(ScrcpyProfile profile, ScrcpyDeviceProbe probe, int tier, long nowMs, int proven = 0, bool weak = false)
    {
        var key = Identify(profile, probe);
        lock (_hints)
        {
            _hints.Remove(key);
            if (tier <= 0 && proven == 0 && !weak) return;
            if (_hints.Count >= 32) _hints.Remove(_hints.MinBy(e => e.Value.ObservedAt).Key);
            _hints[key] = (tier, nowMs, probe.RttMs, proven, weak);
        }
    }

    internal ScrcpyAdaptiveDecision Resolve(ScrcpyProfile profile, ScrcpyDeviceProbe probe, long nowMs)
    {
        var fresh = ScrcpyAdaptivePolicy.Resolve(profile, probe);
        if (!fresh.IsAdaptiveApplied) return fresh;
        var key = Identify(profile, probe);
        lock (_hints)
        {
            if (!_hints.TryGetValue(key, out var hint)) return fresh;
            if (nowMs - hint.ObservedAt is < 0 or >= 300_000)
            {
                _hints.Remove(key);
                return fresh;
            }
            // Ignore stale congestion after a substantial path improvement.
            if (probe.RttMs > 0 && probe.RttMs < hint.Rtt * 2 / 3) return fresh;
            var selected = hint.Tier > fresh.TierIndex ? ScrcpyAdaptivePolicy.ResolveTier(profile, probe, hint.Tier) : fresh;
            var comparable = hint.Rtt > 0 && probe.RttMs >= hint.Rtt * 2 / 3 && probe.RttMs <= hint.Rtt * 3 / 2;
            var audio = selected.EffectiveProfile;
            var weak = hint.Weak && comparable;
            return selected with
            {
                EffectiveProfile = weak && audio is { AudioEnabled: true, AudioCodec: ScrcpyAudioCodec.Opus, AudioBitRate: 128_000 }
                    ? audio with { AudioBitRate = 64_000 } : audio,
                RecentPressure = hint.Tier > fresh.TierIndex || weak,
                ProvenRate = comparable && !weak ? hint.Proven : 0,
            };
        }
    }
}


// --- Source: ScrcpyResolutionPlanner.cs ---
public sealed record ScrcpyDisplayMetrics(
    int PhysicalWidth,
    int PhysicalHeight,
    int PhysicalDpi,
    int? OverrideWidth = null,
    int? OverrideHeight = null,
    int? OverrideDpi = null)
{
    public bool HasValidPhysical => PhysicalWidth > 0 && PhysicalHeight > 0;
    public int EffectiveWidth => OverrideWidth is > 0 ? OverrideWidth.Value : PhysicalWidth;
    public int EffectiveHeight => OverrideHeight is > 0 ? OverrideHeight.Value : PhysicalHeight;
    public int EffectiveDpi => OverrideDpi is > 0 ? OverrideDpi.Value : (PhysicalDpi > 0 ? PhysicalDpi : 420);
}

public sealed record ScrcpyAdaptiveResolutionPlan(
    int Width,
    int Height,
    int Dpi,
    bool UseVirtualDisplay,
    string Spec);

/// <summary>
/// RDP-like adaptive client resolution planner for Android and Windows parity.
/// Computes 16px-aligned target dimensions matching the client viewport aspect ratio
/// (480px floor, 680k pixel budget for constrained software encoders), scales DPI proportionally,
/// and produces native <c>new_display</c> specs for <c>flex_display</c> virtual displays.
/// </summary>
public static class ScrcpyResolutionPlanner
{
    public const int MinDimension = 480;
    public const int MaxDimension = 2560;
    public const int Alignment = 16;
    public const int MinDpi = 200;
    public const int MaxDpi = 480;
    public const int ConstrainedSoftwareMaxPixels = 680_000;
    public const string WmSeparator = "__WM__";

    private static readonly Regex PhysicalSizeRegex = new(@"Physical\s+size:\s*(\d+)\s*x\s*(\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex OverrideSizeRegex = new(@"Override\s+size:\s*(\d+)\s*x\s*(\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex PhysicalDensityRegex = new(@"Physical\s+density:\s*(\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex OverrideDensityRegex = new(@"Override\s+density:\s*(\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static ScrcpyDisplayMetrics? ParseWmOutput(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;

        var physSizeMatch = PhysicalSizeRegex.Match(raw);
        var ovrSizeMatch = OverrideSizeRegex.Match(raw);
        var physDpiMatch = PhysicalDensityRegex.Match(raw);
        var ovrDpiMatch = OverrideDensityRegex.Match(raw);

        var physW = physSizeMatch.Success ? ParsePositive(physSizeMatch.Groups[1].Value) : 0;
        var physH = physSizeMatch.Success ? ParsePositive(physSizeMatch.Groups[2].Value) : 0;
        var ovrW = ovrSizeMatch.Success ? ParsePositiveNullable(ovrSizeMatch.Groups[1].Value) : null;
        var ovrH = ovrSizeMatch.Success ? ParsePositiveNullable(ovrSizeMatch.Groups[2].Value) : null;
        var physDpi = physDpiMatch.Success ? ParsePositive(physDpiMatch.Groups[1].Value) : 0;
        var ovrDpi = ovrDpiMatch.Success ? ParsePositiveNullable(ovrDpiMatch.Groups[1].Value) : null;

        if (physW <= 0 && physH <= 0 && physDpi <= 0 && ovrW is null && ovrDpi is null)
            return null;

        return new ScrcpyDisplayMetrics(physW, physH, physDpi, ovrW, ovrH, ovrDpi);
    }

    public static ScrcpyAdaptiveResolutionPlan? Plan(
        int clientWidthPx,
        int clientHeightPx,
        ScrcpyDeviceProbe probe,
        int tierMaxSize,
        ScrcpyDisplayMetrics? metrics,
        bool useVirtualDisplay)
    {
        if (clientWidthPx <= 0 || clientHeightPx <= 0) return null;
        if (probe is null) throw new ArgumentNullException(nameof(probe));

        // Mirror Android: avoid needless upscaling, including on narrow windows.
        // Account for the minimum dimension before rounding to macroblocks.
        var deviceLimit = probe.IsSoftwareOnly ? 1280 : 1920;
        var edge = Math.Max(MinDimension, tierMaxSize > 0 ? Math.Min(tierMaxSize, deviceLimit) : deviceLimit);
        var budget = !probe.IsSoftwareOnly || probe.CpuCount >= 4 ? int.MaxValue
            : edge <= 720 ? 360_000 : edge <= 960 ? 520_000 : ConstrainedSoftwareMaxPixels;
        var longSide = (double)Math.Max(clientWidthPx, clientHeightPx);
        var shortSide = (double)Math.Min(clientWidthPx, clientHeightPx);
        var scale = Math.Min(Math.Max(1.0, MinDimension / shortSide), edge / longSide);
        scale = Math.Min(scale, Math.Sqrt(budget / (longSide * shortSide)));
        scale = Math.Min(scale, budget / (MinDimension * longSide));
        var targetW = Align16FloorClamped(clientWidthPx * scale);
        var targetH = Align16FloorClamped(clientHeightPx * scale);

        var physDpi = metrics is { PhysicalDpi: > 0 } ? metrics.PhysicalDpi : 420;
        var physShort = metrics is { HasValidPhysical: true }
            ? Math.Min(metrics.PhysicalWidth, metrics.PhysicalHeight)
            : 1080;
        var targetShort = Math.Min(targetW, targetH);
        var scaledDpi = (int)Math.Round(physDpi * (double)targetShort / Math.Max(1, physShort), MidpointRounding.AwayFromZero);
        var dpi = Math.Clamp(scaledDpi, MinDpi, MaxDpi);

        return new ScrcpyAdaptiveResolutionPlan(
            Width: targetW,
            Height: targetH,
            Dpi: dpi,
            UseVirtualDisplay: useVirtualDisplay,
            Spec: $"{targetW}x{targetH}/{dpi}");
    }

    public static string BuildApplyWmCommand(int width, int height, int dpi)
    {
        var w = Math.Clamp(width, MinDimension, MaxDimension);
        var h = Math.Clamp(height, MinDimension, MaxDimension);
        var d = Math.Clamp(dpi, MinDpi, MaxDpi);
        return $"wm size {w}x{h}; wm density {d}";
    }

    public static string BuildRestoreWmCommand(ScrcpyDisplayMetrics? original)
    {
        var sizeCmd = original is { OverrideWidth: > 0, OverrideHeight: > 0 }
            ? $"wm size {original.OverrideWidth.Value}x{original.OverrideHeight.Value}"
            : "wm size reset";
        var dpiCmd = original is { OverrideDpi: > 0 }
            ? $"wm density {original.OverrideDpi.Value}"
            : "wm density reset";
        return $"{sizeCmd}; {dpiCmd}";
    }

    private static int Align16FloorClamped(double value)
    {
        var floored = (int)Math.Floor(value / Alignment) * Alignment;
        return Math.Clamp(floored, MinDimension, MaxDimension);
    }

    private static int ParsePositive(string text) =>
        int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) && v > 0 ? v : 0;

    private static int? ParsePositiveNullable(string text) =>
        int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) && v > 0 ? v : null;
}


// --- Source: ScrcpyRuntimeAdaptiveMonitor.cs ---
public enum AdaptiveActionKind { Hold, Downgrade, Upgrade }

public sealed record AdaptiveSample(
    long TimestampMs,
    double VideoFps,
    double TargetFps,
    long ControlRttMs,
    double DecodeLatencyMs,
    long BytesPerSec,
    bool IsStaticScreen = false,
    bool IsInteractiveActive = false,
    long CurrentTierMaxRttMs = 0L,
    long PendingMs = 0L,
    ScrcpyStreamPressure.Window Traffic = default,
    bool RecentInput = false);

public sealed record AdaptiveMonitorDecision(AdaptiveActionKind Action, int TargetTierIndex, string Reason);

/// <summary>Only AUTO. Rate changes are live. Format changes wait for a clean input boundary.</summary>
public sealed class ScrcpyRuntimeAdaptiveMonitor
{
    public const long EvalIntervalMs = 500L;
    public const int DowngradeStreakRequired = 5;
    public const int UpgradeStreakRequired = 12;
    public const long UpgradeCooldownMs = 30_000L;
    public const long MinCongestionRttMs = 350L;

    private readonly IReadOnlyList<AdaptiveTier>? _ladder;
    public int CurrentTierIndex { get; private set; }
    public int TierCount { get; }
    public int BitRate { get; private set; }
    private int _slow, _overshoot, _clearWindows;
    private long _lastRateChange, _drainEstimate;
    private int _congested, _deferredTier = -1;
    private long _healthyMs, _lastHealthy, _lastClear, _lastEvaluation;
    private bool _probing;
    private long? _lastUpgrade;
    private long _retryMs = UpgradeCooldownMs;
    private long _lastSwitch, _deferredUntil;
    private long _baseline = long.MaxValue, _lastAckRtt, _lastAckAt;

    public ScrcpyRuntimeAdaptiveMonitor(int initialTierIndex, int tierCount, IReadOnlyList<AdaptiveTier>? ladder = null, bool recentPressure = false)
    {
        if (tierCount < 1 || ladder != null && ladder.Count != tierCount)
            throw new ArgumentOutOfRangeException(nameof(tierCount));
        TierCount = tierCount;
        _ladder = ladder;
        _probing = !recentPressure;
        Reset(initialTierIndex);
        _lastRateChange = -1000;
    }

    // Preserve the applied rate when recording freezes the controller or
    // a touch cancels a pending format change before it reaches the wire.
    public void Reset(int tierIndex, long nowMs = 0, int? appliedBitRate = null)
    {
        CurrentTierIndex = Math.Clamp(tierIndex, 0, TierCount - 1);
        var nominal = _ladder?[CurrentTierIndex].BitRate ?? 900_000;
        BitRate = appliedBitRate is int rate && rate > 0 && rate <= nominal ? rate : nominal;
        _slow = _overshoot = _clearWindows = 0;
        _drainEstimate = 0;
        _lastRateChange = nowMs;
        _congested = 0;
        _healthyMs = 0;
        _lastHealthy = _lastClear = -1;
        _lastEvaluation = nowMs;
        _deferredTier = -1;
        _lastSwitch = nowMs;
    }

    public AdaptiveMonitorDecision Evaluate(AdaptiveSample sample)
    {
        var hold = new AdaptiveMonitorDecision(AdaptiveActionKind.Hold, CurrentTierIndex, string.Empty);
        if (TierCount < 2) return hold;
        var now = sample.TimestampMs;
        var step = Math.Clamp(now - _lastEvaluation, 0L, EvalIntervalMs);
        _lastEvaluation = now;
        if (_lastHealthy >= 0 && (now - _lastHealthy is < 0 or > 15_000)) _healthyMs = 0;
        if (_lastClear >= 0 && (now - _lastClear is < 0 or > 8_000)) _clearWindows = 0;
        var rtt = sample.ControlRttMs;
        if (rtt > 0)
        {
            _baseline = Math.Min(_baseline, rtt);
            _lastAckAt = now;
            _lastAckRtt = rtt;
        }
        var traffic = sample.Traffic;
        var moving = !sample.IsStaticScreen && sample.VideoFps >= Math.Min(8, Math.Max(1, sample.TargetFps));
        var active = traffic.Frames >= 3;
        var growing = traffic.Frames > 0 && traffic.GrowthMs >= 60 && traffic.BacklogMs >= 200;
        var delayed = active && traffic.BacklogMs >= 220 && traffic.GrowthMs >= -20 &&
                      (traffic.GrowthMs >= 15 || traffic.BacklogMs >= 360 || sample.PendingMs >= 200);
        _slow = delayed ? Math.Min(6, _slow + 1) : 0;
        var queued = growing || _slow >= 3;
        var threshold = Math.Min(
            Math.Max(MinCongestionRttMs, Math.Min(320, _ladder?[CurrentTierIndex].MaxControlRttMs ?? sample.CurrentTierMaxRttMs) * 2),
            Math.Max(250, Math.Min(320, _baseline) * 3 + 80));
        var late = active && rtt > 0 && rtt > Math.Min(320, _baseline) * 2 + 75;
        var urgent = sample.PendingMs >= 1500 || growing && traffic.BacklogMs >= 900 && _congested > 0;
        var receivedFps = traffic.Frames * 1000.0 / Math.Max(1L, traffic.ElapsedMs);
        var decoderBusy = !sample.IsStaticScreen && active &&
            (sample.DecodeLatencyMs >= 65 || traffic.Frames >= 6 && sample.VideoFps * 2 < receivedFps &&
                (sample.DecodeLatencyMs >= 35 || sample.VideoFps == 0));
        var pressure = urgent || queued || sample.PendingMs >= 500 || rtt >= threshold || decoderBusy;
        if (growing && traffic.ReceivedBps > 0)
            _drainEstimate = _drainEstimate == 0 ? traffic.ReceivedBps : (_drainEstimate * 2 + traffic.ReceivedBps) / 3;
        else if (!delayed) _drainEstimate = 0;
        var nominal = _ladder?[CurrentTierIndex].BitRate ?? 900_000;

        // Immediate rate-only feedback is safe even during a held pointer or composition.
        if (pressure || late)
        {
            _clearWindows = 0;
            if (now - _lastRateChange >= 900 && (queued || sample.PendingMs >= 500 || late || rtt >= threshold))
            {
                // During an extended drag, cut rate further rather than changing geometry.
                var severe = urgent && _congested > 0 || growing && _congested >= 2 ||
                             _slow >= 4 && traffic.BacklogMs >= 450;
                var floor = severe ? 300_000 : Math.Max(300_000, nominal / 3);
                var cut = BitRate * (urgent ? 55 : growing ? 70 : 82) / 100;
                var limit = _drainEstimate > 0 && growing ? (int)Math.Min(cut, _drainEstimate * 85 / 100) : cut;
                BitRate = Math.Clamp(limit, Math.Min(floor, BitRate), BitRate);
                _lastRateChange = now;
            }
        }
        else if (moving && active && traffic.BacklogMs < 140 && sample.PendingMs < 120 &&
                 traffic.ReceivedBps >= BitRate / 4 && rtt < threshold)
        {
            _lastClear = now;
            _clearWindows = Math.Min(_clearWindows + 1, 4);
            if (_clearWindows >= 3 && traffic.ReceivedBps >= nominal * 3L / 4) _deferredTier = -1;
            if (_clearWindows >= 4 && BitRate < nominal && now - _lastRateChange >= 1000)
            {
                BitRate = Math.Min(nominal, BitRate + Math.Max(50_000, BitRate / 8));
                _lastRateChange = now;
            }
        }
        else if (active || sample.PendingMs >= 120) _clearWindows = 0;
        _overshoot = active && BitRate <= nominal / 2 && traffic.BacklogMs >= 220 && traffic.GrowthMs >= -20
            ? Math.Min(6, _overshoot + 1) : 0;
        if (pressure || _overshoot >= 3)
        {
            _healthyMs = Math.Max(0, _healthyMs - 2_000);
            if (urgent || _congested >= 1) _probing = false;
            _congested = Math.Min(DowngradeStreakRequired, _congested + (growing ? 2 : 1));
            if ((urgent || _congested >= DowngradeStreakRequired) && CurrentTierIndex < TierCount - 1)
            {
                var target = Math.Min(TierCount - 1, CurrentTierIndex + (urgent ? 2 : 1));
                // Only estimate capacity while the sender actually outpaces the receiver.
                if (growing && _drainEstimate > 0 && _ladder != null)
                    while (target < TierCount - 1 && _ladder[target].BitRate > _drainEstimate * 4 / 5)
                        target++;
                _deferredTier = Math.Max(_deferredTier, target);
                _deferredUntil = now + 2_000;
            }
        }
        else _congested = active && traffic.BacklogMs >= 180 && traffic.GrowthMs >= -20
            ? Math.Max(0, _congested - 1) : 0;
        if (_deferredTier >= 0 && now > _deferredUntil) _deferredTier = -1;
        if (_deferredTier >= 0)
        {
            if (sample.IsInteractiveActive || now - _lastSwitch < (urgent ? 1500 : 3500)) return hold;
            // Back off an unsuccessful higher-quality trial on a saturated link.
            _probing = false;
            _retryMs = _lastUpgrade is long upgraded && now - upgraded < 15_000
                ? Math.Min(240_000L, _retryMs * 2) : UpgradeCooldownMs;
            _lastUpgrade = null;
            var previousRate = BitRate;
            Reset(_deferredTier, now);
            BitRate = Math.Min(BitRate, previousRate);
            return new AdaptiveMonitorDecision(AdaptiveActionKind.Downgrade, CurrentTierIndex, "congestion");
        }
        if (pressure || _overshoot >= 3 || CurrentTierIndex == 0) return hold;
        var nextRtt = Math.Min(1000L, _ladder?[CurrentTierIndex - 1].MaxControlRttMs ?? 120L);
        var fast = _probing && now < UpgradeCooldownMs;
        var required = fast ? 4_000L : UpgradeStreakRequired * EvalIntervalMs;
        var deadline = fast ? 8_000L : _retryMs;
        var ackFits = now - _lastAckAt > 5000 || _lastAckRtt <= nextRtt * 85 / 100;
        if (late || !ackFits || sample.PendingMs >= 150 || traffic.BacklogMs >= 150 ||
            BitRate < nominal || (active && sample.DecodeLatencyMs >= 25))
        {
            _healthyMs = Math.Max(0, _healthyMs - step * 2);
            return hold;
        }
        if (moving && active && traffic.ReceivedBps >= nominal / 2)
        {
            _healthyMs = Math.Min(UpgradeStreakRequired * EvalIntervalMs, _healthyMs + step);
            _lastHealthy = now;
        }
        else if (active) return hold;
        // Count loaded video windows only. Finish a swipe before a format change.
        if (_lastHealthy < 0 || (now - _lastHealthy is < 0 or > 3_000) || _healthyMs < required ||
            now - _lastSwitch < deadline || sample.IsInteractiveActive || sample.RecentInput) return hold;
        _lastUpgrade = now;
        Reset(CurrentTierIndex - 1, now);
        BitRate = Math.Min(BitRate, nominal + nominal / 4);
        return new AdaptiveMonitorDecision(AdaptiveActionKind.Upgrade, CurrentTierIndex, "recovered");
    }
}


// --- Source: ScrcpyServerOptions.cs ---
/// <summary>
/// Builds <c>scrcpy-server v5.1</c> launch and query commands and verifies/deploys
/// the selected, pinned server over <see cref="AdbSyncClient"/>.
/// </summary>
public static class ScrcpyServerOptions
{
    public const string ServerVersion = "5.1";
    public const string ServerSha256 = "7adb82c9634e015df3b34d7eef44a2a0fde4cd2a5d302a886e438e47f15c1739";
    public const long ServerSize = 734514L;
    public const string RemoteServerPath = "/data/local/tmp/scrcpy-server.jar";

    internal sealed record ServerAsset(string FileName, string RemotePath, string Sha256, long Size)
    {
        public string BundledPath => Path.Combine(AppContext.BaseDirectory, "scrcpy", FileName);
    }

    internal static readonly ServerAsset CodecProbe = new("rdpsync-codec-v1.jar",
        "/data/local/tmp/rdpsync-codec-v1.jar", "c39398f787aed76b08a4ad6ca3dc3b21121464d5bc1c42309c70c189d438022f", 5272L);
    private static readonly ServerAsset Stock = new("scrcpy-server.jar", RemoteServerPath, ServerSha256, ServerSize);
    private static readonly ServerAsset Adaptive = new("rdpsync-video-5.1-v1.jar",
        "/data/local/tmp/rdpsync-video-5.1-v1.jar",
        "85edc0315270b7210769a81aa8306a33067492044401a347357497c29fb591f3", 221228L);

    // Use the original preset. A resolved Auto tier is a concrete custom encoder configuration.
    internal static ServerAsset ServerFor(ScrcpyProfile profile) =>
        profile.QualityPreset == ScrcpyQualityPreset.Auto && profile.VideoSource == ScrcpyVideoSource.Display
            ? Adaptive : Stock;

    private static readonly Regex ScidRegex = new(@"^[0-9a-f]{8}$", RegexOptions.Compiled);
    private static readonly HashSet<string> ValidQueryFlags = new(StringComparer.Ordinal)
    {
        "list_cameras", "list_displays", "list_apps", "list_encoders",
    };

    public static string GenerateScid()
    {
        var value = RandomNumberGenerator.GetInt32(0, int.MaxValue);
        return value.ToString("x8");
    }

    public static int EffectiveMaxSize(ScrcpyProfile profile) => profile.QualityPreset switch
    {
        ScrcpyQualityPreset.Auto => 1920,
        ScrcpyQualityPreset.Fast720p => 1280,
        ScrcpyQualityPreset.Balanced1080p => 1920,
        ScrcpyQualityPreset.Original => 0,
        ScrcpyQualityPreset.Custom => profile.MaxSize,
        _ => profile.MaxSize,
    };

    public static int EffectiveVideoBitRate(ScrcpyProfile profile) => profile.QualityPreset switch
    {
        ScrcpyQualityPreset.Auto => 8_000_000,
        ScrcpyQualityPreset.Fast720p => 4_000_000,
        ScrcpyQualityPreset.Balanced1080p => 8_000_000,
        ScrcpyQualityPreset.Original => 16_000_000,
        ScrcpyQualityPreset.Custom => profile.VideoBitRate,
        _ => profile.VideoBitRate,
    };

    public static string BuildLaunchCommand(
        ScrcpyProfile profile,
        string scid,
        bool controlEnabled = true,
        string serverPath = RemoteServerPath)
    {
        if (profile is null) throw new ArgumentNullException(nameof(profile));
        if (string.IsNullOrEmpty(scid) || !ScidRegex.IsMatch(scid))
            throw new ArgumentException("scid must be 8 lowercase hex characters.", nameof(scid));

        var args = new List<string>
        {
            $"CLASSPATH={serverPath}",
            "app_process",
            "/",
            "com.genymobile.scrcpy.Server",
            ServerVersion,
            $"scid={scid}",
            "log_level=info",
            "tunnel_forward=true",
            "cleanup=false",
            "send_dummy_byte=true",
            "send_device_meta=true",
            "send_frame_meta=true",
            "video=true",
            $"video_source={profile.VideoSource.ToWire()}",
            $"video_codec={profile.VideoCodec.ToWire()}",
            $"video_bit_rate={EffectiveVideoBitRate(profile)}",
        };

        var maxSize = EffectiveMaxSize(profile);
        if (maxSize > 0) args.Add($"max_size={maxSize}");
        if (profile.MaxFps > 0) args.Add($"max_fps={profile.MaxFps}");

        if (profile.VideoSource == ScrcpyVideoSource.Display)
        {
            args.Add("downsize_on_error=true");
            args.Add("video_codec_options=i-frame-interval=2");

            if (profile.NewDisplayEnabled)
            {
                args.Add($"new_display={profile.NewDisplaySpec ?? string.Empty}");
                args.Add("flex_display=true");
                args.Add("display_ime_policy=local");
            }
            else if (profile.DisplayId != 0)
            {
                args.Add($"display_id={profile.DisplayId}");
            }
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(profile.CameraId))
                args.Add($"camera_id={profile.CameraId}");
            else
                args.Add($"camera_facing={profile.CameraFacing.ToWire()}");

            if (!string.IsNullOrWhiteSpace(profile.CameraSize))
                args.Add($"camera_size={profile.CameraSize}");
            if (profile.CameraFps.HasValue)
                args.Add($"camera_fps={profile.CameraFps.Value}");
            if (profile.CameraHighSpeed)
                args.Add("camera_high_speed=true");
        }

        args.Add($"audio={(profile.AudioEnabled ? "true" : "false")}");
        if (profile.AudioEnabled)
        {
            args.Add($"audio_codec={profile.AudioCodec.ToWire()}");
            args.Add($"audio_source={profile.AudioSource.ToWire()}");
            args.Add($"audio_bit_rate={profile.AudioBitRate}");
            if (profile.AudioDup) args.Add("audio_dup=true");
        }

        // Control channel MUST remain enabled in BOTH display and camera modes (torch/zoom in camera mode).
        args.Add($"control={(controlEnabled ? "true" : "false")}");
        if (controlEnabled && profile.VideoSource == ScrcpyVideoSource.Display)
        {
            args.Add($"clipboard_autosync={(profile.ClipboardAutosync ? "true" : "false")}");
            args.Add($"stay_awake={(profile.StayAwake ? "true" : "false")}");
            args.Add($"power_off_on_close={(profile.PowerOffOnClose ? "true" : "false")}");
            args.Add($"show_touches={(profile.ShowTouches ? "true" : "false")}");
        }

        return string.Join(" ", args);
    }

    internal static void VerifyServer(byte[] bytes, string sha = ServerSha256, long size = ServerSize)
    {
        if (bytes.LongLength != size || !Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes))
            .Equals(sha, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Unexpected RdpSync server asset.");
    }

    public static string BuildQueryCommand(string queryFlag, string serverPath = RemoteServerPath)
    {
        if (!ValidQueryFlags.Contains(queryFlag))
            throw new ArgumentException($"Unsupported scrcpy query flag: {queryFlag}", nameof(queryFlag));
        return $"CLASSPATH={serverPath} app_process / com.genymobile.scrcpy.Server {ServerVersion} cleanup=false {queryFlag}=true";
    }

    /// <summary>
    /// Verify the selected server by length and SHA-256. Returns true if pushed.
    /// </summary>
    public static bool EnsureServerDeployed(
        AdbClient adbClient,
        AdbSyncClient syncClient,
        Func<byte[]> loadServerBytes,
        string expectedSha256 = ServerSha256,
        long expectedSize = ServerSize,
        string remotePath = RemoteServerPath)
    {
        AdbStatResult? stat = null;
        try { stat = syncClient.Stat(remotePath); } catch { }

        if (stat is { Exists: true } && stat.Size == expectedSize)
        {
            var hashOut = string.Empty;
            try
            {
                hashOut = adbClient.ExecShell(
                    $"sha256sum {remotePath} 2>/dev/null || toybox sha256sum {remotePath} 2>/dev/null");
            }
            catch { }

            if (hashOut.Trim().StartsWith(expectedSha256, StringComparison.OrdinalIgnoreCase))
                return false;
        }

        var bytes = loadServerBytes();
        VerifyServer(bytes, expectedSha256, expectedSize);
        using var ms = new MemoryStream(bytes, writable: false);
        syncClient.Push(remotePath, ms, mode: 0b110_100_100, totalBytes: bytes.Length);
        return true;
    }
}


// --- Source: ScrcpyStreamPressure.cs ---
/// <summary>Per-stream clock deltas. Remote capture time is not a round-trip measurement.</summary>
public sealed class ScrcpyStreamPressure
{
    public readonly record struct Window(long BacklogMs, long GrowthMs, long ReceivedBps, int Frames, long ElapsedMs = 500);
    private readonly object _gate = new();
    private long _lastArrival = -1, _lastPts = -1, _backlog, _previousBacklog, _bytes;
    private int _frames;
    private long _lastAck, _lastProgress = -1;

    public void ResetVideo()
    {
        lock (_gate)
        {
            _lastArrival = _lastPts = -1;
            _previousBacklog = _backlog = _bytes = _frames = 0;
        }
    }

    public void Received(long nowMs, long ptsUs, int size)
    {
        lock (_gate)
        {
            var pts = ptsUs / 1000;
            var elapsed = nowMs - _lastArrival;
            var media = pts - _lastPts;
            if (_lastArrival < 0 || elapsed is < 0 or > 5000 || media is < 0 or > 5000)
                _backlog = _previousBacklog = 0;
            else
                _backlog = Math.Clamp(_backlog + elapsed - media, 0L, 10_000L);
            _lastArrival = nowMs;
            _lastPts = pts;
            _bytes += size;
            _frames++;
        }
    }

    public long BacklogMs(long nowMs)
    {
        lock (_gate) return _lastArrival >= 0 && nowMs - _lastArrival < 1500 ? _backlog : 0;
    }

    public Window Sample(long elapsedMs)
    {
        lock (_gate)
        {
            var result = new Window(_backlog, _backlog - _previousBacklog, _bytes * 8000 / Math.Max(1, elapsedMs), _frames, elapsedMs);
            _previousBacklog = _backlog;
            _bytes = _frames = 0;
            return result;
        }
    }

    public bool ControlTimedOut(long nowMs, long waitingMs, long acknowledgements)
    {
        lock (_gate)
        {
            if (acknowledgements != _lastAck)
            {
                _lastAck = acknowledgements;
                _lastProgress = nowMs;
            }
            var progress = Math.Max(_lastProgress, _lastArrival);
            var live = progress >= 0 && nowMs - progress is >= 0 and <= 1500;
            return waitingMs >= (live ? 16_000L : 10_000L);
        }
    }

    // Two RTTs of compressed video, not a whole file-transfer window.
    // A 64 KiB floor alone would queue 350 ms ahead of input at 1.5 Mbit/s.
    private static long Budget(int bitRate, long openRttMs) =>
        bitRate * Math.Clamp(openRttMs, 40L, 200L) / 4000L;

    public static int VideoCredit(int bitRate, long openRttMs) =>
        (int)Math.Clamp(Budget(bitRate, openRttMs), 24L * 1024, 256L * 1024);

    // Reserve bounded credit at ADB OPEN, then release it as the encoder recovers.
    internal static int OpeningVideoCredit(int current, bool adaptive, bool tunnel) =>
        !adaptive ? current : Math.Min(current * 2, tunnel ? 96 * 1024 : 256 * 1024);

    public static int AudioCredit(int bitRate, long openRttMs) =>
        (int)Math.Clamp(Budget(bitRate, openRttMs), 12L * 1024, 96L * 1024);
}


// --- Source: ScrcpyVideoBudget.cs ---
/// <summary>A_OPEN is spendable immediately. Only a recently measured clean link gets extra
/// headroom. Withhold and release earned video ACKs independently of input/audio.</summary>
public sealed class ScrcpyVideoBudget
{
    private long _rtt, _observed, _lastUseful = -1;
    private int _clean, _low;
    public int Opening { get; }
    public int Current { get; private set; }
    public int Proven { get; private set; }
    public bool Weak { get; private set; }

    public ScrcpyVideoBudget(int rate, long openRttMs, bool tunnel, bool recentPressure, int provenRate)
    {
        _rtt = Math.Clamp(openRttMs, 1, 200);
        var initial = ScrcpyStreamPressure.VideoCredit(rate, _rtt);
        Opening = !tunnel ? ScrcpyStreamPressure.OpeningVideoCredit(initial, true, false)
            : recentPressure ? Math.Min(initial * 2, 48 * 1024)
            : provenRate >= 3_000_000 ? (int)Math.Min(192 * 1024L, Math.Max(Math.Min(initial * 2L, 96 * 1024L), provenRate * _rtt / 5000))
            : ScrcpyStreamPressure.OpeningVideoCredit(initial, true, true);
        Current = Math.Min(initial, Opening);
    }

    public int Observe(long now, int rate, long ackMs, long pendingMs, ScrcpyStreamPressure.Window window)
    {
        var active = window.Frames >= 3;
        var congested = pendingMs >= 200 || ackMs > Math.Max(180L, _rtt * 2 + 50) ||
            window.Frames > 0 && (window.BacklogMs >= 200 || window.GrowthMs >= 90 && window.BacklogMs >= 120);
        if (now - _lastUseful is < 0 or > 5000)
        {
            _clean = _low = 0;
            _observed = 0;
        }
        if (active || congested) _lastUseful = now;
        if (congested)
        {
            _clean = Proven = 0;
            _observed = 0;
            _low = rate <= 900_000 && active && window.BacklogMs >= 200 ? _low + 1 : 0;
            if (_low >= 3) Weak = true;
            var drain = active && window.ReceivedBps > 0 ? (int)Math.Min(rate, window.ReceivedBps) : rate;
            Current = Math.Max(24 * 1024, Math.Min(Current * 3 / 4, ScrcpyStreamPressure.VideoCredit(drain, _rtt)));
        }
        else if (active && pendingMs < 120 && window.BacklogMs < 120 && window.GrowthMs < 60)
        {
            _low = 0;
            // Do not use a queue-inflated RTT as evidence for opening a larger window.
            if (ackMs is >= 1 and <= 200) _rtt = (_rtt * 7 + ackMs + 4) / 8;
            var received = Math.Min(rate, window.ReceivedBps);
            _observed = _observed == 0 ? received : (3 * _observed + received) / 4;
            // A contracted window can itself keep a good link below rate/3.
            var windowBps = Current * 8000L / Math.Max(40L, _rtt);
            _clean = received >= Math.Min(rate / 3L, windowBps * 2 / 3) ? Math.Min(12, _clean + 1) : 0;
            if (_clean >= 12 && _observed >= 1_500_000)
            {
                Proven = (int)_observed;
                Weak = false;
            }
            var target = ScrcpyStreamPressure.VideoCredit((int)Math.Min(rate, _observed * 2), _rtt);
            if (_clean >= 3 && target > Current)
                Current = Math.Min(Opening, Math.Min(target, Current + Math.Max(4096, Current / 8)));
        }
        Current = Math.Min(Current, ScrcpyStreamPressure.VideoCredit(rate, _rtt));
        return Current;
    }
}


// --- Source: ScrcpyHardwareKeyboard.cs ---
// Optional hardware mode only. Text composition still belongs to the local WPF editor.
// scrcpy releases the device when its control connection closes.
internal sealed class ScrcpyHardwareKeyboard(Func<byte[], bool> send)
{
    private const int Id = 1;
    private static readonly byte[] Descriptor = Convert.FromHexString(
        "05010906A101050719E029E71500250175019508810295017508810195067508" +
        "150025650507190029658100C0");
    private readonly List<byte> _held = new(6);
    private bool _registered;

    internal bool Send(int action, int code, int meta)
    {
        byte usage = code switch
        {
            66 => 0x28, 111 => 0x29, 67 => 0x2A, 61 => 0x2B,
            122 => 0x4A, 92 => 0x4B, 112 => 0x4C, 123 => 0x4D, 93 => 0x4E,
            22 => 0x4F, 21 => 0x50, 20 => 0x51, 19 => 0x52,
            _ => 0
        };
        if (usage == 0 || action is not (0 or 1)) return false;
        if (action == 0)
        {
            if (_held.Contains(usage)) return true; // hardware repeat is handled by Android
            if (_held.Count == 6) return false;
            if (!_registered)
            {
                _registered = send(ScrcpyControlWriter.EncodeUhidCreate(Id, 0x18d1, 0x4ee7,
                    "RdpSync UHID Keyboard", Descriptor));
                if (!_registered) return false;
            }
            _held.Add(usage);
        }
        else if (!_held.Remove(usage)) return false;

        var report = new byte[8];
        if (_held.Count > 0)
            report[0] = (byte)(((meta & 4096) != 0 ? 1 : 0) | ((meta & 1) != 0 ? 2 : 0) |
                ((meta & 2) != 0 ? 4 : 0));
        _held.CopyTo(report, 2);
        send(ScrcpyControlWriter.EncodeUhidInput(Id, report));
        return true;
    }
}


// --- Source: ScrcpyMp4Recorder.cs ---
/// <summary>
/// Zero-transcode pure C# ISO-BMFF (MP4) muxer converting Annex-B H.264/H.265 streams into
/// standard playable <c>.mp4</c> files (<c>ftyp</c> + <c>mdat</c> + <c>moov</c>) with zero FFmpeg dependencies.
/// </summary>
public sealed class ScrcpyMp4Recorder : IDisposable
{
    private const uint Timescale = 90_000;
    private const uint DefaultSampleDurationTicks = 1_500; // 60 fps fallback (90000 / 60)

    private readonly object _gate = new();
    private readonly string _outputPath;
    private readonly int _codecId;
    private readonly List<SampleEntry> _samples = new();

    private FileStream? _stream;
    private long _mdatHeaderPos;
    private long _mdatPayloadStart;
    private int _width;
    private int _height;
    private byte[]? _sps;
    private byte[]? _pps;
    private bool _finalized;

    private readonly record struct SampleEntry(
        uint Size,
        uint Offset,
        long PtsUs,
        bool IsSync);

    public string OutputPath => _outputPath;
    public int FrameCount => _samples.Count;
    public long BytesWritten { get; private set; }
    public bool IsRecording => _stream is not null && !_finalized;

    public ScrcpyMp4Recorder(string outputPath, int width, int height, int codecId = ScrcpyCodecIds.H264)
    {
        if (string.IsNullOrWhiteSpace(outputPath))
            throw new ArgumentException("Output path is required.", nameof(outputPath));
        _outputPath = outputPath;
        _width = Math.Max(16, width);
        _height = Math.Max(16, height);
        _codecId = codecId;
    }

    public static string BuildDefaultRecordingPath(string deviceName, string? baseDirectory = null)
    {
        var dir = string.IsNullOrWhiteSpace(baseDirectory)
            ? Path.Combine(string.IsNullOrWhiteSpace(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos)) ? Path.GetTempPath() : Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "RdpSync")
            : baseDirectory;
        var safeName = SanitizeFileName(string.IsNullOrWhiteSpace(deviceName) ? "Android" : deviceName);
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        return Path.Combine(dir, $"RdpSync_{safeName}_{stamp}.mp4");
    }

    public void Start()
    {
        lock (_gate)
        {
            if (_stream is not null) return;
            var dir = Path.GetDirectoryName(_outputPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            _stream = new FileStream(_outputPath, FileMode.Create, FileAccess.ReadWrite, FileShare.Read);

            // 1. ftyp box (isom / iso2 / avc1 / mp41)
            WriteBox(_stream, "ftyp", ms =>
            {
                WriteFourCc(ms, "isom");
                WriteUInt32BE(ms, 0x00000200);
                WriteFourCc(ms, "isom");
                WriteFourCc(ms, "iso2");
                WriteFourCc(ms, _codecId == ScrcpyCodecIds.H265 ? "hvc1" : "avc1");
                WriteFourCc(ms, "mp41");
            });

            // 2. Placeholder mdat box (size patched on Finish)
            _mdatHeaderPos = _stream.Position;
            WriteUInt32BE(_stream, 8);
            WriteFourCc(_stream, "mdat");
            _mdatPayloadStart = _stream.Position;
        }
    }

    public void UpdateDimensions(int width, int height)
    {
        if (width <= 0 || height <= 0) return;
        lock (_gate)
        {
            _width = width;
            _height = height;
        }
    }

    public void WriteConfig(byte[] annexBConfig)
    {
        if (annexBConfig is null || annexBConfig.Length == 0) return;
        lock (_gate)
        {
            foreach (var nal in SplitAnnexBNalUnits(annexBConfig))
            {
                CaptureParameterSet(nal);
            }
        }
    }

    public void WriteFrame(ScrcpyPacket.Frame frame)
    {
        if (frame is null || frame.Data.Length == 0) return;
        lock (_gate)
        {
            if (_stream is null || _finalized) return;

            var nals = SplitAnnexBNalUnits(frame.Data);
            if (nals.Count == 0) return;

            var sampleStart = _stream.Position;
            uint sampleSize = 0;
            var lenBuf = new byte[4];

            foreach (var nal in nals)
            {
                if (nal.Length == 0) continue;
                CaptureParameterSet(nal);
                BinaryPrimitives.WriteUInt32BigEndian(lenBuf, (uint)nal.Length);
                _stream.Write(lenBuf, 0, 4);
                _stream.Write(nal, 0, nal.Length);
                sampleSize += (uint)(4 + nal.Length);
            }

            if (sampleSize == 0) return;
            _samples.Add(new SampleEntry(sampleSize, (uint)sampleStart, frame.PtsUs, frame.IsKeyFrame));
            BytesWritten += sampleSize;
        }
    }

    public void Finish()
    {
        lock (_gate)
        {
            if (_stream is null || _finalized) return;
            _finalized = true;

            try
            {
                var mdatEnd = _stream.Position;
                var mdatSize = mdatEnd - _mdatHeaderPos;
                if (mdatSize > uint.MaxValue)
                    throw new IOException("MP4 recording exceeded 4 GiB 32-bit mdat limit.");

                // Patch mdat box length
                _stream.Position = _mdatHeaderPos;
                WriteUInt32BE(_stream, (uint)mdatSize);
                _stream.Position = mdatEnd;

                // Append moov box
                var moov = BuildMoovBox();
                _stream.Write(moov, 0, moov.Length);
                _stream.Flush();
            }
            finally
            {
                _stream.Dispose();
                _stream = null;
            }
        }
    }

    public void Dispose() => Finish();

    private void CaptureParameterSet(byte[] nal)
    {
        if (nal.Length == 0) return;
        if (_codecId == ScrcpyCodecIds.H264)
        {
            var nalType = nal[0] & 0x1F;
            if (nalType == 7) _sps = nal;
            else if (nalType == 8) _pps = nal;
        }
    }

    /// <summary>
    /// Splits an Annex-B bitstream (<c>00 00 01</c> or <c>00 00 00 01</c> start codes) into raw NAL units.
    /// </summary>
    public static List<byte[]> SplitAnnexBNalUnits(byte[] data)
    {
        var result = new List<byte[]>();
        if (data.Length == 0) return result;

        var starts = new List<(int PrefixPos, int DataPos)>();
        var i = 0;
        while (i + 3 <= data.Length)
        {
            if (data[i] == 0 && data[i + 1] == 0)
            {
                if (data[i + 2] == 1)
                {
                    starts.Add((i, i + 3));
                    i += 3;
                    continue;
                }
                if (i + 3 < data.Length && data[i + 2] == 0 && data[i + 3] == 1)
                {
                    starts.Add((i, i + 4));
                    i += 4;
                    continue;
                }
            }
            i++;
        }

        if (starts.Count == 0)
        {
            result.Add(data);
            return result;
        }

        for (var idx = 0; idx < starts.Count; idx++)
        {
            var start = starts[idx].DataPos;
            var end = idx + 1 < starts.Count ? starts[idx + 1].PrefixPos : data.Length;
            if (end > start)
            {
                var nal = new byte[end - start];
                Buffer.BlockCopy(data, start, nal, 0, nal.Length);
                result.Add(nal);
            }
        }
        return result;
    }

    private byte[] BuildMoovBox()
    {
        var durations = ComputeSampleDurations();
        uint totalDuration = 0;
        foreach (var d in durations)
            totalDuration += d;
        if (totalDuration == 0) totalDuration = DefaultSampleDurationTicks;

        using var ms = new MemoryStream();
        WriteBox(ms, "moov", moov =>
        {
            // mvhd (version 0)
            WriteBox(moov, "mvhd", mvhd =>
            {
                WriteUInt32BE(mvhd, 0); // version + flags
                WriteUInt32BE(mvhd, 0); // creation_time
                WriteUInt32BE(mvhd, 0); // modification_time
                WriteUInt32BE(mvhd, Timescale);
                WriteUInt32BE(mvhd, totalDuration);
                WriteUInt32BE(mvhd, 0x00010000); // rate 1.0
                WriteUInt16BE(mvhd, 0x0100);     // volume 1.0
                WriteZeros(mvhd, 10);
                WriteIdentityMatrix(mvhd);
                WriteZeros(mvhd, 24);
                WriteUInt32BE(mvhd, 2); // next_track_ID
            });

            // trak
            WriteBox(moov, "trak", trak =>
            {
                WriteBox(trak, "tkhd", tkhd =>
                {
                    WriteUInt32BE(tkhd, 0x00000003); // version 0, flags: enabled | in_movie
                    WriteUInt32BE(tkhd, 0);
                    WriteUInt32BE(tkhd, 0);
                    WriteUInt32BE(tkhd, 1); // track_ID
                    WriteUInt32BE(tkhd, 0);
                    WriteUInt32BE(tkhd, totalDuration);
                    WriteZeros(tkhd, 8);
                    WriteUInt16BE(tkhd, 0); // layer
                    WriteUInt16BE(tkhd, 0); // alternate_group
                    WriteUInt16BE(tkhd, 0); // volume
                    WriteUInt16BE(tkhd, 0); // reserved
                    WriteIdentityMatrix(tkhd);
                    WriteUInt32BE(tkhd, (uint)_width << 16);
                    WriteUInt32BE(tkhd, (uint)_height << 16);
                });

                WriteBox(trak, "mdia", mdia =>
                {
                    WriteBox(mdia, "mdhd", mdhd =>
                    {
                        WriteUInt32BE(mdhd, 0);
                        WriteUInt32BE(mdhd, 0);
                        WriteUInt32BE(mdhd, 0);
                        WriteUInt32BE(mdhd, Timescale);
                        WriteUInt32BE(mdhd, totalDuration);
                        WriteUInt16BE(mdhd, 0x55C4); // "und"
                        WriteUInt16BE(mdhd, 0);
                    });

                    WriteBox(mdia, "hdlr", hdlr =>
                    {
                        WriteUInt32BE(hdlr, 0);
                        WriteUInt32BE(hdlr, 0);
                        WriteFourCc(hdlr, "vide");
                        WriteZeros(hdlr, 12);
                        var name = Encoding.ASCII.GetBytes("VideoHandler\0");
                        hdlr.Write(name, 0, name.Length);
                    });

                    WriteBox(mdia, "minf", minf =>
                    {
                        WriteBox(minf, "vmhd", vmhd =>
                        {
                            WriteUInt32BE(vmhd, 1);
                            WriteZeros(vmhd, 8);
                        });

                        WriteBox(minf, "dinf", dinf =>
                        {
                            WriteBox(dinf, "dref", dref =>
                            {
                                WriteUInt32BE(dref, 0);
                                WriteUInt32BE(dref, 1);
                                WriteBox(dref, "url ", url => WriteUInt32BE(url, 1));
                            });
                        });

                        WriteBox(minf, "stbl", stbl =>
                        {
                            // stsd
                            WriteBox(stbl, "stsd", stsd =>
                            {
                                WriteUInt32BE(stsd, 0);
                                WriteUInt32BE(stsd, 1);
                                var sampleBox = _codecId == ScrcpyCodecIds.H265 ? "hvc1" : "avc1";
                                WriteBox(stsd, sampleBox, entry =>
                                {
                                    WriteZeros(entry, 6);
                                    WriteUInt16BE(entry, 1); // data_reference_index
                                    WriteZeros(entry, 16);
                                    WriteUInt16BE(entry, (ushort)_width);
                                    WriteUInt16BE(entry, (ushort)_height);
                                    WriteUInt32BE(entry, 0x00480000); // horizresolution 72 dpi
                                    WriteUInt32BE(entry, 0x00480000); // vertresolution 72 dpi
                                    WriteUInt32BE(entry, 0);
                                    WriteUInt16BE(entry, 1); // frame_count
                                    WriteZeros(entry, 32);   // compressorname
                                    WriteUInt16BE(entry, 0x0018); // depth
                                    WriteUInt16BE(entry, 0xFFFF); // pre_defined

                                    if (_codecId == ScrcpyCodecIds.H264)
                                    {
                                        WriteBox(entry, "avcC", avcc =>
                                        {
                                            var sps = _sps ?? new byte[] { 0x67, 0x42, 0xC0, 0x1F };
                                            var pps = _pps ?? new byte[] { 0x68, 0xCE, 0x3C, 0x80 };
                                            avcc.WriteByte(1); // configurationVersion
                                            avcc.WriteByte(sps.Length > 1 ? sps[1] : (byte)0x42);
                                            avcc.WriteByte(sps.Length > 2 ? sps[2] : (byte)0xC0);
                                            avcc.WriteByte(sps.Length > 3 ? sps[3] : (byte)0x1F);
                                            avcc.WriteByte(0xFF); // 4-byte NAL length size
                                            avcc.WriteByte(0xE1); // 1 SPS
                                            WriteUInt16BE(avcc, (ushort)sps.Length);
                                            avcc.Write(sps, 0, sps.Length);
                                            avcc.WriteByte(1);    // 1 PPS
                                            WriteUInt16BE(avcc, (ushort)pps.Length);
                                            avcc.Write(pps, 0, pps.Length);
                                        });
                                    }
                                });
                            });

                            // stts
                            WriteBox(stbl, "stts", stts =>
                            {
                                WriteUInt32BE(stts, 0);
                                WriteUInt32BE(stts, (uint)durations.Count);
                                foreach (var d in durations)
                                {
                                    WriteUInt32BE(stts, 1);
                                    WriteUInt32BE(stts, d);
                                }
                            });

                            // stss (sync samples / keyframes)
                            var syncIndices = new List<uint>();
                            for (var i = 0; i < _samples.Count; i++)
                            {
                                if (_samples[i].IsSync) syncIndices.Add((uint)(i + 1));
                            }
                            if (syncIndices.Count > 0)
                            {
                                WriteBox(stbl, "stss", stss =>
                                {
                                    WriteUInt32BE(stss, 0);
                                    WriteUInt32BE(stss, (uint)syncIndices.Count);
                                    foreach (var idx in syncIndices)
                                        WriteUInt32BE(stss, idx);
                                });
                            }

                            // stsc (1 sample per chunk)
                            WriteBox(stbl, "stsc", stsc =>
                            {
                                WriteUInt32BE(stsc, 0);
                                WriteUInt32BE(stsc, 1);
                                WriteUInt32BE(stsc, 1); // first_chunk
                                WriteUInt32BE(stsc, 1); // samples_per_chunk
                                WriteUInt32BE(stsc, 1); // sample_description_index
                            });

                            // stsz
                            WriteBox(stbl, "stsz", stsz =>
                            {
                                WriteUInt32BE(stsz, 0);
                                WriteUInt32BE(stsz, 0);
                                WriteUInt32BE(stsz, (uint)_samples.Count);
                                foreach (var s in _samples)
                                    WriteUInt32BE(stsz, s.Size);
                            });

                            // stco
                            WriteBox(stbl, "stco", stco =>
                            {
                                WriteUInt32BE(stco, 0);
                                WriteUInt32BE(stco, (uint)_samples.Count);
                                foreach (var s in _samples)
                                    WriteUInt32BE(stco, s.Offset);
                            });
                        });
                    });
                });
            });
        });
        return ms.ToArray();
    }

    private List<uint> ComputeSampleDurations()
    {
        var result = new List<uint>(_samples.Count);
        for (var i = 0; i < _samples.Count; i++)
        {
            if (i + 1 < _samples.Count)
            {
                var deltaUs = _samples[i + 1].PtsUs - _samples[i].PtsUs;
                if (deltaUs > 0 && deltaUs < 5_000_000)
                {
                    result.Add((uint)Math.Max(1L, deltaUs * Timescale / 1_000_000L));
                    continue;
                }
            }
            result.Add(DefaultSampleDurationTicks);
        }
        return result;
    }

    private static void WriteBox(Stream target, string fourCc, Action<MemoryStream> writeBody)
    {
        using var body = new MemoryStream();
        writeBody(body);
        var bytes = body.ToArray();
        WriteUInt32BE(target, (uint)(8 + bytes.Length));
        WriteFourCc(target, fourCc);
        target.Write(bytes, 0, bytes.Length);
    }

    private static void WriteFourCc(Stream s, string fourCc)
    {
        var bytes = Encoding.ASCII.GetBytes(fourCc);
        if (bytes.Length != 4) throw new ArgumentException($"Invalid FourCC: {fourCc}");
        s.Write(bytes, 0, 4);
    }

    private static void WriteUInt32BE(Stream s, uint value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(buf, value);
        s.Write(buf);
    }

    private static void WriteUInt16BE(Stream s, ushort value)
    {
        Span<byte> buf = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(buf, value);
        s.Write(buf);
    }

    private static void WriteZeros(Stream s, int count)
    {
        for (var i = 0; i < count; i++) s.WriteByte(0);
    }

    private static void WriteIdentityMatrix(Stream s)
    {
        WriteUInt32BE(s, 0x00010000);
        WriteUInt32BE(s, 0);
        WriteUInt32BE(s, 0);
        WriteUInt32BE(s, 0);
        WriteUInt32BE(s, 0x00010000);
        WriteUInt32BE(s, 0);
        WriteUInt32BE(s, 0);
        WriteUInt32BE(s, 0);
        WriteUInt32BE(s, 0x40000000);
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(name.Length);
        foreach (var ch in name)
        {
            sb.Append(Array.IndexOf(invalid, ch) >= 0 ? '_' : ch);
        }
        return sb.ToString().Trim('_');
    }
}

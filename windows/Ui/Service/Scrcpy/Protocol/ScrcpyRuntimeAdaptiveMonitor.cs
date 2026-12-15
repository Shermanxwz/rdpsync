// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;

namespace _1RM.Service.Scrcpy.Protocol;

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

/// <summary>Auto display mirrors only. Never replace the encoder during a drag.</summary>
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
    private int _congested, _healthy, _deferredTier = -1;
    private long? _lastUpgrade;
    private long _retryMs = UpgradeCooldownMs;
    private long _lastSwitch, _healthySince, _deferredUntil;
    private long _baseline = long.MaxValue, _lastAckRtt, _lastAckAt;

    public ScrcpyRuntimeAdaptiveMonitor(int initialTierIndex, int tierCount, IReadOnlyList<AdaptiveTier>? ladder = null)
    {
        if (tierCount < 1 || ladder != null && ladder.Count != tierCount)
            throw new ArgumentOutOfRangeException(nameof(tierCount));
        TierCount = tierCount;
        _ladder = ladder;
        Reset(initialTierIndex);
    }

    public void Reset(int tierIndex, long nowMs = 0)
    {
        CurrentTierIndex = Math.Clamp(tierIndex, 0, TierCount - 1);
        _congested = _healthy = 0;
        _deferredTier = -1;
        _lastSwitch = nowMs;
        _lastAckRtt = 0;
    }

    public AdaptiveMonitorDecision Evaluate(AdaptiveSample sample)
    {
        var hold = new AdaptiveMonitorDecision(AdaptiveActionKind.Hold, CurrentTierIndex, string.Empty);
        if (TierCount < 2) return hold;
        var now = sample.TimestampMs;
        var rtt = sample.ControlRttMs;
        if (rtt > 0)
        {
            _baseline = Math.Min(_baseline, rtt);
            _lastAckAt = now;
            _lastAckRtt = rtt;
        }
        var traffic = sample.Traffic;
        var growing = traffic.Frames > 0 && traffic.GrowthMs >= 60 && traffic.BacklogMs >= 240;
        var threshold = Math.Min(
            Math.Max(MinCongestionRttMs, Math.Min(320, sample.CurrentTierMaxRttMs) * 2),
            Math.Max(250, Math.Min(320, _baseline) * 3 + 80));
        var urgent = sample.PendingMs >= 1500 || growing && traffic.BacklogMs >= 900;
        var decoderBusy = !sample.IsStaticScreen && traffic.Frames >= 3 && sample.DecodeLatencyMs >= 65;
        var pressure = urgent || growing || sample.PendingMs >= 500 || rtt >= threshold || decoderBusy;
        if (pressure)
        {
            _healthy = 0;
            _congested = Math.Min(DowngradeStreakRequired, _congested + (growing ? 2 : 1));
            if ((urgent || _congested >= DowngradeStreakRequired) && CurrentTierIndex < TierCount - 1)
            {
                var target = Math.Min(TierCount - 1, CurrentTierIndex + (urgent ? 2 : 1));
                // Only estimate capacity while the sender actually outpaces the receiver.
                if (growing && traffic.ReceivedBps > 0 && _ladder != null)
                    while (target < TierCount - 1 && _ladder[target].BitRate > traffic.ReceivedBps * 4 / 5)
                        target++;
                _deferredTier = Math.Max(_deferredTier, target);
                _deferredUntil = now + 2_000;
            }
        }
        else _congested = 0;
        if (_deferredTier >= 0 && now > _deferredUntil) _deferredTier = -1;
        if (_deferredTier >= 0)
        {
            if (sample.IsInteractiveActive || now - _lastSwitch < (urgent ? 1500 : 3500)) return hold;
            // Back off an unsuccessful higher-quality trial on a saturated link.
            _retryMs = _lastUpgrade is long upgraded && now - upgraded < 15_000
                ? Math.Min(240_000L, _retryMs * 2) : UpgradeCooldownMs;
            _lastUpgrade = null;
            Reset(_deferredTier, now);
            return new AdaptiveMonitorDecision(AdaptiveActionKind.Downgrade, CurrentTierIndex, "congestion");
        }
        if (pressure || CurrentTierIndex == 0) return hold;
        var nextRtt = Math.Min(1000L, _ladder?[CurrentTierIndex - 1].MaxControlRttMs ?? 120L);
        var moving = !sample.IsStaticScreen && sample.VideoFps >= Math.Min(8, Math.Max(1, sample.TargetFps));
        var delivered = traffic.Frames >= 3 && traffic.ReceivedBps >= (_ladder?[CurrentTierIndex].BitRate ?? 900_000) / 3;
        var safe = moving && (rtt > 0 || delivered) && sample.PendingMs < 150 && sample.DecodeLatencyMs < 25 &&
                   traffic.BacklogMs < 150 && (now - _lastAckAt > 5000 || _lastAckRtt <= nextRtt * 85 / 100);
        if (!safe)
        {
            _healthy = 0;
            return hold;
        }
        if (_healthy == 0) _healthySince = now;
        _healthy = Math.Min(UpgradeStreakRequired, _healthy + 1);
        if (_healthy < UpgradeStreakRequired || now - _healthySince < 11_500 || now - _lastSwitch < _retryMs ||
            sample.IsInteractiveActive || sample.RecentInput) return hold;
        _lastUpgrade = now;
        Reset(CurrentTierIndex - 1, now);
        return new AdaptiveMonitorDecision(AdaptiveActionKind.Upgrade, CurrentTierIndex, "recovered");
    }
}

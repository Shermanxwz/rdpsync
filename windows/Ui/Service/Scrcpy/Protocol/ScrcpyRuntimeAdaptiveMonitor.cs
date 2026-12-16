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

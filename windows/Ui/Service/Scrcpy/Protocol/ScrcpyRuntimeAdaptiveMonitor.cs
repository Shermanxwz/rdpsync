// SPDX-License-Identifier: GPL-3.0-only
using System;

namespace _1RM.Service.Scrcpy.Protocol;

public enum AdaptiveActionKind
{
    Hold,
    Downgrade,
    Upgrade,
}

public sealed record AdaptiveSample(
    long TimestampMs,
    double VideoFps,
    double TargetFps,
    long ControlRttMs,
    double DecodeLatencyMs,
    long BytesPerSec,
    bool IsStaticScreen = false,
    bool IsInteractiveActive = false,
    long CurrentTierMaxRttMs = 0L);

public sealed record AdaptiveMonitorDecision(
    AdaptiveActionKind Action,
    int TargetTierIndex,
    string Reason);

/// <summary>
/// Stage-2 runtime adaptive quality state machine for <see cref="ScrcpyQualityPreset.Auto"/>.
/// Evaluates 3-second telemetry windows using RTT/decode congestion signals only (never low VFR FPS),
/// 5-window downgrade hysteresis, 12-window + 60-second cooldown upgrade hysteresis, and active-gesture
/// deferral so a hot-restart never interrupts an ongoing drag or tap.
/// </summary>
public sealed class ScrcpyRuntimeAdaptiveMonitor
{
    public const long EvalIntervalMs = 3_000L;
    public const int DowngradeStreakRequired = 5;
    public const int UpgradeStreakRequired = 12;
    public const long UpgradeCooldownMs = 60_000L;

    public const long MinCongestionRttMs = 350L;
    public const long CongestedRttMs = MinCongestionRttMs;
    public const double CongestedDecodeMs = 65.0;
    public const long HealthyRttMs = 90L;
    public const double HealthyDecodeMs = 25.0;

    private readonly int _tierCount;
    private int _currentTierIndex;
    private int _congestedStreak;
    private int _healthyStreak;
    private long _lastDowngradeMs = long.MinValue;

    public ScrcpyRuntimeAdaptiveMonitor(int initialTierIndex, int tierCount)
    {
        if (tierCount < 1) throw new ArgumentOutOfRangeException(nameof(tierCount), "tierCount must be >= 1.");
        _tierCount = tierCount;
        _currentTierIndex = Math.Clamp(initialTierIndex, 0, tierCount - 1);
    }

    public int CurrentTierIndex => _currentTierIndex;
    public int TierCount => _tierCount;
    public int CongestedStreak => _congestedStreak;
    public int HealthyStreak => _healthyStreak;

    public void Reset(int tierIndex, long nowMs = 0)
    {
        _currentTierIndex = Math.Clamp(tierIndex, 0, _tierCount - 1);
        _congestedStreak = 0;
        _healthyStreak = 0;
        if (nowMs > 0) _lastDowngradeMs = nowMs;
    }

    public AdaptiveMonitorDecision Evaluate(AdaptiveSample sample)
    {
        if (sample is null) throw new ArgumentNullException(nameof(sample));

        var tierRttDouble = sample.CurrentTierMaxRttMs > 0 && sample.CurrentTierMaxRttMs < long.MaxValue / 2
            ? sample.CurrentTierMaxRttMs * 2L
            : 0L;
        var rttThreshold = Math.Max(MinCongestionRttMs, tierRttDouble);

        // Guard: static screen (0 FPS, very low bitrate, normal control RTT) must NOT trigger downgrade.
        var isStatic = sample.IsStaticScreen || sample.ControlRttMs < 0
            || (sample.VideoFps <= 0.5 && sample.BytesPerSec < 8_000 && sample.ControlRttMs < rttThreshold);
        if (isStatic)
        {
            _congestedStreak = 0;
            _healthyStreak = 0;
            return new AdaptiveMonitorDecision(AdaptiveActionKind.Hold, _currentTierIndex, "static_screen_guard");
        }

        // VFR screen encoding legitimately emits 0..10 fps during reading/typing/light interaction,
        // so low FPS is NEVER treated as congestion. Only true control RTT or decoder backlog qualifies.
        var rttCongested = sample.ControlRttMs >= rttThreshold;
        var decodeCongested = sample.DecodeLatencyMs >= CongestedDecodeMs && sample.VideoFps >= 5.0;
        var congested = rttCongested || decodeCongested;
        if (sample.ControlRttMs == 0 && !decodeCongested)
        {
            _congestedStreak = _healthyStreak = 0;
            return new AdaptiveMonitorDecision(AdaptiveActionKind.Hold, _currentTierIndex, "no_new_ack");
        }

        if (congested)
        {
            _congestedStreak++;
            _healthyStreak = 0;
            if (_congestedStreak >= DowngradeStreakRequired && _currentTierIndex < _tierCount - 1)
            {
                if (sample.IsInteractiveActive)
                    return new AdaptiveMonitorDecision(AdaptiveActionKind.Hold, _currentTierIndex, "interactive_deferred");

                _currentTierIndex++;
                _congestedStreak = 0;
                _lastDowngradeMs = sample.TimestampMs;
                var reason = rttCongested
                    ? $"rtt={sample.ControlRttMs}ms"
                    : $"decode={sample.DecodeLatencyMs:F1}ms";
                return new AdaptiveMonitorDecision(AdaptiveActionKind.Downgrade, _currentTierIndex, reason);
            }
            return new AdaptiveMonitorDecision(AdaptiveActionKind.Hold, _currentTierIndex, "congested_observing");
        }

        _congestedStreak = 0;

        var healthyRttLimit = sample.CurrentTierMaxRttMs > 0 && sample.CurrentTierMaxRttMs < long.MaxValue
            ? Math.Max(HealthyRttMs, sample.CurrentTierMaxRttMs / 2L)
            : HealthyRttMs;
        var healthy = sample.ControlRttMs <= healthyRttLimit
            && sample.DecodeLatencyMs <= HealthyDecodeMs;

        if (healthy)
        {
            _healthyStreak++;
            var cooldownElapsed = _lastDowngradeMs == long.MinValue
                || (sample.TimestampMs - _lastDowngradeMs) >= UpgradeCooldownMs;
            if (_healthyStreak >= UpgradeStreakRequired && cooldownElapsed && _currentTierIndex > 0)
            {
                if (sample.IsInteractiveActive)
                    return new AdaptiveMonitorDecision(AdaptiveActionKind.Hold, _currentTierIndex, "interactive_deferred");

                _currentTierIndex--;
                _healthyStreak = 0;
                return new AdaptiveMonitorDecision(AdaptiveActionKind.Upgrade, _currentTierIndex, "sustained_healthy");
            }
            return new AdaptiveMonitorDecision(AdaptiveActionKind.Hold, _currentTierIndex, "healthy_observing");
        }

        _healthyStreak = 0;
        return new AdaptiveMonitorDecision(AdaptiveActionKind.Hold, _currentTierIndex, "steady");
    }
}

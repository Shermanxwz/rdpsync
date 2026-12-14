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
    bool IsStaticScreen = false);

public sealed record AdaptiveMonitorDecision(
    AdaptiveActionKind Action,
    int TargetTierIndex,
    string Reason);

/// <summary>
/// Stage-2 runtime adaptive quality state machine for <see cref="ScrcpyQualityPreset.Auto"/>.
/// Evaluates 2-second telemetry windows with static-screen 0-FPS guard, 3-window downgrade hysteresis,
/// and 9-window + 20-second cooldown upgrade hysteresis.
/// </summary>
public sealed class ScrcpyRuntimeAdaptiveMonitor
{
    public const long EvalIntervalMs = 2_000L;
    public const int DowngradeStreakRequired = 3;
    public const int UpgradeStreakRequired = 9;
    public const long UpgradeCooldownMs = 20_000L;

    public const long CongestedRttMs = 180L;
    public const double CongestedDecodeMs = 40.0;
    public const long HealthyRttMs = 65L;
    public const double HealthyDecodeMs = 18.0;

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

        // Guard: static screen (0 FPS, very low bitrate, normal control RTT) must NOT trigger downgrade.
        var isStatic = sample.IsStaticScreen
            || (sample.VideoFps <= 0.5 && sample.BytesPerSec < 8_000 && sample.ControlRttMs < 120);
        if (isStatic)
        {
            _congestedStreak = 0;
            _healthyStreak = 0;
            return new AdaptiveMonitorDecision(AdaptiveActionKind.Hold, _currentTierIndex, "static_screen_guard");
        }

        var fpsUnderperforming = sample.TargetFps >= 15.0
            && sample.VideoFps > 0.5
            && sample.VideoFps < sample.TargetFps * 0.65;
        var congested = sample.ControlRttMs >= CongestedRttMs
            || sample.DecodeLatencyMs >= CongestedDecodeMs
            || fpsUnderperforming;

        if (congested)
        {
            _congestedStreak++;
            _healthyStreak = 0;
            if (_congestedStreak >= DowngradeStreakRequired && _currentTierIndex < _tierCount - 1)
            {
                _currentTierIndex++;
                _congestedStreak = 0;
                _lastDowngradeMs = sample.TimestampMs;
                var reason = sample.ControlRttMs >= CongestedRttMs
                    ? $"rtt={sample.ControlRttMs}ms"
                    : (sample.DecodeLatencyMs >= CongestedDecodeMs
                        ? $"decode={sample.DecodeLatencyMs:F1}ms"
                        : $"fps={sample.VideoFps:F1}/{sample.TargetFps:F0}");
                return new AdaptiveMonitorDecision(AdaptiveActionKind.Downgrade, _currentTierIndex, reason);
            }
            return new AdaptiveMonitorDecision(AdaptiveActionKind.Hold, _currentTierIndex, "congested_observing");
        }

        _congestedStreak = 0;

        var fpsHealthy = sample.TargetFps <= 0.0 || sample.VideoFps >= sample.TargetFps * 0.85;
        var healthy = sample.ControlRttMs <= HealthyRttMs
            && sample.DecodeLatencyMs <= HealthyDecodeMs
            && fpsHealthy;

        if (healthy)
        {
            _healthyStreak++;
            var cooldownElapsed = _lastDowngradeMs == long.MinValue
                || (sample.TimestampMs - _lastDowngradeMs) >= UpgradeCooldownMs;
            if (_healthyStreak >= UpgradeStreakRequired && cooldownElapsed && _currentTierIndex > 0)
            {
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

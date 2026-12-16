// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.Generic;
using System.Linq;

namespace _1RM.Service.Scrcpy.Protocol;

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

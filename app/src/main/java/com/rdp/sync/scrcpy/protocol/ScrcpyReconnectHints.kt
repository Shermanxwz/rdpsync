// SPDX-License-Identifier: MIT
package com.rdp.sync.scrcpy.protocol

import com.rdp.sync.network.scrcpy.ScrcpyAudioCodec
import com.rdp.sync.network.scrcpy.ScrcpyConnectionMode
import com.rdp.sync.network.scrcpy.ScrcpyProfile

/** Apply recent pressure only on the next AUTO launch. No credentials, disk or WebDAV state. */
internal class ScrcpyReconnectHints {
    private data class Key(val id: String, val mode: ScrcpyConnectionMode, val encoderTier: AdaptiveTier)
    private data class Hint(val index: Int, val observedAt: Long, val rtt: Long, val proven: Int, val weak: Boolean)
    private val hints = LinkedHashMap<Key, Hint>()

    private fun key(profile: ScrcpyProfile, probe: ScrcpyDeviceProbe) =
        Key(profile.id, profile.connectionMode, ScrcpyAdaptivePolicy.selectLadder(probe).first())

    @Synchronized fun remember(profile: ScrcpyProfile, probe: ScrcpyDeviceProbe, tier: Int, nowMs: Long,
        proven: Int = 0, weak: Boolean = false,
    ) {
        val key = key(profile, probe)
        hints.remove(key)
        if (tier <= 0 && proven == 0 && !weak) return
        if (hints.size >= 32) hints.remove(hints.keys.first())
        hints[key] = Hint(tier, nowMs, probe.rttMs, proven, weak)
    }

    @Synchronized fun resolve(profile: ScrcpyProfile, probe: ScrcpyDeviceProbe, nowMs: Long): ScrcpyAdaptiveDecision {
        val fresh = ScrcpyAdaptivePolicy.resolve(profile, probe)
        if (!fresh.isAdaptiveApplied) return fresh
        val key = key(profile, probe)
        val hint = hints[key] ?: return fresh
        if (nowMs - hint.observedAt !in 0L until 300_000L) {
            hints.remove(key)
            return fresh
        }
        // Ignore stale congestion after a substantial path improvement.
        if (probe.rttMs > 0 && probe.rttMs < hint.rtt * 2 / 3) return fresh
        val selected = if (hint.index > fresh.tierIndex) ScrcpyAdaptivePolicy.resolveTier(profile, probe, hint.index) else fresh
        val comparable = hint.rtt > 0 && probe.rttMs in (hint.rtt * 2 / 3)..(hint.rtt * 3 / 2)
        val autoAudio = selected.effectiveProfile
        val weak = hint.weak && comparable
        val tuned = if (weak && autoAudio.audioEnabled && autoAudio.audioCodec == ScrcpyAudioCodec.OPUS &&
            autoAudio.audioBitRate == 128_000) autoAudio.copy(audioBitRate = 64_000) else autoAudio
        return selected.copy(
            effectiveProfile = tuned,
            recentPressure = hint.index > fresh.tierIndex || weak,
            provenRate = if (comparable && !weak) hint.proven else 0,
        )
    }
}

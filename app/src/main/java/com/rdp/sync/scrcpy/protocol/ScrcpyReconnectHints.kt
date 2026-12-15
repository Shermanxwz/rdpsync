// SPDX-License-Identifier: MIT
package com.rdp.sync.scrcpy.protocol

import com.rdp.sync.network.scrcpy.ScrcpyConnectionMode
import com.rdp.sync.network.scrcpy.ScrcpyProfile

/** Apply recent pressure only on the next AUTO launch. No credentials, disk or WebDAV state. */
internal class ScrcpyReconnectHints {
    private data class Key(val id: String, val mode: ScrcpyConnectionMode, val encoderTier: AdaptiveTier)
    private data class Hint(val index: Int, val observedAt: Long)
    private val hints = LinkedHashMap<Key, Hint>()

    private fun key(profile: ScrcpyProfile, probe: ScrcpyDeviceProbe) =
        Key(profile.id, profile.connectionMode, ScrcpyAdaptivePolicy.selectLadder(probe).first())

    @Synchronized fun remember(profile: ScrcpyProfile, probe: ScrcpyDeviceProbe, tier: Int, nowMs: Long) {
        val key = key(profile, probe)
        hints.remove(key)
        if (tier <= 0) return
        if (hints.size >= 32) hints.remove(hints.keys.first())
        hints[key] = Hint(tier, nowMs)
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
        // A new, slower connection always wins over an old estimate.
        return if (hint.index > fresh.tierIndex) ScrcpyAdaptivePolicy.resolveTier(profile, probe, hint.index) else fresh
    }
}

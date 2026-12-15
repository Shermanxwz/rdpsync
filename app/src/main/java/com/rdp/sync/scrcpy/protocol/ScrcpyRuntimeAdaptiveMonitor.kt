// SPDX-License-Identifier: MIT
package com.rdp.sync.scrcpy.protocol

data class AdaptiveTelemetrySample(
    val nowMs: Long,
    val controlRttMs: Long, // Only a newly acknowledged write, otherwise <= 0.
    val renderedFps: Int,
    val targetFps: Int,
    val maxFrameIntervalMs: Long,
    val isInteractiveActive: Boolean,
    val pendingMs: Long = 0,
    val traffic: ScrcpyStreamPressure.Window = ScrcpyStreamPressure.Window(0, 0, 0, 0),
    val recentInput: Boolean = false,
)

sealed class AdaptiveMonitorAction {
    data object Hold : AdaptiveMonitorAction()
    data class SwitchTier(val newTierIndex: Int, val reason: String) : AdaptiveMonitorAction()
}

/** AUTO display mirrors only. A switch replaces the encoder, so defer it across touch gestures. */
class ScrcpyRuntimeAdaptiveMonitor(
    private val ladder: List<AdaptiveTier>,
    initialTierIndex: Int = 0,
    initialNowMs: Long = 0L,
) {
    companion object {
        const val EVAL_INTERVAL_MS = 500L
        const val DOWNGRADE_STREAK = 5
        const val UPGRADE_STREAK = 12
        const val UPGRADE_COOLDOWN_MS = 30_000L
        const val MIN_CONGESTION_RTT_MS = 350L
    }

    var currentTierIndex = initialTierIndex.coerceIn(0, ladder.lastIndex.coerceAtLeast(0))
        private set
    private var congested = 0
    private var healthy = 0
    private var healthySince = 0L
    private var lastSwitch = initialNowMs
    private var lastUpgrade: Long? = null
    private var retryMs = UPGRADE_COOLDOWN_MS
    private var deferredTier = -1
    private var deferredUntil = 0L
    private var baseline = Long.MAX_VALUE
    private var lastAckAt = 0L
    private var lastAckRtt = 0L

    fun evaluate(sample: AdaptiveTelemetrySample): AdaptiveMonitorAction {
        val hold = AdaptiveMonitorAction.Hold
        if (ladder.size < 2) return hold
        val now = sample.nowMs
        val rtt = sample.controlRttMs
        if (rtt > 0) {
            baseline = minOf(baseline, rtt)
            lastAckAt = now
            lastAckRtt = rtt
        }
        val tier = ladder[currentTierIndex]
        val traffic = sample.traffic
        // Only count a growing queue. A long interval on an unchanged screen is normal VFR.
        val growing = traffic.frames > 0 && traffic.growthMs >= 60 && traffic.backlogMs >= 240
        val threshold = minOf(
            maxOf(MIN_CONGESTION_RTT_MS, tier.maxControlRttMs.coerceAtMost(320) * 2),
            (baseline.coerceAtMost(320) * 3 + 80).coerceAtLeast(250),
        )
        val urgent = sample.pendingMs >= 1500 || (growing && traffic.backlogMs >= 900)
        val pressure = urgent || growing || sample.pendingMs >= 500 || rtt >= threshold
        if (pressure) {
            healthy = 0
            congested = (congested + if (growing) 2 else 1).coerceAtMost(DOWNGRADE_STREAK)
            if ((urgent || congested >= DOWNGRADE_STREAK) && currentTierIndex < ladder.lastIndex) {
                var target = currentTierIndex + 1
                if (urgent) target = minOf(ladder.lastIndex, target + 1)
                if (growing && traffic.receivedBps > 0) {
                    // Reserve bandwidth for control and audio. Do not estimate capacity on still screens.
                    while (target < ladder.lastIndex && ladder[target].videoBitRate > traffic.receivedBps * 4 / 5) target++
                }
                deferredTier = maxOf(deferredTier, target)
                deferredUntil = now + 2_000
            }
        } else {
            congested = 0
        }
        if (deferredTier >= 0 && now > deferredUntil) deferredTier = -1
        if (deferredTier >= 0) {
            if (sample.isInteractiveActive || now - lastSwitch < (if (urgent) 1500L else 3500L)) return hold
            return switch(deferredTier, now, "congestion")
        }
        if (pressure || currentTierIndex == 0) return hold

        val next = ladder[currentTierIndex - 1]
        val moving = sample.renderedFps >= minOf(8, sample.targetFps.coerceAtLeast(1))
        val delivered = traffic.frames >= 3 && traffic.receivedBps >= tier.videoBitRate / 3
        val safe = moving && (rtt > 0 || delivered) && sample.pendingMs < 150 &&
            traffic.backlogMs < 150 && (now - lastAckAt > 5000 || lastAckRtt <= next.maxControlRttMs.coerceAtMost(1000) * 85 / 100)
        if (!safe) {
            healthy = 0
            return hold
        }
        if (healthy == 0) healthySince = now
        healthy = (healthy + 1).coerceAtMost(UPGRADE_STREAK)
        if (healthy < UPGRADE_STREAK || now - healthySince < 11_500 || now - lastSwitch < retryMs ||
            sample.isInteractiveActive || sample.recentInput
        ) return hold
        return switch(currentTierIndex - 1, now, "recovered")
    }

    private fun switch(index: Int, now: Long, reason: String): AdaptiveMonitorAction {
        // A healthy low tier does not prove headroom for the next one. If a
        // trial fails, progressively space probes instead of cycling forever.
        if (index < currentTierIndex) {
            lastUpgrade = now
        } else {
            retryMs = if (lastUpgrade?.let { now - it < 15_000 } == true) {
                (retryMs * 2).coerceAtMost(240_000L)
            } else UPGRADE_COOLDOWN_MS
            lastUpgrade = null
        }
        reset(index, now)
        return AdaptiveMonitorAction.SwitchTier(index, reason)
    }

    fun reset(tierIndex: Int, nowMs: Long) {
        currentTierIndex = tierIndex.coerceIn(0, ladder.lastIndex.coerceAtLeast(0))
        congested = 0
        healthy = 0
        deferredTier = -1
        lastSwitch = nowMs
        lastAckRtt = 0
    }
}

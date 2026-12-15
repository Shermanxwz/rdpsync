// SPDX-License-Identifier: MIT
package com.rdp.sync.scrcpy.protocol

/**
 * Runtime telemetry snapshot fed into [ScrcpyRuntimeAdaptiveMonitor] every 3 seconds.
 */
data class AdaptiveTelemetrySample(
    val nowMs: Long,
    val controlRttMs: Long,
    val renderedFps: Int,
    val targetFps: Int,
    val maxFrameIntervalMs: Long,
    val isInteractiveActive: Boolean,
)

/**
 * Result of evaluating one 3-second runtime adaptive window.
 */
sealed class AdaptiveMonitorAction {
    data object Hold : AdaptiveMonitorAction()
    data class SwitchTier(val newTierIndex: Int, val reason: String) : AdaptiveMonitorAction()
}

/**
 * Closed-loop runtime adaptive tier monitor for `ScrcpyQualityPreset.AUTO` DISPLAY sessions.
 *
 * Rules (v1.6.3 anti-thrashing):
 * - Never classifies low FPS or frame-interval jitter as congestion (Android SurfaceFlinger only
 *   emits frames on screen damage, so 0-12 FPS is normal even while interacting).
 * - Congestion is strictly sustained severe control RTT (`>= max(350ms, currentTier.maxControlRttMs * 2)`).
 * - Downgrades 1 tier after 5 consecutive congested 3s windows (15s).
 * - Upgrades 1 tier after 12 consecutive healthy 3s windows (36s) AND at least 60s since last switch.
 * - Defers any tier switch while [AdaptiveTelemetrySample.isInteractiveActive] is true so a hot-restart
 *   never interrupts an active touch/drag gesture.
 */
class ScrcpyRuntimeAdaptiveMonitor(
    private val ladder: List<AdaptiveTier>,
    initialTierIndex: Int = 0,
    initialNowMs: Long = 0L,
) {
    companion object {
        const val EVAL_INTERVAL_MS = 3_000L
        const val DOWNGRADE_STREAK = 5
        const val UPGRADE_STREAK = 12
        const val UPGRADE_COOLDOWN_MS = 60_000L
        const val MIN_CONGESTION_RTT_MS = 350L
    }

    var currentTierIndex: Int = initialTierIndex.coerceIn(0, (ladder.size - 1).coerceAtLeast(0))
        private set

    private var congestedStreak: Int = 0
    private var healthyStreak: Int = 0
    private var lastSwitchMs: Long = initialNowMs

    fun evaluate(sample: AdaptiveTelemetrySample): AdaptiveMonitorAction {
        if (ladder.size <= 1) return AdaptiveMonitorAction.Hold

        // No new ACK in this interval is neither congestion nor an upgrade signal.
        if (sample.controlRttMs <= 0) {
            healthyStreak = 0
            congestedStreak = 0
            return AdaptiveMonitorAction.Hold
        }
        val current = ladder[currentTierIndex]
        val rttThreshold = if (current.maxControlRttMs == Long.MAX_VALUE) {
            Long.MAX_VALUE
        } else {
            maxOf(MIN_CONGESTION_RTT_MS, current.maxControlRttMs * 2L)
        }
        val rttCongested = sample.controlRttMs > 0L && sample.controlRttMs >= rttThreshold

        if (rttCongested) {
            congestedStreak = (congestedStreak + 1).coerceAtMost(DOWNGRADE_STREAK)
            healthyStreak = 0
            if (congestedStreak >= DOWNGRADE_STREAK && currentTierIndex < ladder.lastIndex) {
                if (sample.isInteractiveActive) {
                    // Defer tier switch until user finishes active gesture.
                    return AdaptiveMonitorAction.Hold
                }
                val nextIndex = currentTierIndex + 1
                currentTierIndex = nextIndex
                congestedStreak = 0
                healthyStreak = 0
                lastSwitchMs = sample.nowMs
                return AdaptiveMonitorAction.SwitchTier(
                    nextIndex,
                    "downgrade:rtt=${sample.controlRttMs}ms>=${rttThreshold}ms",
                )
            }
            return AdaptiveMonitorAction.Hold
        }

        // Window is healthy.
        congestedStreak = 0
        healthyStreak = (healthyStreak + 1).coerceAtMost(UPGRADE_STREAK)

        if (currentTierIndex > 0 &&
            healthyStreak >= UPGRADE_STREAK &&
            (sample.nowMs - lastSwitchMs) >= UPGRADE_COOLDOWN_MS
        ) {
            if (sample.isInteractiveActive) {
                return AdaptiveMonitorAction.Hold
            }
            val targetHigher = ladder[currentTierIndex - 1]
            val rttSafeForUpgrade = sample.controlRttMs <= (targetHigher.maxControlRttMs * 0.85).toLong()
            if (rttSafeForUpgrade) {
                val nextIndex = currentTierIndex - 1
                currentTierIndex = nextIndex
                congestedStreak = 0
                healthyStreak = 0
                lastSwitchMs = sample.nowMs
                return AdaptiveMonitorAction.SwitchTier(nextIndex, "upgrade:healthy_streak")
            }
        }

        return AdaptiveMonitorAction.Hold
    }

    fun reset(tierIndex: Int, nowMs: Long) {
        currentTierIndex = tierIndex.coerceIn(0, (ladder.size - 1).coerceAtLeast(0))
        congestedStreak = 0
        healthyStreak = 0
        lastSwitchMs = nowMs
    }
}

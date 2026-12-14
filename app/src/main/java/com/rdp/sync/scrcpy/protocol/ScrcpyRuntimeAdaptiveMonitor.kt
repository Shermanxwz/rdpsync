// SPDX-License-Identifier: MIT
package com.rdp.sync.scrcpy.protocol

/**
 * Runtime telemetry snapshot fed into [ScrcpyRuntimeAdaptiveMonitor] every 2 seconds.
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
 * Result of evaluating one 2-second runtime adaptive window.
 */
sealed class AdaptiveMonitorAction {
    data object Hold : AdaptiveMonitorAction()
    data class SwitchTier(val newTierIndex: Int, val reason: String) : AdaptiveMonitorAction()
}

/**
 * Closed-loop runtime adaptive tier monitor for `ScrcpyQualityPreset.AUTO` DISPLAY sessions.
 *
 * Rules:
 * - Never misclassifies a static screen (0 FPS while idle) as lag.
 * - Downgrades 1 tier after 3 consecutive congested 2s windows (~6s).
 * - Upgrades 1 tier after 9 consecutive healthy 2s windows (~18s) AND at least 20s since last switch.
 */
class ScrcpyRuntimeAdaptiveMonitor(
    private val ladder: List<AdaptiveTier>,
    initialTierIndex: Int = 0,
    initialNowMs: Long = 0L,
) {
    companion object {
        const val EVAL_INTERVAL_MS = 2_000L
        const val DOWNGRADE_STREAK = 3
        const val UPGRADE_STREAK = 9
        const val UPGRADE_COOLDOWN_MS = 20_000L
        const val MAX_ACTIVE_JITTER_MS = 140L
        const val MIN_ACTIVE_FPS_RATIO = 0.55
    }

    var currentTierIndex: Int = initialTierIndex.coerceIn(0, (ladder.size - 1).coerceAtLeast(0))
        private set

    private var congestedStreak: Int = 0
    private var healthyStreak: Int = 0
    private var lastSwitchMs: Long = initialNowMs

    fun evaluate(sample: AdaptiveTelemetrySample): AdaptiveMonitorAction {
        if (ladder.size <= 1) return AdaptiveMonitorAction.Hold

        val current = ladder[currentTierIndex]
        val rttCongested = sample.controlRttMs > 0L && sample.controlRttMs > current.maxControlRttMs

        // Static screen guard: when no user interaction is active and renderedFps == 0,
        // Android's SurfaceFlinger/scrcpy intentionally sends 0 frames; never treat as lag.
        val isStaticIdle = !sample.isInteractiveActive && sample.renderedFps == 0
        val jitterCongested = !isStaticIdle && sample.isInteractiveActive && sample.maxFrameIntervalMs > MAX_ACTIVE_JITTER_MS
        val fpsThreshold = (sample.targetFps * MIN_ACTIVE_FPS_RATIO).toInt().coerceAtLeast(1)
        val fpsCongested = !isStaticIdle && sample.isInteractiveActive && sample.targetFps > 0 && sample.renderedFps < fpsThreshold

        val isCongested = rttCongested || jitterCongested || fpsCongested

        if (isCongested) {
            congestedStreak++
            healthyStreak = 0
            if (congestedStreak >= DOWNGRADE_STREAK && currentTierIndex < ladder.lastIndex) {
                val nextIndex = currentTierIndex + 1
                currentTierIndex = nextIndex
                congestedStreak = 0
                healthyStreak = 0
                lastSwitchMs = sample.nowMs
                val reason = when {
                    rttCongested -> "rtt=${sample.controlRttMs}ms>${current.maxControlRttMs}ms"
                    jitterCongested -> "jitter=${sample.maxFrameIntervalMs}ms"
                    else -> "fps=${sample.renderedFps}/${sample.targetFps}"
                }
                return AdaptiveMonitorAction.SwitchTier(nextIndex, "downgrade:$reason")
            }
            return AdaptiveMonitorAction.Hold
        }

        // Window is healthy.
        congestedStreak = 0
        healthyStreak++

        if (currentTierIndex > 0 &&
            healthyStreak >= UPGRADE_STREAK &&
            (sample.nowMs - lastSwitchMs) >= UPGRADE_COOLDOWN_MS
        ) {
            val targetHigher = ladder[currentTierIndex - 1]
            val rttSafeForUpgrade = sample.controlRttMs <= 0L ||
                sample.controlRttMs <= (targetHigher.maxControlRttMs * 0.85).toLong()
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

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

/** Only AUTO. A rate change is live. Format changes wait for a clean input boundary. */
class ScrcpyRuntimeAdaptiveMonitor(
    private val ladder: List<AdaptiveTier>,
    initialTierIndex: Int = 0,
    initialNowMs: Long = 0L,
    recentPressure: Boolean = false,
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
    var bitRate = ladder.getOrNull(currentTierIndex)?.videoBitRate ?: 0
        private set
    private var slow = 0
    private var overshoot = 0
    private var lastRateChange = initialNowMs - 1_000
    private var clearWindows = 0
    private var drainEstimate = 0L
    private var congested = 0
    // Only count windows that actually carried and rendered useful video.
    private var healthyMs = 0L
    private var lastHealthy = -1L
    private var lastClear = -1L
    private var lastEvaluation = initialNowMs
    private var probing = !recentPressure
    private val startedAt = initialNowMs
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
        val step = (now - lastEvaluation).coerceIn(0L, EVAL_INTERVAL_MS)
        lastEvaluation = now
        if (lastHealthy >= 0 && now - lastHealthy !in 0L..15_000L) healthyMs = 0
        if (lastClear >= 0 && now - lastClear !in 0L..8_000L) clearWindows = 0
        val rtt = sample.controlRttMs
        if (rtt > 0) {
            baseline = minOf(baseline, rtt)
            lastAckAt = now
            lastAckRtt = rtt
        }
        val tier = ladder[currentTierIndex]
        val traffic = sample.traffic
        val moving = sample.renderedFps >= minOf(8, sample.targetFps.coerceAtLeast(1))
        val active = traffic.frames >= 3
        val growing = traffic.frames > 0 && traffic.growthMs >= 60 && traffic.backlogMs >= 200
        val delayed = active && traffic.backlogMs >= 220 && traffic.growthMs >= -20 &&
            (traffic.growthMs >= 15 || traffic.backlogMs >= 360 || sample.pendingMs >= 200)
        // Several small increases matter even when no single sample crosses 60 ms.
        slow = if (delayed) (slow + 1).coerceAtMost(6) else 0
        val queued = growing || slow >= 3
        val threshold = minOf(
            maxOf(MIN_CONGESTION_RTT_MS, tier.maxControlRttMs.coerceAtMost(320) * 2),
            (baseline.coerceAtMost(320) * 3 + 80).coerceAtLeast(250),
        )
        val late = active && rtt > 0 && rtt > baseline.coerceAtMost(320) * 2 + 75
        val urgent = sample.pendingMs >= 1500 || growing && traffic.backlogMs >= 900 && congested > 0
        // Rendering is in frames/second, input counts are per actual sampling window.
        val receivedFps = traffic.frames * 1000L / traffic.elapsedMs.coerceAtLeast(1)
        val decoderBusy = traffic.frames >= 6 && sample.renderedFps * 2L < receivedFps &&
            (sample.maxFrameIntervalMs >= 140 || sample.renderedFps == 0)
        val pressure = urgent || queued || sample.pendingMs >= 500 || rtt >= threshold || decoderBusy
        if (growing && traffic.receivedBps > 0) {
            drainEstimate = if (drainEstimate == 0L) traffic.receivedBps else
                (drainEstimate * 2 + traffic.receivedBps) / 3
        } else if (!delayed) drainEstimate = 0
        val nominal = tier.videoBitRate
        // Fast loop: trim even mid-gesture, without a new decoder, session or layout.
        // A single slow sample is not enough to cut resolution.
        if (pressure || late) {
            clearWindows = 0
            if (now - lastRateChange >= 900 && (queued || sample.pendingMs >= 500 || late || rtt >= threshold)) {
                // A long drag can outlast a collapse in uplink capacity. Let rate
                // drop below the ordinary floor without changing touch geometry.
                val severe = (urgent && congested > 0) || (growing && congested >= 2) ||
                    (slow >= 4 && traffic.backlogMs >= 450)
                val floor = if (severe) 300_000 else maxOf(300_000, nominal / 3)
                val cut = bitRate * (if (urgent) 55 else if (growing) 70 else 82) / 100
                val limit = if (drainEstimate > 0 && growing) minOf(cut.toLong(), drainEstimate * 85 / 100).toInt() else cut
                bitRate = limit.coerceIn(minOf(floor, bitRate), bitRate)
                lastRateChange = now
            }
        } else if (moving && active && traffic.backlogMs < 140 && sample.pendingMs < 120 &&
            traffic.receivedBps >= bitRate / 4 && rtt < threshold
        ) {
            lastClear = now
            clearWindows = (clearWindows + 1).coerceAtMost(4)
            // Cancel an old deferred drop only with sustained evidence the original load fits.
            if (clearWindows >= 3 && traffic.receivedBps >= nominal * 3L / 4) deferredTier = -1
            if (bitRate < nominal && clearWindows >= 4 && now - lastRateChange >= 1000) {
                bitRate = minOf(nominal, bitRate + maxOf(50_000, bitRate / 8))
                lastRateChange = now
            }
        } else if (active || sample.pendingMs >= 120) clearWindows = 0

        // If pressure does not drain after a rate cut, reduce pixel cost too.
        overshoot = if (active && bitRate <= nominal / 2 && traffic.backlogMs >= 220 &&
            traffic.growthMs >= -20) (overshoot + 1).coerceAtMost(6) else 0
        if (pressure || overshoot >= 3) {
            healthyMs = (healthyMs - 2_000L).coerceAtLeast(0L)
            if (urgent || congested >= 1) probing = false
            congested = (congested + if (growing) 2 else 1).coerceAtMost(DOWNGRADE_STREAK)
            if ((urgent || congested >= DOWNGRADE_STREAK) && currentTierIndex < ladder.lastIndex) {
                var target = currentTierIndex + 1
                if (urgent) target = minOf(ladder.lastIndex, target + 1)
                if (growing && drainEstimate > 0) {
                    // Reserve bandwidth for control and audio. Do not estimate capacity on still screens.
                    while (target < ladder.lastIndex && ladder[target].videoBitRate > drainEstimate * 4 / 5) target++
                }
                deferredTier = maxOf(deferredTier, target)
                deferredUntil = now + 2_000
            }
        } else {
            congested = if (active && traffic.backlogMs >= 180 && traffic.growthMs >= -20)
                (congested - 1).coerceAtLeast(0) else 0
        }
        if (deferredTier >= 0 && now > deferredUntil) deferredTier = -1
        if (deferredTier >= 0) {
            if (sample.isInteractiveActive || now - lastSwitch < (if (urgent) 1500L else 3500L)) return hold
            return switch(deferredTier, now, "congestion")
        }
        if (pressure || overshoot >= 3 || currentTierIndex == 0) return hold

        val next = ladder[currentTierIndex - 1]
        val fast = probing && now - startedAt < UPGRADE_COOLDOWN_MS
        val required = if (fast) 4_000L else UPGRADE_STREAK * EVAL_INTERVAL_MS
        val deadline = if (fast) 8_000L else retryMs
        val ackFits = now - lastAckAt > 5000 || lastAckRtt <= next.maxControlRttMs.coerceAtMost(1000) * 85 / 100
        if (late || !ackFits || sample.pendingMs >= 150 || traffic.backlogMs >= 150 || bitRate < nominal) {
            healthyMs = (healthyMs - step * 2).coerceAtLeast(0L)
            return hold
        }
        if (moving && active && traffic.receivedBps >= nominal / 2) {
            healthyMs = minOf(UPGRADE_STREAK * EVAL_INTERVAL_MS, healthyMs + step)
            lastHealthy = now
        } else if (active) {
            // A trickle of frames with fast control ACKs does not prove headroom.
            return hold
        }
        // Let a finished swipe settle. Still screens never earn time or use stale evidence.
        if (lastHealthy < 0 || now - lastHealthy !in 0L..3_000L || healthyMs < required ||
            now - lastSwitch < deadline || sample.isInteractiveActive || sample.recentInput
        ) return hold
        val result = switch(currentTierIndex - 1, now, "recovered")
        bitRate = minOf(bitRate, nominal + nominal / 4)
        return result
    }

    private fun switch(index: Int, now: Long, reason: String): AdaptiveMonitorAction {
        // A healthy low tier does not prove headroom for the next one. If a
        // trial fails, progressively space probes instead of cycling forever.
        if (index < currentTierIndex) {
            lastUpgrade = now
        } else {
            probing = false
            retryMs = if (lastUpgrade?.let { now - it < 15_000 } == true) {
                (retryMs * 2).coerceAtMost(240_000L)
            } else UPGRADE_COOLDOWN_MS
            lastUpgrade = null
        }
        val prior = bitRate
        val lower = index > currentTierIndex
        reset(index, now)
        if (lower) bitRate = minOf(bitRate, prior)
        return AdaptiveMonitorAction.SwitchTier(index, reason)
    }

    // A suspended decision must not undo a live rate cut when recording
    // finishes or a new touch arrives between evaluation and dispatch.
    fun reset(tierIndex: Int, nowMs: Long, appliedBitRate: Int? = null) {
        currentTierIndex = tierIndex.coerceIn(0, ladder.lastIndex.coerceAtLeast(0))
        val nominal = ladder.getOrNull(currentTierIndex)?.videoBitRate ?: 0
        bitRate = appliedBitRate?.takeIf { it in 1..nominal } ?: nominal
        slow = 0
        overshoot = 0
        clearWindows = 0
        drainEstimate = 0
        lastRateChange = nowMs
        congested = 0
        healthyMs = 0
        lastHealthy = -1
        lastClear = -1
        lastEvaluation = nowMs
        deferredTier = -1
        lastSwitch = nowMs
    }
}

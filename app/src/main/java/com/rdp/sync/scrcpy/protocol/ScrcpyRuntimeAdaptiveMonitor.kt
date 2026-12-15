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
            clearWindows = (clearWindows + 1).coerceAtMost(4)
            // Cancel an old deferred drop only with sustained evidence the original load fits.
            if (clearWindows >= 3 && traffic.receivedBps >= nominal * 3L / 4) deferredTier = -1
            if (bitRate < nominal && clearWindows >= 4 && now - lastRateChange >= 1000) {
                bitRate = minOf(nominal, bitRate + maxOf(50_000, bitRate / 8))
                lastRateChange = now
            }
        } else clearWindows = 0

        // If pressure does not drain after a rate cut, reduce pixel cost too.
        overshoot = if (active && bitRate <= nominal / 2 && traffic.backlogMs >= 220 &&
            traffic.growthMs >= -20) (overshoot + 1).coerceAtMost(6) else 0
        if (pressure || overshoot >= 3) {
            healthy = 0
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
        if (pressure || currentTierIndex == 0) return hold

        val next = ladder[currentTierIndex - 1]
        val delivered = active && traffic.receivedBps >= nominal / 2
        // A quick ACK next to a trickle of video is not proof of capacity.
        val safe = moving && !late && (delivered || !active && rtt > 0) && sample.pendingMs < 150 &&
            (!active || bitRate == nominal) && traffic.backlogMs < 150 &&
            (now - lastAckAt > 5000 || lastAckRtt <= next.maxControlRttMs.coerceAtMost(1000) * 85 / 100)
        if (!safe) {
            healthy = 0
            return hold
        }
        if (healthy == 0) healthySince = now
        healthy = (healthy + 1).coerceAtMost(UPGRADE_STREAK)
        if (healthy < UPGRADE_STREAK || now - healthySince < 11_500 || now - lastSwitch < retryMs ||
            sample.isInteractiveActive || sample.recentInput
        ) return hold
        val result = switch(currentTierIndex - 1, now, "recovered")
        // Probe a faster tier in steps. Jumping immediately from 0.9 to 1.8
        // Mbps can recreate the very queue that just drained.
        if (delivered) bitRate = minOf(bitRate, nominal + nominal / 4)
        return result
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
        healthy = 0
        deferredTier = -1
        lastSwitch = nowMs
        lastAckRtt = 0
    }
}

// SPDX-License-Identifier: MIT
package com.rdp.sync.scrcpy.protocol

/** A_OPEN is spendable immediately. Only a recently measured clean link gets extra headroom.
 * After OPEN we only withhold or release earned ACKs, never borrow from input/audio. */
class ScrcpyVideoBudget(
    rate: Int, openRttMs: Long, tunnel: Boolean, recentPressure: Boolean, provenRate: Int,
) {
    private var rtt = openRttMs.coerceIn(1, 200)
    private val initial = ScrcpyStreamPressure.videoCredit(rate, rtt)
    val opening: Int = when {
        !tunnel -> ScrcpyStreamPressure.openingVideoCredit(initial, true, false)
        recentPressure -> minOf(initial * 2, 48 * 1024)
        provenRate >= 3_000_000 -> maxOf(minOf(initial * 2L, 96L * 1024), provenRate.toLong() * rtt / 5000)
            .coerceAtMost(192L * 1024).toInt()
        else -> ScrcpyStreamPressure.openingVideoCredit(initial, true, true)
    }
    var current = minOf(initial, opening)
        private set
    private var clean = 0
    private var low = 0
    private var observed = 0L
    private var lastUseful = -1L
    var proven = 0
        private set
    var weak = false
        private set

    fun observe(now: Long, rate: Int, ackMs: Long, pendingMs: Long, window: ScrcpyStreamPressure.Window): Int {
        val active = window.frames >= 3
        val congested = pendingMs >= 200 || ackMs > maxOf(180L, rtt * 2 + 50) ||
            (window.frames > 0 && (window.backlogMs >= 200 || window.growthMs >= 90 && window.backlogMs >= 120))
        if (now - lastUseful !in 0L..5000L) {
            clean = 0
            observed = 0
            low = 0
        }
        if (active || congested) lastUseful = now
        if (congested) {
            clean = 0
            proven = 0
            observed = 0
            low = if (rate <= 900_000 && active && window.backlogMs >= 200) low + 1 else 0
            if (low >= 3) weak = true
            val drain = if (active && window.receivedBps > 0) minOf(rate.toLong(), window.receivedBps).toInt() else rate
            current = minOf(current * 3 / 4, ScrcpyStreamPressure.videoCredit(drain, rtt)).coerceAtLeast(24 * 1024)
        } else if (active && pendingMs < 120 && window.backlogMs < 120 && window.growthMs < 60) {
            low = 0
            // Avoid positive feedback: do not grow from a queue-inflated RTT.
            if (ackMs in 1L..200L) rtt = (rtt * 7 + ackMs + 4) / 8
            val received = minOf(rate.toLong(), window.receivedBps)
            observed = if (observed == 0L) received else (3 * observed + received) / 4
            // After contraction the credit limit itself can keep a good path
            // below rate/3. Probe gradually when that smaller window is busy.
            val windowBps = current * 8000L / maxOf(40L, rtt)
            clean = if (received >= minOf(rate / 3L, windowBps * 2 / 3)) minOf(12, clean + 1) else 0
            if (clean >= 12 && observed >= 1_500_000) {
                proven = observed.toInt()
                weak = false
            }
            val target = ScrcpyStreamPressure.videoCredit(minOf(rate.toLong(), observed * 2).toInt(), rtt)
            if (clean >= 3 && target > current) current = minOf(opening, target, current + maxOf(4096, current / 8))
        }
        current = minOf(current, ScrcpyStreamPressure.videoCredit(rate, rtt))
        return current
    }
}

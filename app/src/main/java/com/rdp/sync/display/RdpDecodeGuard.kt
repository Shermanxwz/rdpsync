package com.rdp.sync.display

/** One hardware retry per user connection, never in response to a quiet desktop or network. */
internal class RdpDecodeGuard {
    private var generation = -1L
    private var frame = -1L
    private var commands = 0L
    private var lastPoll = -1L
    private var staleSince = -1L
    private var failed = false

    fun needsSoftware(now: Long, stats: LongArray, connected: Boolean): Boolean {
        if (failed || stats.size < 14 || stats[11] <= 0) return false
        if (stats[12] != 0L) {
            failed = true
            return true
        }
        // Demand fresh AVC decode traffic throughout the interval. No time-only black-screen heuristic.
        val continuous = lastPoll >= 0 && now - lastPoll in 1L..2500L
        lastPoll = now
        if (!continuous || !connected || generation != stats[11] || frame != stats[0] || stats[13] <= commands) {
            staleSince = -1
        } else if (staleSince < 0) {
            staleSince = now
        } else if (now - staleSince >= 8_000L) {
            failed = true
        }
        generation = stats[11]
        frame = stats[0]
        commands = stats[13]
        return failed
    }
}

// SPDX-License-Identifier: MIT
package com.rdp.sync.scrcpy.protocol

/** Per stream. Only compare deltas: the remote PTS and the local clock have unrelated origins. */
class ScrcpyStreamPressure {
    data class Window(val backlogMs: Long, val growthMs: Long, val receivedBps: Long, val frames: Int)

    private var lastArrival = -1L
    private var lastPts = -1L
    private var backlog = 0L
    private var previousBacklog = 0L
    private var bytes = 0L
    private var frames = 0
    private var lastAck = 0L
    private var lastProgress = -1L

    @Synchronized fun resetVideo() {
        lastArrival = -1L
        lastPts = -1L
        backlog = 0
        previousBacklog = 0
        bytes = 0
        frames = 0
    }

    @Synchronized fun received(nowMs: Long, ptsUs: Long, size: Int) {
        val pts = ptsUs / 1000
        val elapsed = nowMs - lastArrival
        val media = pts - lastPts
        if (lastArrival < 0 || elapsed !in 0..5000L || media !in 0..5000L) {
            // Rotation, encoder restart, suspend or a long still screen.
            backlog = 0
            previousBacklog = 0
        } else {
            backlog = (backlog + elapsed - media).coerceIn(0L, 10_000L)
        }
        lastArrival = nowMs
        lastPts = pts
        bytes += size
        frames++
    }

    @Synchronized fun backlogMs(nowMs: Long) =
        if (lastArrival >= 0 && nowMs - lastArrival < 1500) backlog else 0L

    @Synchronized fun sample(elapsedMs: Long): Window {
        val result = Window(backlog, backlog - previousBacklog, bytes * 8000L / elapsedMs.coerceAtLeast(1), frames)
        previousBacklog = backlog
        bytes = 0
        frames = 0
        return result
    }

    /** Grant an extra drain interval on a live link, never an unlimited lease from video alone. */
    @Synchronized fun controlTimedOut(nowMs: Long, waitingMs: Long, acknowledgements: Long): Boolean {
        if (acknowledgements != lastAck) {
            lastAck = acknowledgements
            lastProgress = nowMs
        }
        val progress = maxOf(lastProgress, lastArrival)
        val live = progress >= 0 && nowMs - progress in 0..1500L
        return waitingMs >= (if (live) 16_000L else 10_000L)
    }

    companion object {
        // Budget two RTTs. On a 1.5 Mbit/s path, even 64 KiB of video ahead
        // of an input receipt takes 350 ms to drain. Scale down with the tier.
        private fun budget(bitRate: Int, openRttMs: Long) =
            bitRate.toLong() * openRttMs.coerceIn(40L, 200L) / 4000L

        fun videoCredit(bitRate: Int, openRttMs: Long): Int =
            budget(bitRate, openRttMs).coerceIn(24L * 1024, 256L * 1024).toInt()

        // Upstream 5.1 has a fixed encoder rate. Keep at least 1.5 of the two
        // opening RTTs, including under prolonged pressure, and restore the full
        // window on recovery. This is receive flow control, not transcoding.
        fun liveCredit(opening: Int, launchRate: Int, budget: Int): Int {
            if (launchRate <= 0 || budget >= launchRate) return opening
            val scaled = opening.toLong() * budget.coerceAtLeast(0) / launchRate
            return maxOf(opening * 3L / 4, scaled).toInt()
        }

        fun audioCredit(bitRate: Int, openRttMs: Long): Int =
            budget(bitRate, openRttMs).coerceIn(12L * 1024, 96L * 1024).toInt()
    }
}

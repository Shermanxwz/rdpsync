// SPDX-License-Identifier: MIT
package com.rdp.sync.scrcpy.protocol

/**
 * Scrcpy only emits frames on damage. Silence alone is normal. Recover only
 * when compressed frames have stopped producing output, a codec reports lost
 * references, or a resumed surface needs a fresh key frame. All times monotonic.
 */
class ScrcpyPlaybackHealth {
    enum class Action { HOLD, RESET_VIDEO, RETRY_CONNECTION }

    private var pendingSince = -1L
    private var outstanding = 0
    private var damaged = false
    private var lastReset = -1L
    private var waitingAfterReset = false
    private var attempts = 0
    private var consecutiveOutputs = 0

    private var needsFirstOutput = false
    private var firstWatchMs = -1L

    /** Initial open, refresh and rotation must all produce at least one image. */
    @Synchronized fun sessionChanged() {
        needsFirstOutput = true
        clearBacklog()
    }

    private fun clearBacklog() {
        pendingSince = -1L
        outstanding = 0
        damaged = false
    }

    @Synchronized fun received(nowMs: Long) {
        if (pendingSince < 0) pendingSince = nowMs
        outstanding++
    }

    @Synchronized fun presented() {
        clearBacklog()
        needsFirstOutput = false
        firstWatchMs = -1L
        waitingAfterReset = false
        if (++consecutiveOutputs >= 8) attempts = 0
    }

    @Synchronized fun referencesLost() {
        damaged = true
        consecutiveOutputs = 0
    }

    @Synchronized fun evaluate(nowMs: Long, enabled: Boolean): Action {
        if (!enabled) {
            clearBacklog()
            waitingAfterReset = false
            firstWatchMs = -1L
            return Action.HOLD
        }
        if (needsFirstOutput && firstWatchMs < 0) firstWatchMs = nowMs
        val firstTimedOut = needsFirstOutput && nowMs - firstWatchMs >= 4_000
        val resetTimedOut = waitingAfterReset && nowMs - lastReset >= 5_000
        val stalled = outstanding >= 4 && nowMs - pendingSince >= 1_400
        if (!stalled && !damaged && !resetTimedOut && !firstTimedOut) return Action.HOLD
        if (lastReset >= 0 && nowMs - lastReset < 5_000) return Action.HOLD
        if (attempts >= 2) return Action.RETRY_CONNECTION
        lastReset = nowMs
        consecutiveOutputs = 0
        attempts++
        sessionChanged()
        firstWatchMs = nowMs
        waitingAfterReset = true
        return Action.RESET_VIDEO
    }
}

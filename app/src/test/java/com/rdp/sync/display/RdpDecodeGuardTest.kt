package com.rdp.sync.display

import org.junit.Assert.*
import org.junit.Test

class RdpDecodeGuardTest {
    private fun stats(frame: Long, commands: Long, generation: Long = 1, failed: Boolean = false) =
        LongArray(14).apply {
            this[0] = frame
            this[11] = generation
            this[12] = if (failed) 1 else 0
            this[13] = commands
        }

    @Test fun explicitFailureSurvivesDisconnectionAndOnlyRetriesOnce() {
        val guard = RdpDecodeGuard()
        assertFalse(guard.needsSoftware(0, LongArray(12), false))
        assertFalse(guard.needsSoftware(1000, stats(1, 0), false))
        assertTrue(guard.needsSoftware(2000, stats(1, 0, failed = true), false))
        assertFalse(guard.needsSoftware(3000, stats(1, 0, failed = true), false))
    }

    @Test fun idleAndNetworkSilenceAreNotDecoderFailures() {
        val guard = RdpDecodeGuard()
        for (i in 0..50) {
            val commands = i / 10L
            assertFalse(guard.needsSoftware(i * 1000L, stats(1, commands), true))
        }
        for (i in 51..80) assertFalse(guard.needsSoftware(i * 1000L, stats(i.toLong(), i.toLong()), true))
    }

    @Test fun resumingFromBackgroundDoesNotCountAsStallTime() {
        val guard = RdpDecodeGuard()
        for (i in 0..5) assertFalse(guard.needsSoftware(i * 1000L, stats(1, i.toLong()), true))
        assertFalse(guard.needsSoftware(30_000, stats(1, 7), true))
    }

    @Test fun sustainedAvcWithoutPaintRequiresSameGenerationAndContinuedTraffic() {
        val guard = RdpDecodeGuard()
        for (i in 0..8) assertFalse(guard.needsSoftware(i * 1000L, stats(0, i.toLong()), true))
        for (i in 9..17) assertFalse(guard.needsSoftware(i * 1000L, stats(0, i.toLong(), 2), true))
        assertTrue(guard.needsSoftware(18_000, stats(0, 18, 2), true))
        assertFalse(guard.needsSoftware(19_000, stats(0, 19, 2), true))
    }
}

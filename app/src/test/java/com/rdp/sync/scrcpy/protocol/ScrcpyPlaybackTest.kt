// SPDX-License-Identifier: MIT
package com.rdp.sync.scrcpy.protocol

import com.rdp.sync.scrcpy.player.ScrcpyVideoInbox
import com.rdp.sync.scrcpy.protocol.ScrcpyPlaybackHealth.Action
import org.junit.Assert.*
import org.junit.Test

class ScrcpyPlaybackTest {
    @Test fun firstFrameAndRotationNeedOutputEvenIfOnlyAHeaderArrives() {
        val h = ScrcpyPlaybackHealth()
        h.sessionChanged()
        assertEquals(Action.HOLD, h.evaluate(0, false))
        assertEquals(Action.HOLD, h.evaluate(100_000, true))
        h.sessionChanged()
        assertEquals(Action.RESET_VIDEO, h.evaluate(104_000, true))
        h.sessionChanged()
        assertEquals(Action.RESET_VIDEO, h.evaluate(109_000, true))
        h.sessionChanged()
        assertEquals(Action.RETRY_CONNECTION, h.evaluate(114_000, true))
        repeat(8) { h.presented() }
        assertEquals(Action.HOLD, h.evaluate(999_000, true))
        h.sessionChanged()
        assertEquals(Action.HOLD, h.evaluate(999_100, true))
        h.presented()
        assertEquals(Action.HOLD, h.evaluate(1_999_000, true))
    }

    @Test fun idleScreensAndRenderProgressDoNotTriggerRecovery() {
        val health = ScrcpyPlaybackHealth()
        health.received(1)
        assertEquals(Action.HOLD, health.evaluate(60_000, true))
        health.presented()
        repeat(5) { health.received(61_000L + it) }
        assertEquals(Action.HOLD, health.evaluate(62_000, true))
        assertEquals(Action.RESET_VIDEO, health.evaluate(62_500, true))
        assertEquals(Action.HOLD, health.evaluate(67_000, true))
        assertEquals(Action.RESET_VIDEO, health.evaluate(68_000, true))
        assertEquals(Action.RETRY_CONNECTION, health.evaluate(73_000, true))
        repeat(10) { health.presented() }
        health.referencesLost()
        assertEquals(Action.RESET_VIDEO, health.evaluate(80_000, true))
        assertEquals(Action.HOLD, health.evaluate(100_000, false))
    }

    @Test fun overflowingInputReplaysMetadataAndWaitsForACompletePredictionChain() {
        val inbox = ScrcpyVideoInbox()
        val session = ScrcpyPacket.Session(0, false, 480, 968)
        val config = ScrcpyPacket.Config(byteArrayOf(1, 2))
        val idr = ScrcpyPacket.Frame(1L, true, byteArrayOf(3))
        val delta = ScrcpyPacket.Frame(2L, false, byteArrayOf(4))
        inbox.offer(session)
        inbox.offer(config)
        inbox.offer(idr)
        var faults = 0
        repeat(512) { if (inbox.offer(delta)) faults++ }
        assertEquals(1, faults)
        assertEquals(session, inbox.poll(false))
        assertNull(inbox.poll(false))
        assertEquals(config, inbox.poll(true))
        assertNull(inbox.poll(true))
        inbox.offer(idr)
        inbox.offer(delta)
        assertEquals(idr, inbox.poll(true))
        assertEquals(delta, inbox.poll(true))
        inbox.offer(session)
        inbox.offer(config)
        val rotated = session.copy(width = 968, height = 480)
        inbox.offer(rotated)
        assertEquals(rotated, inbox.poll(false))
        assertNull(inbox.poll(true))
    }

    @Test fun stalledRotationReplaysTheWholePrefixOnceEvenWithoutAnInputSlot() {
        val session = ScrcpyPacket.Session(0, true, 960, 480)
        val config = ScrcpyPacket.Config(byteArrayOf(1))
        val idr = ScrcpyPacket.Frame(7, true, byteArrayOf(2))
        val delta = ScrcpyPacket.Frame(8, false, byteArrayOf(3))
        val chain = listOf(session, config, idr, delta)
        for (consumed in 1..chain.size) {
            val inbox = ScrcpyVideoInbox()
            inbox.offer(session)
            assertSame(session, inbox.poll(false))
            inbox.offer(config)
            assertFalse(inbox.canRetryStartup(session))
            inbox.offer(idr)
            inbox.offer(delta)
            repeat(consumed - 1) { assertSame(chain[it + 1], inbox.poll(true)) }
            assertTrue(inbox.retryStartup(session))
            for (packet in chain) assertSame(packet, inbox.poll(true))
            assertFalse(inbox.retryStartup(session))
            assertNull(inbox.poll(true))
        }
    }

    @Test fun firstPictureOrSupersedingHeaderDisarmsStartupRecovery() {
        val inbox = ScrcpyVideoInbox()
        val old = ScrcpyPacket.Session(0, true, 960, 480)
        val fresh = old.copy() // Same dimensions, different session.
        val idr = ScrcpyPacket.Frame(1, true, byteArrayOf(2))
        for (session in listOf(old, fresh)) {
            inbox.offer(session)
            inbox.offer(idr)
            assertSame(session, inbox.poll(false))
            assertTrue(inbox.canRetryStartup(session))
        }
        inbox.presented(old)
        assertFalse(inbox.retryStartup(old))
        assertTrue(inbox.canRetryStartup(fresh))
        inbox.presented(fresh)
        assertFalse(inbox.retryStartup(fresh))
        assertSame(idr, inbox.poll(true))
    }

    @Test fun newKeyFrameReplacesBacklogWithoutDiscardingCodecData() {
        val inbox = ScrcpyVideoInbox()
        val header = ScrcpyPacket.Session(0, false, 480, 960)
        val config = ScrcpyPacket.Config(byteArrayOf(7))
        val key = ScrcpyPacket.Frame(1, true, byteArrayOf(2))
        val next = key.copy(ptsUs = 25)
        inbox.offer(header)
        inbox.offer(config)
        inbox.offer(key)
        repeat(18) { assertFalse(inbox.offer(key.copy(ptsUs = 2L + it, isKeyFrame = false))) }
        assertFalse(inbox.offer(next))
        assertSame(header, inbox.poll(false))
        assertSame(config, inbox.poll(true))
        assertSame(next, inbox.poll(true))
        assertNull(inbox.poll(true))
    }

    @Test fun startupReplayNeverTakesCapacityFromLiveVideo() {
        val inbox = ScrcpyVideoInbox()
        val session = ScrcpyPacket.Session(0, true, 960, 480)
        val key = ScrcpyPacket.Frame(1, true, byteArrayOf(2))
        inbox.offer(session)
        inbox.offer(key)
        assertSame(session, inbox.poll(false))
        assertSame(key, inbox.poll(true))
        repeat(32) { assertFalse(inbox.offer(key.copy(ptsUs = 2L + it, isKeyFrame = false))) }
        assertFalse(inbox.retryStartup(session))
        repeat(32) { assertEquals(2L + it, (inbox.poll(true) as ScrcpyPacket.Frame).ptsUs) }
    }

    @Test fun missingAcksAreNotRepeatedSamples() {
        val monitor = ScrcpyRuntimeAdaptiveMonitor(ScrcpyAdaptivePolicy.SW_CONSTRAINED_LADDER, 1)
        repeat(80) { i ->
            val rtt = if (i % 3 == 0) 680L else -1L
            val sample = AdaptiveTelemetrySample(i * 3000L, rtt, 30, 30, 30, false)
            assertEquals(AdaptiveMonitorAction.Hold, monitor.evaluate(sample))
        }
        assertEquals(1, monitor.currentTierIndex)
    }
}

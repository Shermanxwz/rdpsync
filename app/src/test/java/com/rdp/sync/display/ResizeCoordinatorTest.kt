package com.rdp.sync.display

import org.junit.Assert.*
import org.junit.Test

class ResizeCoordinatorTest {
    private val old = DesktopSize(1280, 720)
    private val rotated = DesktopSize(720, 1280)
    @Test fun debounceAndActualAcknowledgementAreSeparate() {
        val c = ResizeCoordinator(); var sent = 0
        val send: (DesktopSize) -> Int = { sent++; 0 }
        c.update(0, rotated, old, 2, send)
        c.update(500, rotated, old, 2, send)
        assertEquals(0, sent)
        c.update(800, rotated, old, 2, send)
        assertEquals(rotated, c.requested)
        c.update(1800, rotated, old, 2, send)
        assertEquals(1, sent)
        c.update(2000, rotated, rotated, 2, send)
        assertNull(c.requested)
    }
    @Test fun adaptiveFailureDoesNotRetryEveryQualityChangeAndRotationUnlocksIt() {
        val c = ResizeCoordinator()
        var sent = 0
        val reject: (DesktopSize) -> Int = { sent++; -4 }
        c.updateAdaptive(0, old, rotated, old, 2, reject)
        c.updateAdaptive(1000, old, rotated, old, 2, reject)
        assertEquals(1, sent)
        assertEquals(rotated, c.failedTarget)
        repeat(5) { c.updateAdaptive(2000L + it * 1000L, old, DesktopSize(800, 450), old, 2, reject) }
        assertEquals(1, sent)
        c.updateAdaptive(9000, rotated, rotated, old, 2, reject)
        c.updateAdaptive(10_000, rotated, rotated, old, 2) { sent++; 0 }
        assertEquals(2, sent)
        c.updateAdaptive(11_000, rotated, rotated, rotated, 2, reject)
        assertNull(c.failure)
        assertNull(c.requested)
    }

    @Test fun timeoutFreezesQueuedQualityChangesUntilLateAcknowledgement() {
        val c = ResizeCoordinator()
        val reduced = DesktopSize(800, 450)
        val sent = mutableListOf<DesktopSize>()
        val send: (DesktopSize) -> Int = { sent.add(it); 0 }
        c.updateAdaptive(0, old, rotated, old, 2, send)
        c.updateAdaptive(1000, old, rotated, old, 2, send)
        c.updateAdaptive(2000, old, reduced, old, 2, send)
        c.updateAdaptive(9000, old, reduced, old, 2, send)
        c.updateAdaptive(10_000, old, reduced, old, 2, send)
        assertEquals(listOf(rotated), sent)
        assertNull(c.requested)
        assertEquals(rotated, c.failedTarget)
        c.updateAdaptive(11_000, old, reduced, rotated, 2, send)
        c.updateAdaptive(12_000, old, reduced, rotated, 2, send)
        assertEquals(listOf(rotated, reduced), sent)
        assertNull(c.failedTarget)
        assertNull(c.failure)
    }

    @Test fun unsupportedDoesNotSendOrReconnect() {
        val c = ResizeCoordinator()
        repeat(100) { c.update(it * 1000L, rotated, old, 0) { error("must not send before caps") } }
        assertNull(c.requested)
    }
    @Test fun ignoredResizeTimesOutWithoutInfiniteRetries() {
        val c = ResizeCoordinator(); var sent = 0
        val send: (DesktopSize) -> Int = { sent++; 0 }
        repeat(30) { c.update(it * 1000L, rotated, old, 2, send) }
        assertEquals(1, sent)
        assertEquals(rotated, c.failedTarget)
        assertNotNull(c.failure)
        c.reset()
        c.update(31000, rotated, old, 2, send)
        c.update(32000, rotated, old, 2, send)
        assertEquals(2, sent)
    }
    @Test fun serverConfirmedActualChangeClearsStaleFailedTarget() {
        val c = ResizeCoordinator(); var sent = 0
        val send: (DesktopSize) -> Int = { sent++; 0 }
        repeat(12) { c.update(it * 1000L, rotated, old, 2, send) }
        assertEquals(1, sent)
        assertEquals(rotated, c.failedTarget)
        val intermediate = DesktopSize(1024, 768)
        c.update(13000, rotated, intermediate, 2, send)
        assertNull(c.failedTarget)
        assertEquals(2, sent)
    }
}

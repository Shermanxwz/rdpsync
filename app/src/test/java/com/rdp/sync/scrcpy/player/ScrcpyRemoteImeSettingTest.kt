// SPDX-License-Identifier: MIT
package com.rdp.sync.scrcpy.player

import java.io.IOException
import java.util.concurrent.CountDownLatch
import java.util.concurrent.FutureTask
import java.util.concurrent.TimeUnit
import org.junit.Assert.*
import org.junit.Test

class ScrcpyRemoteImeSettingTest {
    private class Lease(private val events: MutableList<String>) : RemoteKeyboardLease {
        override var active = true
        var failed = false
        override fun verify() {
            events.add("verify")
            if (failed) throw IOException()
        }
        override fun close() {
            events.add("release")
            active = false
        }
    }

    @Test fun verifyReplacementAndOnlyShowRemoteOnExplicitRequest() {
        for (software in listOf(false, true)) {
            val seen = mutableListOf<String>()
            val mode = ScrcpyRemoteImeSetting({ hardware ->
                assertEquals(!software, hardware)
                seen.add("lease")
                Lease(seen)
            }, { seen.add("show") })
            mode.request(false)
            mode.reconcile()
            mode.request(true, software)
            assertTrue(mode.reconcile())
            mode.reconcile()
            mode.request(false, reveal = true)
            mode.request(true, software)
            mode.reconcile()
            mode.request(false, reveal = true)
            mode.reconcile()
            mode.reconcile()
            mode.request(true, software)
            mode.reconcile()
            mode.retire()
            assertFalse(mode.reconcile())
            val expected = mutableListOf("lease")
            if (!software) expected.add("verify")
            assertEquals(expected + listOf("release", "show", "lease", "release"), seen)
        }
    }

    @Test fun noFalseSuccessOnRejectionAndRetryAfterLoss() {
        val seen = mutableListOf<String>()
        var attempt = 0
        lateinit var acquired: Lease
        val mode = ScrcpyRemoteImeSetting({
            if (++attempt == 1) throw IOException()
            Lease(seen).also { acquired = it }
        }, { fail() })
        mode.request(true)
        assertThrows(IOException::class.java) { mode.reconcile() }
        assertTrue(mode.reconcile())
        acquired.failed = true
        mode.request(true)
        assertTrue(mode.reconcile())
        acquired.active = false
        assertTrue(mode.reconcile())
        assertEquals(4, attempt)
        assertEquals(listOf("verify", "release", "release"), seen)
        mode.retire()
        assertFalse(mode.reconcile())
    }

    @Test fun disconnectDuringSlowRegistrationImmediatelyReleasesIt() {
        val seen = mutableListOf<String>()
        val started = CountDownLatch(1)
        val gate = CountDownLatch(1)
        val mode = ScrcpyRemoteImeSetting({
            started.countDown()
            assertTrue(gate.await(3, TimeUnit.SECONDS))
            Lease(seen)
        }, { fail() })
        mode.request(true)
        val work = FutureTask<Boolean> { mode.reconcile() }
        Thread(work).start()
        assertTrue(started.await(2, TimeUnit.SECONDS))
        mode.retire()
        gate.countDown()
        assertFalse(work.get(4, TimeUnit.SECONDS))
        mode.reconcile()
        assertEquals(listOf("release"), seen)
    }
}

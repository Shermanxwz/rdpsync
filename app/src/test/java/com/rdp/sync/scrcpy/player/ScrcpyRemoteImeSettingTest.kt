// SPDX-License-Identifier: MIT
package com.rdp.sync.scrcpy.player

import java.io.IOException
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit
import java.util.concurrent.FutureTask
import org.junit.Assert.*
import org.junit.Test

class ScrcpyRemoteImeSettingTest {
    private val get = "settings get secure show_ime_with_hard_keyboard"
    private val put = "settings put secure show_ime_with_hard_keyboard"
    private val delete = "settings delete secure show_ime_with_hard_keyboard"

    @Test fun noHardwareLeaseIsReleasedBeforeOneExplicitShowAndNeverShownOnDisconnect() {
        val seen = mutableListOf<String>()
        val mode = ScrcpyRemoteImeSetting(
            acquire = { seen += "lease"; java.io.Closeable { seen += "release" } },
            show = { seen += "reveal" },
        ) { error("Software-only takeover should not change hard keyboard preferences") }
        mode.request(false)
        mode.reconcile()
        mode.request(true, useSoftware = true)
        mode.reconcile()
        mode.reconcile()
        mode.request(false, reveal = true)
        mode.reconcile()
        mode.reconcile()
        mode.request(true, useSoftware = true)
        mode.reconcile()
        mode.retire()
        mode.reconcile()
        assertEquals(listOf("lease", "release", "reveal", "lease", "release"), seen)
    }

    @Test fun neverWriteWhenNoChangeOrUnknownSetting() {
        for (initial in listOf("0", "", "Permission denied")) {
            val seen = mutableListOf<String>()
            val mode = ScrcpyRemoteImeSetting { seen.add(it); initial }
            mode.request(false)
            mode.reconcile()
            assertTrue(seen.isEmpty())
            mode.request(true)
            if (initial == "0") mode.reconcile()
            else assertThrows(IOException::class.java) { mode.reconcile() }
            mode.retire()
            mode.reconcile()
            assertEquals(listOf(get), seen)
        }
    }

    @Test fun keepOneOriginalPerConnectionAcrossRestartsAndRapidToggles() {
        for (initial in listOf("1", "null")) {
            val seen = mutableListOf<String>()
            val mode = ScrcpyRemoteImeSetting {
                seen.add(it)
                if (it == get) initial else ""
            }
            mode.request(true)
            mode.reconcile()
            mode.request(false)
            mode.request(true)
            mode.reconcile()
            mode.reconcile()
            mode.request(false)
            mode.reconcile()
            mode.retire()
            mode.reconcile()
            assertEquals(listOf(get, "$put 0", if (initial == "1") "$put 1" else delete), seen)
        }
    }

    @Test fun closingDuringSlowReadCannotApplyLateChange() {
        val started = CountDownLatch(1)
        val gate = CountDownLatch(1)
        val mode = ScrcpyRemoteImeSetting {
            assertEquals(get, it)
            started.countDown()
            assertTrue(gate.await(3, TimeUnit.SECONDS))
            "1"
        }
        mode.request(true)
        val work = FutureTask { mode.reconcile() }
        Thread(work).start()
        assertTrue(started.await(2, TimeUnit.SECONDS))
        try {
            mode.retire()
        } finally {
            gate.countDown()
        }
        work.get(4, TimeUnit.SECONDS)
        mode.reconcile()
    }

    @Test fun aTimedOutWriteStillRestoresOnExit() {
        val seen = mutableListOf<String>()
        val mode = ScrcpyRemoteImeSetting {
            seen.add(it)
            when (it) {
                get -> "1"
                "$put 0" -> throw IOException("Late response")
                else -> ""
            }
        }
        mode.request(true)
        assertThrows(IOException::class.java) { mode.reconcile() }
        mode.retire()
        mode.reconcile()
        assertEquals(listOf(get, "$put 0", "$put 1"), seen)
    }
}

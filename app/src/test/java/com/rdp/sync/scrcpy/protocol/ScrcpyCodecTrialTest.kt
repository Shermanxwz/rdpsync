// SPDX-License-Identifier: MIT
package com.rdp.sync.scrcpy.protocol

import com.rdp.sync.network.scrcpy.ScrcpyProfile
import com.rdp.sync.network.scrcpy.ScrcpyQualityPreset
import com.rdp.sync.scrcpy.protocol.ScrcpyCodecTrial.Timing
import org.junit.Assert.*
import org.junit.Test

class ScrcpyCodecTrialTest {
    private val profile = ScrcpyProfile(name = "test")
    private val probe = ScrcpyDeviceProbe("test", false, 8, listOf("c2.vendor.hevc.encoder"), 95,
        displayMetrics = DisplayMetricsProbe(1080, 1920, physicalDensity = 400))

    @Test fun advertisedHevcOnlyEnablesMeasurement() {
        val target = checkNotNull(ScrcpyCodecTrial.target(profile, probe, profile))
        assertEquals(1080, target.width)
        assertNull(ScrcpyCodecTrial.target(profile, probe.copy(displayMetrics = null), profile))
        assertNull(ScrcpyCodecTrial.target(profile, probe.copy(isQemu = true), profile))
        assertNull(ScrcpyCodecTrial.target(profile, probe.copy(videoEncoders = listOf("c2.android.hevc.encoder")), profile))
        assertNull(ScrcpyCodecTrial.target(profile.copy(qualityPreset = ScrcpyQualityPreset.CUSTOM), probe, profile))
        val history = ScrcpyCodecTrial.History()
        assertFalse(history.approved(target, 0))
        assertTrue(history.reserve(target, 1))
        assertFalse(history.reserve(target, 2))
        history.accept(target, 1)
        assertTrue(history.approved(target, 3))
        assertFalse(history.approved(target.copy(id = "other"), 3))
        assertFalse(history.approved(target.copy(height = 1280), 3))
        assertFalse(history.approved(target, 1_800_001))
        history.reject(target, 5)
        history.accept(target, 1)
        assertFalse(history.approved(target, 6))
    }

    @Test fun oneSlowComponentOrLongTailVetoesHevc() {
        val base = Timing(5500, 8000)
        assertTrue(ScrcpyCodecTrial.qualifies(base, base, base, Timing(6000, 9000)))
        assertFalse(ScrcpyCodecTrial.qualifies(base, base, Timing(8000, 9000), Timing(2000, 3000)))
        assertFalse(ScrcpyCodecTrial.qualifies(base, base, base, Timing(5100, 22000)))
        assertFalse(ScrcpyCodecTrial.qualifies(base, base, Timing(0, 0), base))
        val slow = Timing(11000, 11500)
        assertFalse(ScrcpyCodecTrial.qualifies(slow, slow, slow, slow))
    }

    @Test fun rejectedSamplesNeverReachTheDecoder() {
        val t = ScrcpyCodecTrial.Target("id", "chip", 480, 800)
        val row = "RDC1 avc 1 480 800 1000 2000" + " YQ==".repeat(9)
        val both = row + "\n" + row.replace("avc", "hevc")
        assertEquals(2, ScrcpyCodecTrial.parse(both, t)?.size)
        for (bad in listOf(row, both.replace("YQ==","!!"), both.replace("avc 1", "avc 0"),
            both.replace("480", "640"), both + "\n" + row, both + " ".repeat(70000))) {
            assertNull(ScrcpyCodecTrial.parse(bad, t))
        }
    }
}

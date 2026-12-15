// SPDX-License-Identifier: MIT
package com.rdp.sync.ui.scrcpy

import com.rdp.sync.network.scrcpy.ScrcpyProfile
import com.rdp.sync.network.scrcpy.ScrcpyProfileCodec
import com.rdp.sync.network.scrcpy.ScrcpyQualityPreset
import org.junit.Assert.*
import org.junit.Test

class VideoFieldsTest {
    private val phone = ScrcpyProfile(name = "Test", qualityPreset = ScrcpyQualityPreset.CUSTOM,
        maxFps = 0, maxSize = 0, videoBitRate = 2_500_001)

    @Test fun preserveWindowsBitratesAndUncappedFieldsAcrossEdits() {
        val fields = VideoFields(phone)
        assertEquals("2.500001", fields.mbps)
        assertEquals(phone, fields.applyTo(phone, phone.qualityPreset))
        assertEquals(2_500_000, fields.copy(mbps = "2,5").rate)
        listOf(100_000, 500_005, 5_000_000, 99_999_999, 100_000_000).forEach {
            assertEquals(it, fields.copy(mbps = formatMbps(it)).rate)
        }
    }

    @Test fun incompleteOrInvalidValuesAreNeverSilentlyReplaced() {
        val fields = VideoFields(phone)
        for (invalid in listOf("", ".", "0", "0.099999", "1.0000001", "-8", "1e2", "100.1", "1000")) {
            assertFalse(invalid, fields.copy(mbps = invalid).valid)
        }
        assertFalse(fields.copy(size = "8193").valid)
        assertFalse(fields.copy(fps = "241").valid)
        assertTrue(fields.copy(size = "8192", fps = "240").valid)
        assertTrue(ScrcpyProfileCodec.validDisplaySpec("480x960/200"))
        assertTrue(ScrcpyProfileCodec.validDisplaySpec(""))
        assertFalse(ScrcpyProfileCodec.validDisplaySpec("480x"))
    }

    @Test fun fixedPresetUsesItsOwnLimitsAfterCustom() {
        val fast = VideoFields(phone).copy(fps = "").applyTo(phone, ScrcpyQualityPreset.FAST_720P)
        assertEquals(4_000_000, fast.videoBitRate)
        assertEquals(1280, fast.maxSize)
        assertEquals(60, fast.maxFps)
    }
}

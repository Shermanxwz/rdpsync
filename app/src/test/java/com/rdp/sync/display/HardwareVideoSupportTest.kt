// SPDX-License-Identifier: MIT
package com.rdp.sync.display

import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class HardwareVideoSupportTest {
    @Test fun hostBackedVirtualDecodersCannotQualifyThroughHardwareFlags() {
        assertTrue(HardwareVideoSupport.virtualDecoder("other", "c2.goldfish.h264.decoder"))
        assertTrue(HardwareVideoSupport.virtualDecoder("ranchu", "c2.vendor.hevc.decoder"))
        assertTrue(HardwareVideoSupport.virtualDecoder("cuttlefish", "c2.vendor.avc.decoder"))
        assertFalse(HardwareVideoSupport.virtualDecoder("chip", "c2.vendor.hevc.decoder"))
    }
}

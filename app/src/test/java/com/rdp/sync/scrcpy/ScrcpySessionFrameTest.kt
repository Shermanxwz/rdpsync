// SPDX-License-Identifier: MIT
package com.rdp.sync.scrcpy

import com.rdp.sync.ui.scrcpy.keyboardPanPx
import org.junit.Assert.assertEquals
import org.junit.Test

class ScrcpySessionFrameTest {
    @Test fun visibleTargetsNeverMoveDuringKeyboardAnimation() {
        for (height in 0..600 step 6) {
            assertEquals(0, keyboardPanPx(1400, 1400, height, .55f, 32))
            assertEquals(0, keyboardPanPx(1400, 1400, height, null, 32))
        }
        assertEquals(0, keyboardPanPx(1400, 1400, -96, .98f, 32))
        assertEquals(0, keyboardPanPx(1400, 1400, 0, .98f, 32))
    }

    @Test fun coveredTargetsMoveJustAboveDockAccountingForLetterbox() {
        assertEquals(232, keyboardPanPx(1400, 1400, 550, .75f, 32))
        assertEquals(32 + 50, keyboardPanPx(1400, 800, 550, .75f, 32))
        assertEquals(0, keyboardPanPx(1400, 800, 500, .75f, 32))
        assertEquals(0, keyboardPanPx(0, 0, 800, .75f, 32))
    }
}

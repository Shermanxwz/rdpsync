// SPDX-License-Identifier: MIT
package com.rdp.sync.scrcpy.player

import android.view.KeyEvent
import org.junit.Assert.*
import org.junit.Test

class ScrcpyUhidHelperTest {
    @Test fun hardwareOnlyRegistersOnARealKeyAndReleasesOnFocusLoss() {
        val packets = mutableListOf<ByteArray>()
        val keyboard = ScrcpyUhidHelper.Keyboard { packets.add(it) }
        keyboard.release()
        assertFalse(keyboard.send(KeyEvent.ACTION_DOWN, KeyEvent.KEYCODE_BACK, 0))
        assertFalse(keyboard.send(KeyEvent.ACTION_UP, KeyEvent.KEYCODE_DPAD_LEFT, 0))
        assertTrue(packets.isEmpty())
        repeat(2) { assertTrue(keyboard.send(KeyEvent.ACTION_DOWN, KeyEvent.KEYCODE_DPAD_LEFT, KeyEvent.META_CTRL_ON)) }
        assertEquals(2, packets.size)
        assertEquals(12, packets[0][0].toInt())
        assertArrayEquals(byteArrayOf(13, 0, 1, 0, 8, 1, 0, 0x50, 0, 0, 0, 0, 0), packets[1])
        assertTrue(keyboard.send(KeyEvent.ACTION_DOWN, KeyEvent.KEYCODE_A, 0))
        assertTrue(keyboard.send(KeyEvent.ACTION_UP, KeyEvent.KEYCODE_A, 0))
        assertEquals(0x50, packets.last()[7].toInt())
        keyboard.release()
        keyboard.release()
        assertEquals(5, packets.size)
        assertArrayEquals(byteArrayOf(13, 0, 1, 0, 8, 0, 0, 0, 0, 0, 0, 0, 0), packets.last())
    }
}

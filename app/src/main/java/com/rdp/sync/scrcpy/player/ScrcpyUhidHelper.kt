// SPDX-License-Identifier: MIT
package com.rdp.sync.scrcpy.player

import android.view.KeyEvent
import com.rdp.sync.scrcpy.protocol.ScrcpyControlWriter

/**
 * Standard USB HID keyboard descriptor and reports for
 * `scrcpy-server v5.1` UHID (`TYPE_UHID_CREATE` / `TYPE_UHID_INPUT` / `TYPE_UHID_DESTROY`).
 */
object ScrcpyUhidHelper {
    const val KEYBOARD_ID = 1
    const val VENDOR_ID = 0x18D1
    const val PRODUCT_ID_KEYBOARD = 0x4EE7

    // Standard 8-byte USB HID Boot Keyboard report descriptor
    val KEYBOARD_REPORT_DESC: ByteArray = byteArrayOf(
        0x05, 0x01, 0x09, 0x06, 0xA1.toByte(), 0x01, 0x05, 0x07,
        0x19, 0xE0.toByte(), 0x29, 0xE7.toByte(), 0x15, 0x00, 0x25, 0x01,
        0x75, 0x01, 0x95.toByte(), 0x08, 0x81.toByte(), 0x02, 0x95.toByte(), 0x01,
        0x75, 0x08, 0x81.toByte(), 0x01, 0x95.toByte(), 0x06, 0x75, 0x08,
        0x15, 0x00, 0x25, 0x65, 0x05, 0x07, 0x19, 0x00,
        0x29, 0x65, 0x81.toByte(), 0x00, 0xC0.toByte(),
    )

    /** One instance per explicit hardware-mode session. A screen tap never attaches a keyboard. */
    internal class Keyboard(private val enqueue: (ByteArray) -> Unit) {
        private val held = linkedSetOf<Int>()
        var registered = false
            private set

        fun send(action: Int, code: Int, meta: Int): Boolean {
            val usage = androidKeyCodeToHidUsage(code) ?: return false
            when (action) {
                KeyEvent.ACTION_DOWN -> {
                    if (usage in held) return true // Android generates hardware key repeats.
                    if (held.size == 6) return false
                    if (!registered) {
                        enqueue(ScrcpyControlWriter.encodeUhidCreate(KEYBOARD_ID, VENDOR_ID,
                            PRODUCT_ID_KEYBOARD, "RdpSync UHID Keyboard", KEYBOARD_REPORT_DESC))
                        registered = true
                    }
                    held.add(usage)
                }
                KeyEvent.ACTION_UP -> if (!held.remove(usage)) return false
                else -> return false
            }
            report(meta)
            return true
        }

        fun release() {
            if (held.isEmpty()) return
            held.clear()
            report(0)
        }

        private fun report(meta: Int) {
            val data = ByteArray(8)
            if (held.isNotEmpty()) data[0] = metaStateToHidModifiers(meta).toByte()
            held.forEachIndexed { i, key -> data[i + 2] = key.toByte() }
            enqueue(ScrcpyControlWriter.encodeUhidInput(KEYBOARD_ID, data))
        }
    }

    private fun metaStateToHidModifiers(meta: Int): Int {
        var bits = 0
        if ((meta and KeyEvent.META_CTRL_LEFT_ON) != 0) bits = bits or 0x01
        if ((meta and KeyEvent.META_SHIFT_LEFT_ON) != 0) bits = bits or 0x02
        if ((meta and KeyEvent.META_ALT_LEFT_ON) != 0) bits = bits or 0x04
        if ((meta and KeyEvent.META_META_LEFT_ON) != 0) bits = bits or 0x08
        if ((meta and KeyEvent.META_CTRL_RIGHT_ON) != 0) bits = bits or 0x10
        if ((meta and KeyEvent.META_SHIFT_RIGHT_ON) != 0) bits = bits or 0x20
        if ((meta and KeyEvent.META_ALT_RIGHT_ON) != 0) bits = bits or 0x40
        if ((meta and KeyEvent.META_META_RIGHT_ON) != 0) bits = bits or 0x80
        // Some keyboards only supply aggregate modifier flags.
        if (bits and 0x11 == 0 && meta and KeyEvent.META_CTRL_ON != 0) bits = bits or 0x01
        if (bits and 0x22 == 0 && meta and KeyEvent.META_SHIFT_ON != 0) bits = bits or 0x02
        if (bits and 0x44 == 0 && meta and KeyEvent.META_ALT_ON != 0) bits = bits or 0x04
        if (bits and 0x88 == 0 && meta and KeyEvent.META_META_ON != 0) bits = bits or 0x08
        return bits
    }

    private fun androidKeyCodeToHidUsage(code: Int): Int? = when (code) {
        in KeyEvent.KEYCODE_A..KeyEvent.KEYCODE_Z -> 0x04 + (code - KeyEvent.KEYCODE_A)
        in KeyEvent.KEYCODE_1..KeyEvent.KEYCODE_9 -> 0x1E + (code - KeyEvent.KEYCODE_1)
        KeyEvent.KEYCODE_0 -> 0x27
        KeyEvent.KEYCODE_ENTER -> 0x28
        KeyEvent.KEYCODE_ESCAPE -> 0x29
        KeyEvent.KEYCODE_DEL -> 0x2A
        KeyEvent.KEYCODE_TAB -> 0x2B
        KeyEvent.KEYCODE_SPACE -> 0x2C
        KeyEvent.KEYCODE_MINUS -> 0x2D
        KeyEvent.KEYCODE_EQUALS -> 0x2E
        KeyEvent.KEYCODE_LEFT_BRACKET -> 0x2F
        KeyEvent.KEYCODE_RIGHT_BRACKET -> 0x30
        KeyEvent.KEYCODE_BACKSLASH -> 0x31
        KeyEvent.KEYCODE_SEMICOLON -> 0x33
        KeyEvent.KEYCODE_APOSTROPHE -> 0x34
        KeyEvent.KEYCODE_GRAVE -> 0x35
        KeyEvent.KEYCODE_COMMA -> 0x36
        KeyEvent.KEYCODE_PERIOD -> 0x37
        KeyEvent.KEYCODE_SLASH -> 0x38
        KeyEvent.KEYCODE_MOVE_HOME -> 0x4A
        KeyEvent.KEYCODE_PAGE_UP -> 0x4B
        KeyEvent.KEYCODE_FORWARD_DEL -> 0x4C
        KeyEvent.KEYCODE_MOVE_END -> 0x4D
        KeyEvent.KEYCODE_PAGE_DOWN -> 0x4E
        KeyEvent.KEYCODE_DPAD_RIGHT -> 0x4F
        KeyEvent.KEYCODE_DPAD_LEFT -> 0x50
        KeyEvent.KEYCODE_DPAD_DOWN -> 0x51
        KeyEvent.KEYCODE_DPAD_UP -> 0x52
        else -> null
    }
}

// SPDX-License-Identifier: MIT
package com.rdp.sync.scrcpy.player

import android.view.KeyEvent
import com.rdp.sync.scrcpy.protocol.ScrcpyControlWriter

/**
 * Standard USB HID Keyboard & Relative Mouse descriptors and report builders for
 * `scrcpy-server v5.1` UHID (`TYPE_UHID_CREATE` / `TYPE_UHID_INPUT` / `TYPE_UHID_DESTROY`).
 */
object ScrcpyUhidHelper {
    const val KEYBOARD_ID = 1
    const val MOUSE_ID = 2
    const val VENDOR_ID = 0x18D1
    const val PRODUCT_ID_KEYBOARD = 0x4EE7
    const val PRODUCT_ID_MOUSE = 0x4EE8

    // Standard 8-byte USB HID Boot Keyboard report descriptor
    val KEYBOARD_REPORT_DESC: ByteArray = byteArrayOf(
        0x05, 0x01, 0x09, 0x06, 0xA1.toByte(), 0x01, 0x05, 0x07,
        0x19, 0xE0.toByte(), 0x29, 0xE7.toByte(), 0x15, 0x00, 0x25, 0x01,
        0x75, 0x01, 0x95.toByte(), 0x08, 0x81.toByte(), 0x02, 0x95.toByte(), 0x01,
        0x75, 0x08, 0x81.toByte(), 0x01, 0x95.toByte(), 0x06, 0x75, 0x08,
        0x15, 0x00, 0x25, 0x65, 0x05, 0x07, 0x19, 0x00,
        0x29, 0x65, 0x81.toByte(), 0x00, 0xC0.toByte(),
    )

    // Standard 4-byte USB HID Relative Mouse report descriptor (buttons, dx, dy, wheel)
    val MOUSE_REPORT_DESC: ByteArray = byteArrayOf(
        0x05, 0x01, 0x09, 0x02, 0xA1.toByte(), 0x01, 0x09, 0x01,
        0xA1.toByte(), 0x00, 0x05, 0x09, 0x19, 0x01, 0x29, 0x03,
        0x15, 0x00, 0x25, 0x01, 0x95.toByte(), 0x03, 0x75, 0x01,
        0x81.toByte(), 0x02, 0x95.toByte(), 0x01, 0x75, 0x05, 0x81.toByte(), 0x01,
        0x05, 0x01, 0x09, 0x30, 0x09, 0x31, 0x09, 0x38,
        0x15, 0x81.toByte(), 0x25, 0x7F, 0x75, 0x08, 0x95.toByte(), 0x03,
        0x81.toByte(), 0x06, 0xC0.toByte(), 0xC0.toByte(),
    )

    fun registerDevices(writer: ScrcpyControlWriter) {
        writer.uhidCreate(KEYBOARD_ID, VENDOR_ID, PRODUCT_ID_KEYBOARD, "RdpSync UHID Keyboard", KEYBOARD_REPORT_DESC)
        writer.uhidCreate(MOUSE_ID, VENDOR_ID, PRODUCT_ID_MOUSE, "RdpSync UHID Mouse", MOUSE_REPORT_DESC)
    }

    fun registerKeyboard(writer: ScrcpyControlWriter) {
        writer.uhidCreate(KEYBOARD_ID, VENDOR_ID, PRODUCT_ID_KEYBOARD, "RdpSync UHID Keyboard", KEYBOARD_REPORT_DESC)
    }

    fun unregisterKeyboard(writer: ScrcpyControlWriter) {
        runCatching { writer.uhidDestroy(KEYBOARD_ID) }
    }

    fun unregisterDevices(writer: ScrcpyControlWriter) {
        runCatching { writer.uhidDestroy(KEYBOARD_ID) }
        runCatching { writer.uhidDestroy(MOUSE_ID) }
    }

    fun sendMouseReport(writer: ScrcpyControlWriter, buttons: Int, dx: Int, dy: Int, wheel: Int = 0) {
        val report = byteArrayOf(
            (buttons and 0x07).toByte(),
            dx.coerceIn(-127, 127).toByte(),
            dy.coerceIn(-127, 127).toByte(),
            wheel.coerceIn(-127, 127).toByte(),
        )
        writer.uhidInput(MOUSE_ID, report)
    }

    fun sendKeyPress(writer: ScrcpyControlWriter, androidKeyCode: Int, metaState: Int, down: Boolean) {
        keyReport(androidKeyCode, metaState, down)?.let { writer.uhidInput(KEYBOARD_ID, it) }
    }

    fun keyReport(androidKeyCode: Int, metaState: Int, down: Boolean): ByteArray? {
        val hidUsage = androidKeyCodeToHidUsage(androidKeyCode) ?: return null
        val mods = metaStateToHidModifiers(metaState)
        val report = ByteArray(8)
        report[0] = mods.toByte()
        if (down) report[2] = hidUsage.toByte()
        return report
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
        KeyEvent.KEYCODE_DPAD_RIGHT -> 0x4F
        KeyEvent.KEYCODE_DPAD_LEFT -> 0x50
        KeyEvent.KEYCODE_DPAD_DOWN -> 0x51
        KeyEvent.KEYCODE_DPAD_UP -> 0x52
        else -> null
    }
}

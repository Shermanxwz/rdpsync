// SPDX-License-Identifier: MIT
package com.rdp.sync.scrcpy.protocol

import java.io.OutputStream
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.util.concurrent.atomic.AtomicLong
import kotlin.math.roundToInt

/**
 * Big-endian control message serializer for `scrcpy-server v5.1` (all 22 control message types).
 */
class ScrcpyControlWriter(private val output: OutputStream) {
    private val writeLock = Any()
    private val clipboardSeq = AtomicLong(1L)

    fun injectKeycode(action: Int, keycode: Int, repeat: Int = 0, metastate: Int = 0) {
        val buf = ByteBuffer.allocate(14).order(ByteOrder.BIG_ENDIAN)
            .put(TYPE_INJECT_KEYCODE)
            .put(action.toByte())
            .putInt(keycode)
            .putInt(repeat)
            .putInt(metastate)
        send(buf.array())
    }

    fun injectText(text: String) {
        val bytes = text.toByteArray(Charsets.UTF_8)
        require(bytes.size <= MAX_INJECT_TEXT_BYTES) { "Text too long for INJECT_TEXT: ${bytes.size}" }
        val buf = ByteBuffer.allocate(5 + bytes.size).order(ByteOrder.BIG_ENDIAN)
            .put(TYPE_INJECT_TEXT)
            .putInt(bytes.size)
            .put(bytes)
        send(buf.array())
    }

    /**
     * Routes pure printable ASCII to `INJECT_TEXT` and any Unicode/Chinese/Emoji string
     * to `SET_CLIPBOARD(paste = true)` so IME/non-ASCII input always succeeds on Android.
     */
    fun injectTextOrUnicode(text: String, sequence: Long = clipboardSeq.getAndIncrement()): Boolean {
        if (isPurePrintableAscii(text)) {
            injectText(text)
            return false
        }
        setClipboard(sequence = sequence, text = text, paste = true)
        return true
    }

    fun injectTouchEvent(
        action: Int,
        pointerId: Long,
        x: Int,
        y: Int,
        screenWidth: Int,
        screenHeight: Int,
        pressure: Float = 1.0f,
        actionButton: Int = 0,
        buttons: Int = 0,
    ) {
        val u16Pressure = (pressure.coerceIn(0f, 1f) * 65535f).roundToInt() and 0xFFFF
        val buf = ByteBuffer.allocate(32).order(ByteOrder.BIG_ENDIAN)
            .put(TYPE_INJECT_TOUCH_EVENT)
            .put(action.toByte())
            .putLong(pointerId)
            .putInt(x)
            .putInt(y)
            .putShort(screenWidth.toShort())
            .putShort(screenHeight.toShort())
            .putShort(u16Pressure.toShort())
            .putInt(actionButton)
            .putInt(buttons)
        send(buf.array())
    }

    /**
     * Encodes scroll deltas in natural `[-16f, 16f]` units scaled by `/ 16f` into signed 16-bit fixed point
     * to match upstream `scrcpy-server` `ControlMessageReader.java` multiplying by 16.
     */
    fun injectScrollEvent(
        x: Int,
        y: Int,
        screenWidth: Int,
        screenHeight: Int,
        hScroll: Float,
        vScroll: Float,
        buttons: Int = 0,
    ) {
        val hFixed = floatToSignedFixed16((hScroll / SCROLL_UNITS_SCALE).coerceIn(-1f, 1f))
        val vFixed = floatToSignedFixed16((vScroll / SCROLL_UNITS_SCALE).coerceIn(-1f, 1f))
        val buf = ByteBuffer.allocate(21).order(ByteOrder.BIG_ENDIAN)
            .put(TYPE_INJECT_SCROLL_EVENT)
            .putInt(x)
            .putInt(y)
            .putShort(screenWidth.toShort())
            .putShort(screenHeight.toShort())
            .putShort(hFixed)
            .putShort(vFixed)
            .putInt(buttons)
        send(buf.array())
    }

    fun backOrScreenOn(action: Int) {
        send(byteArrayOf(TYPE_BACK_OR_SCREEN_ON, action.toByte()))
    }

    fun expandNotificationPanel() = send(byteArrayOf(TYPE_EXPAND_NOTIFICATION_PANEL))
    fun expandSettingsPanel() = send(byteArrayOf(TYPE_EXPAND_SETTINGS_PANEL))
    fun collapsePanels() = send(byteArrayOf(TYPE_COLLAPSE_PANELS))

    fun getClipboard(copyKey: Int = COPY_KEY_NONE) {
        send(byteArrayOf(TYPE_GET_CLIPBOARD, copyKey.toByte()))
    }

    fun setClipboard(sequence: Long, text: String, paste: Boolean = false) {
        val bytes = text.toByteArray(Charsets.UTF_8)
        require(bytes.size <= MAX_CLIPBOARD_BYTES) { "Clipboard payload too large: ${bytes.size}" }
        val buf = ByteBuffer.allocate(14 + bytes.size).order(ByteOrder.BIG_ENDIAN)
            .put(TYPE_SET_CLIPBOARD)
            .putLong(sequence)
            .put(if (paste) 1.toByte() else 0.toByte())
            .putInt(bytes.size)
            .put(bytes)
        send(buf.array())
    }

    fun setDisplayPower(on: Boolean) {
        send(byteArrayOf(TYPE_SET_DISPLAY_POWER, if (on) 1.toByte() else 0.toByte()))
    }

    fun rotateDevice() = send(byteArrayOf(TYPE_ROTATE_DEVICE))

    fun uhidCreate(
        id: Int,
        vendorId: Int,
        productId: Int,
        name: String,
        reportDesc: ByteArray,
    ) {
        val nameBytes = name.toByteArray(Charsets.UTF_8)
        require(nameBytes.size <= 127) { "UHID name exceeds 127 bytes" }
        require(reportDesc.size <= 4096) { "UHID report descriptor too large" }
        val buf = ByteBuffer.allocate(1 + 2 + 2 + 2 + 1 + nameBytes.size + 2 + reportDesc.size)
            .order(ByteOrder.BIG_ENDIAN)
            .put(TYPE_UHID_CREATE)
            .putShort(id.toShort())
            .putShort(vendorId.toShort())
            .putShort(productId.toShort())
            .put(nameBytes.size.toByte())
            .put(nameBytes)
            .putShort(reportDesc.size.toShort())
            .put(reportDesc)
        send(buf.array())
    }

    fun uhidInput(id: Int, data: ByteArray) {
        require(data.size <= 4096) { "UHID input payload too large" }
        val buf = ByteBuffer.allocate(1 + 2 + 2 + data.size)
            .order(ByteOrder.BIG_ENDIAN)
            .put(TYPE_UHID_INPUT)
            .putShort(id.toShort())
            .putShort(data.size.toShort())
            .put(data)
        send(buf.array())
    }

    fun uhidDestroy(id: Int) {
        val buf = ByteBuffer.allocate(3).order(ByteOrder.BIG_ENDIAN)
            .put(TYPE_UHID_DESTROY)
            .putShort(id.toShort())
        send(buf.array())
    }

    fun startApp(name: String) {
        val bytes = name.toByteArray(Charsets.UTF_8)
        require(bytes.size <= 255) { "App name too long: ${bytes.size}" }
        val buf = ByteBuffer.allocate(2 + bytes.size).order(ByteOrder.BIG_ENDIAN)
            .put(TYPE_START_APP)
            .put(bytes.size.toByte())
            .put(bytes)
        send(buf.array())
    }

    fun resetVideo() = send(byteArrayOf(TYPE_RESET_VIDEO))

    fun cameraSetTorch(enabled: Boolean) {
        send(byteArrayOf(TYPE_CAMERA_SET_TORCH, if (enabled) 1.toByte() else 0.toByte()))
    }

    fun cameraZoomIn() = send(byteArrayOf(TYPE_CAMERA_ZOOM_IN))
    fun cameraZoomOut() = send(byteArrayOf(TYPE_CAMERA_ZOOM_OUT))

    /**
     * `scrcpy-server v5.1` TYPE_RESIZE_DISPLAY wire format: 5 bytes (`1B type + 2B uint16 width + 2B uint16 height`).
     */
    fun resizeDisplay(width: Int, height: Int) {
        require(width in 1..65535 && height in 1..65535) { "Display resize requires 1..65535 dimensions" }
        val buf = ByteBuffer.allocate(5).order(ByteOrder.BIG_ENDIAN)
            .put(TYPE_RESIZE_DISPLAY)
            .putShort(width.toShort())
            .putShort(height.toShort())
        send(buf.array())
    }

    fun scanFile(path: String) {
        val bytes = path.toByteArray(Charsets.UTF_8)
        require(bytes.size <= 4096) { "Scan file path too long" }
        val buf = ByteBuffer.allocate(5 + bytes.size).order(ByteOrder.BIG_ENDIAN)
            .put(TYPE_SCAN_FILE)
            .putInt(bytes.size)
            .put(bytes)
        send(buf.array())
    }

    private fun send(bytes: ByteArray) = synchronized(writeLock) {
        output.write(bytes)
        output.flush()
    }

    companion object {
        const val TYPE_INJECT_KEYCODE: Byte = 0
        const val TYPE_INJECT_TEXT: Byte = 1
        const val TYPE_INJECT_TOUCH_EVENT: Byte = 2
        const val TYPE_INJECT_SCROLL_EVENT: Byte = 3
        const val TYPE_BACK_OR_SCREEN_ON: Byte = 4
        const val TYPE_EXPAND_NOTIFICATION_PANEL: Byte = 5
        const val TYPE_EXPAND_SETTINGS_PANEL: Byte = 6
        const val TYPE_COLLAPSE_PANELS: Byte = 7
        const val TYPE_GET_CLIPBOARD: Byte = 8
        const val TYPE_SET_CLIPBOARD: Byte = 9
        const val TYPE_SET_DISPLAY_POWER: Byte = 10
        const val TYPE_ROTATE_DEVICE: Byte = 11
        const val TYPE_UHID_CREATE: Byte = 12
        const val TYPE_UHID_INPUT: Byte = 13
        const val TYPE_UHID_DESTROY: Byte = 14
        const val TYPE_START_APP: Byte = 16
        const val TYPE_RESET_VIDEO: Byte = 17
        const val TYPE_CAMERA_SET_TORCH: Byte = 18
        const val TYPE_CAMERA_ZOOM_IN: Byte = 19
        const val TYPE_CAMERA_ZOOM_OUT: Byte = 20
        const val TYPE_RESIZE_DISPLAY: Byte = 21
        const val TYPE_SCAN_FILE: Byte = 22

        const val COPY_KEY_NONE = 0
        const val COPY_KEY_COPY = 1
        const val COPY_KEY_CUT = 2

        const val MAX_INJECT_TEXT_BYTES = 300
        const val MAX_CLIPBOARD_BYTES = 256 * 1024 - 14
        const val SCROLL_UNITS_SCALE = 16f

        internal fun isPurePrintableAscii(text: String): Boolean =
            text.isNotEmpty() && text.all { it.code in 0x20..0x7E }

        internal fun floatToSignedFixed16(value: Float): Short {
            val clamped = value.coerceIn(-1f, 1f)
            val scaled = (clamped * 32768f).roundToInt().coerceIn(Short.MIN_VALUE.toInt(), Short.MAX_VALUE.toInt())
            return scaled.toShort()
        }
    }
}

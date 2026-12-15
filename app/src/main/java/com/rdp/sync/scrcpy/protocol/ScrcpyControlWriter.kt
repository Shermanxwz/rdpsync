// SPDX-License-Identifier: MIT
package com.rdp.sync.scrcpy.protocol

import java.io.OutputStream
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.util.concurrent.atomic.AtomicLong
import kotlin.math.roundToInt

/**
 * Big-endian control message serializer for `scrcpy-server v5.1` (all 22 control message types).
 * Exposes pure static `encode*` builders and `writeRawBatch` for [ScrcpyControlDispatcher].
 */
class ScrcpyControlWriter(private val output: OutputStream) {
    private val writeLock = Any()
    private val clipboardSeq = AtomicLong(1L)

    fun writeRawBatch(bytes: ByteArray) {
        if (bytes.isEmpty()) return
        send(bytes)
    }

    fun injectKeycode(action: Int, keycode: Int, repeat: Int = 0, metastate: Int = 0) {
        send(encodeKeycode(action, keycode, repeat, metastate))
    }

    fun injectText(text: String) {
        send(encodeText(text))
    }

    /**
     * Routes short printable ASCII to `INJECT_TEXT` and any Unicode/Chinese/Emoji string
     * to `SET_CLIPBOARD(paste = true)` so IME/non-ASCII input always succeeds on Android.
     */
    fun injectTextOrUnicode(text: String, sequence: Long = clipboardSeq.getAndIncrement()): Boolean {
        if (canInjectText(text)) {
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
        send(
            encodeTouchEvent(
                action = action,
                pointerId = pointerId,
                x = x,
                y = y,
                screenW = screenWidth,
                screenH = screenHeight,
                pressure = pressure,
                actionButton = actionButton,
                buttons = buttons,
            )
        )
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
        send(encodeScrollEvent(x, y, screenWidth, screenHeight, hScroll, vScroll, buttons))
    }

    fun backOrScreenOn(action: Int) {
        send(encodeBackOrScreenOn(action))
    }

    fun expandNotificationPanel() = send(encodeSimple(TYPE_EXPAND_NOTIFICATION_PANEL))
    fun expandSettingsPanel() = send(encodeSimple(TYPE_EXPAND_SETTINGS_PANEL))
    fun collapsePanels() = send(encodeSimple(TYPE_COLLAPSE_PANELS))

    fun getClipboard(copyKey: Int = COPY_KEY_NONE) {
        send(encodeGetClipboard(copyKey))
    }

    fun setClipboard(sequence: Long, text: String, paste: Boolean = false) {
        send(encodeSetClipboard(sequence, text, paste))
    }

    fun setDisplayPower(on: Boolean) {
        send(encodeSetDisplayPower(on))
    }

    fun rotateDevice() = send(encodeSimple(TYPE_ROTATE_DEVICE))

    fun uhidCreate(
        id: Int,
        vendorId: Int,
        productId: Int,
        name: String,
        reportDesc: ByteArray,
    ) {
        send(encodeUhidCreate(id, vendorId, productId, name, reportDesc))
    }

    fun uhidInput(id: Int, data: ByteArray) {
        send(encodeUhidInput(id, data))
    }

    fun uhidDestroy(id: Int) {
        send(encodeUhidDestroy(id))
    }

    fun startApp(name: String) {
        send(encodeStartApp(name))
    }

    fun resetVideo() = send(encodeSimple(TYPE_RESET_VIDEO))

    fun cameraSetTorch(enabled: Boolean) {
        send(encodeCameraSetTorch(enabled))
    }

    fun cameraZoomIn() = send(encodeSimple(TYPE_CAMERA_ZOOM_IN))
    fun cameraZoomOut() = send(encodeSimple(TYPE_CAMERA_ZOOM_OUT))

    /**
     * `scrcpy-server v5.1` TYPE_RESIZE_DISPLAY wire format: 5 bytes (`1B type + 2B uint16 width + 2B uint16 height`).
     */
    fun resizeDisplay(width: Int, height: Int) {
        send(encodeResizeDisplay(width, height))
    }

    fun scanFile(path: String) {
        send(encodeScanFile(path))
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
        const val TYPE_VIDEO_TUNE: Byte = 0x70

        const val COPY_KEY_NONE = 0
        const val COPY_KEY_COPY = 1
        const val COPY_KEY_CUT = 2

        const val MAX_INJECT_TEXT_BYTES = 300
        const val MAX_CLIPBOARD_BYTES = 256 * 1024 - 14
        const val SCROLL_UNITS_SCALE = 16f

        fun encodeSimple(type: Byte): ByteArray = byteArrayOf(type)

        fun encodeKeycode(action: Int, keycode: Int, repeat: Int = 0, metastate: Int = 0): ByteArray =
            ByteBuffer.allocate(14).order(ByteOrder.BIG_ENDIAN)
                .put(TYPE_INJECT_KEYCODE)
                .put(action.toByte())
                .putInt(keycode)
                .putInt(repeat)
                .putInt(metastate)
                .array()

        fun encodeText(text: String): ByteArray {
            val bytes = text.toByteArray(Charsets.UTF_8)
            require(bytes.size <= MAX_INJECT_TEXT_BYTES) { "Text too long for INJECT_TEXT: ${bytes.size}" }
            return ByteBuffer.allocate(5 + bytes.size).order(ByteOrder.BIG_ENDIAN)
                .put(TYPE_INJECT_TEXT)
                .putInt(bytes.size)
                .put(bytes)
                .array()
        }

        fun encodeTouchEvent(
            action: Int,
            pointerId: Long,
            x: Int,
            y: Int,
            screenW: Int,
            screenH: Int,
            pressure: Float = 1.0f,
            actionButton: Int = 0,
            buttons: Int = 0,
        ): ByteArray {
            val u16Pressure = (pressure.coerceIn(0f, 1f) * 65535f).roundToInt() and 0xFFFF
            return ByteBuffer.allocate(32).order(ByteOrder.BIG_ENDIAN)
                .put(TYPE_INJECT_TOUCH_EVENT)
                .put(action.toByte())
                .putLong(pointerId)
                .putInt(x)
                .putInt(y)
                .putShort(screenW.toShort())
                .putShort(screenH.toShort())
                .putShort(u16Pressure.toShort())
                .putInt(actionButton)
                .putInt(buttons)
                .array()
        }

        fun encodeScrollEvent(
            x: Int,
            y: Int,
            screenW: Int,
            screenH: Int,
            hScroll: Float,
            vScroll: Float,
            buttons: Int = 0,
        ): ByteArray {
            val hFixed = floatToSignedFixed16((hScroll / SCROLL_UNITS_SCALE).coerceIn(-1f, 1f))
            val vFixed = floatToSignedFixed16((vScroll / SCROLL_UNITS_SCALE).coerceIn(-1f, 1f))
            return ByteBuffer.allocate(21).order(ByteOrder.BIG_ENDIAN)
                .put(TYPE_INJECT_SCROLL_EVENT)
                .putInt(x)
                .putInt(y)
                .putShort(screenW.toShort())
                .putShort(screenH.toShort())
                .putShort(hFixed)
                .putShort(vFixed)
                .putInt(buttons)
                .array()
        }

        fun encodeBackOrScreenOn(action: Int): ByteArray =
            byteArrayOf(TYPE_BACK_OR_SCREEN_ON, action.toByte())

        fun encodeGetClipboard(copyKey: Int = COPY_KEY_NONE): ByteArray =
            byteArrayOf(TYPE_GET_CLIPBOARD, copyKey.toByte())

        fun encodeSetClipboard(sequence: Long, text: String, paste: Boolean = false): ByteArray {
            val bytes = text.toByteArray(Charsets.UTF_8)
            require(bytes.size <= MAX_CLIPBOARD_BYTES) { "Clipboard payload too large: ${bytes.size}" }
            return ByteBuffer.allocate(14 + bytes.size).order(ByteOrder.BIG_ENDIAN)
                .put(TYPE_SET_CLIPBOARD)
                .putLong(sequence)
                .put(if (paste) 1.toByte() else 0.toByte())
                .putInt(bytes.size)
                .put(bytes)
                .array()
        }

        fun encodeSetDisplayPower(on: Boolean): ByteArray =
            byteArrayOf(TYPE_SET_DISPLAY_POWER, if (on) 1.toByte() else 0.toByte())

        fun encodeUhidCreate(
            id: Int,
            vendorId: Int,
            productId: Int,
            name: String,
            reportDesc: ByteArray,
        ): ByteArray {
            val nameBytes = name.toByteArray(Charsets.UTF_8)
            require(nameBytes.size <= 127) { "UHID name exceeds 127 bytes" }
            require(reportDesc.size <= 4096) { "UHID report descriptor too large" }
            return ByteBuffer.allocate(1 + 2 + 2 + 2 + 1 + nameBytes.size + 2 + reportDesc.size)
                .order(ByteOrder.BIG_ENDIAN)
                .put(TYPE_UHID_CREATE)
                .putShort(id.toShort())
                .putShort(vendorId.toShort())
                .putShort(productId.toShort())
                .put(nameBytes.size.toByte())
                .put(nameBytes)
                .putShort(reportDesc.size.toShort())
                .put(reportDesc)
                .array()
        }

        fun encodeUhidInput(id: Int, data: ByteArray): ByteArray {
            require(data.size <= 4096) { "UHID input payload too large" }
            return ByteBuffer.allocate(1 + 2 + 2 + data.size)
                .order(ByteOrder.BIG_ENDIAN)
                .put(TYPE_UHID_INPUT)
                .putShort(id.toShort())
                .putShort(data.size.toShort())
                .put(data)
                .array()
        }

        fun encodeUhidDestroy(id: Int): ByteArray =
            ByteBuffer.allocate(3).order(ByteOrder.BIG_ENDIAN)
                .put(TYPE_UHID_DESTROY)
                .putShort(id.toShort())
                .array()

        fun encodeStartApp(name: String): ByteArray {
            val bytes = name.toByteArray(Charsets.UTF_8)
            require(bytes.size <= 255) { "App name too long: ${bytes.size}" }
            return ByteBuffer.allocate(2 + bytes.size).order(ByteOrder.BIG_ENDIAN)
                .put(TYPE_START_APP)
                .put(bytes.size.toByte())
                .put(bytes)
                .array()
        }

        fun encodeCameraSetTorch(enabled: Boolean): ByteArray =
            byteArrayOf(TYPE_CAMERA_SET_TORCH, if (enabled) 1.toByte() else 0.toByte())

        fun encodeKeyboardPolicy(local: Boolean): ByteArray =
            byteArrayOf((if (local) 0x71 else 0x72).toByte())

        /** RdpSync 5.1-r1. Zero size and fps leave the running encoder in place. */
        fun encodeVideoTune(bitRate: Int, maxSize: Int = 0, maxFps: Int = 0): ByteArray {
            require(bitRate in 100_000..50_000_000)
            require(maxSize == 0 && maxFps == 0 || maxSize in 256..4096 && maxFps in 5..120)
            return ByteBuffer.allocate(8).order(ByteOrder.BIG_ENDIAN)
                .put(TYPE_VIDEO_TUNE).putInt(bitRate).putShort(maxSize.toShort()).put(maxFps.toByte()).array()
        }

        fun encodeResizeDisplay(width: Int, height: Int): ByteArray {
            require(width in 1..65535 && height in 1..65535) { "Display resize requires 1..65535 dimensions" }
            return ByteBuffer.allocate(5).order(ByteOrder.BIG_ENDIAN)
                .put(TYPE_RESIZE_DISPLAY)
                .putShort(width.toShort())
                .putShort(height.toShort())
                .array()
        }

        fun encodeScanFile(path: String): ByteArray {
            val bytes = path.toByteArray(Charsets.UTF_8)
            require(bytes.size <= 4096) { "Scan file path too long" }
            return ByteBuffer.allocate(5 + bytes.size).order(ByteOrder.BIG_ENDIAN)
                .put(TYPE_SCAN_FILE)
                .putInt(bytes.size)
                .put(bytes)
                .array()
        }

        internal fun canInjectText(text: String): Boolean =
            text.length <= MAX_INJECT_TEXT_BYTES && isPurePrintableAscii(text)

        internal fun fitsClipboard(text: String): Boolean =
            text.length <= MAX_CLIPBOARD_BYTES &&
                (text.length <= MAX_CLIPBOARD_BYTES / 3 || text.toByteArray(Charsets.UTF_8).size <= MAX_CLIPBOARD_BYTES)

        internal fun isPurePrintableAscii(text: String): Boolean =
            text.isNotEmpty() && text.all { it.code in 0x20..0x7E }

        internal fun floatToSignedFixed16(value: Float): Short {
            val clamped = value.coerceIn(-1f, 1f)
            val scaled = (clamped * 32768f).roundToInt().coerceIn(Short.MIN_VALUE.toInt(), Short.MAX_VALUE.toInt())
            return scaled.toShort()
        }
    }
}

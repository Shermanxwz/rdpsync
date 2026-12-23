// SPDX-License-Identifier: MIT
package com.rdp.sync.ui.vnc

import android.graphics.Bitmap
import com.rdp.sync.network.RdpInputDispatcher
import com.rdp.sync.ui.rdp.DesktopCursor
import com.rdp.sync.ui.rdp.DesktopFrameSource
import com.rdp.sync.vnc.VncCursor
import com.rdp.sync.vnc.VncClient
import com.rdp.sync.vnc.VncFrame
import com.rdp.sync.vnc.VncKeys
import kotlin.math.abs

/** The presentation bitmap is stable while the network worker decodes the next update. */
internal class VncFrames : DesktopFrameSource {
    private var bitmap: Bitmap? = null
    private var updated = false
    @Volatile private var shape: DesktopCursor? = null

    override fun cursor() = shape

    @Synchronized fun publishCursor(cursor: VncCursor?) {
        shape = if (cursor == null) DesktopCursor(null) else DesktopCursor(
            Bitmap.createBitmap(cursor.argbPixels, cursor.width, cursor.height, Bitmap.Config.ARGB_8888),
            cursor.hotX, cursor.hotY)
        updated = true
    }

    @Synchronized fun publish(frame: VncFrame) {
        val target = bitmap?.takeIf { it.width == frame.width && it.height == frame.height }
            ?: Bitmap.createBitmap(frame.width, frame.height, Bitmap.Config.ARGB_8888).also { bitmap = it }
        frame.consumeChanges { x, y, w, h ->
            target.setPixels(frame.pixels, y * frame.width + x, frame.width, x, y, w, h)
            updated = true
        }
    }

    @Synchronized override fun poll(): Bitmap? {
        if (!updated) return null
        updated = false
        return bitmap
    }
}

internal object VncScanCodes {
    private val keys = buildMap {
        fun row(start: Int, text: String) = text.forEachIndexed { i, c -> put(start + i, c.code) }
        row(2, "1234567890-=")
        row(0x10, "qwertyuiop[]")
        row(0x1e, "asdfghjkl;'`")
        row(0x2b, "\\zxcvbnm,./")
        put(0x39, 32)
        put(1, VncKeys.ESC); put(0x0e, VncKeys.BACKSPACE); put(0x0f, VncKeys.TAB)
        put(0x1c, VncKeys.RETURN); put(0xe01c, 0xff8d)
        put(0x1d, VncKeys.CTRL); put(0xe01d, 0xffe4)
        put(0x2a, VncKeys.SHIFT); put(0x36, 0xffe2)
        put(0x38, VncKeys.ALT); put(0xe038, 0xffea)
        put(0xe05b, VncKeys.SUPER); put(0xe05c, 0xffec)
        put(0xe05d, 0xff67); put(0x3a, 0xffe5); put(0x45, 0xff7f); put(0x46, 0xff14)
        put(0xe047, 0xff50); put(0xe04b, 0xff51); put(0xe048, 0xff52); put(0xe04d, 0xff53)
        put(0xe050, 0xff54); put(0xe049, 0xff55); put(0xe051, 0xff56); put(0xe04f, 0xff57)
        put(0xe052, 0xff63); put(0xe053, VncKeys.DELETE)
        repeat(10) { put(0x3b + it, 0xffbe + it) }
        put(0x57, 0xffc8); put(0x58, 0xffc9)
    }
    fun symbol(scan: Int, mac: Boolean): Int? = when {
        mac && scan == 0xe05b -> VncKeys.META
        mac && scan == 0xe05c -> 0xffe8
        else -> keys[scan]
    }
}

internal class VncInput(private val client: VncClient, mac: Boolean) {
    private var mask = 0
    private val remainder = IntArray(2)
    private fun bit(button: Int) = when (button) { 1 -> 1; 2 -> 4; 3 -> 2; else -> 0 }

    private fun wheel(axis: Int, x: Int, y: Int, delta: Int): Int {
        remainder[axis] += delta
        val steps = remainder[axis] / 120
        remainder[axis] %= 120
        val bit = if (axis == 0) (if (steps > 0) 8 else 16) else (if (steps > 0) 64 else 32)
        repeat(abs(steps)) { client.pointer(x, y, mask or bit); client.pointer(x, y, mask) }
        return 0
    }

    val dispatcher = RdpInputDispatcher(
        touchSender = { _, _, _, _ -> false },
        wheelSender = { x, y, delta -> wheel(0, x, y, delta) },
        hwheelSender = { x, y, delta -> wheel(1, x, y, delta) },
        pointerSender = { x, y, button ->
            if (button != 0) client.pointer(x, y, mask or bit(button))
            client.pointer(x, y, mask)
            0
        },
        mouseButtonSender = { x, y, button, down ->
            mask = if (down) mask or bit(button) else mask and bit(button).inv()
            client.pointer(x, y, mask)
            0
        },
        keySender = { scan, down ->
            VncScanCodes.symbol(scan, mac)?.let { client.key(it, down != 0) }
            0
        },
        textSender = { client.text(it); 0 },
        dragOnMove = true,
    )
}

// SPDX-License-Identifier: MIT
package com.rdp.sync.vnc

import java.io.DataInputStream
import java.io.DataOutputStream
import kotlin.math.abs

internal data class VncScreen(val id: Int, val x: Int, val y: Int, val width: Int, val height: Int, val flags: Int)
internal enum class VncResize { UNKNOWN, AVAILABLE, REFUSED }
internal val VncProfile.autoResizeDefault get() = targetOs == "generic" || targetOs == "linux"

/** The input worker supplies settled viewport sizes. The RFB reader supplies server confirmations.
 * Access is serialized by the client's write lock. Never derive a new target from a server resize. */
internal class VncDisplay(private val targetOs: String) {
    private data class Size(val width: Int, val height: Int)
    private var pending: Size? = null
    private var outstanding = false
    private var sent: Size? = null
    var screens: List<VncScreen> = emptyList()
        private set
    var resize = VncResize.UNKNOWN
        private set

    fun viewport(w: Int, h: Int, enabled: Boolean) {
        if (!enabled || targetOs == "ios" || w <= 0 || h <= 0) {
            pending = null
            sent = null
            return
        }
        fun snap(n: Int) = n.coerceIn(320, 4096) and -2
        pending = Size(snap(w), snap(h))
    }

    fun announce(reason: Int, status: Int, layout: List<VncScreen>) {
        if (reason == 1) {
            outstanding = false
            if (status != 0) {
                resize = VncResize.REFUSED
                pending = null
                return
            }
        }
        screens = layout
        if (resize != VncResize.REFUSED) resize = if (layout.isEmpty()) VncResize.UNKNOWN else VncResize.AVAILABLE
    }

    fun sendIfNeeded(out: DataOutputStream, width: Int, height: Int) {
        val size = pending ?: return
        if (resize != VncResize.AVAILABLE || outstanding) return
        pending = null
        if (size == sent || (abs(size.width - width) < 16 && abs(size.height - height) < 16)) return
        val screen = screens.first()
        sent = size
        outstanding = true
        with(out) {
            writeByte(251); writeByte(0); writeShort(size.width); writeShort(size.height)
            writeByte(1); writeByte(0); writeInt(screen.id)
            writeShort(0); writeShort(0); writeShort(size.width); writeShort(size.height); writeInt(screen.flags)
        }
    }

    companion object {
        fun readScreens(input: DataInputStream): List<VncScreen> = with(input) {
            val count = readUnsignedByte()
            readUnsignedByte(); readUnsignedShort()
            List(count) {
                VncScreen(readInt(), readUnsignedShort(), readUnsignedShort(), readUnsignedShort(), readUnsignedShort(), readInt())
            }
        }
    }
}

internal enum class VncTier(val preset: String, val jpeg: Int, val compression: Int) {
    HIGH("high", 8, 3), BALANCED("balanced", 6, 5), LOW("low", 3, 8)
}

/** One vote per measured frame window. Require two consecutive votes and four seconds
 * between automatic changes. The initial balanced tier also works without Fence support. */
internal class VncQuality(initial: String) {
    var preset = initial
        private set
    var tier = tierFor(initial)
        private set
    private var candidate: VncTier? = null
    private var changedAt: Long? = null

    private fun tierFor(value: String) = if (value == "auto") VncTier.BALANCED else VncTier.entries.single { it.preset == value }

    fun select(value: String, nowMs: Long): Boolean {
        if (value == preset) return false
        tier = tierFor(value)
        preset = value
        candidate = null
        changedAt = nowMs
        return true
    }

    fun observe(nowMs: Long, fps: Int, rtt: Long?): Boolean {
        if (preset != "auto") return false
        val vote = when {
            (rtt != null && rtt > 130) || fps <= 2 -> VncTier.LOW
            rtt != null && rtt <= 45 && fps >= 12 -> VncTier.HIGH
            else -> VncTier.BALANCED
        }
        if (vote == tier) { candidate = null; return false }
        val previous = candidate
        candidate = vote
        if (vote != previous || changedAt?.let { nowMs - it < 4000 } == true) return false
        tier = vote
        changedAt = nowMs
        candidate = null
        return true
    }
}

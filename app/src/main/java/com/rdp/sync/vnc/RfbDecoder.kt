// SPDX-License-Identifier: MIT
package com.rdp.sync.vnc

import java.io.BufferedInputStream
import java.io.Closeable
import java.io.DataInputStream
import java.io.InputStream
import java.util.zip.Inflater

internal class VncCursor(val width: Int, val height: Int, val hotX: Int, val hotY: Int, val argbPixels: IntArray)

internal fun interface RfbImageDecoder {
    fun decodeInto(data: ByteArray, png: Boolean, frame: VncFrame, x: Int, y: Int, width: Int, height: Int)
}

internal fun pixelCount(w: Int, h: Int): Int {
    require(w in 1..16384 && h in 1..16384 && w.toLong() * h <= 16_777_216)
    return w * h
}

internal class VncFrame(val width: Int, val height: Int) {
    val pixels = IntArray(pixelCount(width, height))
    // A new (or rotated) desktop needs a full publish. Subsequent updates need
    // only the bounding box of their decoded rectangles, including CopyRect.
    private var left = 0
    private var top = 0
    private var right = width
    private var bottom = height

    fun changed(x: Int, y: Int, w: Int, h: Int) {
        left = minOf(left, x)
        top = minOf(top, y)
        right = maxOf(right, x + w)
        bottom = maxOf(bottom, y + h)
    }

    fun consumeChanges(copy: (x: Int, y: Int, w: Int, h: Int) -> Unit) {
        if (right <= left || bottom <= top) return
        copy(left, top, right - left, bottom - top)
        left = width
        top = height
        right = 0
        bottom = 0
    }

    fun checkRect(x: Int, y: Int, w: Int, h: Int) {
        require(w > 0 && h > 0 && x >= 0 && y >= 0 && x <= width - w && y <= height - h)
    }
    fun fill(x: Int, y: Int, w: Int, h: Int, color: Int) {
        for (row in y until y + h) {
            val i = row * width + x
            pixels.fill(color, i, i + w)
        }
    }
}

/** Zlib, ZRLE and the four Tight streams each persist across independently framed SYNC_FLUSH segments. */
internal class RfbDecoder(private val image: RfbImageDecoder) : Closeable {
    private val streams = Array(6) { Inflater() }
    private val scan = ByteArray(16384 * 4)
    private val palette = IntArray(256)
    override fun close() = streams.forEach { it.end() }

    private fun compressed(src: DataInputStream, size: Int, stream: Int, read: (DataInputStream) -> Unit) {
        require(size in 1..67_108_864)
        val inflater = streams[stream]
        if (inflater.finished()) inflater.reset()
        val source = object : InputStream() {
            var left = size
            val chunk = ByteArray(minOf(16384, size))
            override fun read(): Int = error("Use buffered reads")
            override fun read(b: ByteArray, off: Int, len: Int): Int {
                while (true) {
                    val n = inflater.inflate(b, off, len)
                    if (n > 0) return n
                    if (inflater.finished()) return -1
                    require(inflater.needsInput() && !inflater.needsDictionary())
                    if (left == 0) return -1
                    val count = minOf(left, chunk.size)
                    src.readFully(chunk, 0, count)
                    inflater.setInput(chunk, 0, count)
                    left -= count
                }
            }
        }
        val data = DataInputStream(BufferedInputStream(source, 16384))
        read(data)
        require(data.read() == -1 && source.left == 0 && inflater.remaining == 0)
    }

    private fun rgb(r: Int, g: Int, b: Int) = -0x1000000 or (r shl 16) or (g shl 8) or b
    private fun DataInputStream.tightColor() = rgb(readUnsignedByte(), readUnsignedByte(), readUnsignedByte())
    private fun DataInputStream.bgr(padding: Boolean = false): Int {
        val b = readUnsignedByte()
        val g = readUnsignedByte()
        val r = readUnsignedByte()
        if (padding) readUnsignedByte()
        return rgb(r, g, b)
    }

    // Cursor coordinates are hotspot offsets, independent of the desktop bounds.
    fun cursor(src: DataInputStream, x: Int, y: Int, w: Int, h: Int): VncCursor? {
        require(w in 0..256 && h in 0..256)
        if (w == 0 || h == 0) return null
        require(x in 0 until w && y in 0 until h)
        val pixels = IntArray(w * h) { src.bgr(padding = true) }
        val stride = (w + 7) / 8
        repeat(h) { row ->
            src.readFully(scan, 0, stride)
            for (col in 0 until w) {
                if (scan[col / 8].toInt() and (0x80 ushr (col % 8)) == 0) pixels[row * w + col] = 0
            }
        }
        return VncCursor(w, h, x, y, pixels)
    }

    fun decode(src: DataInputStream, frame: VncFrame, x: Int, y: Int, w: Int, h: Int, encoding: Int) {
        frame.checkRect(x, y, w, h)
        when (encoding) {
            0 -> raw(src, frame, x, y, w, h)
            1 -> {
                val sx = src.readUnsignedShort()
                val sy = src.readUnsignedShort()
                frame.checkRect(sx, sy, w, h)
                for (row in if (sy < y) h - 1 downTo 0 else 0 until h) {
                    val pos = (sy + row) * frame.width + sx
                    frame.pixels.copyInto(frame.pixels, (y + row) * frame.width + x, pos, pos + w)
                }
            }
            5 -> hextile(src, frame, x, y, w, h)
            6 -> compressed(src, src.readInt(), 4) { raw(it, frame, x, y, w, h) }
            16 -> compressed(src, src.readInt(), 5) { zrle(it, frame, x, y, w, h) }
            7, -260 -> tight(src, frame, x, y, w, h)
            else -> throw VncProtocolError("不支持的 RFB 编码 $encoding")
        }
        frame.changed(x, y, w, h)
    }

    private fun raw(src: DataInputStream, frame: VncFrame, x: Int, y: Int, w: Int, h: Int, bpp: Int = 4) {
        for (row in y until y + h) {
            src.readFully(scan, 0, w * bpp)
            var dest = row * frame.width + x
            var p = 0
            repeat(w) {
                frame.pixels[dest++] = rgb(scan[p + 2].toInt() and 255, scan[p + 1].toInt() and 255, scan[p].toInt() and 255)
                p += bpp
            }
        }
    }

    private fun hextile(src: DataInputStream, frame: VncFrame, x: Int, y: Int, w: Int, h: Int) {
        var bg: Int? = null
        var fg: Int? = null
        for (ty in y until y + h step 16) for (tx in x until x + w step 16) {
            val tw = minOf(16, x + w - tx)
            val th = minOf(16, y + h - ty)
            val mask = src.readUnsignedByte()
            if (mask and 1 != 0) {
                raw(src, frame, tx, ty, tw, th)
                continue
            }
            require(mask < 32)
            if (mask and 2 != 0) bg = src.bgr(true)
            if (mask and 4 != 0) fg = src.bgr(true)
            frame.fill(tx, ty, tw, th, requireNotNull(bg))
            if (mask and 8 != 0) repeat(src.readUnsignedByte()) {
                val color = if (mask and 16 != 0) src.bgr(true) else requireNotNull(fg)
                val xy = src.readUnsignedByte()
                val wh = src.readUnsignedByte()
                val dx = xy ushr 4
                val dy = xy and 15
                val sw = (wh ushr 4) + 1
                val sh = (wh and 15) + 1
                require(dx + sw <= tw && dy + sh <= th)
                frame.fill(tx + dx, ty + dy, sw, sh, color)
            }
        }
    }

    private fun indexed(src: DataInputStream, f: VncFrame, x: Int, y: Int, w: Int, h: Int, colors: Int, bits: Int) {
        for (row in y until y + h) {
            var value = 0
            var offset = row * f.width + x
            repeat(w) { i ->
                val shift = i * bits % 8
                if (shift == 0) value = src.readUnsignedByte()
                val index = (value ushr (8 - shift - bits)) and ((1 shl bits) - 1)
                require(index < colors)
                f.pixels[offset++] = palette[index]
            }
        }
    }

    private fun zrle(src: DataInputStream, f: VncFrame, x: Int, y: Int, w: Int, h: Int) {
        for (ty in y until y + h step 64) for (tx in x until x + w step 64) {
            val tw = minOf(64, x + w - tx)
            val th = minOf(64, y + h - ty)
            val mode = src.readUnsignedByte()
            val n = mode and 127
            require(mode <= 16 || mode == 128 || mode >= 130)
            repeat(n) { palette[it] = src.bgr() }
            when (mode) {
                0 -> raw(src, f, tx, ty, tw, th, 3)
                1 -> f.fill(tx, ty, tw, th, palette[0])
                in 2..16 -> indexed(src, f, tx, ty, tw, th, n, when (n) { 2 -> 1; in 3..4 -> 2; else -> 4 })
                else -> {
                    var pos = 0
                    while (pos < tw * th) {
                        val code = if (n == 0) 128 else src.readUnsignedByte()
                        val color = if (n == 0) src.bgr() else {
                            require((code and 127) < n)
                            palette[code and 127]
                        }
                        var length = 1
                        if (code >= 128) do {
                            val b = src.readUnsignedByte()
                            length += b
                            require(length <= tw * th - pos)
                        } while (b == 255)
                        repeat(length) {
                            f.pixels[(ty + pos / tw) * f.width + tx + pos % tw] = color
                            pos++
                        }
                    }
                }
            }
        }
    }

    private fun DataInputStream.compactLength(): Int {
        val a = readUnsignedByte()
        if (a < 128) return a
        val b = readUnsignedByte()
        return (a and 127) or ((b and 127) shl 7) or (if (b >= 128) readUnsignedByte() shl 14 else 0)
    }

    private fun tight(src: DataInputStream, f: VncFrame, x: Int, y: Int, w: Int, h: Int) {
        val control = src.readUnsignedByte()
        repeat(4) { if (control and (1 shl it) != 0) streams[it].reset() }
        val kind = control ushr 4
        when (kind) {
            8 -> f.fill(x, y, w, h, src.tightColor())
            9, 10 -> {
                val data = ByteArray(src.compactLength().also { require(it > 0) }).also(src::readFully)
                image.decodeInto(data, kind == 10, f, x, y, w, h)
            }
            in 0..7 -> {
                val filter = if (kind and 4 != 0) src.readUnsignedByte() else 0
                require(filter in 0..2)
                val colors = if (filter == 1) src.readUnsignedByte() + 1 else 0
                repeat(colors) { palette[it] = src.tightColor() }
                val bits = when { colors == 0 -> 24; colors <= 2 -> 1; else -> 8 }
                val bytes = h * ((w * bits + 7) / 8)
                fun basic(input: DataInputStream) {
                    if (colors != 0) indexed(input, f, x, y, w, h, colors, bits)
                    else tightRgb(input, f, x, y, w, h, filter == 2)
                }
                if (bytes < 12) basic(src) else compressed(src, src.compactLength(), kind and 3, ::basic)
            }
            else -> throw VncProtocolError("无效 Tight 编码")
        }
    }

    private fun tightRgb(input: DataInputStream, f: VncFrame, x: Int, y: Int, w: Int, h: Int, gradient: Boolean) {
        for (r in 0 until h) {
            input.readFully(scan, 0, 3 * w)
            var i = (y + r) * f.width + x
            for (c in 0 until w) {
                val p = c * 3
                val sample = rgb(scan[p].toInt() and 255, scan[p + 1].toInt() and 255, scan[p + 2].toInt() and 255)
                if (!gradient) f.pixels[i] = sample
                else {
                    val left = if (c > 0) f.pixels[i - 1] else 0
                    val up = if (r > 0) f.pixels[i - f.width] else 0
                    val corner = if (c > 0 && r > 0) f.pixels[i - f.width - 1] else 0
                    fun channel(shift: Int): Int {
                        fun Int.component() = (this ushr shift) and 255
                        val prediction = (left.component() + up.component() - corner.component()).coerceIn(0, 255)
                        return (sample.component() + prediction) and 255
                    }
                    f.pixels[i] = rgb(channel(16), channel(8), channel(0))
                }
                ++i
            }
        }
    }
}

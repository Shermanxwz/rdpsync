// SPDX-License-Identifier: MIT
package com.rdp.sync.vnc

import java.io.BufferedInputStream
import java.io.BufferedOutputStream
import java.io.Closeable
import java.io.DataInputStream
import java.io.DataOutputStream
import java.net.InetSocketAddress
import java.net.Socket
import java.util.concurrent.atomic.AtomicBoolean

internal data class VncStats(val security: String, val encoding: String, val width: Int, val height: Int,
                             val fps: Int, val rtt: Long?, val preset: String, val tier: VncTier, val resize: VncResize,
                             val hasFrame: Boolean) {
    val metrics get() = "${width}×$height · $fps FPS · RTT ${rtt?.let { "$it ms" } ?: "—"} · $encoding"
    override fun toString() = "$security · $metrics · $preset (${tier.preset})"
}

/** One instance per connection. Exactly one reader and serialized output from the input worker and protocol loop. */
internal class VncClient(
    private val profile: VncProfile,
    private val login: VncLogin,
    private val verifier: VncCertificateVerifier,
    private val image: RfbImageDecoder,
    private val onFrame: (VncFrame, VncStats) -> Unit,
    onClipboard: (String) -> Unit,
    private val onCursor: (VncCursor?) -> Unit = {},
    private val clock: () -> Long = { System.nanoTime() / 1_000_000L },
) : Closeable {
    private val socket = Socket()
    private val closed = AtomicBoolean()
    @Volatile var writeFailure: java.io.IOException? = null
        private set
    private var output: DataOutputStream? = null
    private val writeLock = Any()
    private val display = VncDisplay(profile.targetOs)
    private val quality = VncQuality(profile.qualityPreset)
    private lateinit var src: DataInputStream
    @Volatile private var current: VncFrame? = null
    @Volatile var viewOnly = profile.viewOnly
        set(value) {
            field = value
            if (value) {
                synchronized(writeLock) { display.viewport(0, 0, false) }
                clipboard.clear()
            }
        }
    @Volatile var clipboardSync = profile.clipboardSync
        set(value) { field = value; if (!value) clipboard.clear() }
    private var continuous = false
    private var triedContinuous = false
    private var lastPing: Long? = null
    private var awaitingPong = false
    private var fence = false
    private var rtt: Long? = null
    private var lastEncoding = "—"
    private var pixelsUpdated = false
    @Volatile var deliveredFrame = false
        private set
    private val clipboard = RfbClipboard({ flags, data ->
        send {
            writeByte(6); writeByte(0); writeShort(0)
            writeInt(if (flags == 0) data.size else -(4 + data.size))
            if (flags != 0) writeInt(flags)
            write(data)
        }
    }, onClipboard)

    override fun close() {
        if (closed.compareAndSet(false, true)) runCatching { socket.close() }
    }

    fun run(host: String = profile.host, port: Int = profile.port) {
        socket.use {
            socket.tcpNoDelay = true
            socket.keepAlive = true
            socket.soTimeout = 20_000
            socket.connect(InetSocketAddress(host, port), 12_000)
            val security = RfbSecurity(profile, login, verifier)
            security.negotiate(socket).use { transport ->
                src = DataInputStream(BufferedInputStream(transport.getInputStream(), 65536))
                val width = src.readUnsignedShort()
                val height = src.readUnsignedShort()
                src.bytes(16)
                src.bytes(src.readInt())
                current = VncFrame(width, height)
                transport.soTimeout = 0
                synchronized(writeLock) {
                    output = DataOutputStream(BufferedOutputStream(transport.getOutputStream()))
                    setup()
                    request(false)
                }
                RfbDecoder(image).use { loop(it, security.name) }
            }
        }
    }

    private fun DataInputStream.bytes(n: Int, limit: Int = CLIPBOARD_LIMIT): ByteArray {
        require(n in 0..limit)
        return ByteArray(n).also(::readFully)
    }

    private fun send(action: DataOutputStream.() -> Unit) = synchronized(writeLock) {
        if (!closed.get()) try {
            output?.let { action(it); it.flush() }
        } catch (e: java.io.IOException) {
            // Wake a reader blocked on a dead connection even when the input dispatcher catches the write error.
            writeFailure = e
            close()
            throw e
        }
    }

    private fun setup() = send {
        writeInt(0)
        write(byteArrayOf(32, 24, 0, 1, 0, -1, 0, -1, 0, -1, 16, 8, 0, 0, 0, 0))
        encodings()
    }

    private fun DataOutputStream.encodings() {
        val encodings = intArrayOf(1, 7, 16, 6, 5, 0, -260, -308, -223, -224, -239, -312, -313,
            quality.tier.jpeg - 32, quality.tier.compression - 256, 0xc0a1e5ce.toInt())
        writeByte(2); writeByte(0); writeShort(encodings.size)
        encodings.forEach(::writeInt)
    }

    fun setQualityPreset(preset: String) {
        synchronized(writeLock) { if (quality.select(preset, clock())) send { encodings() } }
    }

    fun setViewport(width: Int, height: Int, enabled: Boolean) = synchronized(writeLock) {
        display.viewport(width, height, enabled && !viewOnly)
        resizeIfNeeded()
    }

    private fun resizeIfNeeded() {
        val frame = current ?: return
        if (!viewOnly) send { display.sendIfNeeded(this, frame.width, frame.height) }
    }

    private fun request(incremental: Boolean, enable: Boolean = false) = send {
        val frame = checkNotNull(current)
        writeByte(if (enable) 150 else 3)
        writeBoolean(enable || incremental)
        writeInt(0); writeShort(frame.width); writeShort(frame.height)
    }

    private fun loop(decoder: RfbDecoder, security: String) {
        var start = clock()
        var frames = 0
        var fps = 0
        while (!closed.get()) when (src.readUnsignedByte()) {
            0 -> {
                val resized = update(decoder)
                if (!continuous || resized) request(!resized)
                if (resized && continuous) request(false, true)
                val now = clock()
                val elapsed = lastPing?.let { now - it } ?: Long.MAX_VALUE
                if (fence && elapsed >= (if (awaitingPong) 8000 else 2000)) {
                    lastPing = now
                    awaitingPong = true
                    send { writeByte(248); writeByte(0); writeShort(0); writeInt(Int.MIN_VALUE); writeByte(8); writeLong(now) }
                }
                if (pixelsUpdated) {
                    deliveredFrame = true
                    frames++
                }
                val frame = checkNotNull(current)
                val stats = synchronized(writeLock) {
                    if (now - start >= 1000) {
                        fps = (frames * 1000L / (now - start)).toInt()
                        if (frames > 0 && quality.observe(now, fps, rtt)) send { encodings() }
                        start = now
                        frames = 0
                    }
                    VncStats(security, lastEncoding, frame.width, frame.height, fps, rtt, quality.preset, quality.tier, display.resize, deliveredFrame)
                }
                onFrame(frame, stats)
            }
            1 -> { src.bytes(3); src.bytes(src.readUnsignedShort() * 6) }
            2 -> Unit
            3 -> {
                src.bytes(3)
                val length = src.readInt()
                clipboard.read(src.bytes(kotlin.math.abs(length), CLIPBOARD_LIMIT + 8192), length < 0, clipboardSync, !viewOnly)
            }
            150 -> {
                if (!triedContinuous) {
                    triedContinuous = true
                    continuous = true
                    request(false, true)
                } else if (continuous) {
                    continuous = false
                    request(true)
                }
            }
            248 -> {
                src.bytes(3)
                val flags = src.readInt()
                val bytes = src.bytes(src.readUnsignedByte(), 64)
                fence = true
                if (flags < 0) send {
                    writeByte(248); writeByte(0); writeShort(0); writeInt(flags and 3)
                    writeByte(bytes.size); write(bytes)
                } else if (awaitingPong && bytes.size == 8 && DataInputStream(bytes.inputStream()).readLong() == lastPing) {
                    rtt = (clock() - checkNotNull(lastPing)).coerceAtLeast(0)
                    awaitingPong = false
                }
            }
            else -> throw VncProtocolError("服务器发送了未知的 RFB 消息")
        }
    }

    private fun update(decoder: RfbDecoder): Boolean {
        src.readUnsignedByte()
        val count = src.readUnsignedShort()
        var resized = false
        pixelsUpdated = false
        var layoutChanged = false
        var cursorChanged = false
        var cursor: VncCursor? = null
        var volume = 0L
        for (i in 0 until count) {
            val x = src.readUnsignedShort()
            val y = src.readUnsignedShort()
            val w = src.readUnsignedShort()
            val h = src.readUnsignedShort()
            val encoding = src.readInt()
            if (encoding == -224) break
            val frame = checkNotNull(current)
            if (encoding == -223 || encoding == -308) {
                if (encoding == -308) {
                    val screens = VncDisplay.readScreens(src)
                    synchronized(writeLock) { display.announce(x, y, screens) }
                    layoutChanged = true
                    if (x == 1 && y != 0) continue
                }
                if (w != frame.width || h != frame.height) {
                    volume += pixelCount(w, h)
                    require(volume <= 67_108_864)
                    current = VncFrame(w, h)
                    resized = true
                }
                continue
            }
            volume += w.toLong() * h
            require(volume <= 67_108_864)
            if (encoding == -239) {
                cursor = decoder.cursor(src, x, y, w, h)
                cursorChanged = true
                continue
            }
            decoder.decode(src, frame, x, y, w, h, encoding)
            pixelsUpdated = true
            lastEncoding = when (encoding) { 0 -> "Raw"; 1 -> "CopyRect"; 5 -> "Hextile"; 6 -> "Zlib"; 16 -> "ZRLE"; else -> "Tight" }
        }
        if (layoutChanged) synchronized(writeLock) { resizeIfNeeded() }
        if (cursorChanged) onCursor(cursor)
        return resized
    }

    private fun DataOutputStream.keyEvent(symbol: Int, down: Boolean) {
        writeByte(4); writeBoolean(down); writeShort(0); writeInt(symbol)
    }
    fun key(symbol: Int, down: Boolean) { if (!viewOnly) send { keyEvent(symbol, down) } }
    fun chord(vararg symbols: Int) {
        if (!viewOnly) send {
            symbols.forEach { keyEvent(it, true) }
            symbols.reversedArray().forEach { keyEvent(it, false) }
        }
    }
    fun text(value: String) {
        if (!viewOnly) send {
            value.codePoints().forEach { c ->
                val sym = VncKeys.symbol(c)
                keyEvent(sym, true); keyEvent(sym, false)
            }
        }
    }
    fun pointer(x: Int, y: Int, mask: Int) {
        if (!viewOnly) send {
            val frame = current ?: return@send
            writeByte(5); writeByte(mask)
            writeShort(x.coerceIn(0, frame.width - 1)); writeShort(y.coerceIn(0, frame.height - 1))
        }
    }
    fun sendClipboard(text: String) = !viewOnly && !closed.get() && clipboard.offer(text)

    /** Called as one input-worker action so later keystrokes cannot overtake the paste. */
    fun pasteOnIos(text: String) {
        if (profile.targetOs != "ios" || text.isEmpty() || text[0] == '\u0000' || !sendClipboard(text)) return
        Thread.sleep(60) // Allow the remote pasteboard to update without holding the socket write lock.
        chord(VncKeys.SUPER, 'v'.code)
    }
}

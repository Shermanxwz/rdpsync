// SPDX-License-Identifier: MIT
package com.rdp.sync.scrcpy.player

import android.media.MediaCodec
import android.media.MediaFormat
import android.os.Build
import android.view.Surface
import com.rdp.sync.scrcpy.protocol.ScrcpyCodecIds
import com.rdp.sync.scrcpy.protocol.ScrcpyPacket
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import java.io.Closeable
import java.nio.ByteBuffer
import java.util.concurrent.atomic.AtomicBoolean

data class ScrcpyTelemetry(
    val fps: Int = 0,
    val width: Int = 0,
    val height: Int = 0,
    val codecName: String = "",
    val latencyMs: Int = 0,
)

/**
 * Hardware-accelerated Android `MediaCodec` video decoder rendering directly to a `Surface`.
 * Uses real-time priority (`KEY_PRIORITY = 0`), low-latency mode (`KEY_LOW_LATENCY = 1` on API 30+),
 * and drops stale queued output buffers so only the latest decoded frame is rendered.
 */
class ScrcpyVideoDecoder(
    private val codecId: Int,
    private val recorderProvider: () -> ScrcpyMp4Recorder? = { null },
    private val onFrameRendered: ((nowMs: Long) -> Unit)? = null,
) : Closeable {
    private val lock = Any()
    private val closed = AtomicBoolean(false)
    private var surface: Surface? = null
    private var codec: MediaCodec? = null
    private var configuredWidth: Int = 0
    private var configuredHeight: Int = 0
    private var lastConfigData: ByteArray? = null
    private var awaitingKeyFrame: Boolean = false

    private val _telemetry = MutableStateFlow(ScrcpyTelemetry(codecName = ScrcpyCodecIds.nameOf(codecId).uppercase()))
    val telemetry: StateFlow<ScrcpyTelemetry> = _telemetry.asStateFlow()

    private var fpsWindowStartNs = System.nanoTime()
    private var fpsFrameCount = 0
    private var lastPtsUs = -1L
    private var lastWallMs = -1L

    fun mimeType(): String = when (codecId) {
        ScrcpyCodecIds.H264 -> MediaFormat.MIMETYPE_VIDEO_AVC
        ScrcpyCodecIds.H265 -> MediaFormat.MIMETYPE_VIDEO_HEVC
        ScrcpyCodecIds.AV1 -> MediaFormat.MIMETYPE_VIDEO_AV1
        else -> MediaFormat.MIMETYPE_VIDEO_AVC
    }

    fun attachSurface(newSurface: Surface?) = synchronized(lock) {
        if (surface === newSurface) return@synchronized
        surface = newSurface
        releaseCodecLocked()
        if (newSurface != null && newSurface.isValid && configuredWidth > 0 && configuredHeight > 0) {
            configureCodecLocked(configuredWidth, configuredHeight, newSurface)
        }
    }

    fun onPacket(packet: ScrcpyPacket) {
        if (closed.get()) return
        when (packet) {
            is ScrcpyPacket.Session -> onSessionChanged(packet.width, packet.height)
            is ScrcpyPacket.Config -> onConfigPacket(packet.data)
            is ScrcpyPacket.Frame -> onFramePacket(packet)
        }
    }

    private fun onSessionChanged(width: Int, height: Int) = synchronized(lock) {
        if (width <= 0 || height <= 0) return@synchronized
        configuredWidth = width
        configuredHeight = height
        lastConfigData = null
        releaseCodecLocked()
        val s = surface
        if (s != null && s.isValid) {
            configureCodecLocked(width, height, s)
        }
        _telemetry.value = _telemetry.value.copy(width = width, height = height)
    }

    private fun onConfigPacket(data: ByteArray) = synchronized(lock) {
        lastConfigData = data
        val rec = recorderProvider()
        if (rec != null && configuredWidth > 0 && configuredHeight > 0) {
            rec.configureVideo(mimeType(), configuredWidth, configuredHeight, data)
        }
        val activeCodec = ensureCodecReadyLocked() ?: return@synchronized
        queueInputLocked(activeCodec, data, ptsUs = 0L, flags = MediaCodec.BUFFER_FLAG_CODEC_CONFIG)
        drainOutputLocked(activeCodec)
    }

    private fun onFramePacket(frame: ScrcpyPacket.Frame) = synchronized(lock) {
        recorderProvider()?.writeVideoFrame(frame.data, frame.ptsUs, frame.isKeyFrame)
        val activeCodec = ensureCodecReadyLocked() ?: return@synchronized
        if (awaitingKeyFrame && !frame.isKeyFrame) return@synchronized
        if (frame.isKeyFrame) awaitingKeyFrame = false

        val flags = if (frame.isKeyFrame) MediaCodec.BUFFER_FLAG_KEY_FRAME else 0
        val submitStartNs = System.nanoTime()
        queueInputLocked(activeCodec, frame.data, ptsUs = frame.ptsUs, flags = flags)
        drainOutputLocked(activeCodec)
        updateTelemetryLocked(frame.ptsUs, submitStartNs)
    }

    private fun ensureCodecReadyLocked(): MediaCodec? {
        codec?.let { return it }
        val s = surface ?: return null
        if (!s.isValid || configuredWidth <= 0 || configuredHeight <= 0) return null
        configureCodecLocked(configuredWidth, configuredHeight, s)
        return codec
    }

    private fun configureCodecLocked(width: Int, height: Int, targetSurface: Surface) {
        releaseCodecLocked()
        try {
            val format = MediaFormat.createVideoFormat(mimeType(), width, height)
            format.setInteger(MediaFormat.KEY_PRIORITY, 0)
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
                format.setInteger(MediaFormat.KEY_LOW_LATENCY, 1)
            }
            val config = lastConfigData
            if (config != null) {
                format.setByteBuffer("csd-0", ByteBuffer.wrap(config))
            }
            val mc = MediaCodec.createDecoderByType(mimeType())
            mc.configure(format, targetSurface, null, 0)
            mc.start()
            codec = mc
            awaitingKeyFrame = config == null
        } catch (_: Exception) {
            releaseCodecLocked()
        }
    }

    private fun queueInputLocked(mc: MediaCodec, data: ByteArray, ptsUs: Long, flags: Int) {
        try {
            val inputIndex = mc.dequeueInputBuffer(10_000L)
            if (inputIndex >= 0) {
                val inputBuffer = mc.getInputBuffer(inputIndex) ?: return
                inputBuffer.clear()
                if (inputBuffer.capacity() < data.size) return
                inputBuffer.put(data)
                mc.queueInputBuffer(inputIndex, 0, data.size, ptsUs, flags)
            }
        } catch (_: Exception) {
            releaseCodecLocked()
        }
    }

    /**
     * Drains all ready decoded output buffers, dropping older frames (`render = false`) and
     * presenting only the newest frame (`render = true`) to prevent render backlog.
     */
    private fun drainOutputLocked(mc: MediaCodec) {
        val info = MediaCodec.BufferInfo()
        val readyIndices = ArrayList<Int>(4)
        try {
            while (true) {
                val outIndex = mc.dequeueOutputBuffer(info, 0L)
                when {
                    outIndex >= 0 -> {
                        readyIndices.add(outIndex)
                    }
                    outIndex == MediaCodec.INFO_OUTPUT_FORMAT_CHANGED -> {
                        if (configuredWidth <= 0 || configuredHeight <= 0) {
                            val fmt = mc.outputFormat
                            val w = if (fmt.containsKey("crop-right") && fmt.containsKey("crop-left")) {
                                fmt.getInteger("crop-right") - fmt.getInteger("crop-left") + 1
                            } else {
                                fmt.getInteger(MediaFormat.KEY_WIDTH)
                            }
                            val h = if (fmt.containsKey("crop-bottom") && fmt.containsKey("crop-top")) {
                                fmt.getInteger("crop-bottom") - fmt.getInteger("crop-top") + 1
                            } else {
                                fmt.getInteger(MediaFormat.KEY_HEIGHT)
                            }
                            if (w > 0 && h > 0) {
                                _telemetry.value = _telemetry.value.copy(width = w, height = h)
                            }
                        }
                    }
                    else -> break
                }
            }
            if (readyIndices.isNotEmpty()) {
                val lastIdx = readyIndices.size - 1
                for (i in 0 until lastIdx) {
                    mc.releaseOutputBuffer(readyIndices[i], false)
                }
                mc.releaseOutputBuffer(readyIndices[lastIdx], true)
                onFrameRendered?.invoke(System.currentTimeMillis())
            }
        } catch (_: Exception) {
            releaseCodecLocked()
        }
    }

    private fun updateTelemetryLocked(ptsUs: Long, submitStartNs: Long) {
        fpsFrameCount++
        val nowNs = System.nanoTime()
        val decodeMs = ((nowNs - submitStartNs) / 1_000_000L).toInt().coerceAtLeast(1)
        val nowMs = System.currentTimeMillis()
        val jitterMs = if (lastPtsUs >= 0 && lastWallMs >= 0 && ptsUs > lastPtsUs) {
            val expectedDeltaMs = (ptsUs - lastPtsUs) / 1_000L
            val actualDeltaMs = nowMs - lastWallMs
            (actualDeltaMs - expectedDeltaMs).coerceIn(0L, 250L).toInt()
        } else {
            0
        }
        lastPtsUs = ptsUs
        lastWallMs = nowMs

        if (nowNs - fpsWindowStartNs >= 1_000_000_000L) {
            val fps = (fpsFrameCount * 1_000_000_000L / (nowNs - fpsWindowStartNs)).toInt()
            fpsFrameCount = 0
            fpsWindowStartNs = nowNs
            _telemetry.value = _telemetry.value.copy(
                fps = fps,
                latencyMs = decodeMs + jitterMs,
            )
        }
    }

    private fun releaseCodecLocked() {
        val mc = codec ?: return
        codec = null
        runCatching { mc.stop() }
        runCatching { mc.release() }
    }

    override fun close() {
        closed.set(true)
        synchronized(lock) {
            surface = null
            releaseCodecLocked()
        }
    }
}

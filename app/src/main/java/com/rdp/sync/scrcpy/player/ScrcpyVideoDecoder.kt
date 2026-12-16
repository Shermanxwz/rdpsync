// SPDX-License-Identifier: MIT
package com.rdp.sync.scrcpy.player

import android.media.MediaCodec
import android.media.MediaFormat
import android.os.Build
import android.os.Handler
import android.os.HandlerThread
import android.os.Process
import android.view.Surface
import com.rdp.sync.scrcpy.protocol.ScrcpyCodecIds
import com.rdp.sync.scrcpy.protocol.ScrcpyPacket
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import java.io.Closeable
import java.util.ArrayDeque
import java.util.concurrent.atomic.AtomicBoolean

data class ScrcpyTelemetry(
    val fps: Int = 0,
    val width: Int = 0,
    val height: Int = 0,
    val codecName: String = "",
    val controlRttMs: Long = 0,
    val videoBacklogMs: Long = 0,
    val waitingForAckMs: Long = 0,
)

/**
 * Socket reads, SurfaceHolder callbacks and the IME never wait for a codec slot.
 * A single handler owns MediaCodec, its input ids and output buffers. A callback
 * from a retired codec cannot consume an id belonging to the next session.
 */
class ScrcpyVideoDecoder(
    private val codecId: Int,
    private val recorderProvider: () -> ScrcpyMp4Recorder? = { null },
    private val onFrameRendered: ((nowMs: Long, width: Int, height: Int) -> Unit)? = null,
    private val onCodecError: () -> Unit = {},
    private val onReferencesLost: () -> Unit = {},
) : Closeable {
    private val closed = AtomicBoolean(false)
    private val inbox = ScrcpyVideoInbox()
    private val pumpPosted = AtomicBoolean(false)
    private val decodeThread = HandlerThread("scrcpy-video-decode", Process.THREAD_PRIORITY_DISPLAY).apply { start() }
    private val handler = Handler(decodeThread.looper)
    private val inputIds = ArrayDeque<Int>()
    private var surface: Surface? = null
    private var codec: MediaCodec? = null
    private var width = 0
    private var height = 0
    private var requestedBufferSize = 1024 * 1024
    private var preferLowLatency = Build.VERSION.SDK_INT >= Build.VERSION_CODES.R
    private var pendingOutput = -1
    private var startingSession: ScrcpyPacket.Session? = null
    private var firstPictureTimerArmed = false
    private var needsKeyAfterResume = false

    // Read and written only on the socket reader, before the bounded display queue.
    private var recordingWidth = 0
    private var recordingHeight = 0

    private val _telemetry = MutableStateFlow(ScrcpyTelemetry(codecName = ScrcpyCodecIds.nameOf(codecId).uppercase()))
    val telemetry: StateFlow<ScrcpyTelemetry> = _telemetry.asStateFlow()

    private var fpsWindowStartNs = System.nanoTime()
    private var fpsFrameCount = 0

    fun mimeType(): String = when (codecId) {
        ScrcpyCodecIds.H264 -> MediaFormat.MIMETYPE_VIDEO_AVC
        ScrcpyCodecIds.H265 -> MediaFormat.MIMETYPE_VIDEO_HEVC
        ScrcpyCodecIds.AV1 -> MediaFormat.MIMETYPE_VIDEO_AV1
        else -> MediaFormat.MIMETYPE_VIDEO_AVC
    }

    fun attachSurface(newSurface: Surface?) {
        if (closed.get()) return
        handler.post {
            if (closed.get() || surface === newSurface) return@post
            if (surface != null && width > 0) {
                releaseCodec()
                inbox.rewind()
                needsKeyAfterResume = true
            }
            surface = newSurface
            if (newSurface?.isValid == true) {
                if (needsKeyAfterResume) onReferencesLost()
                needsKeyAfterResume = false
                pump()
            }
        }
    }

    fun onPacket(packet: ScrcpyPacket) {
        if (closed.get()) return
        when (packet) {
            is ScrcpyPacket.Session -> {
                require(packet.width > 0 && packet.height > 0) { "Invalid video dimensions" }
                recordingWidth = packet.width
                recordingHeight = packet.height
            }
            is ScrcpyPacket.Config -> if (recordingWidth > 0 && recordingHeight > 0) {
                recorderProvider()?.configureVideo(mimeType(), recordingWidth, recordingHeight, packet.data)
            }
            is ScrcpyPacket.Frame -> recorderProvider()?.writeVideoFrame(packet.data, packet.ptsUs, packet.isKeyFrame)
        }
        if (inbox.offer(packet)) onReferencesLost()
        requestPump()
    }

    private fun requestPump() {
        if (pumpPosted.compareAndSet(false, true)) {
            handler.post {
                pumpPosted.set(false)
                pump()
            }
        }
    }

    private fun pump() {
        val target = surface?.takeIf { it.isValid } ?: return
        if (closed.get()) return
        // Do not starve output callbacks if the network delivers a burst.
        repeat(6) {
            val startup = startingSession
            if (startup != null && !firstPictureTimerArmed && inbox.canRetryStartup(startup)) {
                // Start timing only once the key frame has arrived, even when
                // the codec never hands out its first input slot.
                firstPictureTimerArmed = true
                handler.postDelayed(checkFirstPicture, 400L)
            }
            val packet = inbox.poll(inputIds.isNotEmpty()) ?: return
            try {
                when (packet) {
                    is ScrcpyPacket.Session -> {
                        width = packet.width
                        height = packet.height
                        _telemetry.value = _telemetry.value.copy(width = width, height = height)
                        // A reset carries fresh CSD and an IDR. Reuse a healthy
                        // same-size codec, but recreate after an explicit fault.
                        if (codec == null || configuredWidth != width || configuredHeight != height) {
                            releaseCodec()
                            try {
                                configure(target)
                            } catch (e: Exception) {
                                releaseCodec()
                                if (!preferLowLatency) throw e
                                preferLowLatency = false
                                configure(target)
                            }
                        }
                        handler.removeCallbacks(checkFirstPicture)
                        startingSession = packet
                        firstPictureTimerArmed = false
                    }
                    is ScrcpyPacket.Config -> submit(packet.data, 0L, MediaCodec.BUFFER_FLAG_CODEC_CONFIG)
                    is ScrcpyPacket.Frame -> submit(packet.data, packet.ptsUs,
                        if (packet.isKeyFrame) MediaCodec.BUFFER_FLAG_KEY_FRAME else 0)
                }
            } catch (_: Exception) {
                decoderFailed()
                return
            }
        }
        requestPump()
    }

    // Some codecs start after a rotation but never give us input slots or a
    // first picture. Replay only an intact prefix, once, on this handler. The
    // reader, recorder and control streams continue independently throughout.
    private val checkFirstPicture = Runnable {
        val session = startingSession ?: return@Runnable
        if (closed.get() || surface?.isValid != true || pendingOutput >= 0) return@Runnable
        if (inbox.retryStartup(session)) {
            releaseCodec()
            preferLowLatency = false
            pump()
        }
    }

    private var configuredWidth = 0
    private var configuredHeight = 0

    private fun configure(target: Surface) {
        val format = MediaFormat.createVideoFormat(mimeType(), width, height)
        format.setInteger(MediaFormat.KEY_PRIORITY, 0)
        format.setInteger(MediaFormat.KEY_MAX_INPUT_SIZE, requestedBufferSize)
        if (preferLowLatency && Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
            format.setInteger(MediaFormat.KEY_LOW_LATENCY, 1)
        }
        val decoder = MediaCodec.createDecoderByType(mimeType())
        codec = decoder
        decoder.setCallback(callback, handler)
        decoder.configure(format, target, null, 0)
        decoder.start()
        configuredWidth = width
        configuredHeight = height
    }

    private fun submit(data: ByteArray, ptsUs: Long, flags: Int) {
        val decoder = checkNotNull(codec)
        val id = inputIds.removeFirst()
        val input = checkNotNull(decoder.getInputBuffer(id))
        input.clear()
        if (input.remaining() < data.size) {
            requestedBufferSize = data.size.coerceIn(requestedBufferSize, 16 * 1024 * 1024)
            error("Decoder buffer too small")
        }
        input.put(data)
        decoder.queueInputBuffer(id, 0, data.size, ptsUs, flags)
    }

    private val callback = object : MediaCodec.Callback() {
        override fun onInputBufferAvailable(codec: MediaCodec, index: Int) {
            if (closed.get() || codec !== this@ScrcpyVideoDecoder.codec) return
            inputIds.addLast(index)
            pump()
        }

        override fun onOutputBufferAvailable(codec: MediaCodec, index: Int, info: MediaCodec.BufferInfo) {
            if (closed.get() || codec !== this@ScrcpyVideoDecoder.codec) return
            try {
                if (info.size == 0 || info.flags and MediaCodec.BUFFER_FLAG_CODEC_CONFIG != 0) {
                    codec.releaseOutputBuffer(index, false)
                    return
                }
                // Only coalesce already decoded images in the same callback burst.
                // Post immediately, so the final frame of a static screen still paints.
                if (pendingOutput >= 0) codec.releaseOutputBuffer(pendingOutput, false)
                else handler.post(presentLatest)
                pendingOutput = index
            } catch (_: Exception) {
                decoderFailed()
            }
        }

        override fun onError(codec: MediaCodec, e: MediaCodec.CodecException) {
            if (codec === this@ScrcpyVideoDecoder.codec && !closed.get()) decoderFailed()
        }

        override fun onOutputFormatChanged(codec: MediaCodec, format: MediaFormat) = Unit
    }

    private val presentLatest = Runnable {
        val decoder = codec ?: return@Runnable
        val index = pendingOutput
        pendingOutput = -1
        if (closed.get() || index < 0) return@Runnable
        try {
            val valid = surface?.isValid == true
            decoder.releaseOutputBuffer(index, valid)
            if (valid) {
                startingSession?.let {
                    handler.removeCallbacks(checkFirstPicture)
                    inbox.presented(it)
                    startingSession = null
                }
                val nowMs = android.os.SystemClock.elapsedRealtime()
                onFrameRendered?.invoke(nowMs, width, height)
                recordOutputTelemetry()
            }
        } catch (_: Exception) {
            decoderFailed()
        }
    }

    private fun decoderFailed() {
        onCodecError()
        releaseCodec()
        preferLowLatency = false
        inbox.rewind()
        onReferencesLost()
    }

    /** The next Session header must rebuild an unresponsive codec, even at the same size. */
    fun invalidateDecoder() {
        if (!closed.get()) handler.post { releaseCodec() }
    }

    private fun recordOutputTelemetry() {
        fpsFrameCount++
        val nowNs = System.nanoTime()
        if (nowNs - fpsWindowStartNs >= 1_000_000_000L) {
            val fps = (fpsFrameCount * 1_000_000_000L / (nowNs - fpsWindowStartNs)).toInt()
            fpsFrameCount = 0
            fpsWindowStartNs = nowNs
            _telemetry.value = _telemetry.value.copy(fps = fps)
        }
    }

    private fun releaseCodec() {
        handler.removeCallbacks(checkFirstPicture)
        startingSession = null
        handler.removeCallbacks(presentLatest)
        pendingOutput = -1
        inputIds.clear()
        val old = codec ?: return
        codec = null
        runCatching { old.release() }
    }

    override fun close() {
        if (!closed.compareAndSet(false, true)) return
        handler.post {
            releaseCodec()
            surface = null
            decodeThread.quitSafely()
        }
    }
}

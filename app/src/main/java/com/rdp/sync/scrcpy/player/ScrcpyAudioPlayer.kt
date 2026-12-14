// SPDX-License-Identifier: MIT
package com.rdp.sync.scrcpy.player

import android.media.AudioAttributes
import android.media.AudioFormat
import android.media.AudioTrack
import android.media.MediaCodec
import android.media.MediaFormat
import com.rdp.sync.scrcpy.protocol.ScrcpyCodecIds
import com.rdp.sync.scrcpy.protocol.ScrcpyPacket
import java.io.Closeable
import java.nio.ByteBuffer
import java.util.concurrent.atomic.AtomicBoolean

/**
 * Real-time `scrcpy-server v5.1` audio decoder & `AudioTrack` player (48kHz stereo PCM).
 * Supports Opus, AAC, FLAC via `MediaCodec` and direct `RAW` PCM passthrough, with live mute/unmute
 * and graceful no-op degradation when `codecId == 0`.
 */
class ScrcpyAudioPlayer(
    private val codecId: Int,
    private val recorderProvider: () -> ScrcpyMp4Recorder? = { null },
) : Closeable {
    private val lock = Any()
    private val closed = AtomicBoolean(false)
    private val muted = AtomicBoolean(false)

    private var codec: MediaCodec? = null
    private var audioTrack: AudioTrack? = null
    private var configured = false

    val isDegraded: Boolean get() = codecId == ScrcpyCodecIds.DISABLED || codecId == ScrcpyCodecIds.ERROR

    fun setMuted(isMuted: Boolean) {
        muted.set(isMuted)
        synchronized(lock) {
            audioTrack?.setVolume(if (isMuted) 0f else 1f)
        }
    }

    fun isMuted(): Boolean = muted.get()

    fun onPacket(packet: ScrcpyPacket) {
        if (closed.get() || isDegraded) return
        when (packet) {
            is ScrcpyPacket.Session -> Unit
            is ScrcpyPacket.Config -> synchronized(lock) {
                configureLocked(packet.data)
                mimeType()?.let { mime ->
                    recorderProvider()?.configureAudio(mime, SAMPLE_RATE, CHANNELS, packet.data)
                }
            }
            is ScrcpyPacket.Frame -> synchronized(lock) {
                if (codecId != ScrcpyCodecIds.RAW) {
                    recorderProvider()?.writeAudioFrame(packet.data, packet.ptsUs)
                }
                if (codecId == ScrcpyCodecIds.RAW) {
                    ensureAudioTrackLocked()
                    if (!muted.get()) {
                        audioTrack?.write(packet.data, 0, packet.data.size)
                    }
                    return@synchronized
                }
                if (!configured) {
                    configureLocked(null)
                }
                val mc = codec ?: return@synchronized
                feedCodecLocked(mc, packet.data, packet.ptsUs)
                drainCodecLocked(mc)
            }
        }
    }

    private fun mimeType(): String? = when (codecId) {
        ScrcpyCodecIds.OPUS -> MediaFormat.MIMETYPE_AUDIO_OPUS
        ScrcpyCodecIds.AAC -> MediaFormat.MIMETYPE_AUDIO_AAC
        ScrcpyCodecIds.FLAC -> MediaFormat.MIMETYPE_AUDIO_FLAC
        else -> null
    }

    private fun configureLocked(csd0: ByteArray?) {
        val mime = mimeType() ?: return
        releaseCodecLocked()
        try {
            val format = MediaFormat.createAudioFormat(mime, SAMPLE_RATE, CHANNELS)
            if (csd0 != null && csd0.isNotEmpty()) {
                format.setByteBuffer("csd-0", ByteBuffer.wrap(csd0))
            }
            if (codecId == ScrcpyCodecIds.OPUS) {
                format.setByteBuffer("csd-1", ByteBuffer.allocate(8))
                format.setByteBuffer("csd-2", ByteBuffer.allocate(8))
            }
            val mc = MediaCodec.createDecoderByType(mime)
            mc.configure(format, null, null, 0)
            mc.start()
            codec = mc
            configured = true
            ensureAudioTrackLocked()
        } catch (_: Exception) {
            releaseCodecLocked()
        }
    }

    private fun ensureAudioTrackLocked() {
        if (audioTrack != null) return
        val minBuf = AudioTrack.getMinBufferSize(
            SAMPLE_RATE,
            AudioFormat.CHANNEL_OUT_STEREO,
            AudioFormat.ENCODING_PCM_16BIT,
        ).coerceAtLeast(8192)
        val track = AudioTrack.Builder()
            .setAudioAttributes(
                AudioAttributes.Builder()
                    .setUsage(AudioAttributes.USAGE_MEDIA)
                    .setContentType(AudioAttributes.CONTENT_TYPE_MOVIE)
                    .build()
            )
            .setAudioFormat(
                AudioFormat.Builder()
                    .setEncoding(AudioFormat.ENCODING_PCM_16BIT)
                    .setSampleRate(SAMPLE_RATE)
                    .setChannelMask(AudioFormat.CHANNEL_OUT_STEREO)
                    .build()
            )
            .setBufferSizeInBytes(minBuf * 2)
            .setTransferMode(AudioTrack.MODE_STREAM)
            .build()
        track.setVolume(if (muted.get()) 0f else 1f)
        track.play()
        audioTrack = track
    }

    private fun feedCodecLocked(mc: MediaCodec, data: ByteArray, ptsUs: Long) {
        try {
            val inIdx = mc.dequeueInputBuffer(5_000L)
            if (inIdx >= 0) {
                val buf = mc.getInputBuffer(inIdx) ?: return
                buf.clear()
                if (buf.capacity() < data.size) return
                buf.put(data)
                mc.queueInputBuffer(inIdx, 0, data.size, ptsUs, 0)
            }
        } catch (_: Exception) {
            releaseCodecLocked()
        }
    }

    private fun drainCodecLocked(mc: MediaCodec) {
        val info = MediaCodec.BufferInfo()
        try {
            while (true) {
                val outIdx = mc.dequeueOutputBuffer(info, 0L)
                if (outIdx >= 0) {
                    val outBuf = mc.getOutputBuffer(outIdx)
                    if (outBuf != null && info.size > 0 && !muted.get()) {
                        val pcm = ByteArray(info.size)
                        outBuf.position(info.offset)
                        outBuf.limit(info.offset + info.size)
                        outBuf.get(pcm)
                        audioTrack?.write(pcm, 0, pcm.size)
                    }
                    mc.releaseOutputBuffer(outIdx, false)
                } else {
                    break
                }
            }
        } catch (_: Exception) {
            releaseCodecLocked()
        }
    }

    private fun releaseCodecLocked() {
        val mc = codec
        codec = null
        configured = false
        if (mc != null) {
            runCatching { mc.stop() }
            runCatching { mc.release() }
        }
    }

    override fun close() {
        closed.set(true)
        synchronized(lock) {
            releaseCodecLocked()
            val track = audioTrack
            audioTrack = null
            if (track != null) {
                runCatching { track.stop() }
                runCatching { track.release() }
            }
        }
    }

    companion object {
        const val SAMPLE_RATE = 48_000
        const val CHANNELS = 2
    }
}

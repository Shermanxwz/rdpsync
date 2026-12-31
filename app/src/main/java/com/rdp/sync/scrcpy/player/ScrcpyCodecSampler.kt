// SPDX-License-Identifier: MIT
package com.rdp.sync.scrcpy.player

import android.content.Context
import android.graphics.SurfaceTexture
import android.media.MediaCodec
import android.media.MediaFormat
import android.os.Build
import android.view.Surface
import com.rdp.sync.display.HardwareVideoSupport
import com.rdp.sync.scrcpy.adb.AdbClient
import com.rdp.sync.scrcpy.adb.AdbSyncClient
import com.rdp.sync.scrcpy.protocol.ScrcpyCodecTrial
import com.rdp.sync.scrcpy.protocol.ScrcpyCodecTrial.Clip
import com.rdp.sync.scrcpy.protocol.ScrcpyCodecTrial.Target
import com.rdp.sync.scrcpy.protocol.ScrcpyCodecTrial.Timing
import com.rdp.sync.scrcpy.protocol.ScrcpyServerOptions

/** Run off the playback thread. Samples are synthetic, bounded and discarded immediately. */
internal object ScrcpyCodecSampler {
    fun measure(context: Context, target: Target, adb: AdbClient, sync: AdbSyncClient, idle: () -> Boolean): Boolean {
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.Q || !idle()) return false
        val hevc = MediaCodec.createDecoderByType(MediaFormat.MIMETYPE_VIDEO_HEVC)
        try {
            if (!HardwareVideoSupport.supports(hevc, MediaFormat.MIMETYPE_VIDEO_HEVC,
                    target.width, target.height)) return false
        } finally {
            hevc.release()
        }
        if (!idle()) return false
        val asset = ScrcpyServerOptions.codecProbe
        ScrcpyServerOptions.ensureServerDeployed(adb, sync,
            { context.assets.open(asset.assetPath).use { it.readBytes() } }, asset.sha256, asset.size, asset.remotePath)
        if (!idle()) return false
        val text = adb.execShell(
            "CLASSPATH=${asset.remotePath} timeout 5 app_process / com.rdpsync.probe.CodecProbe ${target.width} ${target.height}",
            timeoutMs = 6500,
        )
        val (avc, hevcClip) = ScrcpyCodecTrial.parse(text, target) ?: return false
        val first = decode(target, avc, idle) ?: return false
        val second = decode(target, hevcClip, idle) ?: return false
        return idle() && ScrcpyCodecTrial.qualifies(avc.encode, first, hevcClip.encode, second)
    }

    /** The fixture runner can time the emulator's software decoder, never admit it into AUTO. */
    internal fun decode(target: Target, clip: Clip, idle: () -> Boolean, requireHardware: Boolean = true): Timing? {
        if (!idle()) return null
        val mime = "video/${clip.codec}"
        val codec = MediaCodec.createDecoderByType(mime)
        var texture: SurfaceTexture? = null
        var surface: Surface? = null
        try {
            if (requireHardware && !HardwareVideoSupport.supports(codec, mime, target.width, target.height)) return null
            val format = MediaFormat.createVideoFormat(mime, target.width, target.height)
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) format.setInteger(MediaFormat.KEY_LOW_LATENCY, 1)
            texture = SurfaceTexture(false)
            surface = Surface(texture)
            codec.configure(format, surface, null, 0)
            codec.start()
            val inputTimeoutUs = if (requireHardware) 100_000L else 2_000_000L
            val eosDrainNs = if (requireHardware) 500_000_000L else 5_000_000_000L
            fun submit(packet: ByteArray, time: Long, flags: Int): Long {
                val slot = codec.dequeueInputBuffer(inputTimeoutUs)
                if (slot < 0) return -1
                checkNotNull(codec.getInputBuffer(slot)).apply { clear(); put(packet) }
                val start = System.nanoTime()
                codec.queueInputBuffer(slot, 0, packet.size, time, flags)
                return start
            }
            if (submit(clip.config, 0, MediaCodec.BUFFER_FLAG_CODEC_CONFIG) < 0) return null
            val times = IntArray(clip.frames.size - 2)
            val starts = LongArray(clip.frames.size)
            var outputs = 0
            val info = MediaCodec.BufferInfo()
            // Feed the next sample when the decoder needs additional input.
            // Charge each frame from its own enqueue, including any buffering.
            for ((i, frame) in clip.frames.withIndex()) {
                if (!idle()) return null
                val last = i == clip.frames.lastIndex
                val flags = when {
                    i == 0 -> MediaCodec.BUFFER_FLAG_KEY_FRAME
                    last -> MediaCodec.BUFFER_FLAG_END_OF_STREAM
                    else -> 0
                }
                starts[i] = submit(frame, (i + 1) * 16_667L, flags)
                if (starts[i] < 0) return null
                val deadline = starts[i] + if (last) eosDrainNs else 16_667_000L
                while (outputs <= i) {
                    if (!idle()) return null
                    val remaining = (deadline - System.nanoTime()) / 1000
                    if (remaining <= 0) break
                    val slot = codec.dequeueOutputBuffer(info, minOf(remaining, 100_000L))
                    if (slot < 0) continue
                    val us = ((System.nanoTime() - starts[outputs]) / 1000).toInt().coerceAtLeast(1)
                    codec.releaseOutputBuffer(slot, false)
                    if (info.flags and MediaCodec.BUFFER_FLAG_CODEC_CONFIG != 0) continue
                    if (info.presentationTimeUs != (outputs + 1) * 16_667L || info.size == 0) return null
                    if (outputs >= 2) times[outputs - 2] = us
                    outputs++
                }
            }
            if (outputs != clip.frames.size) return null
            times.sort()
            return Timing(times[times.size / 2], times.last())
        } finally {
            try { codec.release() } finally {
                surface?.release()
                texture?.release()
            }
        }
    }
}

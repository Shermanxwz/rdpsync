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
            fun submit(packet: ByteArray, time: Long, flags: Int): Long {
                val slot = codec.dequeueInputBuffer(100_000)
                if (slot < 0) return -1
                checkNotNull(codec.getInputBuffer(slot)).apply { clear(); put(packet) }
                val start = System.nanoTime()
                codec.queueInputBuffer(slot, 0, packet.size, time, flags)
                return start
            }
            if (submit(clip.config, 0, MediaCodec.BUFFER_FLAG_CODEC_CONFIG) < 0) return null
            val times = IntArray(clip.frames.size - 2)
            val info = MediaCodec.BufferInfo()
            for ((i, frame) in clip.frames.withIndex()) {
                if (!idle()) return null
                val pts = (i + 1) * 16_667L
                val start = submit(frame, pts, if (i == 0) MediaCodec.BUFFER_FLAG_KEY_FRAME else 0)
                if (start < 0) return null
                while (true) {
                    if (System.nanoTime() - start > 150_000_000) return null
                    val slot = codec.dequeueOutputBuffer(info, 100_000)
                    if (slot == MediaCodec.INFO_TRY_AGAIN_LATER) return null
                    if (slot < 0) continue
                    val us = ((System.nanoTime() - start) / 1000).toInt().coerceAtLeast(1)
                    codec.releaseOutputBuffer(slot, false)
                    if (info.flags and MediaCodec.BUFFER_FLAG_CODEC_CONFIG != 0) continue
                    if (info.presentationTimeUs != pts || info.size == 0) return null
                    if (i >= 2) times[i - 2] = us
                    break
                }
            }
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

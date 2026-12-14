// SPDX-License-Identifier: MIT
package com.rdp.sync.scrcpy.player

import android.content.ContentValues
import android.content.Context
import android.media.MediaCodec
import android.media.MediaFormat
import android.media.MediaMuxer
import android.net.Uri
import android.os.Build
import android.os.Environment
import android.os.ParcelFileDescriptor
import android.provider.MediaStore
import java.io.Closeable
import java.io.File
import java.nio.ByteBuffer
import java.text.SimpleDateFormat
import java.util.Date
import java.util.Locale

/**
 * Zero-transcode MP4 recorder writing encoded H.264/H.265/AV1 + Opus/AAC packets directly
 * to `Movies/RdpSync/RdpSync_Scrcpy_<timestamp>.mp4` via `MediaMuxer`.
 */
class ScrcpyMp4Recorder(private val context: Context) : Closeable {
    private val lock = Any()
    private var muxer: MediaMuxer? = null
    private var pfd: ParcelFileDescriptor? = null
    private var mediaUri: Uri? = null
    private var legacyFile: File? = null

    private var videoTrackIndex: Int = -1
    private var audioTrackIndex: Int = -1
    private var started: Boolean = false
    private var videoFormatPending: MediaFormat? = null
    private var audioFormatPending: MediaFormat? = null
    private var startPtsUs: Long = -1L
    private var startedWallMs: Long = 0L
    private var displayName: String = ""

    val isActive: Boolean get() = synchronized(lock) { muxer != null }

    fun durationSeconds(): Long = synchronized(lock) {
        if (startedWallMs <= 0L) 0L else ((System.currentTimeMillis() - startedWallMs) / 1000L).coerceAtLeast(0L)
    }

    fun startRecording(): String = synchronized(lock) {
        if (muxer != null) return@synchronized displayName
        val stamp = SimpleDateFormat("yyyyMMdd_HHmmss", Locale.US).format(Date())
        val name = "RdpSync_Scrcpy_$stamp.mp4"
        displayName = name
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
            val values = ContentValues().apply {
                put(MediaStore.Video.Media.DISPLAY_NAME, name)
                put(MediaStore.Video.Media.MIME_TYPE, "video/mp4")
                put(MediaStore.Video.Media.RELATIVE_PATH, "${Environment.DIRECTORY_MOVIES}/RdpSync")
                put(MediaStore.Video.Media.IS_PENDING, 1)
            }
            val uri = context.contentResolver.insert(MediaStore.Video.Media.EXTERNAL_CONTENT_URI, values)
                ?: throw IllegalStateException("Unable to create MediaStore MP4 entry")
            val descriptor = context.contentResolver.openFileDescriptor(uri, "rw")
                ?: throw IllegalStateException("Unable to open MediaStore MP4 descriptor")
            mediaUri = uri
            pfd = descriptor
            muxer = MediaMuxer(descriptor.fileDescriptor, MediaMuxer.OutputFormat.MUXER_OUTPUT_MPEG_4)
        } else {
            @Suppress("DEPRECATION")
            val dir = File(Environment.getExternalStoragePublicDirectory(Environment.DIRECTORY_MOVIES), "RdpSync")
            dir.mkdirs()
            val outFile = File(dir, name)
            legacyFile = outFile
            muxer = MediaMuxer(outFile.absolutePath, MediaMuxer.OutputFormat.MUXER_OUTPUT_MPEG_4)
        }
        startedWallMs = System.currentTimeMillis()
        startPtsUs = -1L
        videoTrackIndex = -1
        audioTrackIndex = -1
        started = false
        tryStartMuxerLocked()
        name
    }

    fun configureVideo(mime: String, width: Int, height: Int, csd0: ByteArray) = synchronized(lock) {
        val format = MediaFormat.createVideoFormat(mime, width, height)
        format.setByteBuffer("csd-0", ByteBuffer.wrap(csd0))
        videoFormatPending = format
        tryStartMuxerLocked()
    }

    fun configureAudio(mime: String, sampleRate: Int, channels: Int, csd0: ByteArray) = synchronized(lock) {
        val format = MediaFormat.createAudioFormat(mime, sampleRate, channels)
        if (csd0.isNotEmpty()) {
            format.setByteBuffer("csd-0", ByteBuffer.wrap(csd0))
        }
        audioFormatPending = format
        tryStartMuxerLocked()
    }

    fun writeVideoFrame(data: ByteArray, ptsUs: Long, isKeyFrame: Boolean) = synchronized(lock) {
        val m = muxer ?: return@synchronized
        if (!started || videoTrackIndex < 0) return@synchronized
        if (startPtsUs < 0L) {
            if (!isKeyFrame) return@synchronized
            startPtsUs = ptsUs
        }
        val relPts = (ptsUs - startPtsUs).coerceAtLeast(0L)
        val info = MediaCodec.BufferInfo().apply {
            offset = 0
            size = data.size
            presentationTimeUs = relPts
            flags = if (isKeyFrame) MediaCodec.BUFFER_FLAG_KEY_FRAME else 0
        }
        runCatching { m.writeSampleData(videoTrackIndex, ByteBuffer.wrap(data), info) }
    }

    fun writeAudioFrame(data: ByteArray, ptsUs: Long) = synchronized(lock) {
        val m = muxer ?: return@synchronized
        if (!started || audioTrackIndex < 0 || startPtsUs < 0L) return@synchronized
        val relPts = (ptsUs - startPtsUs).coerceAtLeast(0L)
        val info = MediaCodec.BufferInfo().apply {
            offset = 0
            size = data.size
            presentationTimeUs = relPts
            flags = 0
        }
        runCatching { m.writeSampleData(audioTrackIndex, ByteBuffer.wrap(data), info) }
    }

    private fun tryStartMuxerLocked() {
        val m = muxer ?: return
        if (started) return
        val vf = videoFormatPending ?: return
        try {
            videoTrackIndex = m.addTrack(vf)
            audioFormatPending?.let { af ->
                runCatching { audioTrackIndex = m.addTrack(af) }
            }
            m.start()
            started = true
        } catch (_: Exception) {
            // Wait until valid config arrives
        }
    }

    fun stopRecording(): String? = synchronized(lock) {
        val name = displayName.ifBlank { null }
        val m = muxer
        muxer = null
        if (m != null) {
            if (started) {
                runCatching { m.stop() }
            }
            runCatching { m.release() }
        }
        started = false
        videoTrackIndex = -1
        audioTrackIndex = -1
        startedWallMs = 0L
        startPtsUs = -1L

        runCatching { pfd?.close() }
        pfd = null

        val uri = mediaUri
        mediaUri = null
        if (uri != null && Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
            val done = ContentValues().apply { put(MediaStore.Video.Media.IS_PENDING, 0) }
            runCatching { context.contentResolver.update(uri, done, null, null) }
        }
        legacyFile = null
        name
    }

    override fun close() {
        stopRecording()
    }
}

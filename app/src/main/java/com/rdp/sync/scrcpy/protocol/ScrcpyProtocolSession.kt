// SPDX-License-Identifier: MIT
package com.rdp.sync.scrcpy.protocol

import com.rdp.sync.network.scrcpy.ScrcpyAudioCodec
import com.rdp.sync.network.scrcpy.ScrcpyConnectionMode
import com.rdp.sync.network.scrcpy.ScrcpyProfile
import com.rdp.sync.scrcpy.adb.AdbClient
import com.rdp.sync.scrcpy.adb.AdbStream
import java.io.Closeable
import java.io.EOFException
import java.io.IOException
import java.io.InputStream
import java.nio.ByteBuffer
import java.nio.ByteOrder

object ScrcpyCodecIds {
    // Video
    const val H264 = 0x68323634 // "h264"
    const val H265 = 0x68323635 // "h265"
    const val AV1 = 0x00617631  // "\0av1"

    // Audio
    const val OPUS = 0x6f707573 // "opus"
    const val AAC = 0x00616163  // "\0aac"
    const val FLAC = 0x666c6163 // "flac"
    const val RAW = 0x00726177  // "\0raw"

    // Special status codes
    const val DISABLED = 0
    const val ERROR = 1

    fun nameOf(codecId: Int): String = when (codecId) {
        H264 -> "h264"
        H265 -> "h265"
        AV1 -> "av1"
        OPUS -> "opus"
        AAC -> "aac"
        FLAC -> "flac"
        RAW -> "raw"
        DISABLED -> "disabled"
        ERROR -> "error"
        else -> "0x${codecId.toUInt().toString(16)}"
    }
}

/**
 * Decoded `scrcpy-server v5.1` media stream packet.
 */
sealed class ScrcpyPacket {
    /**
     * v5.1 Session Change Header (12 bytes total, NO trailing payload):
     * - int32 flags (bit 31 = PACKET_FLAG_SESSION; bit 0 = isClientResize)
     * - int32 width
     * - int32 height
     */
    data class Session(
        val flags: Int,
        val isClientResize: Boolean,
        val width: Int,
        val height: Int,
    ) : ScrcpyPacket()

    data class Config(val data: ByteArray) : ScrcpyPacket() {
        override fun equals(other: Any?): Boolean = other is Config && data.contentEquals(other.data)
        override fun hashCode(): Int = data.contentHashCode()
    }

    data class Frame(
        val ptsUs: Long,
        val isKeyFrame: Boolean,
        val data: ByteArray,
    ) : ScrcpyPacket() {
        override fun equals(other: Any?): Boolean =
            other is Frame && ptsUs == other.ptsUs && isKeyFrame == other.isKeyFrame && data.contentEquals(other.data)
        override fun hashCode(): Int = 31 * (31 * ptsUs.hashCode() + isKeyFrame.hashCode()) + data.contentHashCode()
    }
}

/**
 * Parses `scrcpy-server v5.1` 12-byte big-endian frame/session/config headers and payloads.
 */
class ScrcpyPacketReader(private val input: InputStream) {
    private val headerBuf = ByteArray(12)

    fun readNext(): ScrcpyPacket? {
        if (!readFullyOrEof(headerBuf)) return null
        val buf = ByteBuffer.wrap(headerBuf).order(ByteOrder.BIG_ENDIAN)
        val ptsAndFlags = buf.long
        val sizeOrHeight = buf.int

        if ((ptsAndFlags and PACKET_FLAG_SESSION) != 0L) {
            // v5.1: NO payload! Reinterpret the 12 header bytes as (int32 flags, int32 width, int32 height).
            val hBuf = ByteBuffer.wrap(headerBuf).order(ByteOrder.BIG_ENDIAN)
            val flags = hBuf.int
            val width = hBuf.int
            val height = hBuf.int
            val isClientResize = (flags and SESSION_FLAG_CLIENT_RESIZE) != 0
            return ScrcpyPacket.Session(flags = flags, isClientResize = isClientResize, width = width, height = height)
        }

        if (sizeOrHeight < 0 || sizeOrHeight > MAX_PACKET_BYTES) {
            throw IOException("Invalid scrcpy packet size: $sizeOrHeight")
        }
        val payload = ByteArray(sizeOrHeight)
        readFullyExact(payload)

        if ((ptsAndFlags and PACKET_FLAG_CONFIG) != 0L) {
            return ScrcpyPacket.Config(payload)
        }
        val isKeyFrame = (ptsAndFlags and PACKET_FLAG_KEY_FRAME) != 0L
        val ptsUs = ptsAndFlags and FLAGS_MASK.inv()
        return ScrcpyPacket.Frame(ptsUs = ptsUs, isKeyFrame = isKeyFrame, data = payload)
    }

    private fun readFullyOrEof(buf: ByteArray): Boolean {
        var pos = 0
        while (pos < buf.size) {
            val n = input.read(buf, pos, buf.size - pos)
            if (n < 0) {
                if (pos == 0) return false
                throw EOFException("Truncated scrcpy packet header ($pos/${buf.size} bytes)")
            }
            pos += n
        }
        return true
    }

    private fun readFullyExact(buf: ByteArray) {
        var pos = 0
        while (pos < buf.size) {
            val n = input.read(buf, pos, buf.size - pos)
            if (n < 0) throw EOFException("Truncated scrcpy packet payload ($pos/${buf.size} bytes)")
            pos += n
        }
    }

    companion object {
        const val PACKET_FLAG_SESSION: Long = 1L shl 63
        const val PACKET_FLAG_CONFIG: Long = 1L shl 62
        const val PACKET_FLAG_KEY_FRAME: Long = 1L shl 61
        const val FLAGS_MASK: Long = 7L shl 61
        const val SESSION_FLAG_CLIENT_RESIZE: Int = 1
        const val MAX_PACKET_BYTES: Int = 16 * 1024 * 1024
    }
}

/**
 * Active `scrcpy-server v5.1` wire session managing the server shell process and
 * Video / Audio / Control `localabstract:scrcpy_<scid>` sockets.
 */
class ScrcpyProtocolSession private constructor(
    val scid: String,
    val deviceName: String,
    val videoCodecId: Int,
    val audioCodecId: Int,
    val audioDegraded: Boolean,
    private val serverShellStream: AdbStream,
    val videoStream: AdbStream,
    val audioStream: AdbStream?,
    val controlStream: AdbStream?,
) : Closeable {
    val pressure = ScrcpyStreamPressure()
    val videoReader: ScrcpyPacketReader = ScrcpyPacketReader(videoStream.inputStream)
    val audioReader: ScrcpyPacketReader? = audioStream?.let { ScrcpyPacketReader(it.inputStream) }
    val controlWriter: ScrcpyControlWriter? = controlStream?.let { ScrcpyControlWriter(it.outputStream) }
    val deviceMessageReader: ScrcpyDeviceMessageReader? = controlStream?.let { ScrcpyDeviceMessageReader(it.inputStream) }

    private val shellLogLock = Any()
    private val shellLogRing = ByteArray(SHELL_LOG_RING_BYTES)
    private var shellLogPos = 0
    private var shellLogCount = 0

    // Continuously drain serverShellStream so ADB's multiplexer reader thread never stalls on a full readQueue.
    private val shellDrainThread: Thread = Thread({
        val buf = ByteArray(4096)
        try {
            val input = serverShellStream.inputStream
            while (true) {
                val n = input.read(buf)
                if (n < 0) break
                if (n > 0) {
                    synchronized(shellLogLock) {
                        var srcOff = 0
                        var rem = n
                        while (rem > 0) {
                            val chunk = minOf(rem, SHELL_LOG_RING_BYTES - shellLogPos)
                            System.arraycopy(buf, srcOff, shellLogRing, shellLogPos, chunk)
                            shellLogPos = (shellLogPos + chunk) % SHELL_LOG_RING_BYTES
                            shellLogCount = minOf(SHELL_LOG_RING_BYTES, shellLogCount + chunk)
                            srcOff += chunk
                            rem -= chunk
                        }
                    }
                }
            }
        } catch (_: Exception) {
            // Stream closed on teardown
        }
    }, "scrcpy-shell-drain").apply {
        isDaemon = true
        start()
    }

    fun recentServerLog(): String = synchronized(shellLogLock) {
        if (shellLogCount == 0) return ""
        val out = ByteArray(shellLogCount)
        val start = if (shellLogCount < SHELL_LOG_RING_BYTES) 0 else shellLogPos
        val firstPart = minOf(shellLogCount, SHELL_LOG_RING_BYTES - start)
        System.arraycopy(shellLogRing, start, out, 0, firstPart)
        if (firstPart < shellLogCount) {
            System.arraycopy(shellLogRing, 0, out, firstPart, shellLogCount - firstPart)
        }
        out.toString(Charsets.UTF_8)
    }

    override fun close() {
        runCatching { controlStream?.close() }
        runCatching { audioStream?.close() }
        runCatching { videoStream.close() }
        runCatching { serverShellStream.close() }
        runCatching { shellDrainThread.interrupt() }
    }

    companion object {
        const val DEVICE_NAME_BYTES = 64
        const val SHELL_LOG_RING_BYTES = 4096

        private class AudioEncoderFatalException : IOException("scrcpy audio encoder reported fatal error (codecId=1)")

        fun start(
            adbClient: AdbClient,
            profile: ScrcpyProfile,
            scid: String = ScrcpyServerOptions.generateScid(),
            controlEnabled: Boolean = true,
            connectTimeoutMs: Long = 4_000L,
            serverPath: String = ScrcpyServerOptions.REMOTE_SERVER_PATH,
            budget: ScrcpyVideoBudget? = null,
        ): ScrcpyProtocolSession {
            return try {
                startOnce(
                    adbClient = adbClient,
                    profile = profile,
                    scid = scid,
                    controlEnabled = controlEnabled,
                    connectTimeoutMs = connectTimeoutMs,
                    serverPath = serverPath, budget = budget,
                    forceAudioDegraded = false,
                )
            } catch (ex: AudioEncoderFatalException) {
                if (!profile.audioEnabled) throw ex
                // Devices without an Opus/AAC encoder (e.g., Redroid containers) emit audio codecId=1.
                // Retry once with universal RAW PCM, then degrade cleanly to video-only if audio HAL fails.
                if (profile.audioCodec != ScrcpyAudioCodec.RAW) {
                    try {
                        return startOnce(
                            adbClient = adbClient,
                            profile = profile.copy(audioCodec = ScrcpyAudioCodec.RAW),
                            scid = ScrcpyServerOptions.generateScid(),
                            controlEnabled = controlEnabled,
                            connectTimeoutMs = connectTimeoutMs,
                            serverPath = serverPath, budget = budget,
                            forceAudioDegraded = false,
                        )
                    } catch (_: AudioEncoderFatalException) {
                        // Fall through to video-only mode
                    }
                }
                startOnce(
                    adbClient = adbClient,
                    profile = profile.copy(audioEnabled = false),
                    scid = ScrcpyServerOptions.generateScid(),
                    controlEnabled = controlEnabled,
                    connectTimeoutMs = connectTimeoutMs,
                    serverPath = serverPath, budget = budget,
                    forceAudioDegraded = true,
                )
            }
        }

        private fun startOnce(
            adbClient: AdbClient,
            profile: ScrcpyProfile,
            scid: String,
            controlEnabled: Boolean,
            connectTimeoutMs: Long,
            serverPath: String,
            forceAudioDegraded: Boolean,
            budget: ScrcpyVideoBudget?,
        ): ScrcpyProtocolSession {
            val launchCmd = ScrcpyServerOptions.buildLaunchCommand(
                profile = profile,
                scid = scid,
                controlEnabled = controlEnabled,
                serverPath = serverPath,
            )
            val shellStream = adbClient.openShell(launchCmd)
            var videoStream: AdbStream? = null
            var audioStream: AdbStream? = null
            var controlStream: AdbStream? = null
            try {
                val socketName = "scrcpy_$scid"
                // 1. Connect Video socket and consume the 1-byte tunnel_forward dummy byte
                val credit = ScrcpyStreamPressure.videoCredit(
                    ScrcpyServerOptions.effectiveVideoBitRate(profile), adbClient.lastOpenRttMs,
                )
                val opening = budget?.opening ?: ScrcpyStreamPressure.openingVideoCredit(
                    credit, serverPath != ScrcpyServerOptions.REMOTE_SERVER_PATH,
                    profile.connectionMode == ScrcpyConnectionMode.SSH_TUNNEL,
                )
                videoStream = connectWithBackoff(adbClient, socketName, connectTimeoutMs, receiveCredit = opening)
                videoStream.limitVideoCredit(budget?.current ?: credit)
                videoStream.readTimeoutMs = maxOf(8_000L, connectTimeoutMs)
                val dummy = videoStream.inputStream.read()
                if (dummy != 0) throw IOException("Expected scrcpy dummy byte 0x00, got $dummy")

                // 2. Connect Audio socket (if enabled) before reading device/codec metadata
                if (profile.audioEnabled) {
                    val audioCredit = if (profile.audioCodec == ScrcpyAudioCodec.RAW) 96 * 1024
                        else ScrcpyStreamPressure.audioCredit(profile.audioBitRate, adbClient.lastOpenRttMs)
                    audioStream = connectWithBackoff(adbClient, socketName, connectTimeoutMs, receiveCredit = audioCredit)
                }

                // 3. Connect Control socket (if enabled) with pipelined writes enabled for zero-stall touch drag
                if (controlEnabled) {
                    controlStream = connectWithBackoff(adbClient, socketName, connectTimeoutMs, pipelinedWrites = true)
                }

                // 4. Read 64-byte device name + 4-byte Video codec header on the first socket
                val nameBytes = ByteArray(DEVICE_NAME_BYTES)
                videoStream.readFully(nameBytes)
                val deviceName = decodeNullPaddedUtf8(nameBytes)
                val videoCodecId = readIntBE(videoStream.inputStream)
                if (videoCodecId == ScrcpyCodecIds.DISABLED || videoCodecId == ScrcpyCodecIds.ERROR) {
                    throw IOException("scrcpy video stream failed to initialize (codecId=$videoCodecId)")
                }

                // 5. Read Audio codec header (4B BE); codecId == 0 degrades cleanly, codecId == 1 triggers RAW/video-only retry.
                var audioCodecId = ScrcpyCodecIds.DISABLED
                var audioDegraded = forceAudioDegraded
                if (audioStream != null) {
                    audioStream.readTimeoutMs = maxOf(8_000L, connectTimeoutMs)
                    audioCodecId = readIntBE(audioStream.inputStream)
                    audioStream.readTimeoutMs = 0L
                    if (audioCodecId == ScrcpyCodecIds.DISABLED) {
                        audioDegraded = true
                        runCatching { audioStream.close() }
                        audioStream = null
                    } else if (audioCodecId == ScrcpyCodecIds.ERROR) {
                        runCatching { audioStream.close() }
                        audioStream = null
                        throw AudioEncoderFatalException()
                    }
                }

                videoStream.readTimeoutMs = 0L
                return ScrcpyProtocolSession(
                    scid = scid,
                    deviceName = deviceName,
                    videoCodecId = videoCodecId,
                    audioCodecId = audioCodecId,
                    audioDegraded = audioDegraded,
                    serverShellStream = shellStream,
                    videoStream = videoStream,
                    audioStream = audioStream,
                    controlStream = controlStream,
                )
            } catch (ex: Exception) {
                runCatching { controlStream?.close() }
                runCatching { audioStream?.close() }
                runCatching { videoStream?.close() }
                runCatching { shellStream.close() }
                throw ex
            }
        }

        private fun connectWithBackoff(
            adbClient: AdbClient,
            socketName: String,
            timeoutMs: Long,
            pipelinedWrites: Boolean = false,
            receiveCredit: Int = com.rdp.sync.scrcpy.adb.AdbProtocol.INITIAL_DELAYED_ACK_BYTES,
        ): AdbStream {
            val deadline = System.nanoTime() + timeoutMs * 1_000_000L
            var delayMs = 50L
            var lastError: Exception? = null
            while (true) {
                try {
                    return adbClient.openStream("localabstract:$socketName", timeoutMs, pipelinedWrites, receiveCredit)
                } catch (ex: Exception) {
                    lastError = ex
                    if (System.nanoTime() >= deadline) {
                        throw IOException("Timed out connecting to localabstract:$socketName", lastError)
                    }
                    Thread.sleep(delayMs)
                    delayMs = minOf(delayMs + 50L, 200L)
                }
            }
        }

        private fun readIntBE(input: InputStream): Int {
            val buf = ByteArray(4)
            var pos = 0
            while (pos < 4) {
                val n = input.read(buf, pos, 4 - pos)
                if (n < 0) throw EOFException("Stream closed reading 4-byte codec header")
                pos += n
            }
            return ByteBuffer.wrap(buf).order(ByteOrder.BIG_ENDIAN).int
        }

        private fun decodeNullPaddedUtf8(bytes: ByteArray): String {
            var end = bytes.indexOf(0)
            if (end < 0) end = bytes.size
            return bytes.copyOfRange(0, end).toString(Charsets.UTF_8)
        }
    }
}

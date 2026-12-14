// SPDX-License-Identifier: MIT
package com.rdp.sync.scrcpy.adb

import java.io.ByteArrayOutputStream
import java.io.Closeable
import java.io.EOFException
import java.io.IOException
import java.io.InputStream
import java.io.OutputStream
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.util.ArrayDeque
import java.util.concurrent.ArrayBlockingQueue
import java.util.concurrent.CompletableFuture
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicInteger

object AdbProtocol {
    const val HEADER_BYTES = 24
    const val A_SYNC = 0x434e5953
    const val A_CNXN = 0x4e584e43
    const val A_OPEN = 0x4e45504f
    const val A_OKAY = 0x59414b4f
    const val A_CLSE = 0x45534c43
    const val A_WRTE = 0x45545257
    const val A_AUTH = 0x48545541

    const val A_VERSION = 0x01000001
    const val DEFAULT_MAX_DATA = 1024 * 1024
    const val MAX_ACCEPTED_PAYLOAD = 4 * 1024 * 1024
    const val INITIAL_DELAYED_ACK_BYTES = 16 * 1024 * 1024
    const val MAX_PIPELINED_WRITES = 32
    const val MAX_PIPELINED_BYTES = 32 * 1024

    const val AUTH_TOKEN = 1
    const val AUTH_SIGNATURE = 2
    const val AUTH_RSAPUBLICKEY = 3

    const val DEFAULT_BANNER =
        "host::features=shell_v2,cmd,stat_v2,ls_v2,fixed_push_mkdir,apex,abb,sendrecv_v2,delayed_ack"

    data class ParsedHeader(
        val command: Int,
        val arg0: Int,
        val arg1: Int,
        val dataLength: Int,
        val dataCrc32: Int,
        val magic: Int,
    )

    fun checksum(data: ByteArray): Int {
        var sum = 0
        for (b in data) {
            sum += b.toInt() and 0xFF
        }
        return sum
    }

    fun parseHeader(bytes: ByteArray): ParsedHeader {
        require(bytes.size == HEADER_BYTES)
        val buf = ByteBuffer.wrap(bytes).order(ByteOrder.LITTLE_ENDIAN)
        val command = buf.int
        val arg0 = buf.int
        val arg1 = buf.int
        val dataLength = buf.int
        val dataCrc32 = buf.int
        val magic = buf.int
        if (magic != (command xor -1)) {
            throw IOException("Invalid ADB packet magic: cmd=0x${command.toUInt().toString(16)} magic=0x${magic.toUInt().toString(16)}")
        }
        if (dataLength < 0 || dataLength > MAX_ACCEPTED_PAYLOAD) {
            throw IOException("Invalid ADB payload length: $dataLength")
        }
        return ParsedHeader(command, arg0, arg1, dataLength, dataCrc32, magic)
    }

    fun bannerSupportsFeature(banner: String, feature: String): Boolean {
        val idx = banner.indexOf("features=")
        if (idx < 0) return false
        val rest = banner.substring(idx + "features=".length)
        val endIdx = rest.indexOfFirst { it == ';' || it == ':' || it.isWhitespace() || it == '\u0000' }
        val featureList = if (endIdx >= 0) rest.substring(0, endIdx) else rest
        return featureList.split(',').any { it.trim() == feature }
    }

    fun encodeInt32LE(value: Int): ByteArray =
        ByteBuffer.allocate(4).order(ByteOrder.LITTLE_ENDIAN).putInt(value).array()

    fun decodeInt32LE(data: ByteArray): Int =
        ByteBuffer.wrap(data, 0, 4).order(ByteOrder.LITTLE_ENDIAN).int
}

class AdbMessage(
    val command: Int,
    val arg0: Int,
    val arg1: Int,
    val data: ByteArray = ByteArray(0),
) {
    fun encodeHeader(): ByteArray {
        val buf = ByteBuffer.allocate(AdbProtocol.HEADER_BYTES).order(ByteOrder.LITTLE_ENDIAN)
        buf.putInt(command)
        buf.putInt(arg0)
        buf.putInt(arg1)
        buf.putInt(data.size)
        buf.putInt(AdbProtocol.checksum(data))
        buf.putInt(command xor -1)
        return buf.array()
    }
}

/**
 * Pure Kotlin ADB protocol client supporting RSA authentication, large maxdata (256 KiB - 1 MiB),
 * ADB `delayed_ack` sliding-window flow control, bounded pipelined control writes on legacy `adbd`,
 * accurate 1-RTT open/write latency tracking, and full concurrent stream multiplexing.
 */
class AdbClient(
    private val transport: AdbTransport,
    private val keyPair: AdbKeyPair,
    private val requestedMaxData: Int = AdbProtocol.DEFAULT_MAX_DATA,
    private val connectTimeoutMs: Long = 30_000L,
) : Closeable {
    private val nextLocalId = AtomicInteger(1)
    private val streams = ConcurrentHashMap<Int, AdbStream>()
    private val closed = AtomicBoolean(false)

    @Volatile
    var peerMaxData: Int = requestedMaxData
        private set

    @Volatile
    var deviceBanner: String = ""
        private set

    @Volatile
    var peerSupportsDelayedAck: Boolean = false
        private set

    @Volatile
    var lastOpenRttMs: Long = -1L
        private set

    private var readerThread: Thread? = null

    /**
     * Performs the ADB CNXN/AUTH handshake and launches the background multiplexer reader thread.
     */
    fun connect(
        banner: String = AdbProtocol.DEFAULT_BANNER,
        onAwaitingDeviceAuth: (() -> Unit)? = null,
    ): String {
        val cnxnBytes = (banner + "\u0000").toByteArray(Charsets.UTF_8)
        transport.writeMessage(AdbMessage(AdbProtocol.A_CNXN, AdbProtocol.A_VERSION, requestedMaxData, cnxnBytes))

        var sentSignature = false
        var sentPublicKey = false
        while (true) {
            val msg = transport.readMessage()
            when (msg.command) {
                AdbProtocol.A_CNXN -> {
                    peerMaxData = minOf(requestedMaxData, maxOf(4096, msg.arg1))
                    deviceBanner = msg.data.toString(Charsets.UTF_8).trimEnd('\u0000')
                    peerSupportsDelayedAck = AdbProtocol.bannerSupportsFeature(deviceBanner, "delayed_ack")
                    startReaderLoop()
                    return deviceBanner
                }
                AdbProtocol.A_AUTH -> {
                    if (msg.arg0 != AdbProtocol.AUTH_TOKEN) {
                        throw IOException("Unexpected ADB AUTH type from device: ${msg.arg0}")
                    }
                    if (!sentSignature) {
                        sentSignature = true
                        val sig = keyPair.signAuthToken(msg.data)
                        transport.writeMessage(AdbMessage(AdbProtocol.A_AUTH, AdbProtocol.AUTH_SIGNATURE, 0, sig))
                    } else if (!sentPublicKey) {
                        sentPublicKey = true
                        onAwaitingDeviceAuth?.invoke()
                        val pub = keyPair.adbPublicKeyPayload()
                        transport.writeMessage(AdbMessage(AdbProtocol.A_AUTH, AdbProtocol.AUTH_RSAPUBLICKEY, 0, pub))
                    } else {
                        throw IOException("ADB authentication rejected by device")
                    }
                }
                else -> throw IOException("Unexpected ADB message during handshake: 0x${msg.command.toUInt().toString(16)}")
            }
        }
    }

    fun openStream(
        destination: String,
        timeoutMs: Long = connectTimeoutMs,
        pipelinedWrites: Boolean = false,
    ): AdbStream {
        check(!closed.get()) { "AdbClient is closed" }
        val localId = nextLocalId.getAndIncrement()
        val useDelayedAck = peerSupportsDelayedAck
        val stream = AdbStream(
            client = this,
            localId = localId,
            delayedAckNegotiated = useDelayedAck,
            pipelinedWrites = pipelinedWrites,
        )
        streams[localId] = stream
        val payload = (destination + "\u0000").toByteArray(Charsets.UTF_8)
        val openArg1 = if (useDelayedAck) AdbProtocol.INITIAL_DELAYED_ACK_BYTES else 0
        try {
            val t0 = System.nanoTime()
            transport.writeMessage(AdbMessage(AdbProtocol.A_OPEN, localId, openArg1, payload))
            stream.awaitOpen(timeoutMs)
            lastOpenRttMs = ((System.nanoTime() - t0) / 1_000_000L).coerceAtLeast(1L)
            return stream
        } catch (ex: Exception) {
            streams.remove(localId)
            stream.markClosedLocally()
            throw ex
        }
    }

    fun openShell(command: String): AdbStream = openStream("shell:$command")

    fun execShell(command: String, timeoutMs: Long = connectTimeoutMs): String {
        openShell(command).use { stream ->
            val out = ByteArrayOutputStream()
            val buf = ByteArray(16 * 1024)
            while (true) {
                val n = stream.inputStream.read(buf)
                if (n < 0) break
                if (n > 0) out.write(buf, 0, n)
            }
            return out.toString(Charsets.UTF_8.name())
        }
    }

    fun openLocalAbstract(socketName: String, pipelinedWrites: Boolean = false): AdbStream =
        openStream("localabstract:$socketName", pipelinedWrites = pipelinedWrites)

    fun enableTcpIp(port: Int = 5555): String {
        require(port in 1..65535)
        openStream("tcpip:$port").use { stream ->
            return stream.inputStream.readBytes().toString(Charsets.UTF_8)
        }
    }

    internal fun sendWrite(localId: Int, remoteId: Int, data: ByteArray) {
        transport.writeMessage(AdbMessage(AdbProtocol.A_WRTE, localId, remoteId, data))
    }

    internal fun sendOkay(localId: Int, remoteId: Int, data: ByteArray = ByteArray(0)) {
        transport.writeMessage(AdbMessage(AdbProtocol.A_OKAY, localId, remoteId, data))
    }

    internal fun sendClose(localId: Int, remoteId: Int) {
        streams.remove(localId)
        if (!closed.get()) {
            runCatching {
                transport.writeMessage(AdbMessage(AdbProtocol.A_CLSE, localId, remoteId))
            }
        }
    }

    private fun startReaderLoop() {
        val thread = Thread({
            try {
                while (!closed.get()) {
                    val msg = transport.readMessage()
                    dispatch(msg)
                }
            } catch (_: Exception) {
                closeAllStreams()
            }
        }, "rdpsync-adb-mux")
        thread.isDaemon = true
        readerThread = thread
        thread.start()
    }

    private fun dispatch(msg: AdbMessage) {
        when (msg.command) {
            AdbProtocol.A_OKAY -> {
                val remoteId = msg.arg0
                val localId = msg.arg1
                streams[localId]?.onOkay(remoteId, msg.data)
            }
            AdbProtocol.A_WRTE -> {
                val remoteId = msg.arg0
                val localId = msg.arg1
                val stream = streams[localId]
                if (stream != null) {
                    stream.onWrite(msg.data)
                    val ackPayload = if (stream.delayedAckActive) {
                        AdbProtocol.encodeInt32LE(msg.data.size)
                    } else {
                        ByteArray(0)
                    }
                    sendOkay(localId, remoteId, ackPayload)
                } else {
                    runCatching { transport.writeMessage(AdbMessage(AdbProtocol.A_CLSE, 0, remoteId)) }
                }
            }
            AdbProtocol.A_CLSE -> {
                val localId = msg.arg1
                val stream = streams.remove(localId)
                stream?.onRemoteClose()
            }
        }
    }

    private fun closeAllStreams() {
        val snapshot = streams.values.toList()
        streams.clear()
        snapshot.forEach { it.onRemoteClose() }
    }

    override fun close() {
        if (!closed.compareAndSet(false, true)) return
        closeAllStreams()
        runCatching { transport.close() }
        readerThread?.interrupt()
    }
}

class AdbStream internal constructor(
    private val client: AdbClient,
    val localId: Int,
    private val delayedAckNegotiated: Boolean = false,
    private val pipelinedWrites: Boolean = false,
) : Closeable {
    @Volatile
    var remoteId: Int = 0
        private set

    @Volatile
    var delayedAckActive: Boolean = false
        private set

    @Volatile
    var lastWriteRttMs: Long = -1L
        private set

    @Volatile
    var ewmaWriteRttMs: Long = -1L
        private set

    private class PendingWrite(val sentNs: Long, var remainingBytes: Int)

    private val openFuture = CompletableFuture<Int>()
    private val writeLock = Object()
    private var availableSendBytes: Long = 0L
    private var inFlightPackets: Int = 0
    private var inFlightBytes: Int = 0
    private val pendingWrites = ArrayDeque<PendingWrite>()

    private val readQueue = ArrayBlockingQueue<ByteArray>(512)
    private val remoteClosed = AtomicBoolean(false)
    private val localClosed = AtomicBoolean(false)

    private val eofSentinel = ByteArray(0)

    val inputStream: InputStream = object : InputStream() {
        private var current: ByteArray? = null
        private var offset: Int = 0

        override fun read(): Int {
            val one = ByteArray(1)
            val n = read(one, 0, 1)
            return if (n < 0) -1 else one[0].toInt() and 0xFF
        }

        override fun read(b: ByteArray, off: Int, len: Int): Int {
            if (len == 0) return 0
            while (current == null || offset >= current!!.size) {
                val next = try {
                    readQueue.take()
                } catch (_: InterruptedException) {
                    Thread.currentThread().interrupt()
                    return -1
                }
                if (next === eofSentinel) {
                    // Put back so subsequent reads also observe EOF immediately.
                    readQueue.offer(eofSentinel)
                    return -1
                }
                current = next
                offset = 0
            }
            val avail = current!!.size - offset
            val toCopy = minOf(len, avail)
            System.arraycopy(current!!, offset, b, off, toCopy)
            offset += toCopy
            return toCopy
        }
    }

    val outputStream: OutputStream = object : OutputStream() {
        override fun write(b: Int) {
            write(byteArrayOf(b.toByte()), 0, 1)
        }

        override fun write(b: ByteArray, off: Int, len: Int) {
            if (len == 0) return
            if (localClosed.get() || remoteClosed.get()) throw IOException("ADB stream is closed")
            val maxChunk = client.peerMaxData
            var pos = 0
            while (pos < len) {
                val chunkSize = minOf(len - pos, maxChunk)
                val chunk = b.copyOfRange(off + pos, off + pos + chunkSize)
                acquireSendCredit(chunkSize)
                client.sendWrite(localId, remoteId, chunk)
                pos += chunkSize
            }
        }

        override fun flush() {
            // Each WRTE is flushed immediately on the underlying transport.
        }
    }

    private fun acquireSendCredit(chunkSize: Int) {
        val deadlineMs = System.currentTimeMillis() + 30_000L
        synchronized(writeLock) {
            while (!localClosed.get() && !remoteClosed.get()) {
                val canSend = if (delayedAckActive) {
                    availableSendBytes >= chunkSize.toLong()
                } else if (pipelinedWrites) {
                    inFlightPackets < AdbProtocol.MAX_PIPELINED_WRITES &&
                        (inFlightPackets == 0 || inFlightBytes + chunkSize <= AdbProtocol.MAX_PIPELINED_BYTES)
                } else {
                    inFlightPackets == 0
                }
                if (canSend) {
                    if (delayedAckActive) {
                        availableSendBytes -= chunkSize.toLong()
                    } else {
                        inFlightPackets++
                        inFlightBytes += chunkSize
                    }
                    pendingWrites.addLast(PendingWrite(System.nanoTime(), chunkSize))
                    return
                }
                val remMs = deadlineMs - System.currentTimeMillis()
                if (remMs <= 0L) {
                    throw IOException("Timed out waiting for ADB OKAY credit")
                }
                try {
                    writeLock.wait(remMs)
                } catch (_: InterruptedException) {
                    Thread.currentThread().interrupt()
                    throw IOException("Interrupted waiting for ADB OKAY")
                }
            }
            throw IOException("ADB stream closed before write acknowledgement")
        }
    }

    fun readFully(buf: ByteArray, off: Int = 0, len: Int = buf.size) {
        var pos = 0
        while (pos < len) {
            val n = inputStream.read(buf, off + pos, len - pos)
            if (n < 0) throw EOFException("ADB stream reached EOF after $pos/$len bytes")
            pos += n
        }
    }

    internal fun awaitOpen(timeoutMs: Long) {
        try {
            remoteId = openFuture.get(timeoutMs, TimeUnit.MILLISECONDS)
        } catch (ex: Exception) {
            throw IOException("Failed to open ADB stream", ex)
        }
    }

    internal fun onOkay(peerRemoteId: Int, data: ByteArray = ByteArray(0)) {
        synchronized(writeLock) {
            if (!openFuture.isDone) {
                remoteId = peerRemoteId
                if (delayedAckNegotiated && data.size == 4) {
                    val initialBytes = AdbProtocol.decodeInt32LE(data)
                    if (initialBytes > 0) {
                        delayedAckActive = true
                        availableSendBytes = initialBytes.toLong()
                    }
                }
                openFuture.complete(peerRemoteId)
                writeLock.notifyAll()
                return
            }

            val nowNs = System.nanoTime()
            if (delayedAckActive) {
                val acked = if (data.size >= 4) AdbProtocol.decodeInt32LE(data) else 0
                if (acked > 0) {
                    availableSendBytes += acked.toLong()
                    var remaining = acked
                    var latestRtt: Long? = null
                    while (pendingWrites.isNotEmpty() && remaining > 0) {
                        val head = pendingWrites.peekFirst()
                        if (head.remainingBytes <= remaining) {
                            pendingWrites.pollFirst()
                            remaining -= head.remainingBytes
                            latestRtt = ((nowNs - head.sentNs) / 1_000_000L).coerceAtLeast(1L)
                        } else {
                            head.remainingBytes -= remaining
                            remaining = 0
                        }
                    }
                    if (latestRtt != null) {
                        lastWriteRttMs = latestRtt
                        val prev = ewmaWriteRttMs
                        ewmaWriteRttMs = if (prev < 0L) latestRtt else ((prev * 3L + latestRtt) / 4L)
                    }
                }
            } else {
                val pending = pendingWrites.pollFirst()
                if (pending != null) {
                    val rttMs = ((nowNs - pending.sentNs) / 1_000_000L).coerceAtLeast(1L)
                    lastWriteRttMs = rttMs
                    val prev = ewmaWriteRttMs
                    ewmaWriteRttMs = if (prev < 0L) rttMs else ((prev * 3L + rttMs) / 4L)
                    inFlightBytes = (inFlightBytes - pending.remainingBytes).coerceAtLeast(0)
                }
                if (inFlightPackets > 0) {
                    inFlightPackets--
                }
            }
            writeLock.notifyAll()
        }
    }

    internal fun onWrite(data: ByteArray) {
        if (data.isEmpty()) return
        try {
            readQueue.put(data)
        } catch (_: InterruptedException) {
            Thread.currentThread().interrupt()
        }
    }

    internal fun onRemoteClose() {
        if (!remoteClosed.compareAndSet(false, true)) return
        if (!openFuture.isDone) {
            openFuture.completeExceptionally(IOException("ADB stream rejected/closed by remote"))
        }
        synchronized(writeLock) {
            writeLock.notifyAll()
        }
        readQueue.offer(eofSentinel)
    }

    internal fun markClosedLocally() {
        localClosed.set(true)
        synchronized(writeLock) {
            writeLock.notifyAll()
        }
        readQueue.offer(eofSentinel)
    }

    override fun close() {
        if (!localClosed.compareAndSet(false, true)) return
        val rid = remoteId
        synchronized(writeLock) {
            writeLock.notifyAll()
        }
        readQueue.offer(eofSentinel)
        client.sendClose(localId, rid)
    }
}

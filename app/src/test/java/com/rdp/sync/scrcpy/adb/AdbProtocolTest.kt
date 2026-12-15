// SPDX-License-Identifier: MIT
package com.rdp.sync.scrcpy.adb

import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import org.junit.rules.TemporaryFolder
import java.io.ByteArrayInputStream
import java.io.ByteArrayOutputStream
import java.io.DataInputStream
import java.io.DataOutputStream
import java.net.InetAddress
import java.net.ServerSocket
import java.net.Socket
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.Executors
import java.util.concurrent.atomic.AtomicInteger

class AdbProtocolTest {
    @get:Rule val temp = TemporaryFolder()

    @Test(timeout = 20_000)
    fun keyStorePersistsAndProducesValid524ByteAospPublicKey() {
        val dir = temp.newFolder("adb-keys")
        val store = AdbKeyStore(dir)
        val kp1 = store.getOrCreate("tester@rdpsync")
        val kp2 = store.getOrCreate("tester@rdpsync")
        assertArrayEquals(kp1.adbPublicKeyPayload(), kp2.adbPublicKeyPayload())
        val rawAosp = AdbKeyPair.encodeAospPublicKey(kp1.rsaPublicKey)
        assertEquals(524, rawAosp.size)
        val lenWords = ByteBuffer.wrap(rawAosp, 0, 4).order(ByteOrder.LITTLE_ENDIAN).int
        assertEquals(64, lenWords)
    }

    @Test(timeout = 20_000)
    fun authHandshakeShellSyncPushPullListStatAndInstallApk() {
        val mockServer = MockAdbServer(requirePublicKeyFallback = true)
        mockServer.start()
        try {
            val keyPair = AdbKeyPair.generate("unit@rdpsync")
            var prompted = false
            TcpAdbTransport("127.0.0.1", mockServer.port).use { transport ->
                AdbClient(transport, keyPair, requestedMaxData = 256 * 1024).use { client ->
                    val banner = client.connect(onAwaitingDeviceAuth = { prompted = true })
                    assertTrue(banner.startsWith("device::"))
                    assertTrue(prompted)
                    assertEquals(256 * 1024, client.peerMaxData)

                    // A hung focus query must not hold the ADB reader or other channels.
                    org.junit.Assert.assertThrows(java.net.SocketTimeoutException::class.java) {
                        client.execShell("stall-for-timeout-test", timeoutMs = 350L)
                    }
                    // Shell command
                    assertEquals("hello-adb\n", client.execShell("echo hello-adb"))

                    // Sync push / stat / pull / list
                    val sync = AdbSyncClient(client)
                    val payload = ByteArray(150_000) { (it % 251).toByte() }
                    val pushed = sync.push("/data/local/tmp/sample.bin", 0b110_100_100, ByteArrayInputStream(payload), payload.size.toLong())
                    assertEquals(payload.size.toLong(), pushed)

                    val stat = sync.stat("/data/local/tmp/sample.bin")
                    assertTrue(stat.exists)
                    assertEquals(payload.size.toLong(), stat.size)

                    val pulled = ByteArrayOutputStream()
                    val pulledSize = sync.pull("/data/local/tmp/sample.bin", pulled)
                    assertEquals(payload.size.toLong(), pulledSize)
                    assertArrayEquals(payload, pulled.toByteArray())

                    val listed = sync.list("/data/local/tmp")
                    assertTrue(listed.any { it.name == "sample.bin" && it.size == payload.size.toLong() })

                    // APK install
                    val install = sync.installApk(ByteArrayInputStream("PK\u0003\u0004fake-apk".toByteArray()))
                    assertTrue(install.success)
                    assertEquals("Success", install.output)

                    // tcpip
                    assertTrue(client.enableTcpIp(5555).contains("restarting in TCP mode"))
                }
            }
        } finally {
            mockServer.close()
        }
    }
}

/**
 * Reusable in-process mock ADB TCP daemon for JVM tests.
 */
internal class MockAdbServer(
    private val requirePublicKeyFallback: Boolean = false,
    private val localAbstractHandler: ((openOrder: Int, socketName: String, send: (ByteArray) -> Unit, receive: () -> ByteArray?) -> Unit)? = null,
) : AutoCloseable {
    private val serverSocket = ServerSocket(0, 16, InetAddress.getByName("127.0.0.1"))
    val port: Int get() = serverSocket.localPort
    private val executor = Executors.newCachedThreadPool()
    private val files = ConcurrentHashMap<String, ByteArray>()
    @Volatile
    private var running = true

    fun start() {
        executor.submit {
            while (running) {
                val sock = try { serverSocket.accept() } catch (_: Exception) { break }
                executor.submit { handleClient(sock) }
            }
        }
    }

    private fun handleClient(sock: Socket) {
        sock.use { s ->
            s.tcpNoDelay = true
            val input = DataInputStream(s.getInputStream())
            val output = DataOutputStream(s.getOutputStream())
            val writeLock = Any()

            fun writeMsg(cmd: Int, arg0: Int, arg1: Int, data: ByteArray = ByteArray(0)) = synchronized(writeLock) {
                val m = AdbMessage(cmd, arg0, arg1, data)
                output.write(m.encodeHeader())
                if (data.isNotEmpty()) output.write(data)
                output.flush()
            }

            fun readMsg(): AdbMessage {
                val hdr = ByteArray(AdbProtocol.HEADER_BYTES)
                input.readFully(hdr)
                val parsed = AdbProtocol.parseHeader(hdr)
                val data = ByteArray(parsed.dataLength).also { if (it.isNotEmpty()) input.readFully(it) }
                return AdbMessage(parsed.command, parsed.arg0, parsed.arg1, data)
            }

            val cnxn = readMsg()
            require(cnxn.command == AdbProtocol.A_CNXN)
            val token = ByteArray(20) { (it + 1).toByte() }
            writeMsg(AdbProtocol.A_AUTH, AdbProtocol.AUTH_TOKEN, 0, token)
            val sigMsg = readMsg()
            require(sigMsg.command == AdbProtocol.A_AUTH && sigMsg.arg0 == AdbProtocol.AUTH_SIGNATURE)
            if (requirePublicKeyFallback) {
                writeMsg(AdbProtocol.A_AUTH, AdbProtocol.AUTH_TOKEN, 0, token)
                val pubMsg = readMsg()
                require(pubMsg.command == AdbProtocol.A_AUTH && pubMsg.arg0 == AdbProtocol.AUTH_RSAPUBLICKEY)
            }
            writeMsg(AdbProtocol.A_CNXN, AdbProtocol.A_VERSION, 256 * 1024, "device::ro.product.model=MockPixel\u0000".toByteArray())

            val remoteIdSeq = AtomicInteger(100)
            val streamQueues = ConcurrentHashMap<Int, java.util.concurrent.LinkedBlockingQueue<ByteArray>>()
            val eof = ByteArray(0)
            var nextSocketOrder = 0

            while (running && !s.isClosed) {
                val msg = try { readMsg() } catch (_: Exception) { break }
                when (msg.command) {
                    AdbProtocol.A_OPEN -> {
                        val localId = msg.arg0
                        val remoteId = remoteIdSeq.getAndIncrement()
                        val dest = msg.data.toString(Charsets.UTF_8).trimEnd('\u0000')
                        val q = java.util.concurrent.LinkedBlockingQueue<ByteArray>()
                        streamQueues[remoteId] = q
                        writeMsg(AdbProtocol.A_OKAY, remoteId, localId)
                        // Assign roles in A_OPEN wire order, before scheduling handlers.
                        val order = if (dest.startsWith("localabstract:")) nextSocketOrder++ else -1
                        executor.submit {
                            handleStream(dest, order, remoteId, localId, q, eof, ::writeMsg)
                        }
                    }
                    AdbProtocol.A_WRTE -> {
                        val localId = msg.arg0
                        val remoteId = msg.arg1
                        streamQueues[remoteId]?.put(msg.data)
                        writeMsg(AdbProtocol.A_OKAY, remoteId, localId)
                    }
                    AdbProtocol.A_CLSE -> {
                        val remoteId = msg.arg1
                        streamQueues.remove(remoteId)?.put(eof)
                    }
                }
            }
        }
    }

    private fun handleStream(
        dest: String,
        openOrder: Int,
        remoteId: Int,
        localId: Int,
        incoming: java.util.concurrent.LinkedBlockingQueue<ByteArray>,
        eof: ByteArray,
        writeMsg: (Int, Int, Int, ByteArray) -> Unit,
    ) {
        fun send(bytes: ByteArray) {
            if (bytes.isNotEmpty()) writeMsg(AdbProtocol.A_WRTE, remoteId, localId, bytes)
        }
        fun closeStream() {
            writeMsg(AdbProtocol.A_CLSE, remoteId, localId, ByteArray(0))
        }

        when {
            dest.startsWith("shell:") -> {
                val cmd = dest.removePrefix("shell:")
                if (cmd == "stall-for-timeout-test") return
                val out = when {
                    cmd.startsWith("echo ") -> cmd.removePrefix("echo ") + "\n"
                    cmd.startsWith("pm install ") -> "Success\n"
                    cmd.startsWith("rm ") -> ""
                    else -> "ok\n"
                }
                send(out.toByteArray(Charsets.UTF_8))
                closeStream()
            }
            dest.startsWith("tcpip:") -> {
                send("restarting in TCP mode port: ${dest.removePrefix("tcpip:")}\n".toByteArray())
                closeStream()
            }
            dest == "sync:" -> {
                handleSync(incoming, eof, ::send)
                closeStream()
            }
            dest.startsWith("localabstract:") && localAbstractHandler != null -> {
                val sockName = dest.removePrefix("localabstract:")
                localAbstractHandler.invoke(openOrder, sockName, ::send) {
                    val item = incoming.take()
                    if (item === eof) null else item
                }
                closeStream()
            }
            else -> closeStream()
        }
    }

    private fun handleSync(
        incoming: java.util.concurrent.LinkedBlockingQueue<ByteArray>,
        eof: ByteArray,
        send: (ByteArray) -> Unit,
    ) {
        val acc = ByteArrayOutputStream()
        var pos = 0
        fun ensure(n: Int): ByteArray {
            while (acc.size() - pos < n) {
                val next = incoming.take()
                if (next === eof) throw java.io.EOFException()
                acc.write(next)
            }
            val arr = acc.toByteArray()
            val slice = arr.copyOfRange(pos, pos + n)
            pos += n
            return slice
        }
        fun readIntLE(): Int = ByteBuffer.wrap(ensure(4)).order(ByteOrder.LITTLE_ENDIAN).int

        while (true) {
            val id = try { readIntLE() } catch (_: Exception) { break }
            val arg = readIntLE()
            when (id) {
                AdbSyncClient.ID_SEND -> {
                    val spec = ensure(arg).toString(Charsets.UTF_8)
                    val path = spec.substringBeforeLast(',')
                    val buf = ByteArrayOutputStream()
                    while (true) {
                        val cid = readIntLE()
                        val carg = readIntLE()
                        if (cid == AdbSyncClient.ID_DATA) {
                            buf.write(ensure(carg))
                        } else if (cid == AdbSyncClient.ID_DONE) {
                            break
                        }
                    }
                    files[path] = buf.toByteArray()
                    send(ByteBuffer.allocate(8).order(ByteOrder.LITTLE_ENDIAN).putInt(AdbSyncClient.ID_OKAY).putInt(0).array())
                }
                AdbSyncClient.ID_STAT -> {
                    val path = ensure(arg).toString(Charsets.UTF_8)
                    val data = files[path]
                    val resp = ByteBuffer.allocate(16).order(ByteOrder.LITTLE_ENDIAN)
                        .putInt(AdbSyncClient.ID_STAT)
                        .putInt(if (data != null) 0b1000_000_110_100_100 else 0)
                        .putInt(data?.size ?: 0)
                        .putInt(if (data != null) 1700000000 else 0)
                        .array()
                    send(resp)
                }
                AdbSyncClient.ID_RECV -> {
                    val path = ensure(arg).toString(Charsets.UTF_8)
                    val data = files[path] ?: ByteArray(0)
                    var off = 0
                    while (off < data.size) {
                        val len = minOf(64 * 1024, data.size - off)
                        send(ByteBuffer.allocate(8 + len).order(ByteOrder.LITTLE_ENDIAN)
                            .putInt(AdbSyncClient.ID_DATA).putInt(len).put(data, off, len).array())
                        off += len
                    }
                    send(ByteBuffer.allocate(8).order(ByteOrder.LITTLE_ENDIAN).putInt(AdbSyncClient.ID_DONE).putInt(0).array())
                }
                AdbSyncClient.ID_LIST -> {
                    val dir = ensure(arg).toString(Charsets.UTF_8).trimEnd('/') + "/"
                    files.forEach { (k, v) ->
                        if (k.startsWith(dir)) {
                            val name = k.removePrefix(dir).toByteArray(Charsets.UTF_8)
                            send(ByteBuffer.allocate(20 + name.size).order(ByteOrder.LITTLE_ENDIAN)
                                .putInt(AdbSyncClient.ID_DENT)
                                .putInt(0b1000_000_110_100_100)
                                .putInt(v.size)
                                .putInt(1700000000)
                                .putInt(name.size)
                                .put(name)
                                .array())
                        }
                    }
                    send(ByteBuffer.allocate(20).order(ByteOrder.LITTLE_ENDIAN).putInt(AdbSyncClient.ID_DONE).array())
                }
                AdbSyncClient.ID_QUIT -> break
            }
        }
    }

    override fun close() {
        running = false
        runCatching { serverSocket.close() }
        executor.shutdownNow()
    }
}

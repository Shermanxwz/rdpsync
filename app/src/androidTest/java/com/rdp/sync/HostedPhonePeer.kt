// SPDX-License-Identifier: MIT
package com.rdp.sync

import android.util.Log
import com.rdp.sync.scrcpy.adb.AdbMessage
import com.rdp.sync.scrcpy.adb.AdbProtocol
import com.rdp.sync.scrcpy.protocol.ScrcpyServerOptions
import java.io.ByteArrayOutputStream
import java.io.Closeable
import java.io.DataInputStream
import java.io.EOFException
import java.io.IOException
import java.net.InetAddress
import java.net.ServerSocket
import java.net.Socket
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.util.concurrent.CountDownLatch
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicReference
import kotlin.concurrent.thread

/**
 * A deterministic ADB peer behind the CI SSH server. Shell/sync use fixed replies.
 * Only the video and control sockets go to the real emulator scrcpy server.
 * Never executes a client command or opens a non-loopback address.
 */
internal class HostedPhonePeer(private val video: Socket, private val control: Socket) : Closeable {
    private val listener = ServerSocket(27185, 1, InetAddress.getByName("127.0.0.1"))
    @Volatile private var socket: Socket? = null
    @Volatile private var stopped = false
    private val fault = AtomicReference<Throwable?>(null)
    val videoPaused = CountDownLatch(1)
    val videoResume = CountDownLatch(1)
    val controlDuringPause = CountDownLatch(1)
    @Volatile var pause = false
    @Volatile var ackDelayMs = 0L
    @Volatile var keyEvents = 0
        private set
    @Volatile var resets = 0
        private set
    @Volatile var imePreference = 1
        private set
    @Volatile var servedOnHiddenDisplay = false
    @Volatile var remoteKeyboardVisible = false
    @Volatile var keyboardAttached = false
        private set
    val keyboardPolicies = java.util.concurrent.CopyOnWriteArrayList<Int>()
    @Volatile var keyboardTransitions = 0
        private set
    @Volatile var editorTapped = false
    @Volatile var requestedRemote = 0
    @Volatile var showNumber = 0
    @Volatile var focusQueries = 0
        private set
    @Volatile var touches = 0
        private set

    @Volatile var gestures = 0
        private set
    @Volatile var videoReads = 0
        private set

    private val receipts = Executors.newSingleThreadScheduledExecutor { task ->
        Thread(task, "hosted-receipt").apply { isDaemon = true }
    }
    private val server = launch("hosted-adb") {
        listener.accept().use { client ->
            socket = client
            client.tcpNoDelay = true
            val output = client.getOutputStream()
            val input = DataInputStream(client.getInputStream())
            fun send(cmd: Int, id: Int, bytes: ByteArray = byteArrayOf()) {
                val msg = if (cmd == AdbProtocol.A_CNXN)
                    AdbMessage(cmd, AdbProtocol.A_VERSION, 1024 * 1024, bytes)
                else AdbMessage(cmd, id + 100, id, bytes)
                synchronized(output) {
                    output.write(msg.encodeHeader() + bytes)
                    output.flush()
                }
            }

            var leaseId = 0
            var videoId = 0
            var controlId = 0
            var syncId = 0
            var lastDueMs = 0L
            val request = ByteArrayOutputStream()
            while (!stopped) {
                val header = AdbProtocol.parseHeader(ByteArray(24).also { input.readFully(it) })
                val bytes = ByteArray(header.dataLength).also { input.readFully(it) }
                val id = header.arg0
                when (header.command) {
                    AdbProtocol.A_CNXN -> send(AdbProtocol.A_CNXN, 0, "device::features=shell_v2\u0000".toByteArray())
                    AdbProtocol.A_OPEN -> {
                        val dst = bytes.decodeToString().trimEnd('\u0000')
                        send(AdbProtocol.A_OKAY, id)
                        when {
                            dst == "sync:" -> syncId = id
                            dst.startsWith("shell:") -> {
                                if ("app_process" in dst) continue
                                if (dst.startsWith("shell:rdpsync_hardware=")) {
                                    check(leaseId == 0 && dst.startsWith("shell:rdpsync_hardware=1\n"))
                                    check("dumpsys input " in dst && "KeyboardType:" in dst)
                                    leaseId = id
                                    imePreference = 0
                                    send(AdbProtocol.A_WRTE, id, byteArrayOf('H'.code.toByte()))
                                    continue
                                }
                                val reply = when {
                                    "sha256sum" in dst -> ScrcpyServerOptions.SERVER_SHA256
                                    "key=show_ime_with_hard_keyboard" in dst -> { requestedRemote++; "OK" }
                                    "dumpsys input_method" in dst -> {
                                        focusQueries++
                                        if (servedOnHiddenDisplay) {
                                            check("mServedInputConnection" in dst)
                                            "now=2026-04-01 12:00:04.300\nmInputShown=false\nmShowRequested=true\n" +
                                                "mCurTokenDisplayId=8\nmCurSeq=7\nmCurFocusedWindow=android.os.BinderProxy@ab\n" +
                                                "StartInput #6\ntime=2026-04-01 12:00:01.000\nreason=WINDOW_FOCUS_GAIN\n" +
                                                "inputType=0x0\nmCurrentTextBoxAttribute\ninputType=0x12\n" +
                                                "mServedInputConnection=RemoteInputConnectionImpl\nmDecorViewVisible=false"
                                        } else if (editorTapped) {
                                            "now=2026-04-01 12:00:00.300000000\nmInputShown=true\n" +
                                                "StartInput #4\ninputType=0x1\nSoftInputShowHideHistory #$showNumber\n" +
                                                "time=2026-04-01 12:00:00.180\nreason=SHOW_SOFT_INPUT\n" +
                                                "mIsInputViewShown=$remoteKeyboardVisible"
                                        } else "mShowRequested=true\nmInputShown=true\ninputType=0x0\ninputType=0x1"
                                    }
                                    else -> "fixture\n__SEP__\n0\n__SEP__\n8\n__SEP__\nc2.test.avc.encoder\n__SEP__\n1\n"
                                }
                                if (reply.isNotEmpty()) send(AdbProtocol.A_WRTE, id, reply.toByteArray())
                                send(AdbProtocol.A_CLSE, id)
                            }
                            dst.startsWith("localabstract:scrcpy_") -> {
                                if (videoId == 0) {
                                    videoId = id
                                    // The test has already consumed the server's socket-ready marker.
                                    send(AdbProtocol.A_WRTE, id, byteArrayOf(0))
                                } else {
                                    check(controlId == 0) { "Unexpected stream restart" }
                                    controlId = id
                                    launch("hosted-video") {
                                        val buf = ByteArray(64 * 1024)
                                        while (!stopped) {
                                            val n = video.getInputStream().read(buf)
                                            if (n < 0) throw EOFException()
                                            videoReads++
                                            if (pause) {
                                                videoPaused.countDown()
                                                check(videoResume.await(10, java.util.concurrent.TimeUnit.SECONDS))
                                            }
                                            send(AdbProtocol.A_WRTE, videoId, buf.copyOf(n))
                                        }
                                    }
                                }
                            }
                            else -> error("Unexpected service")
                        }
                    }
                    AdbProtocol.A_WRTE -> {
                        if (id == leaseId) {
                            val cmd = bytes.decodeToString().trim()
                            check(cmd in listOf("keep", "verify", "stop"))
                            send(AdbProtocol.A_OKAY, id)
                            if (cmd == "stop") {
                                imePreference = 1
                                leaseId = 0
                                send(AdbProtocol.A_WRTE, id, "D".toByteArray())
                                send(AdbProtocol.A_CLSE, id)
                            } else send(AdbProtocol.A_WRTE, id, "R".toByteArray())
                            continue
                        }
                        if (id == controlId) {
                            // Check real gesture, Enter and refresh packets in wire order.
                            val batch = ByteBuffer.wrap(bytes).order(ByteOrder.BIG_ENDIAN)
                            while (batch.hasRemaining()) {
                                val start = batch.position()
                                val type = batch.get().toInt()
                                when (type) {
                                    // The fixture's "remote" and controller share one OS.
                                    // Emulate only UHID to avoid attaching a keyboard to both.
                                    12 -> {
                                        check(!keyboardAttached && batch.short.toInt() == 1)
                                        batch.position(batch.position() + 4)
                                        val nameLength = batch.get().toInt() and 255
                                        batch.position(batch.position() + nameLength)
                                        val descLength = batch.short.toInt() and 65535
                                        val desc = ByteArray(descLength).also { batch.get(it) }
                                        check(desc.take(4) == listOf<Byte>(5, 1, 9, 6))
                                        keyboardAttached = true
                                        keyboardTransitions++
                                    }
                                    14 -> {
                                        check(keyboardAttached && batch.short.toInt() == 1)
                                        keyboardAttached = false
                                        keyboardTransitions++
                                    }
                                    0 -> {
                                        check(batch.get().toInt() == keyEvents % 2)
                                        check(batch.int == android.view.KeyEvent.KEYCODE_ENTER)
                                        check(batch.int == 0 && batch.int == 0)
                                        keyEvents++
                                    }
                                    2 -> {
                                        val action = batch.get().toInt()
                                        batch.position(batch.position() + 30)
                                        touches++
                                        if (action == 1) {
                                            gestures++
                                            Log.i("RemotePhoneProof", "tunnel up #$gestures after $touches packets, $videoReads video reads")
                                            if (pause && videoPaused.count == 0L && gestures == 4) controlDuringPause.countDown()
                                        }
                                    }
                                    0x71, 0x72 -> keyboardPolicies.add(type)
                                    0x70 -> {
                                        val rate = batch.int
                                        val size = batch.short.toInt() and 65535
                                        val fps = batch.get().toInt() and 255
                                        check(rate in 100_000..50_000_000)
                                        check(size == 0 && fps == 0 || size in 256..4096 && fps in 5..120)
                                        Log.i("RemotePhoneProof", "AUTO live $rate cap=$size fps=$fps")
                                    }
                                    17 -> {
                                        resets++
                                        Log.i("RemotePhoneProof", "video reset")
                                    }
                                    else -> error("Unexpected remote phone message $type")
                                }
                                // The editor fixture emulates a separate phone. Forwarding that tap
                                // into our own second display would steal focus from the controller.
                                if (type != 12 && type != 14 && type != 0x71 && type != 0x72 && !(type == 2 && editorTapped)) {
                                    control.getOutputStream().write(bytes, start, batch.position() - start)
                                }
                            }
                            // Delay OKAYs, not the reader. Pipelined packets must be
                            // delivered in parallel with the preceding acknowledgement.
                            val delay = ackDelayMs
                            if (delay > 0) {
                                val now = android.os.SystemClock.elapsedRealtime()
                                lastDueMs = maxOf(now + delay, lastDueMs)
                                receipts.schedule(Runnable {
                                    try {
                                        if (!stopped) send(AdbProtocol.A_OKAY, id)
                                    } catch (error: IOException) {
                                        if (!stopped) fault.compareAndSet(null, error)
                                    }
                                }, lastDueMs - now, TimeUnit.MILLISECONDS)
                                continue
                            }
                        } else if (id == syncId) {
                            request.write(bytes)
                        }
                        send(AdbProtocol.A_OKAY, id)
                        if (id == syncId && request.size() >= 8) {
                            val data = ByteBuffer.wrap(request.toByteArray()).order(ByteOrder.LITTLE_ENDIAN)
                            val type = data.int
                            if (request.size() >= 8 + data.int) {
                                if (type == 0x54415453) {
                                    val stat = ByteBuffer.allocate(16).order(ByteOrder.LITTLE_ENDIAN)
                                        .putInt(type).putInt(0x81a4).putInt(ScrcpyServerOptions.SERVER_SIZE.toInt()).putInt(1)
                                    send(AdbProtocol.A_WRTE, id, stat.array())
                                }
                                request.reset()
                            }
                        }
                    }
                    AdbProtocol.A_CLSE -> if (id == controlId && id != 0) return@use
                }
            }
        }
    }

    private fun launch(name: String, work: () -> Unit) = thread(isDaemon = true, name = name) {
        try {
            work()
        } catch (ex: Throwable) {
            if (!stopped) fault.compareAndSet(null, ex)
        }
    }

    /** After a failed pixel assertion, determine whether a fresh IDR reflects the gesture. */
    fun diagnosticRefresh() { control.getOutputStream().write(17) }

    fun assertHealthy() { fault.get()?.let { throw it } }

    override fun close() {
        stopped = true
        receipts.shutdownNow()
        videoResume.countDown()
        listener.close()
        socket?.close()
        video.close()
        control.close()
        server.join(1_500)
    }
}

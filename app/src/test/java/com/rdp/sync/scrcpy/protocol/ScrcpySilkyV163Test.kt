// SPDX-License-Identifier: MIT
package com.rdp.sync.scrcpy.protocol

import com.rdp.sync.scrcpy.adb.AdbClient
import com.rdp.sync.scrcpy.adb.AdbKeyPair
import com.rdp.sync.scrcpy.adb.AdbMessage
import com.rdp.sync.scrcpy.adb.AdbProtocol
import com.rdp.sync.scrcpy.adb.AdbTransport
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.ByteArrayOutputStream
import java.io.IOException
import java.io.OutputStream
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.util.concurrent.CopyOnWriteArrayList
import java.util.concurrent.CountDownLatch
import java.util.concurrent.LinkedBlockingQueue
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicInteger

class ScrcpySilkyV163Test {

    private class InMemoryAdbTransport(
        private val peerBanner: String,
        private val initialAckWindowBytes: Int?,
        private val ackDelayMs: Long = 0L,
    ) : AdbTransport {
        val inbound = LinkedBlockingQueue<AdbMessage>()
        val outbound = CopyOnWriteArrayList<AdbMessage>()
        private val closed = AtomicBoolean(false)
        private val nextRemoteId = AtomicInteger(100)
        private val ackScheduler = java.util.concurrent.Executors.newSingleThreadScheduledExecutor()

        override fun readMessage(): AdbMessage {
            while (!closed.get()) {
                val msg = inbound.poll(100, TimeUnit.MILLISECONDS)
                if (msg != null) return msg
            }
            throw IOException("Closed")
        }

        override fun writeMessage(message: AdbMessage) {
            if (closed.get()) throw IOException("Closed")
            outbound.add(message)
            when (message.command) {
                AdbProtocol.A_CNXN -> {
                    inbound.put(
                        AdbMessage(
                            AdbProtocol.A_CNXN,
                            AdbProtocol.A_VERSION,
                            AdbProtocol.DEFAULT_MAX_DATA,
                            (peerBanner + "\u0000").toByteArray(Charsets.UTF_8),
                        )
                    )
                }
                AdbProtocol.A_OPEN -> {
                    val rid = nextRemoteId.incrementAndGet()
                    val data = if (initialAckWindowBytes != null) {
                        ByteBuffer.allocate(4).order(ByteOrder.LITTLE_ENDIAN).putInt(initialAckWindowBytes).array()
                    } else {
                        ByteArray(0)
                    }
                    inbound.put(AdbMessage(AdbProtocol.A_OKAY, rid, message.arg0, data))
                }
                AdbProtocol.A_WRTE -> {
                    val ackData = if (initialAckWindowBytes != null) {
                        ByteBuffer.allocate(4).order(ByteOrder.LITTLE_ENDIAN).putInt(message.data.size).array()
                    } else {
                        ByteArray(0)
                    }
                    val sendAck = Runnable {
                        if (!closed.get()) {
                            inbound.put(AdbMessage(AdbProtocol.A_OKAY, message.arg1, message.arg0, ackData))
                        }
                    }
                    if (ackDelayMs > 0L) {
                        ackScheduler.schedule(sendAck, ackDelayMs, TimeUnit.MILLISECONDS)
                    } else {
                        sendAck.run()
                    }
                }
            }
        }

        override fun close() {
            closed.set(true)
            ackScheduler.shutdownNow()
        }
    }

    @Test(timeout = 15_000)
    fun stalledVideoConsumerCannotBlockAnotherStreamsAckOrClose() {
        val transport = InMemoryAdbTransport("device::features=shell_v2,delayed_ack", 31)
        AdbClient(transport, AdbKeyPair.generate("stream@test")).use { client ->
            client.connect()
            val video = client.openLocalAbstract("video")
            val control = client.openLocalAbstract("control", pipelinedWrites = true)
            // Within the negotiated byte window, but more than 512 WRTE messages.
            repeat(640) { index ->
                transport.inbound.put(AdbMessage(AdbProtocol.A_WRTE, video.remoteId, video.localId,
                    ByteArray(1024) { index.toByte() }))
            }
            control.outputStream.write(ByteArray(85))
            val deadline = System.nanoTime() + TimeUnit.SECONDS.toNanos(2)
            while (control.acknowledgedWrites < 3 && System.nanoTime() < deadline) Thread.sleep(5)
            assertEquals(3L, control.acknowledgedWrites)
            assertEquals(listOf(31, 31, 23), transport.outbound.filter {
                it.command == AdbProtocol.A_WRTE && it.arg0 == control.localId
            }.map { it.data.size })
            fun credit() = transport.outbound.filter {
                it.command == AdbProtocol.A_OKAY && it.arg0 == video.localId
            }.sumOf { AdbProtocol.decodeInt32LE(it.data) }
            assertTrue(credit() in 1 until 640 * 1024)
            val block = ByteArray(1024)
            repeat(640) { index ->
                video.readFully(block)
                assertTrue(block.all { it == index.toByte() })
            }
            assertEquals(640 * 1024, credit())
            transport.inbound.put(AdbMessage(AdbProtocol.A_CLSE, video.remoteId, video.localId))
            assertEquals(-1, video.inputStream.read())
        }
    }

    @Test(timeout = 10_000)
    fun legacyReaderWithholdsOnlyOneStreamsCreditAndPreservesEof() {
        val transport = InMemoryAdbTransport("device::features=shell_v2", null)
        AdbClient(transport, AdbKeyPair.generate("stream@test")).use { client ->
            client.connect()
            val video = client.openLocalAbstract("video")
            transport.inbound.put(AdbMessage(AdbProtocol.A_WRTE, video.remoteId, video.localId, ByteArray(600_000)))
            val other = client.openLocalAbstract("other")
            assertFalse(transport.outbound.any { it.command == AdbProtocol.A_OKAY })
            video.readFully(ByteArray(600_000))
            assertEquals(1, transport.outbound.count { it.command == AdbProtocol.A_OKAY && it.data.isEmpty() })
            transport.inbound.put(AdbMessage(AdbProtocol.A_CLSE, other.remoteId, other.localId))
            assertEquals(-1, other.inputStream.read())
        }
    }

    @Test(timeout = 15_000)
    fun adbDelayedAckNegotiationAndLegacyFallback() {
        val keyPair = AdbKeyPair.generate("v163@rdpsync")

        // 1. Peer advertising delayed_ack with 4B LE initial send window
        InMemoryAdbTransport(
            peerBanner = "device::ro.product.name=test;features=shell_v2,delayed_ack",
            initialAckWindowBytes = 4 * 1024 * 1024,
        ).use { transport ->
            AdbClient(transport, keyPair).use { client ->
                client.connect()
                assertTrue(client.peerSupportsDelayedAck)
                assertEquals(AdbProtocol.DEFAULT_MAX_DATA, client.peerMaxData)
                client.openLocalAbstract("scrcpy_test", pipelinedWrites = true).use { stream ->
                    assertTrue(stream.delayedAckActive)
                    val openMsg = transport.outbound.first { it.command == AdbProtocol.A_OPEN }
                    client.openStream("localabstract:media", receiveCredit = 96 * 1024).use {
                        assertEquals(96 * 1024, transport.outbound.last { it.command == AdbProtocol.A_OPEN }.arg1)
                        val media = it
                        fun grants() = transport.outbound.filter { msg ->
                            msg.command == AdbProtocol.A_OKAY && msg.arg0 == media.localId
                        }.map { msg -> AdbProtocol.decodeInt32LE(msg.data) }
                        media.limitVideoCredit(24 * 1024)
                        media.onWrite(ByteArray(48 * 1024))
                        assertTrue(grants().isEmpty())
                        media.onWrite(ByteArray(48 * 1024))
                        assertEquals(listOf(24 * 1024), grants())
                        media.limitVideoCredit(512 * 1024)
                        media.onWrite(ByteArray(8))
                        assertEquals(listOf(24 * 1024, 72 * 1024 + 8), grants())
                        assertEquals(96 * 1024 + 8, grants().sum())
                    }
                    assertEquals(AdbProtocol.INITIAL_DELAYED_ACK_BYTES, openMsg.arg1)
                    stream.outputStream.write(ByteArray(64) { 0x2A })
                }
            }
        }

        // 2. Legacy peer without delayed_ack -> arg1 == 0 and legacy flow control
        InMemoryAdbTransport(
            peerBanner = "device::ro.product.name=legacy;features=shell_v2,cmd",
            initialAckWindowBytes = null,
        ).use { transport ->
            AdbClient(transport, keyPair).use { client ->
                client.connect()
                assertFalse(client.peerSupportsDelayedAck)
                client.openLocalAbstract("scrcpy_legacy", pipelinedWrites = false).use { stream ->
                    assertFalse(stream.delayedAckActive)
                    val openMsg = transport.outbound.first { it.command == AdbProtocol.A_OPEN }
                    assertEquals(0, openMsg.arg1)
                    stream.outputStream.write(ByteArray(32) { 0x11 })
                }
            }
        }
    }

    @Test(timeout = 15_000)
    fun legacyControlPipeliningSends16PacketsWithout16SequentialRtts() {
        val keyPair = AdbKeyPair.generate("v163-pipe@rdpsync")
        // Simulate 40ms RTT legacy adbd: 16 sequential writes would take >= 640ms;
        // pipelined writes (up to 32 in-flight / 32 KiB) must finish in << 250ms.
        InMemoryAdbTransport(
            peerBanner = "device::ro.product.name=legacy;features=shell_v2,cmd",
            initialAckWindowBytes = null,
            ackDelayMs = 40L,
        ).use { transport ->
            AdbClient(transport, keyPair).use { client ->
                client.connect()
                assertFalse(client.peerSupportsDelayedAck)
                client.openLocalAbstract("scrcpy_ctrl", pipelinedWrites = true).use { stream ->
                    val startMs = System.nanoTime() / 1_000_000L
                    val pkt = ByteArray(32) { 0x07 }
                    repeat(16) {
                        stream.outputStream.write(pkt)
                    }
                    val elapsedMs = (System.nanoTime() / 1_000_000L) - startMs
                    assertTrue(
                        "Expected 16 pipelined control writes to complete in <300ms (was ${elapsedMs}ms)",
                        elapsedMs < 300L,
                    )
                }
            }
        }
    }

    @Test(timeout = 10_000)
    fun controlDispatcherMovePacingAndZeroMsBarrierWakeup() {
        val writeTimestamps = CopyOnWriteArrayList<Long>()
        val upWritten = CountDownLatch(1)
        val captured = ByteArrayOutputStream()

        val out = object : OutputStream() {
            override fun write(b: Int) {
                captured.write(b)
            }

            override fun write(b: ByteArray, off: Int, len: Int) {
                writeTimestamps.add(System.nanoTime() / 1_000_000L)
                synchronized(captured) {
                    captured.write(b, off, len)
                }
                // Detect ACTION_UP (action byte == 1 at offset 1 of any 32B touch packet)
                var pos = off
                while (pos + 32 <= off + len) {
                    if (b[pos] == ScrcpyControlWriter.TYPE_INJECT_TOUCH_EVENT && b[pos + 1] == 1.toByte()) {
                        upWritten.countDown()
                    }
                    pos += 32
                }
            }
        }

        val writer = ScrcpyControlWriter(out)
        ScrcpyControlDispatcher(writer, maxBatchBytes = 4096, moveMinIntervalMs = 60L).use { dispatcher ->
            // Send first MOVE so pacing timer starts
            dispatcher.enqueueTouch(action = 2, pointerId = 1L, x = 10, y = 10, screenW = 720, screenH = 1280, pressure = 1f)
            assertTrue(dispatcher.flush(1_000L))

            // Enqueue a second MOVE (would be paced for ~60ms), then immediately enqueue ACTION_UP barrier
            dispatcher.enqueueTouch(action = 2, pointerId = 1L, x = 50, y = 50, screenW = 720, screenH = 1280, pressure = 1f)
            val beforeUpMs = System.nanoTime() / 1_000_000L
            dispatcher.enqueueTouch(action = 1, pointerId = 1L, x = 50, y = 50, screenW = 720, screenH = 1280, pressure = 0f)

            assertTrue("ACTION_UP barrier must wake pacing immediately", upWritten.await(1_000, TimeUnit.MILLISECONDS))
            val upLatencyMs = (System.nanoTime() / 1_000_000L) - beforeUpMs
            assertTrue("Expected barrier flush < 45ms (bypassing 60ms move pacing), got ${upLatencyMs}ms", upLatencyMs < 45L)
        }
    }

    @Test
    fun runtimeAdaptiveMonitorAntiThrashingAndInteractiveDeferral() {
        val ladder = ScrcpyAdaptivePolicy.SW_CONSTRAINED_LADDER
        val monitor = ScrcpyRuntimeAdaptiveMonitor(ladder, initialTierIndex = 0, initialNowMs = 0L)

        // 1. VFR 0 FPS or 5 FPS interactive with normal RTT must NEVER downgrade
        for (i in 1..10) {
            val fps = if (i % 2 == 0) 0 else 5
            val act = monitor.evaluate(
                AdaptiveTelemetrySample(
                    nowMs = i * 3_000L,
                    controlRttMs = 120L,
                    renderedFps = fps,
                    targetFps = 30,
                    maxFrameIntervalMs = 500L,
                    isInteractiveActive = true,
                )
            )
            assertEquals(AdaptiveMonitorAction.Hold, act)
        }
        assertEquals(0, monitor.currentTierIndex)

        // 2. Five consecutive RTT >= 350ms windows while interactive -> MUST defer downgrade!
        var nowMs = 30_000L
        for (i in 1..6) {
            nowMs += 3_000L
            val act = monitor.evaluate(
                AdaptiveTelemetrySample(
                    nowMs = nowMs,
                    controlRttMs = 420L,
                    renderedFps = 15,
                    targetFps = 30,
                    maxFrameIntervalMs = 80L,
                    isInteractiveActive = true,
                )
            )
            assertEquals("Must hold while user is actively interacting", AdaptiveMonitorAction.Hold, act)
        }
        assertEquals(0, monitor.currentTierIndex)

        // 3. Once interaction stops -> immediately downgrades on next congested window
        nowMs += 3_000L
        val down = monitor.evaluate(
            AdaptiveTelemetrySample(
                nowMs = nowMs,
                controlRttMs = 420L,
                renderedFps = 15,
                targetFps = 30,
                maxFrameIntervalMs = 80L,
                isInteractiveActive = false,
            )
        )
        assertTrue(down is AdaptiveMonitorAction.SwitchTier)
        assertEquals(1, (down as AdaptiveMonitorAction.SwitchTier).newTierIndex)
        val downAtMs = nowMs

        // 4. Upgrade requires BOTH 12 healthy windows AND 30s cooldown
        var upgraded = false
        for (i in 1..22) {
            nowMs += 3_000L
            val act = monitor.evaluate(
                AdaptiveTelemetrySample(
                    nowMs = nowMs,
                    controlRttMs = 35L,
                    renderedFps = 25,
                    targetFps = 25,
                    maxFrameIntervalMs = 40L,
                    isInteractiveActive = false,
                    traffic = ScrcpyStreamPressure.Window(0, 0, 2_000_000, 12),
                )
            )
            if (act is AdaptiveMonitorAction.SwitchTier) {
                assertTrue(nowMs - downAtMs >= ScrcpyRuntimeAdaptiveMonitor.UPGRADE_COOLDOWN_MS)
                assertEquals(0, act.newTierIndex)
                upgraded = true
                break
            }
        }
        assertTrue(upgraded)
    }

    @Test
    fun resolutionPlannerEnforces480Floor680kBudget16pxAlignmentAndNewDisplaySpec() {
        val metrics = DisplayMetricsProbe(
            physicalWidth = 1080,
            physicalHeight = 2400,
            overrideWidth = null,
            overrideHeight = null,
            physicalDensity = 440,
            overrideDensity = null,
        )

        // Constrained 2-core SW: <= 680,000 px, 16px aligned, >= 480 floor
        val swPlan = ScrcpyResolutionPlanner.plan(
            clientWidthPx = 2560,
            clientHeightPx = 1440,
            isSoftwareOnly = true,
            cpuCores = 2,
            tierMaxSize = 1280,
            physMetrics = metrics,
        )
        assertNotNull(swPlan)
        assertEquals(680_000, ScrcpyResolutionPlanner.SW_CONSTRAINED_PIXEL_BUDGET)
        assertEquals(480, ScrcpyResolutionPlanner.MIN_EDGE)
        assertTrue(swPlan!!.width * swPlan.height <= 680_000)
        assertEquals(0, swPlan.width % 16)
        assertEquals(0, swPlan.height % 16)
        assertTrue(swPlan.width >= 480 && swPlan.height >= 480)
        assertEquals("${swPlan.width}x${swPlan.height}/${swPlan.densityDpi}", swPlan.toNewDisplaySpec())

        // Tiny viewport clamps cleanly to 480px floor
        val tinyPlan = ScrcpyResolutionPlanner.plan(
            clientWidthPx = 300,
            clientHeightPx = 400,
            isSoftwareOnly = false,
            cpuCores = 8,
            tierMaxSize = 1920,
            physMetrics = metrics,
        )
        assertNotNull(tinyPlan)
        assertTrue(tinyPlan!!.width >= 480 && tinyPlan.height >= 480)
        assertEquals(0, tinyPlan.width % 16)
        assertEquals(0, tinyPlan.height % 16)
    }

    @Test(timeout = 15_000)
    fun adbDelayedAckPartialCoalescedAndPerStreamLegacyFallback() {
        val keyPair = AdbKeyPair.generate("v163-partial@rdpsync")

        // (a) Partial split ACKs (two 50B A_OKAYs for one 100B A_WRTE) and coalesced ACKs (one 128B A_OKAY for two 64B A_WRTEs)
        val manualTransport = object : AdbTransport {
            val inbound = LinkedBlockingQueue<AdbMessage>()
            val outbound = CopyOnWriteArrayList<AdbMessage>()
            private val closed = AtomicBoolean(false)
            private val nextRemoteId = AtomicInteger(200)

            override fun readMessage(): AdbMessage {
                while (!closed.get()) {
                    val msg = inbound.poll(100, TimeUnit.MILLISECONDS)
                    if (msg != null) return msg
                }
                throw IOException("Closed")
            }

            override fun writeMessage(message: AdbMessage) {
                if (closed.get()) throw IOException("Closed")
                outbound.add(message)
                when (message.command) {
                    AdbProtocol.A_CNXN -> inbound.put(
                        AdbMessage(
                            AdbProtocol.A_CNXN,
                            AdbProtocol.A_VERSION,
                            AdbProtocol.DEFAULT_MAX_DATA,
                            "device::ro.product.name=test;features=shell_v2,delayed_ack\u0000".toByteArray(Charsets.UTF_8),
                        )
                    )
                    AdbProtocol.A_OPEN -> {
                        val rid = nextRemoteId.incrementAndGet()
                        inbound.put(
                            AdbMessage(
                                AdbProtocol.A_OKAY,
                                rid,
                                message.arg0,
                                AdbProtocol.encodeInt32LE(4 * 1024 * 1024),
                            )
                        )
                    }
                }
            }

            override fun close() {
                closed.set(true)
            }
        }

        manualTransport.use { transport ->
            AdbClient(transport, keyPair).use { client ->
                client.connect()
                assertTrue(client.peerSupportsDelayedAck)
                client.openLocalAbstract("scrcpy_partial", pipelinedWrites = true).use { stream ->
                    assertTrue(stream.delayedAckActive)
                    // 1. Send one 100B write, acknowledge with two 50B partial A_OKAY packets
                    stream.outputStream.write(ByteArray(100) { 0x1A })
                    transport.inbound.put(AdbMessage(AdbProtocol.A_OKAY, stream.remoteId, stream.localId, AdbProtocol.encodeInt32LE(50)))
                    Thread.sleep(50)
                    assertEquals("Partial 50/100 ACK must not complete pending write yet", -1L, stream.ewmaWriteRttMs)

                    transport.inbound.put(AdbMessage(AdbProtocol.A_OKAY, stream.remoteId, stream.localId, AdbProtocol.encodeInt32LE(50)))
                    var deadline = System.currentTimeMillis() + 2_000L
                    while (stream.ewmaWriteRttMs < 0L && System.currentTimeMillis() < deadline) {
                        Thread.sleep(10)
                    }
                    assertTrue("Second 50B ACK must complete 100B write and update EWMA RTT", stream.ewmaWriteRttMs >= 1L)

                    // 2. Send two 64B writes, acknowledge with one coalesced 128B A_OKAY packet
                    stream.outputStream.write(ByteArray(64) { 0x2B })
                    stream.outputStream.write(ByteArray(64) { 0x3C })
                    transport.inbound.put(AdbMessage(AdbProtocol.A_OKAY, stream.remoteId, stream.localId, AdbProtocol.encodeInt32LE(128)))
                    Thread.sleep(50)
                    assertTrue("Coalesced 128B ACK must keep EWMA RTT valid", stream.ewmaWriteRttMs >= 1L)
                }
            }
        }

        // (b) Per-stream legacy fallback: peer banner advertises delayed_ack,
        //     but A_OPEN's A_OKAY has empty payload -> inbound A_WRTE must get empty 0-byte A_OKAY
        InMemoryAdbTransport(
            peerBanner = "device::ro.product.name=mixed;features=shell_v2,delayed_ack",
            initialAckWindowBytes = null,
        ).use { transport ->
            AdbClient(transport, keyPair).use { client ->
                client.connect()
                assertTrue(client.peerSupportsDelayedAck)
                client.openLocalAbstract("scrcpy_fallback", pipelinedWrites = false).use { stream ->
                    assertFalse("Empty A_OKAY payload on A_OPEN must disable delayedAckActive", stream.delayedAckActive)
                    transport.inbound.put(AdbMessage(AdbProtocol.A_WRTE, stream.remoteId, stream.localId, byteArrayOf(1, 2, 3, 4)))
                    val deadline = System.currentTimeMillis() + 2_000L
                    var replyOkay: AdbMessage? = null
                    while (replyOkay == null && System.currentTimeMillis() < deadline) {
                        replyOkay = transport.outbound.firstOrNull { it.command == AdbProtocol.A_OKAY && it.arg0 == stream.localId }
                        if (replyOkay == null) Thread.sleep(10)
                    }
                    assertNotNull("Client must reply with A_OKAY for inbound A_WRTE", replyOkay)
                    assertEquals("Fallback stream must send empty 0-byte A_OKAY, not 4-byte delayed_ack", 0, replyOkay!!.data.size)
                }
            }
        }
    }
}

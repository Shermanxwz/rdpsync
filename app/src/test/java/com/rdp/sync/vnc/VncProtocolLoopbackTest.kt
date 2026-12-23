// SPDX-License-Identifier: MIT
package com.rdp.sync.vnc

import com.rdp.sync.network.ssh.*
import com.rdp.sync.security.CertificateTrustStore
import com.rdp.sync.ui.vnc.VncInput
import com.rdp.sync.ui.vnc.VncClipboardGuard
import com.rdp.sync.ui.vnc.VncScanCodes
import kotlinx.coroutines.runBlocking
import org.junit.Assert.*
import org.junit.Test
import java.io.ByteArrayInputStream
import java.io.DataInputStream
import java.io.EOFException
import java.net.SocketException
import java.util.UUID
import java.util.concurrent.CompletableFuture
import java.util.concurrent.TimeUnit
import kotlin.math.abs

class VncProtocolLoopbackTest {
    private val profile = VncProfile(name = "Screen", host = "127.0.0.1", clipboardSync = true)
    private val pins = VncCertificatePins(CertificateTrustStore(object : CertificateTrustStore.Storage {
        private val entries = mutableMapOf<String, String>()
        override val namespace = UUID.randomUUID().toString()
        override fun read(key: String) = entries[key]
        override fun write(key: String, value: String): Boolean { entries[key] = value; return true }
    }), profile)
    private val image = RfbImageDecoder { data, png, frame, x, y, w, h ->
        assertEquals(png, data[0] == 0x89.toByte())
        val pixels = VncLoopbackPeer.pixels(data, w, h)
        for (row in 0 until h) pixels.copyInto(frame.pixels, (y + row) * frame.width + x, row * w, (row + 1) * w)
    }

    private fun peer(mode: String, run: (VncLoopbackPeer) -> Unit) {
        VncLoopbackPeer(mode).use { server ->
            val result = CompletableFuture.runAsync { server.serve() }
            run(server)
            result.get(30, TimeUnit.SECONDS)
        }
    }

    private fun connect(peer: VncLoopbackPeer, mode: String) {
        val p = if (mode == "ios") profile.copy(port = peer.port, targetOs = "ios", clipboardSync = false)
                else profile.copy(port = peer.port)
        var frames = 0
        val clips = mutableListOf<String>()
        val login = VncLogin(if (mode in setOf("apple", "tls") || mode.startsWith("reject")) "测试" else "", peer.secret)
        lateinit var client: VncClient
        client = VncClient(p, login, pins, image, { frame, stats ->
            frames++
            if (frame.width == 8) {
                assertEquals(24, frame.height)
                checkPixels(frame.pixels)
                if (frames == 1) {
                    assertEquals(VncResize.AVAILABLE, stats.resize)
                    client.viewOnly = true
                    client.setViewport(1024, 768, true)
                    client.key(VncKeys.RETURN, true)
                    client.text("ignored")
                    client.pointer(0, 0, 1)
                    client.chord(VncKeys.ALT, VncKeys.TAB)
                    client.sendClipboard("ignored")
                    client.viewOnly = false
                    client.sendClipboard("回传🍎\n")
                    gestures(client)
                }
            } else {
                assertEquals(2, frame.width)
                assertArrayEquals(intArrayOf(0xff010203.toInt(), 0xff040506.toInt()), frame.pixels)
                if (mode == "short") client.sendClipboard("é\r\n")
                if (mode == "ios") iosPaste(client)
                if (frames == 4) assertNotNull(stats.rtt)
            }
        }, { clips.add(it) })
        if (mode == "frames") {
            // Disable the pending resize before the first server layout. Any 251 would break the wire sequence.
            client.setViewport(1024, 768, true)
            client.viewOnly = true
            client.viewOnly = false
        }
        client.use {
            try {
                if (mode == "ssh") {
                    val jump = SshEndpoint.of("127.0.0.1", peer.sshPort)
                    val hostPins = object : SshHostPins {
                        override fun read(endpoint: SshEndpoint) = peer.pin
                        override fun compareAndSet(endpoint: SshEndpoint, previous: String?, replacement: String) = false
                    }
                    VncTransport.tunnel(p, client, jump, "fixture", SshAuth.Password(peer.secret.toByteArray()), hostPins)
                } else client.run()
            } catch (e: EOFException) { if (frames == 0) throw e }
            catch (ex: SocketException) { if (frames == 0) throw ex }
        }
        assertEquals(if (mode == "frames") 4 else 1, frames)
        if (mode == "frames") assertEquals(listOf("中文", "é", "剪贴板🍎\n"), clips)
    }

    @Test(timeout = 40_000) fun iosPasteProvidesUtf8BeforeCommandVEvenWithSyncOff() =
        peer("ios") { connect(it, "ios") }

    private fun iosPaste(client: VncClient) = runBlocking {
        val input = VncInput(client, mac = false).dispatcher
        try {
            input.enqueueAction {
                client.viewOnly = true
                client.pasteOnIos("ignored")
                client.viewOnly = false
                client.pasteOnIos("")
                client.pasteOnIos("界".repeat(CLIPBOARD_LIMIT / 3 + 1))
            }
            var elapsed = 0L
            input.enqueueAction {
                val start = System.nanoTime()
                client.pasteOnIos("粘贴🍎\n")
                elapsed = TimeUnit.NANOSECONDS.toMillis(System.nanoTime() - start)
            }
            input.enqueueKeyStroke(1) // Escape must follow the complete paste chord.
            input.awaitIdle()
            assertTrue("Expected a pasteboard delivery delay", elapsed >= 40)
        } finally { input.shutdownAndJoin() }
    }

    private fun gestures(client: VncClient) = runBlocking {
        // Exercise the actual desktop input queue, including RDP to RFB button ordering.
        val input = VncInput(client, mac = false).dispatcher
        try {
            input.enqueueText("中🍎")
            input.enqueueShortcut(0x1d, 0x2e)
            for (button in listOf(1, 3, 2)) input.enqueuePointerClick(90, 80, button)
            for (delta in listOf(120, -120)) {
                input.enqueueWheel(90, 80, delta)
                input.awaitIdle()
            }
            for (delta in listOf(-120, 120)) {
                input.enqueueHWheel(90, 80, delta)
                input.awaitIdle()
            }
            fun touch(type: Int, x: Int, y: Int, time: Long) =
                input.enqueueDirectTouch(1, type, x, y, x.toFloat(), y.toFloat(), time, 2f)
            touch(0, 1, 2, 10)
            touch(1, 6, 20, 50)
            touch(2, 6, 20, 60)
            touch(0, 3, 4, 100)
            touch(2, 3, 4, 720)
            input.awaitIdle()
        } finally { input.shutdownAndJoin() }
    }

    private fun checkPixels(pixels: IntArray) {
        for (i in pixels.indices) {
            val x = i % 8
            val y = i / 8
            val other = y == 2 && x in 1..2 || y in listOf(7, 17, 18) && x % 2 != 0 || y == 9 && x == 7
            val expected = if (other) 0xffabcdef.toInt() else 0xff112233.toInt()
            if (y == 22) {
                for (shift in listOf(0, 8, 16)) assertTrue(abs(((pixels[i] ushr shift) and 255) - ((expected ushr shift) and 255)) <= 4)
            } else assertEquals("pixel $x,$y", expected, pixels[i])
        }
    }

    private fun rejection(mode: String, expected: String?) = peer(mode) { server ->
        val error = assertThrows(VncProtocolError::class.java) { connect(server, mode) }
        val category = if (mode.startsWith("rejectLogin")) VncProtocolError.Reason.LOGIN else VncProtocolError.Reason.PROTOCOL
        assertEquals(category, error.reason)
        val message = checkNotNull(error.message)
        assertFalse(message.contains(server.secret) || message.contains("测试"))
        assertEquals(expected, error.serverReason)
        if (expected != null) assertTrue(message.endsWith(expected))
    }

    @Test(timeout = 40_000) fun rfb38ReportsSanitizedRejectionsAndKeepsLoginRetry() {
        rejection("rejectTypes", "Too many authentication failures")
        rejection("rejectLogin", "登录被拒绝 … … �")
        rejection("rejectLoginLimit", "x".repeat(199))
        rejection("rejectLogin37", null)
    }

    @Test(timeout = 40_000) fun incompleteOrOversizedReasonsKeepOriginalFailure() {
        for (phase in listOf("rejectTypes", "rejectLogin")) {
            for (suffix in listOf("Eof", "Truncated", "Empty", "Oversize", "Negative")) rejection(phase + suffix, null)
        }
    }

    @Test(timeout = 60_000) fun noneClassicAppleAndSsh() {
        for (mode in listOf("none33", "none37", "none", "classic", "short", "apple", "ssh")) peer(mode) { connect(it, mode) }
    }

    @Test(timeout = 40_000) fun allEncodingsRotationClipboardKeysAndContinuousUpdates() =
        peer("frames") { connect(it, "frames") }

    @Test(timeout = 120_000) fun tlsApprovalPinningAndChangedLeafRejection() {
        peer("tls") { server ->
            val pinRequired = assertThrows(VncPinRequired::class.java) { connect(server, "tls") }
            assertNull(VncRecovery().apply { delivered() }.next(pinRequired))
            val prompt = pinRequired.pending
            assertFalse(prompt.changed)
            assertEquals(server.fingerprint, prompt.challenge.fingerprint)
            assertTrue(pins.approve(prompt))
            assertFalse(pins.approve(prompt))
            repeat(6) { connect(server, "tls") }
        }
        peer("downgrade") { server ->
            val error = assertThrows(VncProtocolError::class.java) { connect(server, "downgrade") }
            assertEquals(VncProtocolError.Reason.TLS, error.reason)
        }
        peer("changed") { server ->
            val prompt = assertThrows(VncPinRequired::class.java) { connect(server, "tls") }.pending
            assertTrue(prompt.changed)
            assertNotEquals(server.fingerprint, prompt.previousFingerprint)
            pins.verify(checkNotNull(prompt.previousFingerprint))
        }
    }

    @Test(timeout = 40_000) fun tlsNoneRequiresAProvenLeafEvenWithoutLogin() {
        peer("noLeaf") { server ->
            assertThrows(javax.net.ssl.SSLException::class.java) { connect(server, "noLeaf") }
            assertFalse(pins.pinned)
        }
    }

    @Test fun rejectUnencryptedPlainAndMapPhysicalKeys() {
        peer("plain") { server ->
            val error = assertThrows(VncProtocolError::class.java) { connect(server, "plain") }
            assertEquals(VncProtocolError.Reason.TLS, error.reason)
        }
        val codes = (0x3b..0x44).toList() + listOf(0x57, 0x58)
        assertEquals((0xffbe..0xffc9).toList(), codes.map { VncScanCodes.symbol(it, false) })
        assertEquals(VncKeys.SUPER, VncScanCodes.symbol(0xe05b, false))
        assertEquals(VncKeys.META, VncScanCodes.symbol(0xe05b, true))
        assertEquals(VncKeys.ALT, VncScanCodes.symbol(0x38, true))
        assertEquals(VncKeys.DELETE, VncScanCodes.symbol(0xe053, false))
        assertEquals(0xff51, VncScanCodes.symbol(0xe04b, false))
        assertEquals(0xe9, VncKeys.symbol(0xe9))
    }

    @Test fun incrementalPublicationCombinesOnlyChangedDestinations() {
        val frame = VncFrame(100, 75)
        val published = mutableListOf<List<Int>>()
        fun publish() = frame.consumeChanges { x, y, w, h -> published.add(listOf(x, y, w, h)) }
        publish()
        RfbDecoder(image).use { decoder ->
            fun rect(x: Int, y: Int, encoding: Int, vararg bytes: Int) {
                val stream = DataInputStream(ByteArrayInputStream(ByteArray(bytes.size) { bytes[it].toByte() }))
                decoder.decode(stream, frame, x, y, 1, 1, encoding)
            }
            rect(31, 42, 0, 3, 2, 1, 0)
            rect(33, 41, 1, 0, 31, 0, 42)
            publish()
            publish()
            assertEquals(0xff010203.toInt(), frame.pixels[41 * 100 + 33])
        }
        assertEquals(listOf(listOf(0, 0, 100, 75), listOf(31, 41, 3, 2)), published)
    }

    @Test fun classicClipboardPrefersValidUtf8AndFallsBackForTheWholeMessage() {
        val received = mutableListOf<String>()
        val clipboard = RfbClipboard({ _, _ -> fail("Unexpected reply") }) { received += it }
        fun read(data: ByteArray, enabled: Boolean = true) = clipboard.read(data, false, enabled, true)
        read("屏幕🍎".toByteArray())
        read(byteArrayOf(0xe9.toByte()))
        read(byteArrayOf(0xc3.toByte(), 0xa9.toByte(), 0xe9.toByte()))
        read("ignored".toByteArray(), enabled = false)
        assertEquals(listOf("屏幕🍎", "é", "Ã©é"), received)
    }

    @Test fun tightSingleColorUsesPackedPaddedRowsAndRejectsIndexOne() {
        val frame = VncFrame(9, 2)
        RfbDecoder(image).use { decoder ->
            // Two bytes per row. Padding bits may be set and must not carry into the next row.
            val input = DataInputStream(byteArrayOf(0x40, 1, 0, 1, 2, 3, 0, 0x7f, 0, 0x7f, 42).inputStream())
            decoder.decode(input, frame, 0, 0, 9, 2, 7)
            assertArrayEquals(IntArray(18) { 0xff010203.toInt() }, frame.pixels)
            assertEquals(42, input.readUnsignedByte())
            val invalid = DataInputStream(byteArrayOf(0x40, 1, 0, 1, 2, 3, 0, 0x80.toByte()).inputStream())
            assertThrows(IllegalArgumentException::class.java) { decoder.decode(invalid, frame, 0, 0, 9, 1, 7) }
        }
    }

    @Test fun malformedRectanglesAndInflationAreBounded() {
        val frame = VncFrame(2, 1)
        assertThrows(IllegalArgumentException::class.java) { VncFrame(65535, 65535) }
        RfbDecoder(image).use { decoder ->
            fun input(vararg bytes: Int) = DataInputStream(ByteArrayInputStream(ByteArray(bytes.size) { bytes[it].toByte() }))
            assertThrows(IllegalArgumentException::class.java) { decoder.decode(input(), frame, 2, 0, 1, 1, 0) }
            assertThrows(IllegalArgumentException::class.java) { decoder.decode(input(0, 2, 0, 0), frame, 0, 0, 1, 1, 1) }
            assertThrows(IllegalArgumentException::class.java) { decoder.decode(input(127, 0, 0, 0), frame, 0, 0, 1, 1, 16) }
            assertThrows(IllegalArgumentException::class.java) { decoder.decode(input(0x40, 3), frame, 0, 0, 1, 1, 7) }
        }
    }

    private fun live(
        mode: String, before: (VncClient) -> Unit = {}, cursor: (VncCursor?) -> Unit = {},
        frame: (VncClient, Int, VncFrame, VncStats) -> Unit,
    ) = peer(mode) { server ->
        var n = 0
        var now = 0L
        lateinit var client: VncClient
        client = VncClient(profile.copy(port = server.port), VncLogin("", null), pins, image, { pixels, stats ->
            frame(client, ++n, pixels, stats)
            now = (if (n % 20 == 1) n + 1 else n) * 100L
        }, {}, cursor, { now })
        client.use {
            before(client)
            if (mode == "cursorLimit") assertThrows(IllegalArgumentException::class.java) { client.run() }
            else assertThrows(EOFException::class.java) { client.run() }
        }
        assertEquals(when (mode) { "quality" -> 41; "resize" -> 4; "cursor" -> 2; else -> 0 }, n)
        assertEquals(mode == "cursor" || mode == "quality", client.deliveredFrame)
    }

    @Test(timeout = 40_000) fun resizeCoalescesUsesAcknowledgedScreenAndStopsOnRefusal() =
        live("resize", before = { it.setViewport(801, 603, true) }) { c, n, pixels, stats ->
            assertEquals(if (n == 1) 2 else 800, pixels.width)
            assertEquals(if (n == 1) 1 else 602, pixels.height)
            assertEquals(if (n < 3) VncResize.AVAILABLE else VncResize.REFUSED, stats.resize)
            if (n == 1) {
                c.setViewport(960, 640, true)
                c.setViewport(1001, 777, true)
            }
            if (n >= 3) c.setViewport(1200, 900, true)
            if (n == 4) c.chord(VncKeys.ESC)
        }

    @Test fun resizeRequiresPermissionLayoutAndMeaningfulChange() {
        val screens = listOf(VncScreen(33, 0, 0, 400, 600, 42), VncScreen(34, 400, 0, 400, 600, 0))
        val bytes = java.io.ByteArrayOutputStream()
        val out = java.io.DataOutputStream(bytes)
        for (os in listOf("generic", "linux", "macos", "ios")) {
            assertEquals(os == "generic" || os == "linux", profile.copy(targetOs = os).autoResizeDefault)
            val d = VncDisplay(os)
            fun update(w: Int, h: Int, enabled: Boolean) {
                d.viewport(w, h, enabled)
                d.sendIfNeeded(out, 800, 600)
            }
            update(4097, 123, true)
            d.announce(0, 0, screens)
            assertEquals(screens, d.screens)
            update(4097, 123, false)
            update(815, 614, true)
            update(800, 600, true)
            assertEquals(0, bytes.size())
            update(4097, 123, true)
            d.announce(1, 0, screens)
            update(4097, 123, true)
            assertEquals(if (os == "ios") 0 else 24, bytes.size())
            if (os != "ios") DataInputStream(bytes.toByteArray().inputStream()).use {
                assertEquals(0xfb00, it.readUnsignedShort())
                assertEquals(4096, it.readUnsignedShort())
                assertEquals(320, it.readUnsignedShort())
            }
            bytes.reset()
        }
    }

    @Test(timeout = 40_000) fun qualitySwitchesInPlaceThenAdaptsToMeasuredFence() =
        live("quality") { c, n, _, stats ->
            if (n == 1) listOf("high", "high", "low", "balanced", "auto").forEach(c::setQualityPreset)
            assertEquals("auto", stats.preset)
            assertEquals(if (n < 41) VncTier.BALANCED else VncTier.LOW, stats.tier)
            if (n == 41) {
                assertEquals(200L, stats.rtt)
                assertEquals(10, stats.fps)
                c.chord(VncKeys.ESC)
            }
        }

    @Test fun qualityRequiresStableVotesAndCooldown() {
        val q = VncQuality("auto")
        assertFalse(q.observe(1000, 60, null))
        assertFalse(q.observe(2000, 15, 45))
        assertTrue(q.observe(3000, 12, 40))
        assertEquals(VncTier.HIGH, q.tier)
        assertFalse(q.observe(4000, 15, 131))
        assertFalse(q.observe(5000, 15, 130))
        assertFalse(q.observe(6000, 15, 46))
        assertTrue(q.observe(7000, 15, 65))
        assertEquals(VncTier.BALANCED, q.tier)
        assertFalse(q.observe(8000, 2, 22))
        assertTrue(q.observe(11000, 1, null))
        assertEquals(VncTier.LOW, q.tier)
        assertTrue(q.select("high", 12000))
        assertFalse(q.observe(18000, 1, 300))
        assertFalse(q.observe(19000, 1, 300))
        assertEquals(VncTier.HIGH, q.tier)
    }

    @Test(timeout = 40_000) fun cursorUsesHotspotMaskAndHideWithoutModifyingDesktop() {
        val shapes = mutableListOf<VncCursor?>()
        live("cursor", cursor = { shapes.add(it) }) { _, _, pixels, stats ->
            assertEquals("Raw", stats.encoding)
            assertArrayEquals(intArrayOf(0xff010203.toInt(), 0xff040506.toInt()), pixels.pixels)
        }
        assertEquals(2, shapes.size)
        val cursor = checkNotNull(shapes.first())
        assertEquals(listOf(9, 2, 8, 1), listOf(cursor.width, cursor.height, cursor.hotX, cursor.hotY))
        assertArrayEquals(IntArray(18) { if (it in listOf(0, 8, 10)) 0xff112233.toInt() else 0 }, cursor.argbPixels)
        assertNull(shapes.last())
    }

    @Test(timeout = 40_000) fun cursorRejectsOversizeAndInvalidHotspotBeforeReadingPixels() {
        live("cursorLimit") { _, _, _, _ -> fail() }
        RfbDecoder(image).use {
            val src = DataInputStream(ByteArrayInputStream(byteArrayOf()))
            assertThrows(IllegalArgumentException::class.java) { it.cursor(src, 0, 0, 1, 257) }
            assertThrows(IllegalArgumentException::class.java) { it.cursor(src, 1, 0, 1, 1) }
            assertNull(it.cursor(src, 0, 0, 12, 0))
        }
    }

    @Test fun onlyEstablishedTransportFailuresRetryAndRealFramesResetBudget() {
        val recovery = VncRecovery()
        assertNull(recovery.next(EOFException()))
        recovery.delivered()
        for ((index, seconds) in listOf(1, 2, 4, 8, 12).withIndex()) {
            val error = when (index) {
                0 -> EOFException()
                1 -> SocketException()
                2 -> java.net.SocketTimeoutException()
                3 -> java.net.UnknownHostException()
                else -> java.io.IOException()
            }
            assertEquals(VncRecovery.Retry(index + 1, seconds), recovery.next(error))
        }
        assertNull(recovery.next(EOFException()))
        recovery.delivered()
        assertEquals(1, recovery.next(EOFException())?.attempt)
        recovery.delivered()
        assertEquals(1, recovery.next(EOFException())?.attempt)
        assertNull(recovery.next(SocketException(), cancelled = true))
        assertNull(recovery.next(SocketException()))
    }

    @Test fun recoveryNeverRetriesTrustAuthProtocolOrCancellationEvenWhenWrapped() {
        val prompt = HostPinRequired(HostPinPrompt(SshEndpoint.of(profile.host), "new", "old"))
        val failures = listOf(VncLoginRequired(false), VncJumpLoginRequired("Jump"), VncJumpFailed("Jump"),
            prompt, javax.net.ssl.SSLException("TLS"), SshCredentialUnavailable(), java.security.cert.CertificateException(),
            java.util.concurrent.CancellationException(), java.util.zip.ZipException()) +
            VncProtocolError.Reason.entries.map { VncProtocolError("Rejected", it) }
        for (failure in failures) {
            val recovery = VncRecovery()
            recovery.delivered()
            assertNull(recovery.next(failure))
            recovery.delivered()
            assertNull(recovery.next(java.io.IOException(failure)))
        }
    }

    @Test fun tunnelAndFilesResolveOnlyOneLinkedSshIdentity() {
        val host = SshProfileWire(UUID.randomUUID().toString(), "Jump", profile.host, 22, "fixture", "", emptyList(), "", "", 0)
        val other = host.copy(id = UUID.randomUUID().toString())
        val p = profile.copy(connectionMode = "ssh_tunnel", sshProfileId = host.id)
        assertSame(host, p.linkedHost(listOf(other, host)))
        assertNull(p.linkedHost(listOf(other)))
        assertNull(p.linkedHost(listOf(host, host)))
        assertNull(profile.copy(sshProfileId = host.id).linkedHost(listOf(host)))
    }

    @Test fun foregroundClipboardPublishesChangesOnceAndRejectsOversizedText() {
        val guard = VncClipboardGuard()
        assertNull(guard.local(null))
        assertNull(guard.local(""))
        assertEquals("初始", guard.local("初始"))
        assertNull(guard.local("初始"))
        guard.remote("远端")
        repeat(3) { assertNull(guard.local("远端")) }
        assertEquals("新内容", guard.local("新内容"))
        assertNull(guard.local("界".repeat(CLIPBOARD_LIMIT / 3 + 1)))
        assertNull(guard.local("\n".repeat(CLIPBOARD_LIMIT / 2)))
        assertNull(guard.local("新内容"))
    }
}

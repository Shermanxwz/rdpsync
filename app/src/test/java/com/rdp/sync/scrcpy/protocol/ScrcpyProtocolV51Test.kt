// SPDX-License-Identifier: MIT
package com.rdp.sync.scrcpy.protocol

import com.rdp.sync.network.scrcpy.ScrcpyAudioCodec
import com.rdp.sync.network.scrcpy.ScrcpyProfile
import com.rdp.sync.network.scrcpy.ScrcpyQualityPreset
import com.rdp.sync.network.scrcpy.ScrcpyVideoCodec
import com.rdp.sync.network.scrcpy.ScrcpyVideoSource
import com.rdp.sync.scrcpy.adb.AdbClient
import com.rdp.sync.scrcpy.adb.AdbKeyPair
import com.rdp.sync.scrcpy.adb.MockAdbServer
import com.rdp.sync.scrcpy.adb.TcpAdbTransport
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.ByteArrayInputStream
import java.io.ByteArrayOutputStream
import java.nio.ByteBuffer
import java.nio.ByteOrder

class ScrcpyProtocolV51Test {
    @Test
    fun parsesV51SessionConfigKeyframeAndNormalPackets() {
        val out = ByteArrayOutputStream()
        // 1. v5.1 SESSION packet (12 bytes total, NO payload, bit 0 = isClientResize = 1)
        val sessionFlags = (1 shl 31) or 1
        out.write(ByteBuffer.allocate(12).order(ByteOrder.BIG_ENDIAN).putInt(sessionFlags).putInt(1080).putInt(1920).array())

        // 2. CONFIG packet (SPS/PPS)
        val spsPps = byteArrayOf(0x00, 0x00, 0x00, 0x01, 0x67, 0x42)
        out.write(ByteBuffer.allocate(12).order(ByteOrder.BIG_ENDIAN)
            .putLong(ScrcpyPacketReader.PACKET_FLAG_CONFIG)
            .putInt(spsPps.size).array())
        out.write(spsPps)

        // 3. KEY_FRAME packet
        val idr = byteArrayOf(0x00, 0x00, 0x00, 0x01, 0x65, 0x88.toByte())
        val pts1 = 123_456L
        out.write(ByteBuffer.allocate(12).order(ByteOrder.BIG_ENDIAN)
            .putLong(ScrcpyPacketReader.PACKET_FLAG_KEY_FRAME or pts1)
            .putInt(idr.size).array())
        out.write(idr)

        // 4. Normal P-frame
        val pFrame = byteArrayOf(0x00, 0x00, 0x00, 0x01, 0x41, 0x9a.toByte())
        val pts2 = 140_122L
        out.write(ByteBuffer.allocate(12).order(ByteOrder.BIG_ENDIAN)
            .putLong(pts2)
            .putInt(pFrame.size).array())
        out.write(pFrame)

        val reader = ScrcpyPacketReader(ByteArrayInputStream(out.toByteArray()))
        val p1 = reader.readNext() as ScrcpyPacket.Session
        assertTrue(p1.isClientResize)
        assertEquals(1080, p1.width)
        assertEquals(1920, p1.height)

        val p2 = reader.readNext() as ScrcpyPacket.Config
        assertArrayEquals(spsPps, p2.data)

        val p3 = reader.readNext() as ScrcpyPacket.Frame
        assertTrue(p3.isKeyFrame)
        assertEquals(pts1, p3.ptsUs)
        assertArrayEquals(idr, p3.data)

        val p4 = reader.readNext() as ScrcpyPacket.Frame
        assertFalse(p4.isKeyFrame)
        assertEquals(pts2, p4.ptsUs)
        assertArrayEquals(pFrame, p4.data)

        assertNull(reader.readNext())
    }

    @Test
    fun longerTextUsesOnePasteAndClipboardAccountsForUtf8Bytes() {
        val out = ByteArrayOutputStream()
        val writer = ScrcpyControlWriter(out)
        val short = "a".repeat(ScrcpyControlWriter.MAX_INJECT_TEXT_BYTES)
        assertFalse(writer.injectTextOrUnicode(short))
        assertEquals(ScrcpyControlWriter.TYPE_INJECT_TEXT, out.toByteArray()[0])
        out.reset()
        val long = short + "Z"
        ScrcpyControlDispatcher(writer).use { dispatch ->
            assertTrue(dispatch.enqueueTextOrUnicode(long))
            assertTrue(dispatch.flush())
        }
        val paste = out.toByteArray()
        assertEquals(ScrcpyControlWriter.TYPE_SET_CLIPBOARD, paste[0])
        assertEquals(1, paste[9].toInt())
        assertEquals(long, paste.decodeToString(14))
        val boundary = "中😊" + "a".repeat(ScrcpyControlWriter.MAX_CLIPBOARD_BYTES - 7)
        assertTrue(ScrcpyControlWriter.fitsClipboard(boundary))
        assertFalse(ScrcpyControlWriter.fitsClipboard(boundary + "a"))
    }

    @Test
    fun controlWriterEncodesAll22TypesAndRoutesUnicodeToClipboard() {
        val out = ByteArrayOutputStream()
        val writer = ScrcpyControlWriter(out)

        // ASCII -> TYPE_INJECT_TEXT (1)
        assertFalse(writer.injectTextOrUnicode("Hello123"))
        assertEquals(ScrcpyControlWriter.TYPE_INJECT_TEXT, out.toByteArray()[0])
        out.reset()

        // Unicode / Chinese / Emoji -> TYPE_SET_CLIPBOARD (9) with paste=true
        assertTrue(writer.injectTextOrUnicode("你好世界🚀", sequence = 42L))
        val clipBytes = out.toByteArray()
        assertEquals(ScrcpyControlWriter.TYPE_SET_CLIPBOARD, clipBytes[0])
        val clipBuf = ByteBuffer.wrap(clipBytes).order(ByteOrder.BIG_ENDIAN)
        clipBuf.get() // type
        assertEquals(42L, clipBuf.long)
        assertEquals(1.toByte(), clipBuf.get()) // paste=true
        val textLen = clipBuf.int
        val textBytes = ByteArray(textLen).also { clipBuf.get(it) }
        assertEquals("你好世界🚀", textBytes.toString(Charsets.UTF_8))
        out.reset()

        // Verify v5.1 TYPE_RESIZE_DISPLAY is exactly 5 bytes (1B type + 2B uint16 width + 2B uint16 height)
        writer.resizeDisplay(1080, 1920)
        val resizeBytes = out.toByteArray()
        assertEquals(5, resizeBytes.size)
        val resizeBuf = ByteBuffer.wrap(resizeBytes).order(ByteOrder.BIG_ENDIAN)
        assertEquals(ScrcpyControlWriter.TYPE_RESIZE_DISPLAY, resizeBuf.get())
        assertEquals(1080, resizeBuf.short.toInt() and 0xFFFF)
        assertEquals(1920, resizeBuf.short.toInt() and 0xFFFF)
        out.reset()

        // Verify TYPE_INJECT_SCROLL_EVENT scales natural [-16f, 16f] by / 16f before fixed16
        writer.injectScrollEvent(500, 800, 1080, 1920, hScroll = 8f, vScroll = -16f, buttons = 0)
        val scrollBytes = out.toByteArray()
        assertEquals(21, scrollBytes.size)
        val scrollBuf = ByteBuffer.wrap(scrollBytes).order(ByteOrder.BIG_ENDIAN)
        assertEquals(ScrcpyControlWriter.TYPE_INJECT_SCROLL_EVENT, scrollBuf.get())
        assertEquals(500, scrollBuf.int)
        assertEquals(800, scrollBuf.int)
        assertEquals(1080, scrollBuf.short.toInt() and 0xFFFF)
        assertEquals(1920, scrollBuf.short.toInt() and 0xFFFF)
        assertEquals(16384.toShort(), scrollBuf.short) // +8f / 16f = +0.5 -> +16384
        assertEquals(Short.MIN_VALUE, scrollBuf.short) // -16f / 16f = -1.0 -> -32768
        assertEquals(0, scrollBuf.int)
        out.reset()

        // Exercise remaining v5.1 control messages including camera torch/zoom, scanFile, UHID
        writer.injectKeycode(0, 66, 0, 0)
        writer.injectTouchEvent(0, 1L, 500, 800, 1080, 1920, 1.0f, 0, 0)
        writer.backOrScreenOn(0)
        writer.expandNotificationPanel()
        writer.expandSettingsPanel()
        writer.collapsePanels()
        writer.getClipboard(ScrcpyControlWriter.COPY_KEY_COPY)
        writer.setDisplayPower(false)
        writer.rotateDevice()
        writer.uhidCreate(1, 0x1234, 0x5678, "kb", byteArrayOf(0x05, 0x01))
        writer.uhidInput(1, byteArrayOf(0x00, 0x00, 0x04))
        writer.uhidDestroy(1)
        writer.startApp("com.android.settings")
        writer.resetVideo()
        writer.cameraSetTorch(true)
        writer.cameraZoomIn()
        writer.cameraZoomOut()
        writer.scanFile("/sdcard/Download/test.png")
        assertTrue(out.size() > 100)
    }

    @Test
    fun buildLaunchCommandEmitsControlInCameraModeWithoutDisplayOnlyFlags() {
        val cameraProfile = ScrcpyProfile(
            name = "Remote Camera",
            videoSource = ScrcpyVideoSource.CAMERA,
            clipboardAutosync = true,
            stayAwake = true,
            powerOffOnClose = true,
            showTouches = true,
        )
        val cmd = ScrcpyServerOptions.buildLaunchCommand(cameraProfile, scid = "abcdef01", controlEnabled = true)
        assertTrue(cmd.contains("video_source=camera"))
        assertTrue(cmd.contains("control=true"))
        assertFalse(cmd.contains("clipboard_autosync="))
        assertFalse(cmd.contains("stay_awake="))
        assertFalse(cmd.contains("power_off_on_close="))
        assertFalse(cmd.contains("show_touches="))

        val displayProfile = cameraProfile.copy(videoSource = ScrcpyVideoSource.DISPLAY)
        val displayCmd = ScrcpyServerOptions.buildLaunchCommand(displayProfile, scid = "abcdef01", controlEnabled = true)
        assertTrue(displayCmd.contains("control=true"))
        assertTrue(displayCmd.contains("cleanup=false"))
        assertFalse(displayCmd.contains("send_codec_meta="))
        assertTrue(displayCmd.contains("clipboard_autosync=true"))
        assertTrue(displayCmd.contains("stay_awake=true"))

        val queryCmd = ScrcpyServerOptions.buildQueryCommand("list_apps")
        assertTrue(queryCmd.contains("cleanup=false"))
        assertTrue(queryCmd.contains("list_apps=true"))
    }

    @Test
    fun deviceMessageReaderDecodesClipboardAckAndUhidOutput() {
        val out = ByteArrayOutputStream()
        val clip = "synced clipboard".toByteArray(Charsets.UTF_8)
        out.write(ScrcpyDeviceMessageReader.TYPE_CLIPBOARD)
        out.write(ByteBuffer.allocate(4).order(ByteOrder.BIG_ENDIAN).putInt(clip.size).array())
        out.write(clip)

        out.write(ScrcpyDeviceMessageReader.TYPE_ACK_CLIPBOARD)
        out.write(ByteBuffer.allocate(8).order(ByteOrder.BIG_ENDIAN).putLong(999L).array())

        out.write(ScrcpyDeviceMessageReader.TYPE_UHID_OUTPUT)
        out.write(ByteBuffer.allocate(4).order(ByteOrder.BIG_ENDIAN).putShort(7).putShort(2).array())
        out.write(byteArrayOf(0x01, 0x02))

        val reader = ScrcpyDeviceMessageReader(ByteArrayInputStream(out.toByteArray()))
        assertEquals(ScrcpyDeviceMessage.Clipboard("synced clipboard"), reader.readNext())
        assertEquals(ScrcpyDeviceMessage.AckClipboard(999L), reader.readNext())
        assertEquals(ScrcpyDeviceMessage.UhidOutput(7, byteArrayOf(0x01, 0x02)), reader.readNext())
        assertNull(reader.readNext())
    }

    @Test(timeout = 20_000)
    fun protocolSessionHandlesHandshakeAndGracefulAudioDegradation() {
        val mockAdb = MockAdbServer(localAbstractHandler = { openOrder, _, send, _ ->
            when (openOrder) {
                0 -> {
                    // Video socket: 1B dummy + 64B device name + 4B H264 codecId + 12B v5.1 SESSION
                    val meta = ByteArray(1 + 64 + 4 + 12)
                    meta[0] = 0
                    val name = "Redroid 13 SG".toByteArray(Charsets.UTF_8)
                    System.arraycopy(name, 0, meta, 1, name.size)
                    ByteBuffer.wrap(meta, 65, 4).order(ByteOrder.BIG_ENDIAN).putInt(ScrcpyCodecIds.H264)
                    ByteBuffer.wrap(meta, 69, 12).order(ByteOrder.BIG_ENDIAN)
                        .putInt(1 shl 31)
                        .putInt(720)
                        .putInt(1280)
                    send(meta)
                    Thread.sleep(500)
                }
                1 -> {
                    // Audio socket returns codecId == 0 -> graceful degradation to video-only!
                    send(ByteBuffer.allocate(4).order(ByteOrder.BIG_ENDIAN).putInt(ScrcpyCodecIds.DISABLED).array())
                    Thread.sleep(200)
                }
                2 -> {
                    // Control socket stays open briefly
                    Thread.sleep(500)
                }
            }
        })
        mockAdb.start()
        try {
            val keyPair = AdbKeyPair.generate("scrcpy@rdpsync")
            val profile = ScrcpyProfile(
                name = "Redroid Test",
                videoCodec = ScrcpyVideoCodec.H264,
                audioEnabled = true,
                audioCodec = ScrcpyAudioCodec.OPUS,
            )
            TcpAdbTransport("127.0.0.1", mockAdb.port).use { transport ->
                AdbClient(transport, keyPair).use { client ->
                    client.connect()
                    ScrcpyProtocolSession.start(client, profile, scid = "1a2b3c4d").use { session ->
                        assertEquals("Redroid 13 SG", session.deviceName)
                        assertEquals(ScrcpyCodecIds.H264, session.videoCodecId)
                        assertTrue(session.audioDegraded)
                        assertNull(session.audioStream)
                        assertNotNull(session.controlWriter)
                        val pkt = session.videoReader.readNext() as ScrcpyPacket.Session
                        assertEquals(720, pkt.width)
                        assertEquals(1280, pkt.height)
                    }
                }
            }
        } finally {
            mockAdb.close()
        }
    }

    @Test
    fun parsesCameraDisplayAppAndEncoderOutputs() {
        val cameras = ScrcpyInfoParsers.parseCameras(
            """
            List of cameras:
                --camera-id=0    (back, 4032x3024, fps=[15, 30, 60])
                --camera-id=1    (front, 1920x1080, fps=[30])
            """.trimIndent()
        )
        assertEquals(2, cameras.size)
        assertEquals("0", cameras[0].id)
        assertEquals(listOf(15, 30, 60), cameras[0].fps)

        val displays = ScrcpyInfoParsers.parseDisplays(
            """
            List of displays:
                --display-id=0    (720x1280)
                --display-id=2    (1920x1080)
            """.trimIndent()
        )
        assertEquals(2, displays.size)
        assertEquals(720, displays[0].width)

        val apps = ScrcpyInfoParsers.parseApps(
            """
             * Settings                        com.android.settings
             - Terminal                        com.example.terminal
            """.trimIndent()
        )
        assertEquals(2, apps.size)
        assertTrue(apps[0].isSystem)
        assertEquals("com.example.terminal", apps[1].packageName)

        val encoders = ScrcpyInfoParsers.parseEncoders(
            """
                --video-codec=h264 --video-encoder='OMX.google.h264.encoder' (sw)
                --audio-codec=opus --audio-encoder='c2.android.opus.encoder' (sw)
            """.trimIndent()
        )
        assertEquals(2, encoders.size)
        assertEquals("h264", encoders[0].codec)
        assertEquals("c2.android.opus.encoder", encoders[1].encoderName)
    }

    @Test
    fun adaptivePolicyResolvesRedroidSoftEncoderAndPhysicalHardwareTiers() {
        val autoProfile = ScrcpyProfile(
            name = "OVH Redroid 13",
            qualityPreset = ScrcpyQualityPreset.AUTO,
            videoCodec = ScrcpyVideoCodec.H265,
            audioEnabled = true,
        )

        val redroidProbe = buildString {
            appendLine("redroid")
            appendLine("__SEP__")
            appendLine("")
            appendLine("__SEP__")
            appendLine("2")
            appendLine("__SEP__")
            appendLine("/vendor/etc/media_codecs.xml:OMX.redroid.h264.encoder")
            appendLine("/vendor/etc/media_codecs_google_audio.xml:OMX.google.aac.encoder")
            appendLine("/vendor/etc/media_codecs_google_video.xml:OMX.google.h264.decoder")
            appendLine("/vendor/etc/media_codecs_google_video.xml:OMX.google.h264.encoder")
        }
        val dRedroid = ScrcpyAdaptivePolicy.resolve(autoProfile, redroidProbe, rttMs = 52L)
        assertTrue(dRedroid.isAdaptiveApplied)
        assertTrue(dRedroid.isSoftwareOnly)
        assertEquals(ScrcpyVideoCodec.H264, dRedroid.effectiveProfile.videoCodec)
        assertEquals(1280, dRedroid.effectiveProfile.maxSize)
        assertEquals(30, dRedroid.effectiveProfile.maxFps)
        assertEquals(2_500_000, dRedroid.effectiveProfile.videoBitRate)
        assertFalse(dRedroid.effectiveProfile.audioEnabled)

        val hwPhoneProbe = "qcom\n__SEP__\n0\n__SEP__\n8\n__SEP__\nc2.qti.avc.encoder\nc2.android.avc.encoder\n"
        val dLan = ScrcpyAdaptivePolicy.resolve(autoProfile, hwPhoneProbe, rttMs = 8L)
        assertTrue(dLan.isAdaptiveApplied)
        assertFalse(dLan.isSoftwareOnly)
        assertEquals(1920, dLan.effectiveProfile.maxSize)
        assertEquals(60, dLan.effectiveProfile.maxFps)
        assertEquals(10_000_000, dLan.effectiveProfile.videoBitRate)
        assertTrue(dLan.effectiveProfile.audioEnabled)

        val dWan = ScrcpyAdaptivePolicy.resolve(autoProfile, hwPhoneProbe, rttMs = 50L)
        assertEquals(1920, dWan.effectiveProfile.maxSize)
        assertEquals(60, dWan.effectiveProfile.maxFps)
        assertEquals(6_000_000, dWan.effectiveProfile.videoBitRate)

        val dHighRtt = ScrcpyAdaptivePolicy.resolve(autoProfile, hwPhoneProbe, rttMs = 120L)
        assertEquals(1280, dHighRtt.effectiveProfile.maxSize)
        assertEquals(45, dHighRtt.effectiveProfile.maxFps)
        assertEquals(3_500_000, dHighRtt.effectiveProfile.videoBitRate)

        val custom = autoProfile.copy(qualityPreset = ScrcpyQualityPreset.CUSTOM, maxFps = 45, videoBitRate = 5_000_000)
        val dCustom = ScrcpyAdaptivePolicy.resolve(custom, redroidProbe, rttMs = 52L)
        assertFalse(dCustom.isAdaptiveApplied)
        assertEquals(45, dCustom.effectiveProfile.maxFps)
        assertEquals(5_000_000, dCustom.effectiveProfile.videoBitRate)
    }
}

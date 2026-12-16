package com.rdp.sync.scrcpy.protocol

import com.rdp.sync.network.scrcpy.ScrcpyProfile
import com.rdp.sync.network.scrcpy.ScrcpyProfileCodec
import com.rdp.sync.network.scrcpy.ScrcpyQualityPreset
import com.rdp.sync.network.scrcpy.ScrcpyVideoSource
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.ByteArrayOutputStream
import java.io.OutputStream
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicInteger

class ScrcpyCeilingV162Test {

    @Test(timeout = 10_000)
    fun controlDispatcherCoalescesTrailingMovesAndPreservesBarriers() {
        val gate = CountDownLatch(1)
        val firstWriteStarted = CountDownLatch(1)
        val captured = ByteArrayOutputStream()
        val batchCount = AtomicInteger(0)

        val blockingOut = object : OutputStream() {
            override fun write(b: Int) {
                captured.write(b)
            }

            override fun write(b: ByteArray, off: Int, len: Int) {
                if (batchCount.incrementAndGet() == 1) {
                    firstWriteStarted.countDown()
                    gate.await(3, TimeUnit.SECONDS)
                }
                synchronized(captured) {
                    captured.write(b, off, len)
                }
            }
        }

        val writer = ScrcpyControlWriter(blockingOut)
        ScrcpyControlDispatcher(writer, maxBatchBytes = 4096).use { dispatcher ->
            // Trigger first write to block worker thread so subsequent enqueues coalesce deterministically
            dispatcher.enqueueRotateDevice()
            assertTrue(firstWriteStarted.await(3, TimeUnit.SECONDS))
            assertTrue("An in-progress write is not flushed", !dispatcher.flush(25))

            // Enqueue DOWN barrier, 3 MOVEs on pointer 1, 2 MOVEs on pointer 2, then UP barrier
            dispatcher.enqueueTouch(action = 0, pointerId = 1L, x = 10, y = 10, screenW = 720, screenH = 1280, pressure = 1f)
            dispatcher.enqueueTouch(action = 2, pointerId = 1L, x = 20, y = 20, screenW = 720, screenH = 1280, pressure = 1f)
            dispatcher.enqueueTouch(action = 2, pointerId = 1L, x = 30, y = 30, screenW = 720, screenH = 1280, pressure = 1f)
            dispatcher.enqueueTouch(action = 2, pointerId = 1L, x = 40, y = 40, screenW = 720, screenH = 1280, pressure = 1f)
            dispatcher.enqueueTouch(action = 2, pointerId = 2L, x = 100, y = 200, screenW = 720, screenH = 1280, pressure = 1f)
            dispatcher.enqueueTouch(action = 2, pointerId = 2L, x = 150, y = 250, screenW = 720, screenH = 1280, pressure = 1f)
            dispatcher.enqueueTouch(action = 1, pointerId = 1L, x = 40, y = 40, screenW = 720, screenH = 1280, pressure = 0f)

            gate.countDown()
            assertTrue(dispatcher.flush(3_000L))
            assertTrue("Expected at least 3 coalesced moves", dispatcher.totalCoalescedMoves >= 3L)
        }

        val bytes = captured.toByteArray()
        // 1B rotate + 4 * 32B touch events (DOWN, latest MOVE p1, latest MOVE p2, UP) = 129 bytes
        assertEquals(1 + 4 * 32, bytes.size)
        assertEquals(ScrcpyControlWriter.TYPE_ROTATE_DEVICE, bytes[0])

        val buf = ByteBuffer.wrap(bytes, 1, 4 * 32).order(ByteOrder.BIG_ENDIAN)
        // Event 0: DOWN p1 (x=10)
        assertEquals(ScrcpyControlWriter.TYPE_INJECT_TOUCH_EVENT, buf.get())
        assertEquals(0.toByte(), buf.get())
        assertEquals(1L, buf.long)
        assertEquals(10, buf.int)
        buf.position(1 + 32)
        // Event 1: coalesced MOVE p1 (x=40)
        assertEquals(ScrcpyControlWriter.TYPE_INJECT_TOUCH_EVENT, buf.get())
        assertEquals(2.toByte(), buf.get())
        assertEquals(1L, buf.long)
        assertEquals(40, buf.int)
        buf.position(1 + 64)
        // Event 2: coalesced MOVE p2 (x=150)
        assertEquals(ScrcpyControlWriter.TYPE_INJECT_TOUCH_EVENT, buf.get())
        assertEquals(2.toByte(), buf.get())
        assertEquals(2L, buf.long)
        assertEquals(150, buf.int)
        buf.position(1 + 96)
        // Event 3: UP p1 (x=40, pressure=0)
        assertEquals(ScrcpyControlWriter.TYPE_INJECT_TOUCH_EVENT, buf.get())
        assertEquals(1.toByte(), buf.get())
        assertEquals(1L, buf.long)
        assertEquals(40, buf.int)
        buf.int // y
        buf.short // w
        buf.short // h
        assertEquals(0.toShort(), buf.short) // pressure == 0
    }

    @Test
    fun adaptiveProbeParsesUhidAndWmMetricsAndServerOptionsIncludeLowLatencyFlags() {
        val rawProbe = """
            qcom
            __SEP__
            0
            __SEP__
            8
            __SEP__
            c2.qti.avc.encoder
            __SEP__
            1
            __SEP__
            Physical size: 1080x2400
            Override size: 720x1600
            __WM__
            Physical density: 440
            Override density: 320
        """.trimIndent()

        val probe = ScrcpyAdaptivePolicy.parseProbeOutput(rawProbe, rttMs = 18L)
        assertTrue(probe.uhidAvailable)
        assertFalse(probe.isSoftwareOnly)
        val dm = probe.displayMetrics
        assertNotNull(dm)
        assertEquals(1080, dm!!.physicalWidth)
        assertEquals(2400, dm.physicalHeight)
        assertEquals(720, dm.overrideWidth)
        assertEquals(1600, dm.overrideHeight)
        assertEquals(440, dm.physicalDensity)
        assertEquals(320, dm.overrideDensity)

        val noUhidProbe = ScrcpyAdaptivePolicy.parseProbeOutput("redroid\n__SEP__\n0\n__SEP__\n2\n__SEP__\nOMX.google.h264.encoder\n__SEP__\n0\n__SEP__\n", rttMs = 45L)
        assertFalse(noUhidProbe.uhidAvailable)
        assertTrue(noUhidProbe.isSoftwareOnly)

        val profile = ScrcpyProfile(name = "Test", videoSource = ScrcpyVideoSource.DISPLAY)
        val cmd = ScrcpyServerOptions.buildLaunchCommand(profile, scid = "1234abcd")
        assertTrue(cmd.contains("downsize_on_error=true"))
        assertTrue(cmd.contains("video_codec_options=i-frame-interval=2"))
        assertFalse(cmd.contains("flex_display=true"))

        val virtualProfile = profile.copy(newDisplayEnabled = true, newDisplaySpec = "720x1280/320")
        val virtualCmd = ScrcpyServerOptions.buildLaunchCommand(virtualProfile, scid = "1234abcd")
        assertTrue(virtualCmd.contains("new_display=720x1280/320"))
        assertTrue(virtualCmd.contains("flex_display=true"))
    }

    @Test
    fun runtimeAdaptiveMonitorRespectsStaticGuardDowngradeAndUpgradeCooldown() {
        val ladder = ScrcpyAdaptivePolicy.SW_CONSTRAINED_LADDER
        val monitor = ScrcpyRuntimeAdaptiveMonitor(ladder, initialTierIndex = 0, initialNowMs = 0L)

        // 1. Static screen (0 FPS while idle, low RTT) must never trigger downgrade
        for (i in 1..6) {
            val action = monitor.evaluate(
                AdaptiveTelemetrySample(
                    nowMs = i * 2_000L,
                    controlRttMs = 30L,
                    renderedFps = 0,
                    targetFps = 30,
                    maxFrameIntervalMs = 0L,
                    isInteractiveActive = false,
                )
            )
            assertEquals(AdaptiveMonitorAction.Hold, action)
        }
        assertEquals(0, monitor.currentTierIndex)

        // 2. Five consecutive RTT-congested windows (>= 350ms, idle) -> downgrade to tier 1
        var downTimeMs = 0L
        var downAction: AdaptiveMonitorAction = AdaptiveMonitorAction.Hold
        for (i in 1..5) {
            downTimeMs = 18_000L + i * 3_000L
            downAction = monitor.evaluate(
                AdaptiveTelemetrySample(
                    nowMs = downTimeMs,
                    controlRttMs = 400L,
                    renderedFps = 12,
                    targetFps = 30,
                    maxFrameIntervalMs = 200L,
                    isInteractiveActive = false,
                )
            )
            if (i < 5) assertEquals(AdaptiveMonitorAction.Hold, downAction)
        }
        assertTrue(downAction is AdaptiveMonitorAction.SwitchTier)
        assertEquals(1, (downAction as AdaptiveMonitorAction.SwitchTier).newTierIndex)

        // 3. Twelve healthy windows + 30s cooldown -> upgrade back to tier 0
        var upgraded = false
        for (i in 1..22) {
            val now = downTimeMs + i * 3_000L
            val act = monitor.evaluate(
                AdaptiveTelemetrySample(
                    nowMs = now,
                    controlRttMs = 25L,
                    renderedFps = 25,
                    targetFps = 25,
                    maxFrameIntervalMs = 45L,
                    isInteractiveActive = false,
                    traffic = ScrcpyStreamPressure.Window(0, 0, 2_000_000, 12),
                )
            )
            if (act is AdaptiveMonitorAction.SwitchTier) {
                assertTrue("Upgrade must respect 30s cooldown", now - downTimeMs >= ScrcpyRuntimeAdaptiveMonitor.UPGRADE_COOLDOWN_MS)
                assertEquals(0, act.newTierIndex)
                upgraded = true
                break
            }
        }
        assertTrue("Expected upgrade back to tier 0 after sustained healthy windows + cooldown", upgraded)
    }

    @Test
    fun resolutionPlannerRespectsAspectRatioPixelBudgetAlignmentAndLosslessRestore() {
        val metrics = DisplayMetricsProbe(
            physicalWidth = 1080,
            physicalHeight = 2400,
            overrideWidth = null,
            overrideHeight = null,
            physicalDensity = 440,
            overrideDensity = null,
        )

        // Constrained 2-core SW device: must stay within 960,000 px and 16px aligned
        val swPlan = ScrcpyResolutionPlanner.plan(
            clientWidthPx = 2560,
            clientHeightPx = 1440,
            isSoftwareOnly = true,
            cpuCores = 2,
            tierMaxSize = 1280,
            physMetrics = metrics,
        )
        assertNotNull(swPlan)
        assertEquals(0, swPlan!!.width % 16)
        assertEquals(0, swPlan.height % 16)
        assertTrue(swPlan.width * swPlan.height <= ScrcpyResolutionPlanner.SW_CONSTRAINED_PIXEL_BUDGET)
        assertTrue(swPlan.densityDpi in ScrcpyResolutionPlanner.MIN_DPI..ScrcpyResolutionPlanner.MAX_DPI)
        assertTrue(swPlan.width > swPlan.height)

        // Hardware device: capped at min(tierMaxSize, 1920)
        val hwPlan = ScrcpyResolutionPlanner.plan(
            clientWidthPx = 3840,
            clientHeightPx = 2160,
            isSoftwareOnly = false,
            cpuCores = 8,
            tierMaxSize = 1920,
            physMetrics = metrics,
        )
        assertNotNull(hwPlan)
        assertEquals(1920, hwPlan!!.width)
        assertEquals(1072, hwPlan.height) // 1080 aligned down to 16px
        assertEquals(0, hwPlan.width % 16)
        assertEquals(0, hwPlan.height % 16)

        // Lossless restore: no prior override -> reset
        val resetCmd = ScrcpyResolutionPlanner.buildRestoreCommand(metrics)
        assertTrue(resetCmd.contains("wm size reset"))
        assertTrue(resetCmd.contains("wm density reset"))

        // Lossless restore: with prior override -> exact previous override restored
        val withOverride = metrics.copy(overrideWidth = 900, overrideHeight = 1600, overrideDensity = 300)
        val restoreCmd = ScrcpyResolutionPlanner.buildRestoreCommand(withOverride)
        assertTrue(restoreCmd.contains("wm size 900x1600"))
        assertTrue(restoreCmd.contains("wm density 300"))
    }

    @Test
    fun profileCodecRoundTripsAdaptiveResolutionAndDefaultsFalseForLegacyJson() {
        val profile = ScrcpyProfile(
            name = "Cloud Phone",
            sshHost = "example.invalid",
            sshUsername = "admin",
            qualityPreset = ScrcpyQualityPreset.AUTO,
            adaptiveResolution = true,
        )
        val encoded = ScrcpyProfileCodec.encode(listOf(profile))
        assertTrue(encoded.contains("\"adaptiveResolution\":true"))

        val decoded = ScrcpyProfileCodec.decode(encoded)
        assertEquals(1, decoded.size)
        assertTrue(decoded[0].adaptiveResolution)

        // Backward compatibility: legacy JSON without adaptiveResolution field defaults to false
        val legacyJson = encoded.replace(",\"adaptiveResolution\":true", "")
        val legacyDecoded = ScrcpyProfileCodec.decode(legacyJson)
        assertEquals(1, legacyDecoded.size)
        assertFalse(legacyDecoded[0].adaptiveResolution)
    }
}

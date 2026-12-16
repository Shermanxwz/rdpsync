// SPDX-License-Identifier: MIT
package com.rdp.sync.scrcpy.protocol

import com.rdp.sync.network.scrcpy.ScrcpyConnectionMode
import com.rdp.sync.network.scrcpy.ScrcpyProfile
import com.rdp.sync.network.scrcpy.ScrcpyQualityPreset
import com.rdp.sync.network.scrcpy.ScrcpyVideoSource
import org.junit.Assert.*
import org.junit.Test

class ScrcpyPressureTest {
    private val ladder = ScrcpyAdaptivePolicy.HW_LADDER

    private fun tick(
        time: Long, rtt: Long = -1, pending: Long = 0, touching: Boolean = false,
        traffic: ScrcpyStreamPressure.Window = ScrcpyStreamPressure.Window(0, 0, 0, 0),
        recent: Boolean = false,
    ) = AdaptiveTelemetrySample(time, rtt, 24, 30, 41, touching, pending, traffic, recent)

    @Test fun recordingPauseKeepsAppliedRateUntilRecoveryIsMeasured() {
        val m = ScrcpyRuntimeAdaptiveMonitor(ladder)
        m.reset(0, 1000, 600_000)
        repeat(6) { m.evaluate(tick(1500 + 500L * it, 25)) }
        assertEquals(600_000, m.bitRate)
        val moving = ScrcpyStreamPressure.Window(0, 0, 550_000, 12)
        repeat(4) { m.evaluate(tick(4500 + 500L * it, 25, traffic = moving)) }
        assertEquals(675_000, m.bitRate)
        assertEquals(0, m.currentTierIndex)
    }

    @Test fun autoDisplayAloneGetsTheLiveEncoder() {
        val profile = ScrcpyProfile(name = "Test", connectionMode = ScrcpyConnectionMode.SSH_TUNNEL)
        for (quality in ScrcpyQualityPreset.entries) {
            for (source in ScrcpyVideoSource.entries) {
                val asset = ScrcpyServerOptions.serverFor(profile.copy(qualityPreset = quality, videoSource = source))
                val auto = quality == ScrcpyQualityPreset.AUTO && source == ScrcpyVideoSource.DISPLAY
                assertEquals(if (auto) "rdpsync-video-5.1-v1.jar" else "scrcpy-server.jar", asset.assetPath.substringAfterLast('/'))
                assertEquals("/data/local/tmp/" + asset.assetPath.substringAfterLast('/'), asset.remotePath)
                assertEquals(if (auto) 221228L else 734514L, asset.size)
                assertEquals(if (auto) "85edc0315270b7210769a81aa8306a33067492044401a347357497c29fb591f3" else ScrcpyServerOptions.SERVER_SHA256, asset.sha256)
            }
        }
        assertEquals(48 * 1024, ScrcpyStreamPressure.openingVideoCredit(24 * 1024, true, true))
        assertEquals(96 * 1024, ScrcpyStreamPressure.openingVideoCredit(150000, true, true))
        assertEquals(256 * 1024, ScrcpyStreamPressure.openingVideoCredit(150000, true, false))
        assertEquals(150000, ScrcpyStreamPressure.openingVideoCredit(150000, false, true))
    }

    @Test fun extendedDragOnCollapsedUplinkReducesRateWithoutResetAndRecovers() {
        val m = ScrcpyRuntimeAdaptiveMonitor(ladder, 0)
        for (i in 1..12) {
            val before = m.bitRate
            val busy = ScrcpyStreamPressure.Window(350L * i, 350, 600_000, 10)
            assertEquals(AdaptiveMonitorAction.Hold, m.evaluate(tick(500L * i, 210, touching = true, traffic = busy)))
            assertTrue(m.bitRate <= before)
        }
        assertEquals(0, m.currentTierIndex)
        val floor = m.bitRate
        assertTrue(floor in 300_000..510_000)
        val clean = ScrcpyStreamPressure.Window(0, 0, 8_000_000, 22)
        for (i in 13..16) m.evaluate(tick(500L * i, 20, touching = true, traffic = clean))
        m.evaluate(tick(8500, 20, traffic = clean))
        assertEquals(0, m.currentTierIndex)
        assertTrue(m.bitRate > floor)
    }

    @Test fun fastAckAloneCannotUpgradeThinVideoAndHealthyProbeRampsGradually() {
        val m = ScrcpyRuntimeAdaptiveMonitor(ladder, 4)
        for (i in 1..90) m.evaluate(tick(500L * i, 15, traffic = ScrcpyStreamPressure.Window(0, 0, 120_000, 12)))
        assertEquals(4, m.currentTierIndex)
        for (i in 91..102) m.evaluate(tick(500L * i, 15, traffic = ScrcpyStreamPressure.Window(0, 0, 850_000, 12)))
        assertEquals(3, m.currentTierIndex)
        assertEquals(1_125_000, m.bitRate)
        for (i in 103..128) m.evaluate(tick(500L * i, 15, traffic = ScrcpyStreamPressure.Window(0, 0, 1_720_000, 12)))
        assertEquals(1_800_000, m.bitRate)
    }

    @Test fun liveRateChangesKeepTouchAndFormatUntilPressurePersists() {
        val m = ScrcpyRuntimeAdaptiveMonitor(ladder, 2)
        for (i in 1..3) {
            val traffic = ScrcpyStreamPressure.Window(210L + i * 20L, 20, 3_000_000, 12)
            assertEquals(AdaptiveMonitorAction.Hold, m.evaluate(tick(i * 500L, 40, touching = true, traffic = traffic)))
            if (i < 3) assertEquals(3_500_000, m.bitRate)
        }
        val cut = m.bitRate
        assertEquals(2_870_000, cut)
        for (i in 4..8) m.evaluate(tick(i * 500L))
        assertEquals(cut, m.bitRate) // A static page is not evidence of available bandwidth.
        for (i in 9..12) {
            m.evaluate(tick(i * 500L, 40, traffic = ScrcpyStreamPressure.Window(0, -10, 2_700_000, 12)))
        }
        assertTrue(m.bitRate in (cut + 1)..3_500_000)
        assertEquals(2, m.currentTierIndex)
        for (i in 13..20) {
            m.evaluate(tick(i * 500L, 40, touching = true, traffic = ScrcpyStreamPressure.Window(420, 0, 1_800_000, 12)))
        }
        assertEquals(2, m.currentTierIndex)
        assertTrue(m.bitRate < cut)
        assertTrue(m.evaluate(tick(10_500)) is AdaptiveMonitorAction.SwitchTier)
    }

    @Test fun videoTuneUsesTheSameWireFormatOnBothClients() {
        val rate = byteArrayOf(0x70, 0, 15, 66, 64)
        assertArrayEquals(rate + byteArrayOf(0, 0, 0), ScrcpyControlWriter.encodeVideoTune(1_000_000))
        assertArrayEquals(rate + byteArrayOf(3, -64, 24), ScrcpyControlWriter.encodeVideoTune(1_000_000, 960, 24))
        assertThrows(IllegalArgumentException::class.java) { ScrcpyControlWriter.encodeVideoTune(1_000_000, 0, 24) }
    }

    @Test fun onlyReconnectsOnTheSameAutoProfileReuseRecentPressure() {
        val history = ScrcpyReconnectHints()
        val p = ScrcpyProfile(name = "A", connectionMode = ScrcpyConnectionMode.TCP)
        val fast = ScrcpyDeviceProbe("phone", false, 8, emptyList(), 10)
        val active = history.resolve(p, fast, 0)
        history.remember(p, fast, 3, 100)
        assertEquals(0, active.tierIndex)
        assertEquals(3, history.resolve(p, fast, 101).tierIndex)
        assertEquals(0, history.resolve(p.copy(id = "other"), fast, 102).tierIndex)
        assertEquals(0, history.resolve(p.copy(connectionMode = ScrcpyConnectionMode.USB), fast, 103).tierIndex)
        assertEquals(0, history.resolve(p, fast.copy(isQemu = true), 104).tierIndex)
        assertTrue(history.resolve(p, fast.copy(rttMs = 900), 105).tierIndex > 3)
        val manual = p.copy(qualityPreset = ScrcpyQualityPreset.CUSTOM)
        assertEquals(manual, history.resolve(manual, fast, 106).effectiveProfile)
        assertEquals(active, history.resolve(p, fast, 300_100))
        history.remember(p, fast, 2, 400_000)
        history.remember(p, fast, 0, 400_100)
        assertEquals(active, history.resolve(p, fast, 400_200))
    }

    @Test fun frozenAckCounterTriggersBeforeTheDeadlineButNeverCutsADrag() {
        val m = ScrcpyRuntimeAdaptiveMonitor(ladder, 1)
        for (i in 1..7) {
            assertEquals(AdaptiveMonitorAction.Hold, m.evaluate(tick(i * 500L, pending = 500L * i, touching = true)))
        }
        // Even if the ACK arrives between UP and the next sample, act on sustained pressure.
        assertEquals(3, (m.evaluate(tick(4000, recent = true)) as AdaptiveMonitorAction.SwitchTier).newTierIndex)
        assertEquals(AdaptiveMonitorAction.Hold, m.evaluate(tick(4500, pending = 1700)))
    }

    @Test fun variableFrameRateAndClockChangesDoNotLookLikeAQueue() {
        val p = ScrcpyStreamPressure()
        p.received(1000, 123_456_000, 1000)
        p.received(5700, 128_156_000, 1000)
        assertEquals(0L, p.sample(4700).backlogMs)
        p.received(6200, 128_256_000, 1000)
        assertEquals(400L, p.sample(500).growthMs)
        p.received(6250, 128_706_000, 1000)
        assertEquals(0L, p.sample(50).backlogMs)
        p.received(6300, 0, 1000)
        assertEquals(0L, p.sample(50).backlogMs)
        p.resetVideo()
        assertEquals(0, p.sample(500).frames)
    }

    @Test fun saturatedSharedTransportSkipsTiersThenRecoversOneAtATime() {
        val p = ScrcpyStreamPressure()
        val m = ScrcpyRuntimeAdaptiveMonitor(ladder, 1)
        p.received(0, 0, 0)
        for (i in 1..3) {
            p.received(i * 500L, i * 125_000L, 93_750)
            val window = p.sample(500)
            assertEquals(1_500_000L, window.receivedBps)
            m.evaluate(tick(i * 500L, traffic = window))
        }
        assertEquals(900_000, ladder[m.currentTierIndex].videoBitRate)
        for (i in 4..70) m.evaluate(tick(i * 500L))
        assertEquals(4, m.currentTierIndex)
        for (i in 71..99) m.evaluate(tick(i * 500L, rtt = 25, recent = true, traffic = ScrcpyStreamPressure.Window(0, 0, 900_000, 12)))
        assertEquals(4, m.currentTierIndex)
        m.evaluate(tick(50_000, rtt = 25))
        assertEquals(3, m.currentTierIndex)
        for (i in 101..130) m.evaluate(tick(i * 500L, rtt = 25))
        assertEquals(3, m.currentTierIndex)
    }

    @Test fun transientSpikeIdleAndRepeatedStaleDataAreNotEvidence() {
        val m = ScrcpyRuntimeAdaptiveMonitor(ladder, 2)
        val burst = ScrcpyStreamPressure.Window(700, 700, 400_000, 2)
        m.evaluate(tick(6000, 450, 800, traffic = burst))
        for (i in 13..180) m.evaluate(tick(i * 500L, traffic = burst.copy(frames = 0, growthMs = 0)))
        assertEquals(2, m.currentTierIndex)
        val floor = ScrcpyRuntimeAdaptiveMonitor(ladder, ladder.lastIndex)
        repeat(20) { floor.evaluate(tick(it * 500L, pending = 1800)) }
        assertEquals(ladder.lastIndex, floor.currentTierIndex)
    }

    @Test fun failedProbeBacksOffUntilThereIsSustainedHeadroom() {
        val m = ScrcpyRuntimeAdaptiveMonitor(ladder, 4)
        val load = ScrcpyStreamPressure.Window(0, 0, 900_000, 12)
        for (i in 1..60) m.evaluate(tick(i * 500L, rtt = 25, traffic = load, recent = i < 60))
        assertEquals(3, m.currentTierIndex)
        for (i in 61..68) m.evaluate(tick(i * 500L, rtt = 750))
        assertEquals(4, m.currentTierIndex)
        for (i in 69..180) m.evaluate(tick(i * 500L, rtt = 25, traffic = load))
        assertEquals(4, m.currentTierIndex)
        for (i in 181..190) m.evaluate(tick(i * 500L, rtt = 25, traffic = load))
        assertEquals(3, m.currentTierIndex)
    }

    @Test fun virtualViewportMatchesTheDesktopUnderEachCap() {
        val small = ScrcpyResolutionPlanner.plan(640, 960, false, 8, 1920)!!
        assertEquals("640x960/249", small.toNewDisplaySpec())
        val narrow = ScrcpyResolutionPlanner.plan(480, 3000, true, 2, 960)!!
        assertEquals("480x960/200", narrow.toNewDisplaySpec())
        val rotated = ScrcpyResolutionPlanner.plan(3000, 480, true, 2, 720)!!
        assertEquals("720x480/200", rotated.toNewDisplaySpec())
    }

    @Test fun coldProbeNeedsLoadAndNeverInterruptsTouchOrComposition() {
        val m = ScrcpyRuntimeAdaptiveMonitor(ladder, 3, 1_000_000L)
        val load = ScrcpyStreamPressure.Window(10, 0, 1_600_000, 14)
        for (i in 1..15) m.evaluate(tick(1_000_000L + i * 500, 65, traffic = load))
        assertEquals(3, m.currentTierIndex)
        m.evaluate(tick(1_008_000, 65, touching = true, traffic = load))
        assertEquals(3, m.currentTierIndex)
        m.evaluate(tick(1_008_500, 65, traffic = load))
        assertEquals(2, m.currentTierIndex)
        assertEquals(2_250_000, m.bitRate)
        val constrained = ScrcpyRuntimeAdaptiveMonitor(ladder, 3, recentPressure = true)
        for (i in 1..59) constrained.evaluate(tick(i * 500L, 65, traffic = load))
        assertEquals(3, constrained.currentTierIndex)
        constrained.evaluate(tick(30_000, 65, traffic = load))
        assertEquals(2, constrained.currentTierIndex)
    }

    @Test fun shortSwipesAndReadingAccumulateOnlyActiveTimeAndResumeTheRateRamp() {
        val m = ScrcpyRuntimeAdaptiveMonitor(ladder, 3)
        // A second of video, followed by three seconds with no frames.
        for (i in 0..31) {
            val phase = i % 8
            val t = if (phase < 2) ScrcpyStreamPressure.Window(0, 0, 1_500_000, 14)
                else ScrcpyStreamPressure.Window(0, 0, 0, 0)
            m.evaluate(tick((i + 1) * 500L, if (phase < 2) 65 else -1, touching = phase < 2,
                traffic = t, recent = phase < 6).copy(renderedFps = if (phase < 2) 28 else 0))
            if (i < 30) assertEquals(3, m.currentTierIndex)
        }
        assertEquals(2, m.currentTierIndex)
        val start = m.bitRate
        for (i in 32..41) {
            if (i % 8 < 2) m.evaluate(tick((i + 1) * 500L, 65, traffic = ScrcpyStreamPressure.Window(0, 0, 2_000_000, 14)))
            else m.evaluate(tick((i + 1) * 500L).copy(renderedFps = 0))
        }
        assertTrue(m.bitRate > start)
    }

    @Test fun staleObservationsAndControlAcksNeverSubstituteForVideo() {
        val m = ScrcpyRuntimeAdaptiveMonitor(ladder, 3)
        val load = ScrcpyStreamPressure.Window(10, 0, 1_600_000, 14)
        for (i in 1..7) m.evaluate(tick(500L * i, 65, traffic = load))
        for (i in 8..55) m.evaluate(tick(500L * i, 10))
        m.evaluate(tick(28_000, 65, traffic = load))
        assertEquals(3, m.currentTierIndex)
        val blocked = ScrcpyRuntimeAdaptiveMonitor(ladder, 1)
        for (i in 1..75) blocked.evaluate(tick(500L * i, 65, traffic = load.copy(receivedBps = 5_600_000)))
        assertEquals(1, blocked.currentTierIndex)
    }

    @Test fun videoBudgetContractsOnQueueAndRequiresEvidenceToReopen() {
        val b = ScrcpyVideoBudget(6_000_000, 120, true, false, 0)
        assertEquals(96 * 1024, b.opening)
        val jam = ScrcpyStreamPressure.Window(400, 200, 600_000, 8)
        assertEquals(24 * 1024, b.observe(500, 6_000_000, 900, 600, jam))
        repeat(5) { b.observe(1000 + it * 500L, 600_000, 450, 200, jam) }
        assertTrue(b.weak)
        val clean = ScrcpyStreamPressure.Window(0, 0, 6_000_000, 24)
        repeat(2) { b.observe(3500 + it * 500L, 6_000_000, 120, 0, clean) }
        assertEquals(24 * 1024, b.current)
        repeat(16) { b.observe(4500 + it * 500L, 6_000_000, 120, 0, clean) }
        assertFalse(b.weak)
        assertEquals(b.opening, b.current)
        val next = ScrcpyVideoBudget(1_800_000, 120, true, false, b.proven)
        assertTrue(next.opening in 97 * 1024..192 * 1024)
        assertTrue(ScrcpyVideoBudget(1_800_000, 120, true, true, b.proven).opening <= 48 * 1024)
    }

    @Test fun constrainedTrafficCanReopenWithoutImaginaryThroughput() {
        val budget = ScrcpyVideoBudget(6_000_000, 120, true, false, 0)
        val idle = ScrcpyStreamPressure.Window(0, 0, 100_000, 8)
        budget.observe(0, 6_000_000, 650, 500, idle.copy(backlogMs = 600))
        repeat(6) { budget.observe(500L * (it + 1), 6_000_000, 120, 0, idle) }
        assertEquals(24 * 1024, budget.current)
        repeat(24) {
            // Only one credit window per 150ms can actually get through.
            val bps = minOf(6_000_000L, budget.current * 8000L / 150L)
            budget.observe(3500L + it * 500L, 6_000_000, 120, 0, idle.copy(receivedBps = bps))
            if (it < 2) assertEquals(24 * 1024, budget.current)
        }
        assertEquals(budget.opening, budget.current)
        assertTrue(budget.proven in 3_000_000..5_242_880)
        assertEquals(96 * 1024, ScrcpyVideoBudget(6_000_000, 120, true, false, 3_000_000).opening)
    }

    @Test fun weakOpusHintIsLocalScopedAndExpiresWithoutOverwritingManualAudio() {
        val p = ScrcpyProfile(name = "Phone", connectionMode = ScrcpyConnectionMode.SSH_TUNNEL, audioEnabled = true)
        val device = ScrcpyDeviceProbe("phone", false, 8, emptyList(), 65)
        val hints = ScrcpyReconnectHints()
        hints.remember(p, device, 4, 0, weak = true)
        assertEquals(64_000, hints.resolve(p, device, 10).effectiveProfile.audioBitRate)
        assertEquals(96_000, hints.resolve(p.copy(audioBitRate = 96_000), device, 20).effectiveProfile.audioBitRate)
        assertEquals(ScrcpyAdaptivePolicy.resolve(p, device.copy(rttMs = 12)),
            hints.resolve(p, device.copy(rttMs = 12), 30))
        assertEquals(128_000, hints.resolve(p, device, 300_000).effectiveProfile.audioBitRate)
        assertEquals(128_000, p.audioBitRate)
    }

    @Test fun liveTrafficGetsBoundedGraceAndCreditIsBounded() {
        val p = ScrcpyStreamPressure()
        assertFalse(p.controlTimedOut(9500, 9500, 0))
        assertTrue(p.controlTimedOut(10_000, 10_000, 0))
        p.received(10_100, 0, 800)
        assertFalse(p.controlTimedOut(10_500, 10_500, 0))
        assertTrue(p.controlTimedOut(12_000, 12_000, 0))
        assertFalse(p.controlTimedOut(13_000, 13_000, 1))
        assertTrue(p.controlTimedOut(16_000, 16_000, 2))
        assertFalse(p.controlTimedOut(60_000, 0, 2))
        assertEquals(24 * 1024, ScrcpyStreamPressure.videoCredit(500_000, 50))
        assertEquals(24 * 1024, ScrcpyStreamPressure.videoCredit(900_000, 90))
        assertEquals(40_500, ScrcpyStreamPressure.videoCredit(1_800_000, 90))
        assertEquals(12 * 1024, ScrcpyStreamPressure.audioCredit(128_000, 90))
        assertEquals(76_800, ScrcpyStreamPressure.audioCredit(1_536_000, 200))
        assertEquals(150_000, ScrcpyStreamPressure.videoCredit(6_000_000, 100))
        assertEquals(256 * 1024, ScrcpyStreamPressure.videoCredit(100_000_000, 9999))
    }
}

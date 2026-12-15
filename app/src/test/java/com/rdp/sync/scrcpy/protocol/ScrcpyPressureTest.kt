// SPDX-License-Identifier: MIT
package com.rdp.sync.scrcpy.protocol

import com.rdp.sync.network.scrcpy.ScrcpyConnectionMode
import com.rdp.sync.network.scrcpy.ScrcpyProfile
import com.rdp.sync.network.scrcpy.ScrcpyQualityPreset
import org.junit.Assert.*
import org.junit.Test

class ScrcpyPressureTest {
    private val ladder = ScrcpyAdaptivePolicy.HW_LADDER

    private fun tick(
        time: Long, rtt: Long = -1, pending: Long = 0, touching: Boolean = false,
        traffic: ScrcpyStreamPressure.Window = ScrcpyStreamPressure.Window(0, 0, 0, 0),
        recent: Boolean = false,
    ) = AdaptiveTelemetrySample(time, rtt, 24, 30, 41, touching, pending, traffic, recent)

    @Test fun receiveBudgetCanChangeDuringTouchWithoutSwitchingTiers() {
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

    @Test fun stockStreamBoundsBackpressureAndRecoversFullCredit() {
        assertEquals(75_000, ScrcpyStreamPressure.liveCredit(100_000, 4_000_000, 500_000))
        assertEquals(80_000, ScrcpyStreamPressure.liveCredit(100_000, 4_000_000, 3_200_000))
        assertEquals(100_000, ScrcpyStreamPressure.liveCredit(100_000, 4_000_000, 8_000_000))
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
        for (i in 71..99) m.evaluate(tick(i * 500L, rtt = 25, recent = true))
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
        for (i in 1..60) m.evaluate(tick(i * 500L, rtt = 25))
        assertEquals(3, m.currentTierIndex)
        for (i in 61..68) m.evaluate(tick(i * 500L, rtt = 750))
        assertEquals(4, m.currentTierIndex)
        for (i in 69..180) m.evaluate(tick(i * 500L, rtt = 25))
        assertEquals(4, m.currentTierIndex)
        for (i in 181..190) m.evaluate(tick(i * 500L, rtt = 25))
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

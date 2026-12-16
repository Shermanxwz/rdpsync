package com.rdp.sync.ui.rdp

import org.junit.Assert.*
import org.junit.Test

class SessionViewportGeometryTest {
    private val safe = SessionSafeInsets(0, 63, 0, 63)

    private fun compact(ime: Int = 0, availableHeight: Int = 1080) = SessionViewportGeometry.calculate(
        1920, 1080, 1920, availableHeight, 0, 0, safe, ime, 0, 147
    )

    @Test fun quickBarFitsOnlyAboveTheKeyboardWithNinetyPercentStillUsable() {
        val short = compact(ime = 623)
        assertEquals(394, short.localDesktopHeight)
        assertFalse(short.fitsImeQuickBar(105))
        assertFalse(short.fitsImeQuickBar(0))
        assertTrue(short.copy(localDesktopHeight = 1050).fitsImeQuickBar(105))
        assertFalse(short.copy(localDesktopHeight = 1049).fitsImeQuickBar(105))
        assertFalse(compact().fitsImeQuickBar(40))
    }

    @Test fun fullViewportReservesUnconsumedSystemBars() {
        val g = compact()
        assertEquals(63, g.top)
        assertEquals(1920, g.width)
        assertEquals(807, g.logicalDesktopHeight)
        assertEquals(807, g.localDesktopHeight)
        assertFalse(g.imeOccluded)
        assertEquals(63, g.desktopTop)
        assertTrue(g.localDesktopHeight / 1080.0 >= 0.72)
    }

    @Test fun keyboardShowAnimationAndHideNeverChangeLogicalViewport() {
        // Composition visibility can still say "hidden" on the first smaller layout.
        // No composition Boolean is part of the remote geometry calculation at all.
        for (ime in listOf(0, 1, 150, 400, 560, 623, 560, 400, 1, 0)) {
            val g = compact(ime)
            assertEquals("IME bottom=$ime", 807, g.logicalDesktopHeight)
            assertTrue(g.localDesktopHeight <= 1080 - safe.top - safe.bottom)
        }
        assertEquals(394, compact(623).localDesktopHeight)
        assertEquals(807, compact(0).localDesktopHeight)
    }

    @Test fun contentCanShrinkBeforeImeInsetsArriveWithoutResizingRemote() {
        val beforeInsets = compact(ime = 0, availableHeight = 247)
        assertEquals(807, beforeInsets.logicalDesktopHeight)
        assertEquals(37, beforeInsets.localDesktopHeight)
        assertEquals(807, compact(623).logicalDesktopHeight)
    }

    @Test fun adjustResizeAlreadyReducedContentDoesNotSubtractImeTwice() {
        val edgeToEdge = compact(560)
        val platformResized = compact(560, availableHeight = 1080 - 560)
        assertEquals(edgeToEdge, platformResized)
        assertEquals(457, platformResized.localDesktopHeight)
        assertEquals(807, platformResized.logicalDesktopHeight)
    }

    @Test fun typingUsesAllSafeSpaceWithoutChangingMeasuredBaseChrome() {
        val compactTyping = compact(560)
        val expandedTyping = SessionViewportGeometry.calculate(
            1920, 1080, 1920, 1080, 0, 0, safe, 560, 168, 316
        )
        assertEquals(807, compactTyping.logicalDesktopHeight)
        assertEquals(470, expandedTyping.logicalDesktopHeight)
        assertEquals(457, compactTyping.localDesktopHeight)
        assertEquals(compactTyping.localDesktopHeight, expandedTyping.localDesktopHeight)
        assertEquals(63, compactTyping.desktopTop)
        assertEquals(63, expandedTyping.desktopTop)
        assertTrue(compactTyping.imeOccluded)
    }

    @Test fun rotationWhileKeyboardOpenUsesNewFullWindowGeometry() {
        val portrait = SessionViewportGeometry.calculate(
            1080, 1920, 1080, 1360, 0, 0, safe, 560, 168, 316
        )
        val landscape = compact(560)
        assertEquals(1310, portrait.logicalDesktopHeight)
        assertEquals(807, landscape.logicalDesktopHeight)
        assertEquals(1080, portrait.width)
        assertEquals(1920, landscape.width)
    }

    @Test fun realWindowResizeAndExpandedChromeStillResizeRemoteDesktop() {
        val expanded = SessionViewportGeometry.calculate(
            1920, 1080, 1920, 1080, 0, 0, safe, 0, 168, 316
        )
        val smallerWindow = SessionViewportGeometry.calculate(
            1600, 800, 1600, 800, 0, 0, safe, 0, 0, 147
        )
        assertEquals(470, expanded.logicalDesktopHeight)
        assertEquals(470, expanded.localDesktopHeight)
        assertEquals(527, smallerWindow.logicalDesktopHeight)
        assertEquals(1600, smallerWindow.width)
        assertEquals(807, compact().logicalDesktopHeight)
    }

    @Test fun alreadyInsetHostDoesNotApplyStatusBarTwice() {
        val insetHost = SessionViewportGeometry.calculate(
            1920, 1080, 1920, 1017, 0, 63, safe, 0, 0, 147
        )
        assertEquals(0, insetHost.top)
        assertEquals(807, insetHost.logicalDesktopHeight)
        assertEquals(807, insetHost.localDesktopHeight)
    }

    @Test fun lateralNavigationAndCutoutAreExcludedAndTinySpaceClampsSafely() {
        val lateral = SessionViewportGeometry.calculate(
            1920, 1080, 1920, 1080, 0, 0, SessionSafeInsets(100, 63, 80, 63), 0, 0, 147
        )
        assertEquals(100, lateral.left)
        assertEquals(1740, lateral.width)
        val occluded = compact(1080)
        assertEquals(807, occluded.logicalDesktopHeight)
        assertEquals(0, occluded.localDesktopHeight)
    }

    @Test fun fullscreenUsesWholeWindowExceptCutoutWithoutBaseChrome() {
        val g = SessionViewportGeometry.calculate(1920, 1080, 1920, 1080, 0, 0,
            SessionSafeInsets(0, 0, 0, 0), 0, 168, 316, fullscreen = true)
        assertEquals(1920, g.logicalDesktopWidth)
        assertEquals(1080, g.logicalDesktopHeight)
        assertEquals(1080, g.localDesktopHeight)
        assertEquals(0, g.desktopTop)
    }

    @Test fun transientBarsOnlyCropLocalFullscreenWithoutResizingRemote() {
        val stableCutout = SessionSafeInsets(80, 0, 0, 0)
        for (visible in listOf(SessionSafeInsets(0, 0, 0, 0), safe,
            SessionSafeInsets(80, 30, 90, 40), SessionSafeInsets(0, 0, 0, 0))) {
            val g = SessionViewportGeometry.calculate(1920, 1080, 1920, 1080, 0, 0,
                stableCutout, 0, 168, 316, fullscreen = true, localSafe = visible)
            assertEquals(1840, g.logicalDesktopWidth)
            assertEquals(1080, g.logicalDesktopHeight)
            assertTrue(g.left >= 80)
            assertTrue(g.left + g.width <= 1920 - visible.right)
            assertTrue(g.desktopTop >= visible.top)
            assertTrue(g.desktopTop + g.localDesktopHeight <= 1080 - visible.bottom)
        }
    }

    @Test fun fullscreenImeAndStaleInsetOrderingKeepFullReferenceFit() {
        val cutout = SessionSafeInsets(0, 30, 0, 0)
        for (ime in listOf(0, 1, 250, 686, 250, 0)) {
            for (available in listOf(1080, 394)) {
                val g = SessionViewportGeometry.calculate(1920, 1080, 1920, available, 0, 0,
                    cutout, ime, 168, 316, fullscreen = true, localSafe = safe)
                assertEquals(1920, g.logicalDesktopWidth)
                assertEquals(1050, g.logicalDesktopHeight)
                assertTrue(g.localDesktopHeight <= available - safe.top)
            }
        }
    }

    @Test fun fullscreenRotationAndExplicitBorderedChoiceAreRealGeometryChanges() {
        val noCutout = SessionSafeInsets(0, 0, 0, 0)
        val portrait = SessionViewportGeometry.calculate(1080, 1920, 1080, 1920, 0, 0,
            noCutout, 0, 168, 316, fullscreen = true)
        val landscape = SessionViewportGeometry.calculate(1920, 1080, 1920, 1080, 0, 0,
            noCutout, 0, 0, 147, fullscreen = true)
        assertEquals(1080, portrait.logicalDesktopWidth)
        assertEquals(1920, portrait.logicalDesktopHeight)
        assertEquals(1920, landscape.logicalDesktopWidth)
        assertEquals(1080, landscape.logicalDesktopHeight)
        assertEquals(807, compact().logicalDesktopHeight)
    }

    @Test fun nonHideableCaptionAndCutoutRemainSafeInFullscreen() {
        val permanent = SessionSafeInsets(75, 80, 25, 0)
        val g = SessionViewportGeometry.calculate(1920, 1080, 1920, 1080, 0, 0,
            permanent, 0, 168, 316, fullscreen = true, localSafe = SessionSafeInsets(0, 0, 0, 0))
        assertEquals(1820, g.logicalDesktopWidth)
        assertEquals(1000, g.logicalDesktopHeight)
        assertEquals(75, g.left)
        assertEquals(80, g.desktopTop)
        assertEquals(1820, g.width)
    }

    @Test fun safeAreaNormalModeWithFloatingHudRespectsSystemBarsWithoutBulkyChrome() {
        // Portrait phone (1080x2400) with status bar + cutout (112px top) and gesture nav bar (72px bottom)
        val phoneSafe = SessionSafeInsets(0, 112, 0, 72)
        val normal = SessionViewportGeometry.calculate(
            1080, 2400, 1080, 2400, 0, 0,
            phoneSafe, imeBottom = 0, headerHeight = 168, toolbarHeight = 316,
            fullscreen = false, floatingHudAlways = true
        )
        assertEquals(1080, normal.logicalDesktopWidth)
        assertEquals(2400 - 112 - 72, normal.logicalDesktopHeight)
        assertEquals(2400 - 112 - 72, normal.localDesktopHeight)
        assertEquals(112, normal.desktopTop)
        assertEquals(0, normal.left)

        // Switching to fullscreen fills entire display (0 top, 0 bottom)
        val edgeToEdge = SessionViewportGeometry.calculate(
            1080, 2400, 1080, 2400, 0, 0,
            SessionSafeInsets(0, 0, 0, 0), imeBottom = 0, headerHeight = 168, toolbarHeight = 316,
            fullscreen = true, floatingHudAlways = true
        )
        assertEquals(1080, edgeToEdge.logicalDesktopWidth)
        assertEquals(2400, edgeToEdge.logicalDesktopHeight)
        assertEquals(0, edgeToEdge.desktopTop)

        // Opening IME in safe-area floating HUD mode preserves logical DISP height
        val typing = SessionViewportGeometry.calculate(
            1080, 2400, 1080, 2400, 0, 0,
            phoneSafe, imeBottom = 840, headerHeight = 168, toolbarHeight = 316,
            fullscreen = false, floatingHudAlways = true
        )
        assertEquals(normal.logicalDesktopHeight, typing.logicalDesktopHeight)
        assertEquals(2400 - 112 - 840, typing.localDesktopHeight)
        assertTrue(typing.imeOccluded)
    }

}

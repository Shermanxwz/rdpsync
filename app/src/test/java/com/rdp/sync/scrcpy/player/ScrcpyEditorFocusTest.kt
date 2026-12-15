// SPDX-License-Identifier: MIT
package com.rdp.sync.scrcpy.player

import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class ScrcpyEditorFocusTest {
    private val live = """
        now=2026-04-01 12:00:00.300000000
        mCurSeq=7
        mCurFocusedWindow=android.os.BinderProxy@acbd
        mInputShown=true
        StartInput #3
        inputType=0x0
        StartInput #4
        time=2026-04-01 12:00:00.121
        reason=CHECK_FOCUS
        inputType=0x12
        SoftInputShowHideHistory #4
        time=2026-04-01 12:00:00.132
        reason=SHOW_SOFT_INPUT
    """.trimIndent()

    @Test fun consumeOnlyFreshExplicitRequestsFromTheLatestEditor() {
        val current = ScrcpyEditorFocus.sample(live, 350)
        assertTrue(current.inputType == 0x12)
        assertTrue(current.shouldOpen(null, null, false))
        assertTrue(ScrcpyEditorFocus.sample(live.replace("ShowHideHistory", "ShowHide"), 350)
            .shouldOpen(null, null, false))
        assertFalse(current.shouldOpen(null, "4", false))
        assertTrue(current.copy(hidden = true).shouldOpen(null, null, true))
        assertFalse(current.copy(hidden = true).shouldOpen(null, "4", true))
        for (stale in listOf(
            live.replace("12:00:00.300", "12:00:02.300"),
            live.replace("SHOW_SOFT_INPUT", "SHOW_AUTO_EDITOR_FORWARD_NAV"),
            live.replace("SHOW_SOFT_INPUT", "SHOW_SETTINGS_ON_CHANGE"),
            live.replace("0x12", "0x0"),
            live.replace("mInputShown=true", "mInputShown=false"),
            live + "\nSoftInputShowHideHistory #5\nreason=HIDE_SOFT_INPUT",
        )) assertFalse(stale, ScrcpyEditorFocus.sample(stale, 350).shouldOpen(null, null, false))
    }

    @Test fun aShowRequestIsNotTheVisibilityOfTheRemoteKeyboard() {
        val hidden = ScrcpyEditorFocus.sample(live + "\nmIsInputViewShown=false", 320)
        assertTrue(hidden.shouldOpen(null, null, true))
        assertTrue(hidden.canTakeOver(true))
        assertFalse(hidden.canTakeOver(false))
        val visible = ScrcpyEditorFocus.sample(live + "\nmIsInputViewShown=true", 320)
        assertFalse(visible.canTakeOver(true))
        assertFalse(visible.canTakeOver(false))
        assertTrue(ScrcpyEditorFocus.sample(live, 320).canTakeOver(true))
    }

    @Test fun visibleWindowWinsOverInflatedGboardViewAndDismissalsDoNotReplayTheTap() {
        val response = live.replace("mInputShown=true", "mInputShown=false") +
            "\nSoftInputShowHideHistory #5\ntime=2026-04-01 12:00:00.166\nreason=HIDE_SOFT_INPUT" +
            "\nSoftInputShowHideHistory #6\ntime=2026-04-01 12:00:00.243\nreason=HIDE_SOFT_INPUT" +
            "\nmDecorViewVisible=false\nmIsInputViewShown=true"
        val result = ScrcpyEditorFocus.sample(response, 350)
        assertTrue(result.canTakeOver(true) && result.shouldOpen(null, null, true))
        assertFalse(result.shouldOpen(null, "4", true))
        assertFalse(result.shouldOpen(null, null, false))
        assertFalse(result.canTakeOver(false))
        assertFalse(ScrcpyEditorFocus.sample(response.replace("ViewVisible=false", "ViewVisible=true"), 350)
            .canTakeOver(true))
        for (other in listOf(response.replace("12:00:00.300", "12:00:02.300"),
            response.replace("CHECK_FOCUS", "WINDOW_FOCUS_GAIN"),
            response.replace("HIDE_SOFT_INPUT", "HIDE_UNSPECIFIED_WINDOW"))) {
            assertFalse(ScrcpyEditorFocus.sample(other, 350).shouldOpen(null, null, true))
        }
    }

    @Test fun waitForColdKeyboardButNeverReplayAnUnrelatedHide() {
        val cold = live.replace("12:00:00.300", "12:00:01.900") +
            "\nSoftInputShowHide #5\ntime=2026-04-01 12:00:00.166\nreason=HIDE_SOFT_INPUT" +
            "\nSoftInputShowHide #6\ntime=2026-04-01 12:00:01.543\nreason=HIDE_SOFT_INPUT" +
            "\nSoftInputShowHide #7\ntime=2026-04-01 12:00:01.814\nreason=HIDE_SOFT_INPUT" +
            "\nmDecorViewVisible=true\nmIsInputViewShown=true"
        val first = ScrcpyEditorFocus.sample(cold, 2_000)
        assertTrue(first.shouldOpen(null, null, true))
        assertFalse(first.canTakeOver(true))
        val closed = cold.replace("ViewVisible=true", "ViewVisible=false")
        val next = ScrcpyEditorFocus.sample(closed, 2_000)
        assertTrue(next.shouldOpen(null, null, true) && next.canTakeOver(true))
        assertFalse(next.shouldOpen(null, "4", true))
        assertFalse(ScrcpyEditorFocus.sample(closed.replace("00.166", "01.166"), 2_000)
            .shouldOpen(null, null, true))
    }

    @Test fun ignoreAutomaticFirstFieldButAllowLaterExplicitTapInThatWindow() {
        val launch = live.replace("reason=CHECK_FOCUS", "reason=WINDOW_FOCUS_GAIN")
        assertFalse(ScrcpyEditorFocus.sample(launch, 350).shouldOpen(null, null, true))
        val entered = launch.replace("12:00:00.121", "11:59:59.121")
        assertTrue(ScrcpyEditorFocus.sample(entered, 350).shouldOpen(null, null, true))
        assertFalse(ScrcpyEditorFocus.sample(entered, 350).shouldOpen(null, "4", true))
    }

    @Test fun missingShowHistoryNeedsSameWindowAndAFreshFocusTransition() {
        val sample = ScrcpyEditorFocus.sample(live.substringBefore("SoftInputShowHideHistory"), 350)
        assertFalse(sample.shouldOpen(null, null, false))
        assertFalse(sample.shouldOpen(sample, null, false))
        val empty = sample.copy(inputType = null, sequence = "6")
        assertTrue(sample.shouldOpen(empty, null, false))
        assertFalse(sample.shouldOpen(empty.copy(windowId = "ab"), null, false))
    }

    @Test fun staleOrIncompleteEditorMetadataNeverJustifiesPanning() {
        listOf(
            "", "mInputShown=true", "mShowRequested=true", "inputType=0x1",
            "mShowRequested=true\ninputType=0x0\ninputType=0x1",
            "mInputShown=true\ninputType=0x80000",
            "mInputShown=true\ninputType=0xF",
            "mInputShown=false\nmShowRequested=false\ninputType=0x20001",
        ).forEach { assertFalse(it, ScrcpyEditorFocus.hasEditor(it)) }
    }

    @Test fun allowOnlyCurrentEditorOfAKnownClass() {
        for (editor in listOf("20001", "12", "3", "24")) {
            assertTrue(ScrcpyEditorFocus.hasEditor("mShowRequested=true\ninputType=0x" + editor))
            assertTrue(ScrcpyEditorFocus.hasEditor("mInputShown=true\ninputType=0x" + editor))
        }
    }
}

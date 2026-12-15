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

    @Test fun hiddenVirtualScreenUsesOnlyANewServedEditorOnThatDisplay() {
        // Android 13 reports no new show and no new system EditorInfo when
        // the IME policy is HIDE. The served editor lives in the client dump.
        val status = """
            now=2026-04-01 12:00:04.300
            mCurSeq=41
            mCurFocusedWindow=android.os.BinderProxy@abba
            mCurTokenDisplayId=8
            mShowRequested=true
            mInputShown=false
            StartInput #40
            time=2026-04-01 12:00:00.032
            reason=WINDOW_FOCUS_GAIN
            inputType=0x0
            SoftInputShowHideHistory #35
            time=2026-04-01 11:59:10.123
            reason=HIDE_SOFT_INPUT_BY_BACK_KEY
            mCurrentTextBoxAttribute
            inputType=0x0
            mServedInputConnection=null
            mCurrentTextBoxAttribute
            inputType=0x12
            mServedInputConnection=RemoteInputConnectionImpl
            mDecorViewVisible=false
            inputType=0x0
            mIsInputViewShown=true
        """.trimIndent()
        fun parse(s: String) = ScrcpyEditorFocus.sample(s, 350, virtualDisplay = true)
        val tap = parse(status)
        assertTrue(tap.inputType == 0x12 && tap.shouldOpen(null, "35", true))
        assertFalse(tap.shouldOpen(tap, null, true))
        assertFalse(tap.shouldOpen(null, tap.requestId, true))
        assertFalse(tap.shouldOpen(null, null, false))
        assertFalse(ScrcpyEditorFocus.sample(status, 350).shouldOpen(null, null, true))
        for (stale in listOf(
            status.replace("ViewVisible=false", "ViewVisible=true"),
            status.replace("mCurTokenDisplayId=8", "mCurTokenDisplayId=0"),
            status.replace("mShowRequested=true", "mShowRequested=false"),
            status.replace("RemoteInputConnectionImpl", "null"),
            status.replace("00.032", "04.203"),
            status.replace("0x12", "0x0"),
            status.replace("0x0", "0x1").replace("=null", "=RemoteInputConnectionImpl"),
        )) assertFalse(stale, parse(stale).shouldOpen(null, null, true))
    }

    @Test fun virtualTrackerUsesTheFocusedClientAndNewRequestEvenWithNoImeToken() {
        val status = """
            now=2026-04-01 12:00:04.300
            mSelfReportedDisplayId=0
            mCurSeq=2
            mFocusedWindow()=android.os.BinderProxy@aa
            mFocusedWindowClient
            mSelfReportedDisplayId=2
            mCurTokenDisplayId=-1
            mImeHiddenByDisplayPolicy=true
            mInputShown=false
            StartInput #1
            time=2026-04-01 12:00:01.123
            reason=SESSION_CREATED_BY_IME
            inputType=0x0
            mImeTrackerService#History
            #5 TYPE_HIDE
            startTime=2026-04-01 12:00:04.211
            reason=HIDE_DISPLAY_IME_POLICY_HIDE
            #4 TYPE_SHOW
            startTime=2026-04-01 12:00:04.211
            reason=SHOW_SOFT_INPUT
            mCurrentEditorInfo
            mServedInputConnection=null
            mCurrentEditorInfo
            inputType=0x1
            mServedInputConnection=RemoteInputConnectionImpl
        """.trimIndent()
        fun tap(s: String) = ScrcpyEditorFocus.sample(s, 350, true)
        val first = tap(status)
        assertTrue(first.windowId == "aa" && first.inputType == 1 && first.displayPolicyHidden)
        assertTrue(first.shouldOpen(null, null, first.displayPolicyHidden))
        assertFalse(first.shouldOpen(first, first.requestId, true))
        val second = tap(status.replace("#4 TYPE_SHOW", "#6 TYPE_SHOW"))
        assertTrue(second.shouldOpen(first, first.requestId, true))
        for (other in listOf(
            status.replace("04.211", "01.211"),
            status.replace("01.123", "04.200"),
            status.replace("mSelfReportedDisplayId=2", "mSelfReportedDisplayId=0"),
            status.replace("HIDE_DISPLAY_IME_POLICY_HIDE", "HIDE_SOFT_INPUT_BY_BACK_KEY"),
            status.replace("mImeHiddenByDisplayPolicy=true", "mImeHiddenByDisplayPolicy=false"),
            status.replace("RemoteInputConnectionImpl", "null"),
            status.replace("SHOW_SOFT_INPUT", "SHOW_AUTO_EDITOR_FORWARD_NAV"),
        )) assertFalse(other, tap(other).shouldOpen(null, null, true))
    }

    @Test fun mirroredSystemDismissalBelongsToTheOriginalTapOnly() {
        val event = live.replace("mInputShown=true", "mInputShown=false") +
            "\nSoftInputShowHideHistory #5\ntime=2026-04-01 12:00:00.196\nreason=HIDE_BUBBLES" +
            "\nmDecorViewVisible=false\nmIsInputViewShown=true"
        for (reason in listOf("HIDE_BUBBLES", "Unknown=19")) {
            val input = event.replace("HIDE_BUBBLES", reason)
            val tap = ScrcpyEditorFocus.sample(input, 340)
            assertTrue(tap.mirrorDismissed && tap.confirmedHidden && tap.canTakeOver(tap.confirmedHidden))
            assertTrue(tap.requestId == "4" && tap.shouldOpen(null, null, true))
            assertFalse(tap.shouldOpen(tap, tap.requestId, true))
            assertFalse(ScrcpyEditorFocus.sample(input, 340, true).mirrorDismissed)
            val stillVisible = ScrcpyEditorFocus.sample(input.replace("Visible=false", "Visible=true"), 340)
            assertFalse(stillVisible.mirrorDismissed || stillVisible.canTakeOver(true))
            assertFalse(ScrcpyEditorFocus.sample(input, 20).mirrorDismissed)
        }
        for (reason in listOf("HIDE_SOFT_INPUT_BY_BACK_KEY", "HIDE_MY_SOFT_INPUT", "Unknown=190", "Unknown=18")) {
            val other = ScrcpyEditorFocus.sample(event.replace("HIDE_BUBBLES", reason), 340)
            assertFalse(other.mirrorDismissed || other.shouldOpen(null, null, true))
        }
        val navigation = ScrcpyEditorFocus.sample(event.replace("CHECK_FOCUS", "WINDOW_FOCUS_GAIN"), 340)
        assertFalse(navigation.shouldOpen(null, null, true))
        val late = event.replace("00.196", "01.010").replace("00.300", "01.200")
        assertFalse(ScrcpyEditorFocus.sample(late, 1_500).mirrorDismissed)
        val observed = ScrcpyEditorFocus.sample(live + "\nmIsInputViewShown=true", 350)
        assertTrue(ScrcpyEditorFocus.sample(late, 1_500, pending = observed).mirrorDismissed)
        for (other in listOf(observed.copy(windowId = "aa"), observed.copy(sequence = "19"),
            observed.copy(requestId = "30"), observed.copy(recentShow = false))) {
            assertFalse(ScrcpyEditorFocus.sample(late, 1_500, pending = other).mirrorDismissed)
        }
    }

    @Test fun missingShowHistoryNeedsSameWindowAndAFreshFocusTransition() {
        val sample = ScrcpyEditorFocus.sample(live.substringBefore("SoftInputShowHideHistory"), 350)
        assertFalse(sample.shouldOpen(null, null, false))
        assertFalse(sample.shouldOpen(sample, null, false))
        val empty = sample.copy(inputType = null, sequence = "6")
        assertTrue(sample.shouldOpen(empty, null, false))
        assertFalse(sample.shouldOpen(empty.copy(windowId = "ab"), null, false))
    }

    @Test fun acceptUserQualifiedHistoryAndNeverConsumeAnUnrelatedAnimation() {
        val hidden = live.replace("mInputShown=true", "mInputShown=false")
            .replace("ShowHideHistory", "ShowHide[10]") +
            "\nSoftInputShowHide[10] #5\ntime=2026-04-01 12:00:00.158\nreason=HIDE_BUBBLES" +
            "\nSoftInputShowHide[10] #6\ntime=2026-04-01 12:00:00.162\nreason=HIDE_SOFT_INPUT_BY_INSETS_API" +
            "\nSoftInputShowHide[10] #7\ntime=2026-04-01 12:00:00.167\nreason=HIDE_SOFT_INPUT_ON_ANIMATION_STATE_CHANGED" +
            "\nmDecorViewVisible=false\nmIsInputViewShown=true"
        val current = ScrcpyEditorFocus.sample(hidden, 350)
        assertTrue(current.requestId == "4" && current.mirrorDismissed)
        assertTrue(current.shouldOpen(null, null, true))
        assertFalse(current.shouldOpen(null, "4", true))
        for (other in listOf("HIDE_SOFT_INPUT_BY_BACK_KEY", "HIDE_SOFT_INPUT_BY_INSETS_API")) {
            val manual = ScrcpyEditorFocus.sample(hidden.replace("HIDE_BUBBLES", other), 350)
            assertFalse(manual.shouldOpen(null, null, true))
        }
    }

    @Test fun queuedShowDuringDismissalMustMatchTheSameEditor() {
        val first = ScrcpyEditorFocus.sample(live + "\nmDecorViewVisible=true\nmIsInputViewShown=true", 350)
        val events = live.replace("mInputShown=true", "mInputShown=false") +
            "\nSoftInputShowHide #5\ntime=2026-04-01 12:00:00.155\nreason=Unknown=19" +
            "\nSoftInputShowHide #6\ntime=2026-04-01 12:00:00.176\nreason=SHOW_SOFT_INPUT" +
            "\nSoftInputShowHide #7\ntime=2026-04-01 12:00:00.192\nreason=HIDE_SOFT_INPUT_BY_INSETS_API" +
            "\nmDecorViewVisible=false\nmIsInputViewShown=true"
        val late = ScrcpyEditorFocus.sample(events, 350)
        assertTrue(late.requestId == "6" && late.follows(first) && late.shouldOpen(null, null, true))
        assertFalse(late.canTakeOver(false))
        assertFalse(late.follows(first.copy(sequence = "8")))
        assertFalse(late.follows(first.copy(windowId = "fe")))
        assertFalse(late.follows(first.copy(inputType = 1)))
        val unrelated = ScrcpyEditorFocus.sample(events.replace("Unknown=19", "HIDE_SOFT_INPUT_BY_BACK_KEY"), 350)
        assertFalse(unrelated.shouldOpen(null, null, true))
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

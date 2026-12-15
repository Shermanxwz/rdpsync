// SPDX-License-Identifier: MIT
package com.rdp.sync.scrcpy.player

import java.time.Duration
import java.time.LocalDateTime
import java.time.format.DateTimeFormatter
import java.util.Locale

/** Sample once after a completed tap. The shell emits metadata only, never text, packages or labels. */
internal object ScrcpyEditorFocus {
    // Old ROMs dump the live EditorInfo. AOSP also keeps start/show rings, oldest first.
    // Filter on device before crossing the transport. Both clocks below are the phone's.
    private const val PREFIX = "date '+now=%Y-%m-%d %H:%M:%S.%N'; dumpsys input_method | "
    private const val FLAGS = "mDecorViewVisible=(true|false)|mIsInputViewShown=(true|false)|" +
        "mInputShown=(true|false)|mShowRequested=(true|false)|mShowExplicitlyRequested=(true|false)|"
    private const val EVENTS = "mCurSeq=[0-9]+|m(Cur)?FocusedWindow([(][)])?=android.os.BinderProxy@[0-9a-fA-F]+|" +
        "StartInput #[0-9]+|SoftInputShowHide(History)?(\\[[0-9]+\\])? #[0-9]+|time=[0-9-]+ [0-9:.]+|" +
        "reason=(Unknown=[0-9]+|[A-Z_]+)|inputType=0x[0-9a-fA-F]+"
    const val QUERY = PREFIX +
        "sed -E '/mImeTrackerService#History:/,\$ { /m(IsInputViewShown|DecorViewVisible)=/!d; }' | " +
        "grep -oE '" + FLAGS + EVENTS + "' | head -n 512"
    // An owned virtual display can hide its IME before a show event is
    // recorded. Only this path also needs tracker and served-client metadata.
    private const val TRACKER = "mImeTrackerService#History"
    const val VIRTUAL_QUERY = PREFIX + "grep -oE '" + FLAGS +
        "mImeHiddenByDisplayPolicy=(true|false)|mCurTokenDisplayId=-?[0-9]+|" +
        "mFocusedWindowClient|mSelfReportedDisplayId=[0-9]+|" +
        "mCurrent(EditorInfo|TextBoxAttribute)|mServedInputConnection=(null|[a-zA-Z0-9.]+)|" +
        TRACKER + "|#[0-9]+ TYPE_(SHOW|HIDE)|startTime=[0-9-]+ [0-9:.]+|" +
        EVENTS + "' | head -n 700"

    private val type = Regex("inputType=0x([0-9a-fA-F]+)")
    private val window = Regex("m(?:Cur)?FocusedWindow(?:[(][)])?=android.os.BinderProxy@([0-9a-fA-F]+)")
    private val display = Regex("mCurTokenDisplayId=([0-9]+)")
    private val focusedDisplay = Regex("mFocusedWindowClient\nmSelfReportedDisplayId=([0-9]+)")
    private val clientAttribute = Regex("(?m)^mCurrent(?:EditorInfo|TextBoxAttribute)$")
    private val trackerRequest = Regex("""(?m)^#([0-9]+) TYPE_(SHOW|HIDE)\nstartTime=([0-9.: -]+)\nreason=([A-Z_]+)$""")
    private val connected = Regex("(?m)^mServedInputConnection=(?:[a-zA-Z0-9.]+[.])?(RemoteInputConnectionImpl|ControlledInputConnectionWrapper|InputConnectionWrapper)$")
    private val seq = Regex("mCurSeq=([0-9]+)")
    private val date = DateTimeFormatter.ofPattern("yyyy-MM-dd HH:mm:ss.SSS", Locale.US)
    // Android 16 includes the user number in the history label.
    private val historyLabel = Regex("""SoftInputShowHide(?:History)?(?:\[[0-9]+\])? #""")
    private val request = Regex("SoftInputShowHideHistory #([0-9]+)")
    private val show = Regex("""(?m)^reason=(SHOW_SOFT_INPUT|SHOW_SOFT_INPUT_BY_INSETS_API|SHOW_INSETS_API|SHOW_SOFT_INPUT_FROM_IME)$""")

    // Android 11–13 can format the SystemUI HIDE_BUBBLES reason as Unknown=19.
    // Never accept a prefix, an arbitrary hide or a Back key as a controller dismissal.
    private val mirrorHide = setOf("reason=HIDE_BUBBLES", "reason=Unknown=19")
    private val hideCompletion = setOf(
        "reason=HIDE_SOFT_INPUT_BY_INSETS_API", "reason=HIDE_SOFT_INPUT_ON_ANIMATION_STATE_CHANGED",
    )

    data class Sample(
        val inputType: Int?,
        val windowId: String?,
        val sequence: String?,
        val requestId: String?,
        val recentShow: Boolean,
        val hasHistory: Boolean,
        val hidden: Boolean,
        val recentFocus: Boolean,
        val inputViewVisible: Boolean?,
        val focusOnNavigation: Boolean,
        val servedOnVirtualDisplay: Boolean = false,
        val displayPolicyHidden: Boolean = false,
        val mirrorDismissed: Boolean = false,
    ) {
        // mInputShown means an IME was requested. It remains true even when
        // Android correctly hides the soft input view for a hardware keyboard.
        val confirmedHidden get() = displayPolicyHidden || mirrorDismissed
        fun canTakeOver(verified: Boolean) = verified && inputViewVisible != true

        // An IME may repeat the request while bringing up a cold window.
        // A different request may supersede it only in the same live editor.
        fun follows(pending: Sample?): Boolean {
            if (pending == null) return true
            if (windowId != pending.windowId || sequence != pending.sequence ||
                inputType != pending.inputType) return false
            return requestId == pending.requestId || (recentShow && windowId != null && sequence != null)
        }

        fun shouldOpen(before: Sample?, consumed: String?, policyHidden: Boolean): Boolean {
            if (inputType == null || focusOnNavigation || (hidden && !policyHidden)) return false
            if (servedOnVirtualDisplay) {
                // No visibility event exists in this case. Only consume the edge
                // into a connected editor, never an unchanged served connection.
                return policyHidden && requestId != consumed && before?.requestId != requestId
            }
            if (recentShow && requestId != consumed) return true
            // Some Android builds omit the visibility history or suppress requests
            // while a hard keyboard is attached. Require a new same-window focus.
            if (hasHistory && (!policyHidden || !hidden)) return false
            return recentFocus && windowId != null && windowId == before?.windowId &&
                sequence != null && sequence != before.sequence && before.inputType == null
        }
    }

    private fun field(text: String): Int? {
        val input = type.find(text)?.groupValues?.get(1)?.toLongOrNull(16)?.toInt() ?: return null
        return input.takeIf { (it and 15) in 1..4 }
    }

    private fun instant(text: String, key: String): LocalDateTime? {
        val value = text.substringAfter(key, "").take(23)
        return runCatching { LocalDateTime.parse(value, date) }.getOrNull()
    }

    private data class Served(val type: Int, val id: String, val time: LocalDateTime? = null)

    private fun servedEditor(
        raw: String, header: String, view: Boolean?, window: String?, sequence: String?,
        recent: (LocalDateTime?) -> Boolean,
    ): Served? {
        if (view == true || sequence == null || "mInputShown=false" !in header) return null
        val screen = (focusedDisplay.find(header) ?: display.find(header))?.groupValues?.get(1)?.toIntOrNull()
        if (screen == null || screen <= 0) return null

        // Client and IME processes can report different editors. Only accept a
        // single client with a live input connection and its own editor type.
        val editor = raw.split(clientAttribute).drop(1).mapNotNull { client ->
            if (connected.containsMatchIn(client)) field(client.substringBefore("mServedInputConnection="))
            else null
        }.singleOrNull() ?: return null

        // On Android 15 the display can have no IME token at all. The tracker
        // lists live requests before completed ones, so order by sequence.
        if (TRACKER in raw) {
            if ("mImeHiddenByDisplayPolicy=true" !in header) return null
            val latest = trackerRequest.findAll(raw.substringAfter(TRACKER))
                .filterNot { it.groupValues[4] == "HIDE_DISPLAY_IME_POLICY_HIDE" }
                .maxByOrNull { it.groupValues[1].toLongOrNull() ?: -1L } ?: return null
            val whenShown = instant(latest.value, "startTime=")
            if (latest.groupValues[2] != "SHOW" || !show.containsMatchIn(latest.value) ||
                !recent(whenShown)) return null
            return Served(editor, "tracker-$screen-" + latest.groupValues[1], whenShown)
        }
        // On Android 13 the only observed transition can be a new served
        // connection with mShowRequested set. Do not reopen that same field.
        if (view != false || window == null || "mShowRequested=true" !in header) return null
        return Served(editor, "display-$screen-$window-$sequence-$editor")
    }

    fun sample(
        metadata: String, ageLimitMs: Long, virtualDisplay: Boolean = false, pending: Sample? = null,
    ): Sample {
        val raw = historyLabel.replace(metadata.replace("\r", ""), "SoftInputShowHideHistory #")
        val status = raw.substringBefore(TRACKER)
        val header = status.substringBefore("StartInput #").substringBefore("SoftInputShowHideHistory #")
        val start = status.substringBefore("SoftInputShowHideHistory #").substringAfterLast("StartInput #", "")
        fun flag(key: String) = raw.substringAfterLast(key, "")
            .substringBefore('\n').trim().toBooleanStrictOrNull()
        // An IME may keep its view inflated after Android has hidden the entire window.
        val decor = flag("mDecorViewVisible=")
        val view = if (decor == false) false else flag("mIsInputViewShown=")
        val history = request.findAll(status).toList()
        val last = history.lastOrNull()
        var index = history.lastIndex
        fun entry(i: Int): String = if (i < 0) "" else status.substring(
            history[i].range.last + 1, history.getOrNull(i + 1)?.range?.first ?: status.length,
        )
        val now = instant(status, "now=")
        val endTime = instant(entry(index), "time=")
        // A recent show followed immediately by our window dismissal is one tap.
        // Consume the original show id even when more than one hide was observed.
        var systemDismissal = false
        if ((decor != null || view != null) && endTime != null) {
            var recognized = false
            while (index > 0 && index >= history.size - 8) {
                val reason = entry(index).lineSequence().firstOrNull { it.startsWith("reason=") } ?: break
                when {
                    !virtualDisplay && reason in mirrorHide -> {
                        systemDismissal = true
                        recognized = true
                    }
                    reason == "reason=HIDE_SOFT_INPUT" && decor != null -> recognized = true
                    !virtualDisplay && reason in hideCompletion -> Unit
                    else -> break
                }
                index--
            }
            // A second show can land *after* our hide, before the first
            // animation finishes. Only join its trailing inset event when a
            // controller dismissal immediately preceded that group of shows.
            if (!recognized && index != history.lastIndex) {
                var first = index
                while (first > 0 && show.containsMatchIn(entry(first - 1))) first--
                val prior = entry(first - 1)
                val previousTime = instant(prior, "time=")
                val priorHide = prior.lineSequence().any { it in mirrorHide || it == "reason=HIDE_SOFT_INPUT" }
                if (!priorHide || previousTime == null || view != false ||
                    Duration.between(previousTime, endTime).toMillis() !in 0L..650L) {
                    index = history.lastIndex
                }
            }
        }
        val event = entry(index)
        val time = instant(event, "time=")
        val dismissed = index != history.lastIndex
        val windowId = window.find(header)?.groupValues?.get(1)
        val sequence = seq.find(header)?.groupValues?.get(1)
        val requestId = history.getOrNull(index)?.groupValues?.get(1)
        // Only extend the pairing interval for a show that this very tap
        // observed in this window before a slow IME finished opening.
        val observed = pending != null && pending.recentShow && !virtualDisplay &&
            requestId != null && pending.requestId == requestId &&
            windowId != null && pending.windowId == windowId && pending.sequence == sequence
        val firstHide = if (dismissed) instant(entry(index + 1), "time=") else null
        val paired = !dismissed || (time != null && firstHide != null && endTime != null &&
            Duration.between(time, firstHide).toMillis() in 0L..(if (observed) 3_000L else 850L) &&
            Duration.between(time, endTime).toMillis() in 0L..(if (observed) 3_800L else 2_200L))
        val focusTime = instant(start, "time=")
        fun recent(t: LocalDateTime?) = t != null && now != null &&
            Duration.between(t, now).toMillis() in -100L..ageLimitMs
        val shown = header.lineSequence().any { it.trim() == "mShowRequested=true" || it.trim() == "mInputShown=true" }
        val hidden = !shown && ("mShowRequested=false" in header || "mInputShown=false" in header)
        val served = if (virtualDisplay && !recent(time)) {
            servedEditor(raw, header, view, windowId, sequence, ::recent)
        } else null
        val recentShow = paired && time != null && recent(time) && show.containsMatchIn(event) &&
            (focusTime == null || !focusTime.isAfter(time.plusNanos(100_000_000L)))
        return Sample(
            inputType = served?.type ?: field(if (type.containsMatchIn(header)) header else start),
            windowId = windowId,
            sequence = sequence,
            requestId = served?.id ?: requestId,
            servedOnVirtualDisplay = served != null,
            displayPolicyHidden = served != null && "mImeHiddenByDisplayPolicy=true" in header,
            mirrorDismissed = systemDismissal && recentShow && view == false && !shown,
            recentShow = recentShow,
            hasHistory = last != null,
            hidden = hidden || dismissed,
            recentFocus = recent(focusTime) && "reason=CHECK_FOCUS" in start,
            inputViewVisible = view,
            // A new screen may request its first field without an editor tap.
            // A later explicit tap in the same editor still has a fresh show time.
            focusOnNavigation = recent(focusTime) && if (served != null) {
                ("reason=WINDOW_FOCUS_GAIN" in start || "reason=SESSION_CREATED_BY_IME" in start) &&
                    (served.time == null || Duration.between(focusTime, served.time).toMillis() < 100L)
            } else {
                "reason=WINDOW_FOCUS_GAIN" in start &&
                    (time == null || Duration.between(focusTime, time).toMillis() < 100L)
            },
        )
    }

    fun hasEditor(status: String): Boolean {
        val snapshot = sample(status, 0)
        return snapshot.inputType != null && !snapshot.hidden &&
            ("mShowRequested=true" in status || "mInputShown=true" in status)
    }
}

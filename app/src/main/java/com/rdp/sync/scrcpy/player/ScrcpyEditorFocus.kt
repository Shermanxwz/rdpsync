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
    const val QUERY = "date '+now=%Y-%m-%d %H:%M:%S.%N'; " +
        "dumpsys input_method | sed '/mImeTrackerService#History:/,\$ { /mIsInputViewShown=/!d; }' | grep -oE '" +
        "mIsInputViewShown=(true|false)|mInputShown=(true|false)|mShowRequested=(true|false)|mShowExplicitlyRequested=(true|false)|" +
        "mCurSeq=[0-9]+|m(Cur)?FocusedWindow=android.os.BinderProxy@[0-9a-fA-F]+|" +
        "StartInput #[0-9]+|SoftInputShowHide(History)? #[0-9]+|time=[0-9-]+ [0-9:.]+|" +
        "reason=[A-Z_]+|inputType=0x[0-9a-fA-F]+' | head -n 512"

    private val type = Regex("inputType=0x([0-9a-fA-F]+)")
    private val window = Regex("m(?:Cur)?FocusedWindow=android.os.BinderProxy@([0-9a-fA-F]+)")
    private val seq = Regex("mCurSeq=([0-9]+)")
    private val date = DateTimeFormatter.ofPattern("yyyy-MM-dd HH:mm:ss.SSS", Locale.US)
    private val request = Regex("SoftInputShowHideHistory #([0-9]+)")
    private val show = Regex("""(?m)^reason=(SHOW_SOFT_INPUT|SHOW_SOFT_INPUT_BY_INSETS_API|SHOW_INSETS_API|SHOW_SOFT_INPUT_FROM_IME)$""")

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
    ) {
        // mInputShown means an IME was requested. It remains true even when
        // Android correctly hides the soft input view for a hardware keyboard.
        fun canTakeOver(verified: Boolean) = verified && inputViewVisible != true

        fun shouldOpen(before: Sample?, consumed: String?, policyHidden: Boolean): Boolean {
            if (inputType == null || focusOnNavigation || (hidden && !policyHidden)) return false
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

    fun sample(metadata: String, ageLimitMs: Long): Sample {
        val status = metadata.replace("\r", "").replace("SoftInputShowHide #", "SoftInputShowHideHistory #")
        val header = status.substringBefore("StartInput #").substringBefore("SoftInputShowHideHistory #")
        val start = status.substringBefore("SoftInputShowHideHistory #").substringAfterLast("StartInput #", "")
        val last = request.findAll(status).lastOrNull()
        val event = last?.let { status.substring(it.range.last + 1) }.orEmpty()
        val now = instant(status, "now=")
        val time = instant(event, "time=")
        val focusTime = instant(start, "time=")
        fun recent(t: LocalDateTime?) = t != null && now != null &&
            Duration.between(t, now).toMillis() in -100L..ageLimitMs
        val shown = header.lineSequence().any { it.trim() == "mShowRequested=true" || it.trim() == "mInputShown=true" }
        val hidden = !shown && ("mShowRequested=false" in header || "mInputShown=false" in header)
        return Sample(
            inputType = field(if (type.containsMatchIn(header)) header else start),
            windowId = window.find(header)?.groupValues?.get(1),
            sequence = seq.find(header)?.groupValues?.get(1),
            requestId = last?.groupValues?.get(1),
            recentShow = time != null && recent(time) && show.containsMatchIn(event) &&
                (focusTime == null || !focusTime.isAfter(time.plusNanos(100_000_000L))),
            hasHistory = last != null,
            hidden = hidden,
            recentFocus = recent(focusTime) && "reason=CHECK_FOCUS" in start,
            inputViewVisible = status.substringAfterLast("mIsInputViewShown=", "")
                .substringBefore('\n').trim().toBooleanStrictOrNull(),
            // A new screen may request its first field without an editor tap.
            // A later explicit tap in the same editor still has a fresh show time.
            focusOnNavigation = recent(focusTime) && "reason=WINDOW_FOCUS_GAIN" in start &&
                (time == null || Duration.between(focusTime, time).toMillis() < 100L),
        )
    }

    fun hasEditor(status: String): Boolean {
        val snapshot = sample(status, 0)
        return snapshot.inputType != null && !snapshot.hidden &&
            ("mShowRequested=true" in status || "mInputShown=true" in status)
    }
}

// SPDX-License-Identifier: MIT
package com.rdp.sync.scrcpy.player

/** Focus hints can guide panning after explicit keyboard activation, never open an editor. */
internal object ScrcpyEditorFocus {
    private val type = Regex("inputType=0x([0-9a-fA-F]+)")

    fun hasEditor(status: String): Boolean {
        // Only the current editor. Ignore later historical or unrelated entries,
        // and ignore TYPE_NULL even when the high bits contain input flags.
        val input = type.find(status)?.groupValues?.get(1)?.toLongOrNull(16) ?: return false
        if ((input and 15L) !in 1L..4L) return false
        return status.lineSequence().any { it.trim() == "mShowRequested=true" || it.trim() == "mInputShown=true" }
    }
}

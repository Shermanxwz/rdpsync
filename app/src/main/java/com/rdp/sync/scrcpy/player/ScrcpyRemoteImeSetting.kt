// SPDX-License-Identifier: MIT
package com.rdp.sync.scrcpy.player

import java.io.IOException

/**
 * One owner per ADB connection, including video restarts. Request and retire never
 * block the caller. Shell reads, writes and restoration run in order on IO threads.
 */
internal class ScrcpyRemoteImeSetting(private val shell: (String) -> String) {
    @Volatile private var requested = false
    @Volatile private var retired = false
    private var suppressed = false
    private var previous: String? = null

    fun request(enabled: Boolean) { requested = enabled }
    fun retire() { retired = true }

    @Synchronized fun reconcile() {
        if (retired || !requested) {
            when (previous) {
                "1" -> write("settings put $KEY 1")
                "null" -> write("settings delete $KEY")
            }
            previous = null
            suppressed = false
            return
        }
        if (suppressed) return
        val current = shell("settings get $KEY").trim()
        if (retired || !requested) return
        when (current) {
            "0" -> Unit // Already hidden by the user. Nothing to undo.
            "1", "null" -> {
                // Keep the original even if the write times out after reaching Android.
                previous = current
                write("settings put $KEY 0")
            }
            else -> throw IOException("Cannot read remote keyboard setting")
        }
        suppressed = true
    }

    private fun write(command: String) {
        val result = shell(command).trim()
        if (result.isNotEmpty() && !result.startsWith("Deleted ")) {
            throw IOException("Cannot update remote keyboard setting")
        }
    }

    private companion object {
        const val KEY = "secure show_ime_with_hard_keyboard"
    }
}

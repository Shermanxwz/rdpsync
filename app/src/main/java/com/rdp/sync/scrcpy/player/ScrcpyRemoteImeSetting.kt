// SPDX-License-Identifier: MIT
package com.rdp.sync.scrcpy.player

import java.io.IOException

/**
 * One owner per ADB connection, including video restarts. Request and retire never
 * block the caller. Shell reads, writes and restoration run in order on IO threads.
 */
internal class ScrcpyRemoteImeSetting(
    private val acquire: (() -> java.io.Closeable)? = null,
    private val show: (() -> Unit)? = null,
    private val shell: (String) -> String,
) {
    private var softwareLease: java.io.Closeable? = null
    @Volatile private var softwareOnly = false
    @Volatile private var showRequested = false
    @Volatile private var requested = false
    @Volatile private var retired = false
    private var suppressed = false
    private var previous: String? = null

    fun request(enabled: Boolean, useSoftware: Boolean = false, reveal: Boolean = false) {
        softwareOnly = useSoftware
        showRequested = !enabled && reveal
        requested = enabled
    }
    fun retire() { retired = true }

    @Synchronized fun reconcile() {
        if (retired || !requested || !softwareOnly) {
            val lease = softwareLease
            softwareLease = null
            lease?.close()
        }
        if (retired || !requested || softwareOnly) {
            when (previous) {
                "1" -> write("settings put $KEY 1")
                "null" -> write("settings delete $KEY")
            }
            previous = null
            suppressed = false
            if (retired) return
            if (requested && softwareOnly && softwareLease == null) {
                softwareLease = acquire?.invoke() ?: throw IOException("No keyboard control stream")
            } else if (!requested && showRequested) {
                showRequested = false
                show?.invoke()
            }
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

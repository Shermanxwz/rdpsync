// SPDX-License-Identifier: MIT
package com.rdp.sync.scrcpy.player

import java.io.Closeable
import java.io.IOException

internal interface RemoteKeyboardLease : Closeable {
    val active: Boolean
    fun verify()
}

/**
 * One device-owned lease per ADB connection. A settings write, or even a
 * successful UHID_CREATE, cannot prove Android accepted an external keyboard.
 * UI calls only publish intent. All round trips run on the serialized IO path.
 */
internal class ScrcpyRemoteImeSetting(
    private val acquire: (hardware: Boolean) -> RemoteKeyboardLease,
    private val show: () -> Unit,
) {
    private class Request(val enabled: Boolean, val hardware: Boolean, val reveal: Boolean)
    @Volatile private var pending = Request(false, false, false)
    @Volatile private var retired = false
    private var applied: Request? = null
    private var lease: RemoteKeyboardLease? = null

    fun request(enabled: Boolean, useSoftware: Boolean = false, reveal: Boolean = false) {
        pending = Request(enabled, !useSoftware, !enabled && reveal)
    }

    fun retire() { retired = true }

    private fun release() {
        val previous = lease ?: return
        lease = null
        applied = null
        previous.close()
    }

    @Synchronized fun reconcile(): Boolean {
        val request = pending
        if (retired || !request.enabled) {
            release()
            if (!retired && request === pending && request.reveal && applied !== request) {
                show()
                applied = request
            }
            return !retired && request === pending
        }
        val current = lease
        if (current == null || !current.active || applied?.hardware != request.hardware) {
            release()
            if (retired || request !== pending) return false
            lease = acquire(request.hardware)
        } else if (request !== applied && request.hardware) {
            // The encoder was re-opened and has a new control socket. Retain
            // the original preference but verify the replacement keyboard.
            try {
                current.verify()
            } catch (_: IOException) {
                runCatching { release() }
                if (retired || request !== pending) return false
                lease = acquire(true)
            }
        }
        if (retired || !pending.enabled) {
            release()
            return false
        }
        applied = request
        return pending === request && lease?.active == true
    }
}

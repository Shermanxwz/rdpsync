// SPDX-License-Identifier: MIT
package com.rdp.sync.vnc

import com.rdp.sync.network.ssh.HostPinRequired
import com.rdp.sync.network.ssh.SshCredentialUnavailable
import java.io.IOException
import java.security.GeneralSecurityException
import java.util.concurrent.CancellationException
import javax.net.ssl.SSLException

/** Owned by one session, across socket attempts. A handshake or a cursor update cannot reset the budget. */
internal class VncRecovery {
    data class Retry(val attempt: Int, val seconds: Int)
    private var attempts = 0
    private var established = false

    fun reset() { attempts = 0; established = false }
    fun delivered() { attempts = 0; established = true }

    fun next(error: Throwable, cancelled: Boolean = false): Retry? {
        if (cancelled || !established || attempts == delays.size || !transient(error)) {
            reset()
            return null
        }
        return Retry(attempts + 1, delays[attempts++])
    }

    private companion object {
        val delays = intArrayOf(1, 2, 4, 8, 12)

        fun transient(error: Throwable): Boolean {
            if (error !is IOException) return false
            var cause: Throwable? = error
            repeat(16) {
                when (val current = cause) {
                    null -> return true
                    is VncProtocolError, is VncLoginRequired, is VncJumpLoginRequired, is VncJumpFailed,
                    is VncPinRequired, is HostPinRequired, is SshCredentialUnavailable,
                    is SSLException, is GeneralSecurityException, is CancellationException,
                    is InterruptedException, is java.util.zip.ZipException, is java.nio.charset.CharacterCodingException,
                    is java.io.FileNotFoundException -> return false
                    else -> cause = current.cause
                }
            }
            return false
        }
    }
}

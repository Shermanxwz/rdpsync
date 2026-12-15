// SPDX-License-Identifier: MIT
package com.rdp.sync.scrcpy.player

import com.rdp.sync.scrcpy.adb.AdbStream
import java.io.IOException
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Job
import kotlinx.coroutines.delay
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch

/** The phone owns restoration even on transport loss or a controller crash. */
internal class ScrcpyImeLease(
    private val stream: AdbStream,
    scope: CoroutineScope,
    lost: () -> Unit,
) : RemoteKeyboardLease {
    @Volatile private var closed = false
    override val active get() = !closed
    override val hardwareReady: Boolean
    private val heartbeat: Job

    init {
        stream.readTimeoutMs = 6_000L
        try {
            hardwareReady = when (stream.inputStream.read()) {
                'H'.code -> true
                'R'.code -> false // uinput hides the IME, but has no UHID endpoint for key reports.
                else -> throw IOException("Keyboard not detected by Android")
            }
            stream.readTimeoutMs = 4_000L
        } catch (e: Exception) {
            stream.close()
            throw e
        }
        heartbeat = scope.launch {
            while (isActive) {
                delay(4_000L)
                synchronized(this@ScrcpyImeLease) {
                    if (closed) return@launch
                    try {
                        exchange("keep", 'R')
                    } catch (_: IOException) {
                        closed = true
                        runCatching { stream.close() }
                        lost()
                        return@launch
                    }
                }
            }
        }
    }

    private fun exchange(command: String, expected: Char) {
        stream.outputStream.write((command + "\n").toByteArray())
        if (stream.inputStream.read() != expected.code) throw IOException("Soft keyboard lease ended")
    }

    @Synchronized override fun verify() {
        if (closed) throw IOException("Keyboard link closed")
        exchange("verify", 'R')
    }

    @Synchronized override fun close() {
        if (closed) return
        closed = true
        heartbeat.cancel()
        stream.use { exchange("stop", 'D') }
    }
}

// SPDX-License-Identifier: MIT
package com.rdp.sync.scrcpy.player

import com.rdp.sync.scrcpy.adb.AdbStream
import java.io.Closeable
import java.io.IOException
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Job
import kotlinx.coroutines.delay
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch

/** No UHID. The phone owns restoration even on transport loss or a controller crash. */
internal class ScrcpyImeLease(
    private val stream: AdbStream,
    scope: CoroutineScope,
    lost: () -> Unit,
) : Closeable {
    private var closed = false
    private val heartbeat: Job

    init {
        stream.readTimeoutMs = 4_000L
        try {
            if (stream.inputStream.read() != 'R'.code) throw IOException("Soft keyboard control unavailable")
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

    @Synchronized override fun close() {
        if (closed) return
        closed = true
        heartbeat.cancel()
        stream.use { exchange("stop", 'D') }
    }
}

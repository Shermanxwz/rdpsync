// SPDX-License-Identifier: MIT
package com.rdp.sync.network.ssh

import java.io.Closeable
import java.io.InputStream
import java.io.InputStreamReader
import java.io.OutputStream
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicReference
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.launch
import kotlinx.coroutines.selects.select

internal class SshSavedCredentialRequired : IllegalStateException("Saved SSH credential required")

internal class SshTerminalSession(
    private val open: (columns: Int, rows: Int) -> PtyHandle,
) : Closeable {
    enum class Status { READY, CONNECTING, CONNECTED, CLOSED, FAILED, KEY_CONFIRMATION, CREDENTIAL_REQUIRED }
    data class Size(val columns: Int, val rows: Int) {
        init { require(columns in 1..160 && rows in 1..80) }
    }

    private val closing = AtomicBoolean(false)
    private val launched = AtomicBoolean(false)
    private val ref = AtomicReference<PtyHandle?>()
    private val activeJob = AtomicReference<Job?>()
    @Volatile private var lastSize = Size(80, 24)
    private val work = CoroutineScope(SupervisorJob() + Dispatchers.IO)
    private val keystrokes = Channel<ByteArray>(64, onUndeliveredElement = { it.fill(0) })
    private val sizes = Channel<Size>(Channel.CONFLATED)
    private val _status = MutableStateFlow(Status.READY)
    val status = _status.asStateFlow()
    private val _prompt = MutableStateFlow<HostPinPrompt?>(null)
    val prompt = _prompt.asStateFlow()
    private val grid = SshTerminalGrid(80, 24)
    private val _frame = MutableStateFlow(grid.frame())
    val frame = _frame.asStateFlow()

    // One controller per connection attempt. It never silently reconnects or approves a key.
    fun start(size: Size) {
        lastSize = size
        if (closing.get() || !launched.compareAndSet(false, true)) return
        grid.resize(size.columns, size.rows)
        _frame.value = grid.frame()
        _status.value = Status.CONNECTING
        val job = work.launch {
            try {
                val handle = open(size.columns, size.rows)
                ref.set(handle)
                if (closing.get()) return@launch
                _status.value = Status.CONNECTED
                coroutineScope {
                    var latestSize = size
                    val writer = launch {
                        try { while (true) select<Unit> {
                            keystrokes.onReceive { bytes ->
                                try {
                                    handle.output.write(bytes)
                                    handle.output.flush()
                                } finally { bytes.fill(0) }
                            }
                            sizes.onReceive { next ->
                                if (latestSize != next) {
                                    handle.resize(next.columns, next.rows)
                                    grid.resize(next.columns, next.rows)
                                    latestSize = next
                                }
                            }
                        } } catch (failure: Exception) {
                            handle.close() // Unblocks the sibling reader on any writer failure.
                            throw failure
                        }
                    }
                    // Keep memory and frame rate bounded even if a remote command floods the PTY.
                    val painter = launch {
                        while (true) { delay(40); _frame.value = grid.frame() }
                    }
                    try {
                        val input = InputStreamReader(handle.input, Charsets.UTF_8)
                        val buffer = CharArray(2048)
                        try {
                            while (true) {
                                val read = input.read(buffer)
                                if (read < 0) break
                                grid.accept(buffer, read)
                            }
                        } finally { buffer.fill('\u0000') }
                    } finally {
                        writer.cancel()
                        painter.cancel()
                        _frame.value = grid.frame()
                    }
                }
                if (!closing.get()) _status.value = Status.CLOSED
            } catch (challenge: HostPinRequired) {
                if (!closing.get()) { _prompt.value = challenge.prompt; _status.value = Status.KEY_CONFIRMATION }
            } catch (_: SshSavedCredentialRequired) {
                if (!closing.get()) _status.value = Status.CREDENTIAL_REQUIRED
            } catch (cancel: CancellationException) {
                throw cancel
            } catch (_: Exception) {
                if (!closing.get()) _status.value = Status.FAILED
            } finally {
                ref.getAndSet(null)?.close()
            }
        }
        activeJob.set(job)
    }

    /** Reconnects the SSH transport while preserving the existing 1200-line terminal scrollback grid. */
    fun reconnect() {
        if (closing.get()) return
        activeJob.getAndSet(null)?.cancel()
        ref.getAndSet(null)?.close()
        _prompt.value = null
        launched.set(false)
        start(lastSize)
    }

    /** Input is bounded. True only means queued, not acknowledged by the host. */
    fun send(text: String): Boolean {
        if (_status.value != Status.CONNECTED || text.length > 4096) return false
        val bytes = text.toByteArray(Charsets.UTF_8)
        if (bytes.isEmpty() || bytes.size > 4096 || keystrokes.trySend(bytes).isFailure) {
            bytes.fill(0)
            return false
        }
        return true
    }

    fun resize(size: Size) { lastSize = size; if (!closing.get()) sizes.trySend(size) }

    fun clearScreen() { grid.clearScreen(); _frame.value = grid.frame() }

    override fun close() {
        if (!closing.compareAndSet(false, true)) return
        _status.value = Status.CLOSED
        _prompt.value = null
        keystrokes.cancel()
        sizes.cancel()
        // JSch disconnect unblocks the reader; close off the UI thread. If open() is
        // still in flight, its own bounded timeout and finally will close the handle.
        ref.getAndSet(null)?.let { handle ->
            CoroutineScope(Dispatchers.IO).launch { handle.close() }
        }
        work.cancel()
    }
}

internal class PtyHandle(
    val input: InputStream,
    val output: OutputStream,
    val resize: (Int, Int) -> Unit,
    private val shutdown: () -> Unit,
) : Closeable {
    private val closed = AtomicBoolean(false)
    override fun close() { if (closed.compareAndSet(false, true)) runCatching { shutdown() } }
}

/** Caller loads the credential on IO and owns its byte arrays. No UI/access is implied here. */
internal fun AndroidSshTransport.openTerminal(
    endpoint: SshEndpoint, username: String, auth: SshAuth, columns: Int, rows: Int,
): PtyHandle {
    val connection = connect(endpoint, username, auth)
    return try {
        val pty = connection.openShell(columns, rows, terminalType = "vt100")
        PtyHandle(pty.input, pty.output, pty::resize) {
            try { pty.close() } finally { connection.close() }
        }
    } catch (failure: Exception) {
        connection.close()
        throw failure
    }
}

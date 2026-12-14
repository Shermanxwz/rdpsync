// SPDX-License-Identifier: MIT
package com.rdp.sync.scrcpy.protocol

import java.io.ByteArrayOutputStream
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.util.ArrayDeque
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicLong

/**
 * Single-thread FIFO coalescing batch dispatcher for scrcpy control packets.
 *
 * Guarantees:
 * - Zero UI-thread blocking: all callers enqueue into an in-memory queue and return immediately.
 * - Strict FIFO ordering with barrier semantics: non-MOVE control messages (`ACTION_DOWN`,
 *   `ACTION_UP`, `ACTION_POINTER_DOWN`, `ACTION_POINTER_UP`, keys, scroll, clipboard, UHID,
 *   resize, etc.) are ordering barriers that MOVE events never cross.
 * - While an ADB `A_WRTE` is in flight, consecutive `ACTION_MOVE` events for the same `pointerId`
 *   in the trailing move run are coalesced in place so only the latest coordinates are sent.
 * - All ready packets are concatenated into a single batch capped at `min(64 KiB, peerMaxData)`
 *   and written via [ScrcpyControlWriter.writeRawBatch] in one ADB `A_WRTE` RTT.
 * - Measures EWMA control RTT (`ewmaRttMs`) around each batch write.
 */
class ScrcpyControlDispatcher(
    private val writer: ScrcpyControlWriter,
    maxBatchBytes: Int = MAX_BATCH_BYTES,
    private val onRttSample: ((Long) -> Unit)? = null,
    private val onError: ((Throwable) -> Unit)? = null,
) : AutoCloseable {

    companion object {
        const val MAX_BATCH_BYTES = 64 * 1024
        const val MIN_BATCH_BYTES = 4096
        const val ACTION_MOVE = 2
    }

    private sealed class QueueEntry(var bytes: ByteArray) {
        class TouchMove(val pointerId: Long, bytes: ByteArray) : QueueEntry(bytes)
        class Barrier(bytes: ByteArray) : QueueEntry(bytes)
    }

    private val effectiveMaxBatch = maxBatchBytes.coerceIn(MIN_BATCH_BYTES, MAX_BATCH_BYTES)
    private val lock = Object()
    private val queue = ArrayDeque<QueueEntry>()
    private val closed = AtomicBoolean(false)

    private val ewmaRttInternal = AtomicLong(-1L)
    private val batchesSentInternal = AtomicLong(0L)
    private val coalescedMovesInternal = AtomicLong(0L)

    val ewmaRttMs: Long get() = ewmaRttInternal.get()
    val totalBatchesSent: Long get() = batchesSentInternal.get()
    val totalCoalescedMoves: Long get() = coalescedMovesInternal.get()

    private val workerThread = Thread(::dispatchLoop, "scrcpy-control-dispatch").apply {
        isDaemon = true
        start()
    }

    /**
     * Enqueues a touch event. `ACTION_MOVE` (2) coalesces with any pending `ACTION_MOVE` for the
     * same [pointerId] after the last non-MOVE barrier; all other touch actions act as barriers.
     */
    fun enqueueTouch(
        action: Int,
        pointerId: Long,
        x: Int,
        y: Int,
        screenW: Int,
        screenH: Int,
        pressure: Float,
        actionButton: Int = 0,
        buttons: Int = 0,
    ) {
        val bytes = ScrcpyControlWriter.encodeTouchEvent(
            action = action,
            pointerId = pointerId,
            x = x,
            y = y,
            screenW = screenW,
            screenH = screenH,
            pressure = pressure,
            actionButton = actionButton,
            buttons = buttons,
        )
        if (action == ACTION_MOVE) {
            enqueueMove(pointerId, bytes)
        } else {
            enqueueBarrier(bytes)
        }
    }

    fun enqueueMove(pointerId: Long, encodedBytes: ByteArray) {
        if (closed.get()) return
        synchronized(lock) {
            if (closed.get()) return
            // Scan backwards from tail until we hit a non-MOVE barrier.
            val iter = queue.descendingIterator()
            while (iter.hasNext()) {
                val entry = iter.next()
                if (entry is QueueEntry.Barrier) break
                if (entry is QueueEntry.TouchMove && entry.pointerId == pointerId) {
                    entry.bytes = encodedBytes
                    coalescedMovesInternal.incrementAndGet()
                    lock.notifyAll()
                    return
                }
            }
            queue.addLast(QueueEntry.TouchMove(pointerId, encodedBytes))
            lock.notifyAll()
        }
    }

    fun enqueueBarrier(encodedBytes: ByteArray) {
        if (closed.get()) return
        synchronized(lock) {
            if (closed.get()) return
            queue.addLast(QueueEntry.Barrier(encodedBytes))
            lock.notifyAll()
        }
    }

    fun enqueueKeycode(action: Int, keycode: Int, repeat: Int = 0, metaState: Int = 0) {
        enqueueBarrier(ScrcpyControlWriter.encodeKeycode(action, keycode, repeat, metaState))
    }

    fun enqueueText(text: String) {
        if (text.isEmpty()) return
        enqueueBarrier(ScrcpyControlWriter.encodeText(text))
    }

    fun enqueueScroll(
        x: Int,
        y: Int,
        screenW: Int,
        screenH: Int,
        hScroll: Float,
        vScroll: Float,
        buttons: Int = 0,
    ) {
        enqueueBarrier(ScrcpyControlWriter.encodeScrollEvent(x, y, screenW, screenH, hScroll, vScroll, buttons))
    }

    fun enqueueBackOrScreenOn(action: Int) {
        enqueueBarrier(ScrcpyControlWriter.encodeBackOrScreenOn(action))
    }

    fun enqueueExpandNotificationPanel() {
        enqueueBarrier(ScrcpyControlWriter.encodeSimple(ScrcpyControlWriter.TYPE_EXPAND_NOTIFICATION_PANEL))
    }

    fun enqueueExpandSettingsPanel() {
        enqueueBarrier(ScrcpyControlWriter.encodeSimple(ScrcpyControlWriter.TYPE_EXPAND_SETTINGS_PANEL))
    }

    fun enqueueCollapsePanels() {
        enqueueBarrier(ScrcpyControlWriter.encodeSimple(ScrcpyControlWriter.TYPE_COLLAPSE_PANELS))
    }

    fun enqueueGetClipboard(copyKey: Int = ScrcpyControlWriter.COPY_KEY_NONE) {
        enqueueBarrier(ScrcpyControlWriter.encodeGetClipboard(copyKey))
    }

    fun enqueueSetClipboard(sequence: Long, text: String, paste: Boolean) {
        enqueueBarrier(ScrcpyControlWriter.encodeSetClipboard(sequence, text, paste))
    }

    fun enqueueTextOrUnicode(text: String, sequence: Long = System.nanoTime()): Boolean {
        if (text.isEmpty()) return false
        val asciiOnly = text.all { it.code in 0x20..0x7E }
        return if (asciiOnly) {
            enqueueText(text)
            false
        } else {
            enqueueSetClipboard(sequence, text, paste = true)
            true
        }
    }

    fun enqueueSetDisplayPower(on: Boolean) {
        enqueueBarrier(ScrcpyControlWriter.encodeSetDisplayPower(on))
    }

    fun enqueueRotateDevice() {
        enqueueBarrier(ScrcpyControlWriter.encodeSimple(ScrcpyControlWriter.TYPE_ROTATE_DEVICE))
    }

    fun enqueueUhidCreate(id: Int, vendorId: Int, productId: Int, name: String, reportDesc: ByteArray) {
        enqueueBarrier(ScrcpyControlWriter.encodeUhidCreate(id, vendorId, productId, name, reportDesc))
    }

    fun enqueueUhidInput(id: Int, data: ByteArray) {
        enqueueBarrier(ScrcpyControlWriter.encodeUhidInput(id, data))
    }

    fun enqueueUhidDestroy(id: Int) {
        enqueueBarrier(ScrcpyControlWriter.encodeUhidDestroy(id))
    }

    fun enqueueStartApp(name: String) {
        enqueueBarrier(ScrcpyControlWriter.encodeStartApp(name))
    }

    fun enqueueResetVideo() {
        enqueueBarrier(ScrcpyControlWriter.encodeSimple(ScrcpyControlWriter.TYPE_RESET_VIDEO))
    }

    fun enqueueCameraSetTorch(on: Boolean) {
        enqueueBarrier(ScrcpyControlWriter.encodeCameraSetTorch(on))
    }

    fun enqueueCameraZoomIn() {
        enqueueBarrier(ScrcpyControlWriter.encodeSimple(ScrcpyControlWriter.TYPE_CAMERA_ZOOM_IN))
    }

    fun enqueueCameraZoomOut() {
        enqueueBarrier(ScrcpyControlWriter.encodeSimple(ScrcpyControlWriter.TYPE_CAMERA_ZOOM_OUT))
    }

    fun enqueueScanFile(path: String) {
        enqueueBarrier(ScrcpyControlWriter.encodeScanFile(path))
    }

    fun enqueueResizeDisplay(width: Int, height: Int) {
        enqueueBarrier(ScrcpyControlWriter.encodeResizeDisplay(width, height))
    }

    /**
     * Waits until all currently queued packets have been written (used in tests or graceful teardown).
     */
    fun drainForTest(timeoutMs: Long = 2_000L): Boolean {
        val deadline = System.currentTimeMillis() + timeoutMs
        synchronized(lock) {
            while (queue.isNotEmpty() && !closed.get()) {
                val rem = deadline - System.currentTimeMillis()
                if (rem <= 0L) return false
                lock.wait(rem.coerceAtMost(20L))
            }
        }
        return true
    }

    private fun dispatchLoop() {
        val batchBuf = ByteArrayOutputStream(4096)
        while (true) {
            val batch: ByteArray = synchronized(lock) {
                while (queue.isEmpty() && !closed.get()) {
                    try {
                        lock.wait()
                    } catch (_: InterruptedException) {
                        if (closed.get()) return
                    }
                }
                if (queue.isEmpty() && closed.get()) return

                batchBuf.reset()
                while (queue.isNotEmpty()) {
                    val next = queue.peekFirst() ?: break
                    val nextSize = next.bytes.size
                    if (batchBuf.size() > 0 && batchBuf.size() + nextSize > effectiveMaxBatch) {
                        break
                    }
                    queue.removeFirst()
                    batchBuf.write(next.bytes)
                    if (batchBuf.size() >= effectiveMaxBatch) break
                }
                lock.notifyAll()
                batchBuf.toByteArray()
            }

            if (batch.isEmpty()) continue
            val t0 = System.nanoTime()
            try {
                writer.writeRawBatch(batch)
                val rttMs = ((System.nanoTime() - t0) / 1_000_000L).coerceAtLeast(0L)
                batchesSentInternal.incrementAndGet()
                val prev = ewmaRttInternal.get()
                val updated = if (prev < 0L) rttMs else ((prev * 3L + rttMs) / 4L)
                ewmaRttInternal.set(updated)
                onRttSample?.invoke(updated)
            } catch (t: Throwable) {
                if (!closed.get()) {
                    onError?.invoke(t)
                }
                return
            }
        }
    }

    override fun close() {
        if (!closed.compareAndSet(false, true)) return
        synchronized(lock) {
            queue.clear()
            lock.notifyAll()
        }
        workerThread.interrupt()
    }
}

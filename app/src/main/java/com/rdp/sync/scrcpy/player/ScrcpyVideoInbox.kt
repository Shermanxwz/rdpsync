// SPDX-License-Identifier: MIT
package com.rdp.sync.scrcpy.player

import com.rdp.sync.scrcpy.protocol.ScrcpyPacket
import java.util.ArrayDeque

/**
 * A bounded hand-off from the socket reader to MediaCodec. No Android APIs or
 * codec operations run under this lock. Compressed delta frames need all prior
 * references, so overflow discards a whole prediction chain, never one P-frame.
 */
internal class ScrcpyVideoInbox {
    private val packets = ArrayDeque<ScrcpyPacket>()
    private var bytes = 0L
    private var session: ScrcpyPacket.Session? = null
    private var config: ScrcpyPacket.Config? = null
    private var waitingForKey = true

    // Keep references (not copies) to the prefix handed to a new decoder until
    // it paints once. A stalled decoder can be replaced without another network
    // round trip. The replay, including unread packets, must fit the same limits.
    private val submitted = ArrayDeque<ScrcpyPacket>()
    private var submittedBytes = 0L
    private var starting = false

    private fun clearPrefix() {
        submitted.clear()
        submittedBytes = 0
        starting = false
    }

    @Synchronized fun presented(expected: ScrcpyPacket.Session) {
        if (session === expected) clearPrefix()
    }

    @Synchronized fun canRetryStartup(expected: ScrcpyPacket.Session): Boolean =
        session === expected && starting && !waitingForKey && submitted.peekFirst() === expected

    @Synchronized fun retryStartup(expected: ScrcpyPacket.Session): Boolean {
        if (!canRetryStartup(expected)) return false
        while (submitted.isNotEmpty()) packets.addFirst(submitted.removeLast())
        bytes += submittedBytes
        clearPrefix() // Never loop if the replacement also stalls.
        return true
    }

    /** Returns true only on a new discontinuity requiring a key frame. */
    @Synchronized fun offer(packet: ScrcpyPacket): Boolean {
        when (packet) {
            is ScrcpyPacket.Session -> {
                session = packet
                config = null
                rewind()
                starting = true
            }
            is ScrcpyPacket.Config -> {
                config = packet
                // Bound repeated codec-specific data even from a broken encoder.
                if (wouldOverflow(packet.data.size)) {
                    rewind()
                    return true
                }
                packets.addLast(packet)
                bytes += packet.data.size
            }
            is ScrcpyPacket.Frame -> {
                if (waitingForKey && !packet.isKeyFrame) return false
                // A complete fresh key frame can supersede a stale prediction
                // chain before the queue fills, even during decoder startup.
                if (wouldOverflow(packet.data.size) || (packet.isKeyFrame && !waitingForKey && packets.size >= 8)) {
                    val stillStarting = starting
                    rewind()
                    if (!packet.isKeyFrame) return true
                    starting = stillStarting
                }
                waitingForKey = false
                packets.addLast(packet)
                bytes += packet.data.size
            }
        }
        // Release the consumed prefix first, never crowd out a live packet.
        if (starting && (submitted.size + packets.size > MAX_PACKETS || submittedBytes + bytes > MAX_BYTES)) {
            clearPrefix()
        }
        return false
    }

    private fun wouldOverflow(incoming: Int) = packets.size >= MAX_PACKETS || bytes + incoming > MAX_BYTES

    @Synchronized fun rewind() {
        packets.clear()
        clearPrefix()
        waitingForKey = true
        bytes = 0L
        session?.let { packets.addLast(it) }
        config?.let {
            packets.addLast(it)
            bytes += it.data.size
        }
    }

    /** Session changes do not consume a codec input buffer. */
    @Synchronized fun poll(inputAvailable: Boolean): ScrcpyPacket? {
        val packet = packets.peekFirst() ?: return null
        if (packet !is ScrcpyPacket.Session && !inputAvailable) return null
        packets.removeFirst()
        val size = when (packet) {
            is ScrcpyPacket.Config -> packet.data.size
            is ScrcpyPacket.Frame -> packet.data.size
            is ScrcpyPacket.Session -> 0
        }
        bytes -= size
        if (starting) {
            submitted.addLast(packet)
            submittedBytes += size
        }
        return packet
    }

    private companion object {
        const val MAX_PACKETS = 32
        const val MAX_BYTES = 8L * 1024 * 1024
    }
}

// SPDX-License-Identifier: MIT
package com.rdp.sync.scrcpy.protocol

import java.io.EOFException
import java.io.IOException
import java.io.InputStream
import java.nio.ByteBuffer
import java.nio.ByteOrder

sealed class ScrcpyDeviceMessage {
    data class Clipboard(val text: String) : ScrcpyDeviceMessage()
    data class AckClipboard(val sequence: Long) : ScrcpyDeviceMessage()
    data class UhidOutput(val id: Int, val data: ByteArray) : ScrcpyDeviceMessage() {
        override fun equals(other: Any?): Boolean =
            other is UhidOutput && id == other.id && data.contentEquals(other.data)
        override fun hashCode(): Int = 31 * id + data.contentHashCode()
    }
}

/**
 * Reads device-to-client messages on the `scrcpy-server v5.1` control socket.
 */
class ScrcpyDeviceMessageReader(private val input: InputStream) {

    /**
     * Reads the next device message, or returns null on clean EOF.
     */
    fun readNext(): ScrcpyDeviceMessage? {
        val type = input.read()
        if (type < 0) return null
        return when (type) {
            TYPE_CLIPBOARD -> {
                val len = readIntBE()
                if (len < 0 || len > MAX_MESSAGE_BYTES) throw IOException("Invalid clipboard length: $len")
                val bytes = ByteArray(len)
                readFully(bytes)
                ScrcpyDeviceMessage.Clipboard(bytes.toString(Charsets.UTF_8))
            }
            TYPE_ACK_CLIPBOARD -> {
                ScrcpyDeviceMessage.AckClipboard(readLongBE())
            }
            TYPE_UHID_OUTPUT -> {
                val id = readUShortBE()
                val size = readUShortBE()
                val data = ByteArray(size)
                readFully(data)
                ScrcpyDeviceMessage.UhidOutput(id, data)
            }
            else -> throw IOException("Unknown scrcpy device message type: $type")
        }
    }

    private fun readUShortBE(): Int {
        val buf = ByteArray(2)
        readFully(buf)
        return ((buf[0].toInt() and 0xFF) shl 8) or (buf[1].toInt() and 0xFF)
    }

    private fun readIntBE(): Int {
        val buf = ByteArray(4)
        readFully(buf)
        return ByteBuffer.wrap(buf).order(ByteOrder.BIG_ENDIAN).int
    }

    private fun readLongBE(): Long {
        val buf = ByteArray(8)
        readFully(buf)
        return ByteBuffer.wrap(buf).order(ByteOrder.BIG_ENDIAN).long
    }

    private fun readFully(buf: ByteArray) {
        var pos = 0
        while (pos < buf.size) {
            val n = input.read(buf, pos, buf.size - pos)
            if (n < 0) throw EOFException("scrcpy control socket closed mid-message")
            pos += n
        }
    }

    companion object {
        const val TYPE_CLIPBOARD = 0
        const val TYPE_ACK_CLIPBOARD = 1
        const val TYPE_UHID_OUTPUT = 2
        const val MAX_MESSAGE_BYTES = 1024 * 1024
    }
}

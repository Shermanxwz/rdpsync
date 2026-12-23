// SPDX-License-Identifier: MIT
package com.rdp.sync.vnc

import java.io.ByteArrayOutputStream
import java.io.DataInputStream
import java.io.DataOutputStream
import java.nio.charset.CharacterCodingException
import java.util.zip.DeflaterOutputStream
import java.util.zip.InflaterInputStream

internal const val CLIPBOARD_LIMIT = 1_048_576

/** Requests can only retrieve text explicitly passed by the UI during this session. */
internal class RfbClipboard(
    private val send: (Int, ByteArray) -> Unit,
    private val receive: (String) -> Unit,
) {
    private var actions = 0
    private var max = 0
    private var pending: ByteArray? = null

    @Synchronized fun clear() { pending = null }

    @Synchronized fun offer(value: String): Boolean {
        if (value.length > CLIPBOARD_LIMIT) return false
        val normalized = value.replace("\r\n", "\n").replace('\r', '\n').substringBefore('\u0000')
        if (actions and (PROVIDE or TEXT) != (PROVIDE or TEXT)) {
            send(0, normalized.toByteArray(Charsets.ISO_8859_1))
            return true
        }
        val data = (normalized.replace("\n", "\r\n") + '\u0000').toByteArray()
        if (data.size > CLIPBOARD_LIMIT) return false
        pending = data
        if (data.size <= max || actions and NOTIFY == 0) provide(data) else send(NOTIFY or TEXT, byteArrayOf())
        return true
    }

    private fun provide(data: ByteArray) {
        val bytes = ByteArrayOutputStream()
        DataOutputStream(DeflaterOutputStream(bytes)).use { it.writeInt(data.size); it.write(data) }
        send(PROVIDE or TEXT, bytes.toByteArray())
    }

    @Synchronized fun read(payload: ByteArray, extended: Boolean, enabled: Boolean, writable: Boolean) {
        if (!extended) {
            if (enabled) {
                val text = try { payload.decodeToString(throwOnInvalidSequence = true) }
                catch (_: CharacterCodingException) { payload.toString(Charsets.ISO_8859_1) }
                pending = null
                receive(text)
            }
            return
        }
        val input = DataInputStream(payload.inputStream())
        val flags = input.readInt()
        val text = flags and TEXT != 0
        when {
            flags and CAPS != 0 -> {
                require(payload.size == 4 + 4 * Integer.bitCount(flags and 65535))
                actions = flags
                max = if (text) input.readInt().coerceAtLeast(0) else 0
                send(CAPS or REQUEST or PEEK or NOTIFY or PROVIDE or TEXT, ByteArray(4))
            }
            flags and ACTIONS == REQUEST && text && writable -> pending?.let(::provide)
            flags and ACTIONS == PEEK && writable -> send(NOTIFY or (if (pending == null) 0 else TEXT), byteArrayOf())
            flags and ACTIONS == NOTIFY && enabled -> {
                pending = null
                if (text && actions and REQUEST != 0) send(REQUEST or TEXT, byteArrayOf())
            }
            flags and ACTIONS == PROVIDE && text && enabled -> {
                DataInputStream(InflaterInputStream(input)).use { stream ->
                    val size = stream.readInt()
                    require(size in 1..CLIPBOARD_LIMIT)
                    val bytes = ByteArray(size).also(stream::readFully)
                    require(bytes.last() == 0.toByte())
                    pending = null
                    receive(bytes.decodeToString(0, size - 1, throwOnInvalidSequence = true).replace("\r\n", "\n"))
                }
            }
        }
    }

    private companion object {
        const val TEXT = 1
        const val CAPS = 1 shl 24
        const val REQUEST = 1 shl 25
        const val PEEK = 1 shl 26
        const val NOTIFY = 1 shl 27
        const val PROVIDE = 1 shl 28
        const val ACTIONS = -0x1000000
    }
}

internal object VncKeys {
    const val SHIFT = 0xffe1
    const val CTRL = 0xffe3
    const val META = 0xffe7
    const val ALT = 0xffe9
    const val SUPER = 0xffeb
    const val ESC = 0xff1b
    const val TAB = 0xff09
    const val DELETE = 0xffff
    const val BACKSPACE = 0xff08
    const val RETURN = 0xff0d
    fun symbol(code: Int) = when (code) {
        8 -> BACKSPACE
        9 -> TAB
        10, 13 -> RETURN
        27 -> ESC
        127 -> DELETE
        in 32..126, in 160..255 -> code
        else -> 0x01000000 or code
    }
}

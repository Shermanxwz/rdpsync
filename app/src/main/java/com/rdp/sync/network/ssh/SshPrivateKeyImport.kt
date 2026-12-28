// SPDX-License-Identifier: MIT
package com.rdp.sync.network.ssh

import java.io.IOException
import java.io.InputStream

internal const val SSH_KEY_IMPORT_MAX_BYTES = 65_536

internal fun isValidSshPrivateKeyBytes(bytes: ByteArray, size: Int = bytes.size): Boolean =
    size in 1..SSH_KEY_IMPORT_MAX_BYTES && acceptedHeaders.any { header ->
        size > header.size && header.indices.all { bytes[it] == header[it] } &&
            (bytes[header.size] == '\n'.code.toByte() || bytes[header.size] == '\r'.code.toByte())
    }

/** Reads at most limit + 1 bytes. Caller owns (and must wipe) the returned array. Does not close input. */
internal fun readSshPrivateKey(input: InputStream): ByteArray {
    val scratch = ByteArray(SSH_KEY_IMPORT_MAX_BYTES + 1)
    var size = 0
    try {
        while (size < scratch.size) {
            val n = input.read(scratch, size, scratch.size - size)
            if (n < 0) break
            if (n == 0) {
                // A provider sometimes returns zero; make progress or stop without busy-looping.
                val next = input.read()
                if (next < 0) break
                scratch[size++] = next.toByte()
            } else size += n
        }
        if (!isValidSshPrivateKeyBytes(scratch, size)) throw IOException("Unsupported SSH key file")
        return scratch.copyOf(size)
    } finally {
        scratch.fill(0)
    }
}

private val acceptedHeaders = arrayOf(
    "-----BEGIN OPENSSH PRIVATE KEY-----",
    "-----BEGIN PRIVATE KEY-----",
    "-----BEGIN ENCRYPTED PRIVATE KEY-----",
    "-----BEGIN RSA PRIVATE KEY-----",
    "-----BEGIN EC PRIVATE KEY-----",
    "-----BEGIN DSA PRIVATE KEY-----",
).map { it.toByteArray(Charsets.US_ASCII) }

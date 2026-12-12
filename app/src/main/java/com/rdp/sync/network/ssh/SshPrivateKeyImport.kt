// SPDX-License-Identifier: MIT
package com.rdp.sync.network.ssh

import java.io.IOException
import java.io.InputStream

internal const val SSH_KEY_IMPORT_MAX_BYTES = 65_536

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
        if (size > SSH_KEY_IMPORT_MAX_BYTES || acceptedHeaders.none { header ->
            size > header.size && header.indices.all { scratch[it] == header[it] } &&
                (scratch[header.size] == '\n'.code.toByte() || scratch[header.size] == '\r'.code.toByte())
        }) throw IOException("Unsupported SSH key file")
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

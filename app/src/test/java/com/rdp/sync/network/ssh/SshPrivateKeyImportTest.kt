// SPDX-License-Identifier: MIT
package com.rdp.sync.network.ssh

import java.io.ByteArrayInputStream
import java.io.IOException
import java.io.InputStream
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertThrows
import org.junit.Test

class SshPrivateKeyImportTest {
    private val header = "-----BEGIN OPENSSH PRIVATE KEY-----\n".toByteArray(Charsets.US_ASCII)

    @Test fun allowsMaximumAndRejectsOneAdditionalByte() {
        val maximum = ByteArray(SSH_KEY_IMPORT_MAX_BYTES) { 'A'.code.toByte() }
        header.copyInto(maximum)
        assertArrayEquals(maximum, readSshPrivateKey(ByteArrayInputStream(maximum)))
        val outside = ByteArrayInputStream(maximum + byteArrayOf(1, 2))
        assertThrows(IOException::class.java) { readSshPrivateKey(outside) }
        assertEquals(1, outside.available())
    }

    @Test fun acceptsEncryptedPemArmourAndRejectsOtherDocuments() {
        val sample = "-----BEGIN ENCRYPTED PRIVATE KEY-----\r\nnot-a-real-key\r\n".toByteArray(Charsets.US_ASCII)
        assertArrayEquals(sample, readSshPrivateKey(ByteArrayInputStream(sample)))
        listOf(byteArrayOf(), "ssh-rsa synthetic".toByteArray(), header.dropLast(1).toByteArray())
            .forEach { assertThrows(IOException::class.java) { readSshPrivateKey(ByteArrayInputStream(it)) } }
    }

    @Test fun streamReturningZeroDoesNotHangOrLoseBytes() {
        val sample = header + byteArrayOf(65, 66)
        val delegate = ByteArrayInputStream(sample)
        val input = object : InputStream() {
            var interrupt = true
            override fun read() = delegate.read()
            override fun read(buffer: ByteArray, offset: Int, length: Int): Int {
                if (interrupt) { interrupt = false; return 0 }
                return delegate.read(buffer, offset, length)
            }
        }
        assertArrayEquals(sample, readSshPrivateKey(input))
    }
}

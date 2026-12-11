// SPDX-License-Identifier: MIT
package com.rdp.sync.network.ssh

import org.apache.sshd.common.config.keys.KeyUtils
import org.apache.sshd.common.digest.BuiltinDigests
import org.apache.sshd.common.file.virtualfs.VirtualFileSystemFactory
import org.apache.sshd.common.keyprovider.KeyPairProvider
import org.apache.sshd.server.SshServer
import org.apache.sshd.sftp.server.SftpSubsystemFactory
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import org.junit.rules.TemporaryFolder
import java.io.ByteArrayInputStream
import java.nio.file.Files
import java.security.KeyPairGenerator
import java.util.UUID
import java.util.concurrent.atomic.AtomicInteger

/** Real KEX and SFTP, restricted to an ephemeral loopback port and temporary root. */
class AndroidSshLoopbackTest {
    @get:Rule val temp = TemporaryFolder()

    @Test(timeout = 45_000)
    fun noAuthenticationBeforeTrustAndVerifiedSftpRoundTrip() {
        val root = temp.newFolder("sftp").toPath()
        val hostKey = KeyPairGenerator.getInstance("RSA").apply { initialize(2048) }.generateKeyPair()
        val independentlyCalculated = KeyUtils.getFingerPrint(BuiltinDigests.sha256, hostKey.public)
        val username = "rdpsync-fixture"
        val password = UUID.randomUUID().toString()
        val attempts = AtomicInteger()
        val ssh = SshServer.setUpDefaultServer()
        ssh.setHost("127.0.0.1")
        ssh.setPort(0)
        ssh.setKeyPairProvider(KeyPairProvider.wrap(hostKey))
        ssh.setFileSystemFactory(VirtualFileSystemFactory(root))
        ssh.setSubsystemFactories(listOf(SftpSubsystemFactory.Builder().build()))
        ssh.setPasswordAuthenticator { user, value, _ ->
            attempts.incrementAndGet()
            user == username && value == password
        }
        try {
            ssh.start()
            val target = SshEndpoint.of("127.0.0.1", ssh.port)
            val pins = MemoryPins()
            val transport = AndroidSshTransport(pins)
            val secret = password.toByteArray(Charsets.UTF_8)
            try {
                val first = assertThrows(HostPinRequired::class.java) {
                    transport.connect(target, username, SshAuth.Password(secret)).close()
                }
                assertEquals(independentlyCalculated, first.prompt.presentedFingerprint)
                assertEquals(0, attempts.get())
                assertFalse(first.prompt.changed)
                assertTrue(transport.trustDisplayedPin(first.prompt))
                val payload = "RdpSync disposable SFTP fixture".toByteArray(Charsets.UTF_8)
                transport.connect(target, username, SshAuth.Password(secret)).use { connection ->
                    connection.withSftp { channel ->
                        channel.put(ByteArrayInputStream(payload), "/fixture.bin")
                        val actual = channel.get("/fixture.bin").use { it.readNBytes(payload.size + 1) }
                        assertArrayEquals(payload, actual)
                    }
                }
                assertArrayEquals(payload, Files.readAllBytes(root.resolve("fixture.bin")))
                assertTrue(attempts.get() > 0)
                val knownAttempts = attempts.get()
                pins.pin = sshFingerprint(byteArrayOf(44, 18, 91))
                val mismatched = assertThrows(HostPinRequired::class.java) {
                    transport.connect(target, username, SshAuth.Password(secret)).close()
                }
                assertTrue(mismatched.prompt.changed)
                assertEquals(independentlyCalculated, mismatched.prompt.presentedFingerprint)
                assertEquals(knownAttempts, attempts.get())
            } finally { secret.fill(0) }
        } finally { ssh.stop(true) }
    }

    private class MemoryPins : SshHostPins {
        var pin: String? = null
        override fun read(endpoint: SshEndpoint): String? = pin
        override fun compareAndSet(endpoint: SshEndpoint, previous: String?, replacement: String): Boolean {
            if (pin != previous) return false
            pin = replacement
            return true
        }
    }
}

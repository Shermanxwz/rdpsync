// SPDX-License-Identifier: MIT
package com.rdp.sync.network.ssh

import com.jcraft.jsch.JSch
import org.apache.sshd.common.config.keys.KeyUtils
import org.apache.sshd.common.digest.BuiltinDigests
import org.apache.sshd.common.file.virtualfs.VirtualFileSystemFactory
import org.apache.sshd.common.keyprovider.KeyPairProvider
import org.apache.sshd.server.SshServer
import org.apache.sshd.sftp.server.SftpSubsystemFactory
import org.bouncycastle.crypto.generators.Ed25519KeyPairGenerator
import org.bouncycastle.crypto.params.Ed25519KeyGenerationParameters
import org.bouncycastle.crypto.params.Ed25519PrivateKeyParameters
import org.bouncycastle.crypto.params.Ed25519PublicKeyParameters
import org.bouncycastle.crypto.util.OpenSSHPrivateKeyUtil
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import org.junit.rules.TemporaryFolder
import java.io.ByteArrayInputStream
import java.io.ByteArrayOutputStream
import java.io.DataOutputStream
import java.nio.file.Files
import java.security.KeyPairGenerator
import java.security.MessageDigest
import java.security.SecureRandom
import java.util.Base64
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

    @Test(timeout = 45_000)
    fun ed25519PrivateKeyAuthenticationUsesBouncyCastleBackend() {
        val root = temp.newFolder("sftp-ed25519").toPath()
        val hostKey = KeyPairGenerator.getInstance("RSA").apply { initialize(2048) }.generateKeyPair()
        val edGen = Ed25519KeyPairGenerator().apply { init(Ed25519KeyGenerationParameters(SecureRandom())) }
        val edPair = edGen.generateKeyPair()
        val edPrivate = edPair.private as Ed25519PrivateKeyParameters
        val edPublic = edPair.public as Ed25519PublicKeyParameters
        val rawOpenSsh = OpenSSHPrivateKeyUtil.encodePrivateKey(edPrivate)
        val pemBody = Base64.getMimeEncoder(70, byteArrayOf('\n'.code.toByte())).encodeToString(rawOpenSsh)
        val pemBytes = ("-----BEGIN OPENSSH " + "PRIVATE KEY-----\n" + pemBody + "\n-----END OPENSSH " + "PRIVATE KEY-----\n")
            .toByteArray(Charsets.UTF_8)
        val pubBlob = ByteArrayOutputStream().apply {
            DataOutputStream(this).use { out ->
                val algo = "ssh-ed25519".toByteArray(Charsets.US_ASCII)
                out.writeInt(algo.size)
                out.write(algo)
                val pub = edPublic.encoded
                out.writeInt(pub.size)
                out.write(pub)
            }
        }.toByteArray()
        val expectedClientFp = "SHA256:" + Base64.getEncoder().withoutPadding()
            .encodeToString(MessageDigest.getInstance("SHA-256").digest(pubBlob))

        val username = "rdpsync-ed25519"
        val pubKeyLogins = AtomicInteger()
        val ssh = SshServer.setUpDefaultServer()
        ssh.setHost("127.0.0.1")
        ssh.setPort(0)
        ssh.setKeyPairProvider(KeyPairProvider.wrap(hostKey))
        ssh.setFileSystemFactory(VirtualFileSystemFactory(root))
        ssh.setSubsystemFactories(listOf(SftpSubsystemFactory.Builder().build()))
        ssh.setPublickeyAuthenticator { user, presentedKey, _ ->
            if (user == username && KeyUtils.getFingerPrint(BuiltinDigests.sha256, presentedKey) == expectedClientFp) {
                pubKeyLogins.incrementAndGet()
                true
            } else {
                false
            }
        }
        val prevSig = JSch.getConfig("ssh-ed25519")
        val prevGen = JSch.getConfig("keypairgen.eddsa")
        val prevFromPrv = JSch.getConfig("keypairgen_fromprivate.eddsa")
        // Force the Android ART Bouncy Castle code path explicitly even on JDK 17/21.
        JSch.setConfig("ssh-ed25519", "com.jcraft.jsch.bc.SignatureEd25519")
        JSch.setConfig("keypairgen.eddsa", "com.jcraft.jsch.bc.KeyPairGenEdDSA")
        JSch.setConfig("keypairgen_fromprivate.eddsa", "com.jcraft.jsch.bc.KeyPairGenEdDSA")
        try {
            ssh.start()
            val target = SshEndpoint.of("127.0.0.1", ssh.port)
            val pins = MemoryPins()
            val transport = AndroidSshTransport(pins)
            val challenge = assertThrows(HostPinRequired::class.java) {
                transport.connect(target, username, SshAuth.PrivateKey(pemBytes, null)).close()
            }
            assertTrue(transport.trustDisplayedPin(challenge.prompt))
            val payload = "ed25519-sftp-ok".toByteArray(Charsets.UTF_8)
            transport.connect(target, username, SshAuth.PrivateKey(pemBytes, null)).use { conn ->
                conn.withSftp { channel ->
                    channel.put(ByteArrayInputStream(payload), "/ed25519.txt")
                    val actual = channel.get("/ed25519.txt").use { it.readNBytes(payload.size + 1) }
                    assertArrayEquals(payload, actual)
                }
            }
            assertTrue("Expected Ed25519 public-key login", pubKeyLogins.get() >= 1)
        } finally {
            pemBytes.fill(0)
            JSch.setConfig("ssh-ed25519", prevSig)
            JSch.setConfig("keypairgen.eddsa", prevGen)
            JSch.setConfig("keypairgen_fromprivate.eddsa", prevFromPrv)
            ssh.stop(true)
        }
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

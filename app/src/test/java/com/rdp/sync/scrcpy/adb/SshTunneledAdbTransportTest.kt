// SPDX-License-Identifier: MIT
package com.rdp.sync.scrcpy.adb

import com.rdp.sync.network.ssh.AndroidSshTransport
import com.rdp.sync.network.ssh.HostPinRequired
import com.rdp.sync.network.ssh.SshAuth
import com.rdp.sync.network.ssh.SshEndpoint
import com.rdp.sync.network.ssh.SshHostPins
import org.apache.sshd.common.config.keys.KeyUtils
import org.apache.sshd.common.digest.BuiltinDigests
import org.apache.sshd.common.keyprovider.KeyPairProvider
import org.apache.sshd.server.SshServer
import org.apache.sshd.server.forward.AcceptAllForwardingFilter
import org.junit.Assert.assertEquals
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Test
import java.security.KeyPairGenerator
import java.util.UUID

class SshTunneledAdbTransportTest {
    @Test(timeout = 45_000)
    fun tunnelsAdbOverLocalSshPortForwardWithStrictHostPinning() {
        val hostKey = KeyPairGenerator.getInstance("RSA").apply { initialize(2048) }.generateKeyPair()
        val expectedFingerprint = KeyUtils.getFingerPrint(BuiltinDigests.sha256, hostKey.public)
        val username = "rdpsync-adb-fixture"
        val password = UUID.randomUUID().toString()

        val mockAdb = MockAdbServer()
        mockAdb.start()
        val ssh = SshServer.setUpDefaultServer().apply {
            host = "127.0.0.1"
            port = 0
            keyPairProvider = KeyPairProvider.wrap(hostKey)
            forwardingFilter = AcceptAllForwardingFilter.INSTANCE
            setPasswordAuthenticator { u, p, _ -> u == username && p == password }
        }
        try {
            ssh.start()
            val endpoint = SshEndpoint.of("127.0.0.1", ssh.port)
            val pins = MemoryPins()
            val secret = password.toByteArray(Charsets.UTF_8)
            try {
                // First attempt without trusted host pin must fail with HostPinRequired
                val promptEx = assertThrows(HostPinRequired::class.java) {
                    SshTunneledAdbTransport.connect(
                        sshEndpoint = endpoint,
                        sshUsername = username,
                        sshAuth = SshAuth.Password(secret),
                        hostPins = pins,
                        remoteAdbHost = "127.0.0.1",
                        remoteAdbPort = mockAdb.port,
                    ).close()
                }
                assertEquals(expectedFingerprint, promptEx.prompt.presentedFingerprint)
                assertTrue(AndroidSshTransport(pins).trustDisplayedPin(promptEx.prompt))

                // Trusted connection opens ephemeral local port forward and completes full ADB handshake + shell
                val adbKey = AdbKeyPair.generate("ssh-tunnel@rdpsync")
                SshTunneledAdbTransport.connect(
                    sshEndpoint = endpoint,
                    sshUsername = username,
                    sshAuth = SshAuth.Password(secret),
                    hostPins = pins,
                    remoteAdbHost = "127.0.0.1",
                    remoteAdbPort = mockAdb.port,
                ).use { transport ->
                    assertTrue(transport.localTunnelPort in 1..65535)
                    AdbClient(transport, adbKey).use { client ->
                        val banner = client.connect()
                        assertTrue(banner.contains("MockPixel"))
                        assertEquals("tunneled-ok\n", client.execShell("echo tunneled-ok"))
                    }
                }
            } finally {
                secret.fill(0)
            }
        } finally {
            ssh.stop(true)
            mockAdb.close()
        }
    }

    private class MemoryPins : SshHostPins {
        private var pin: String? = null
        override fun read(endpoint: SshEndpoint): String? = pin
        override fun compareAndSet(endpoint: SshEndpoint, previous: String?, replacement: String): Boolean {
            if (pin != previous) return false
            pin = replacement
            return true
        }
    }
}

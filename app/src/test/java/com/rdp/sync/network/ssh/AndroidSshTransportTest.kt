// SPDX-License-Identifier: MIT
package com.rdp.sync.network.ssh

import com.jcraft.jsch.HostKeyRepository
import org.junit.Assert.*
import org.junit.Test

class AndroidSshTransportTest {
    private class MemoryPins : SshHostPins {
        val entries = mutableMapOf<SshEndpoint, String>()
        override fun read(endpoint: SshEndpoint) = entries[endpoint]
        override fun compareAndSet(endpoint: SshEndpoint, previous: String?, replacement: String): Boolean {
            if (entries[endpoint] != previous) return false
            entries[endpoint] = replacement
            return true
        }
    }

    @Test fun firstConnectionDoesNotPersistUntilUserApprovesExactFingerprint() {
        val pins = MemoryPins()
        val host = SshEndpoint.of("Example.ORG.")
        val key = byteArrayOf(1, 2, 3)
        val repo = StrictHostKeys(host, pins)
        assertEquals(HostKeyRepository.NOT_INCLUDED, repo.check(host.pinId, key))
        val prompt = requireNotNull(repo.prompt)
        assertFalse(prompt.changed)
        assertTrue(pins.entries.isEmpty())
        assertTrue(AndroidSshTransport(pins).trustDisplayedPin(prompt))
        assertEquals(HostKeyRepository.OK, StrictHostKeys(host, pins).check(host.pinId, key))
        assertEquals(HostKeyRepository.NOT_INCLUDED,
            StrictHostKeys(SshEndpoint.of("example.org", 2222), pins).check("[example.org]:2222", key))
    }

    @Test fun changedKeyIsBlockedAndStaleApprovalCannotOverwriteMoreRecentPin() {
        val pins = MemoryPins()
        val host = SshEndpoint.of("[::1]")
        val old = byteArrayOf(1)
        val new = byteArrayOf(2)
        val alternate = byteArrayOf(3)
        val transport = AndroidSshTransport(pins)
        val r0 = StrictHostKeys(host, pins)
        r0.check(host.pinId, old)
        assertTrue(transport.trustDisplayedPin(requireNotNull(r0.prompt)))
        val r1 = StrictHostKeys(host, pins)
        val r2 = StrictHostKeys(host, pins)
        assertEquals(HostKeyRepository.CHANGED, r1.check(host.pinId, new))
        assertEquals(HostKeyRepository.CHANGED, r2.check(host.pinId, alternate))
        val firstPrompt = requireNotNull(r1.prompt)
        assertTrue(firstPrompt.changed)
        assertEquals(sshFingerprint(old), firstPrompt.previousFingerprint)
        assertEquals(HostKeyRepository.OK, StrictHostKeys(host, pins).check(host.pinId, old))
        assertTrue(transport.trustDisplayedPin(firstPrompt))
        assertFalse(transport.trustDisplayedPin(requireNotNull(r2.prompt)))
        assertEquals(sshFingerprint(new), pins.read(host))
    }

    @Test fun mismatchedEndpointCannotCreateATrustPrompt() {
        val host = SshEndpoint.of("example.org", 2200)
        val repo = StrictHostKeys(host, MemoryPins())
        assertEquals(HostKeyRepository.CHANGED, repo.check("[example.org]:22", byteArrayOf(1)))
        assertNull(repo.prompt)
    }
}

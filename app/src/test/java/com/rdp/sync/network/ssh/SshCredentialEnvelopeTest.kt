package com.rdp.sync.network.ssh

import org.junit.Assert.*
import org.junit.Test
import java.util.UUID
import javax.crypto.spec.SecretKeySpec

class SshCredentialEnvelopeTest {
    private val key = SecretKeySpec(ByteArray(32) { (31 - it).toByte() }, "AES")
    private val id = UUID.fromString("300824fd-5358-4b29-9bb7-82d0ffc875de")

    @Test fun protectsAndBindsCredentialsToProfile() {
        val secret = "fixture-not-a-real-secret".toByteArray()
        val first = SshCredentialEnvelope.seal(id, SshAuth.Password(secret), key)
        val second = SshCredentialEnvelope.seal(id, SshAuth.Password(secret), key)
        assertFalse(first.contentEquals(second))
        assertFalse(first.toString(Charsets.ISO_8859_1).contains(secret.toString(Charsets.UTF_8)))
        assertArrayEquals(secret, (SshCredentialEnvelope.open(id, first, key) as SshAuth.Password).bytes)
        assertThrows(javax.crypto.AEADBadTagException::class.java) {
            SshCredentialEnvelope.open(UUID(0, 1), first, key)
        }
        first[first.lastIndex] = (first.last().toInt() xor 1).toByte()
        assertThrows(javax.crypto.AEADBadTagException::class.java) { SshCredentialEnvelope.open(id, first, key) }
    }

    @Test fun keyPassphraseAbsenceIsDistinctFromEmpty() {
        for (phrase in listOf(null, byteArrayOf(), byteArrayOf(3))) {
            val sealed = SshCredentialEnvelope.seal(id, SshAuth.PrivateKey(byteArrayOf(1, 2), phrase), key)
            val result = SshCredentialEnvelope.open(id, sealed, key) as SshAuth.PrivateKey
            assertArrayEquals(byteArrayOf(1, 2), result.encoded)
            if (phrase == null) assertNull(result.passphrase) else assertArrayEquals(phrase, result.passphrase)
        }
    }
}

// SPDX-License-Identifier: MIT
package com.rdp.sync.network.ssh

import android.content.Context
import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import android.util.AtomicFile
import java.io.File
import java.io.FileNotFoundException
import java.io.IOException
import java.nio.ByteBuffer
import java.security.KeyStore
import java.util.UUID
import javax.crypto.Cipher
import javax.crypto.KeyGenerator
import javax.crypto.SecretKey
import javax.crypto.spec.GCMParameterSpec

class SshCredentialUnavailable : IOException("The saved SSH credential could not be unlocked")

/** Device-only storage, excluded from backup and separate from profile sync. Call off the UI thread. */
class LocalSshCredentialStore(context: Context) {
    private val dir = File(context.noBackupFilesDir, "ssh-secrets")
    fun save(id: UUID, auth: SshAuth) = checked {
        synchronized(lock) {
            check(dir.isDirectory || dir.mkdirs())
            val encrypted = SshCredentialEnvelope.seal(id, auth, key(create = true))
            val file = file(id)
            val stream = file.startWrite()
            try {
                stream.write(encrypted)
                file.finishWrite(stream)
            } catch (failure: Exception) {
                file.failWrite(stream)
                throw failure
            } finally { encrypted.fill(0) }
        }
    }

    /** Caller is responsible for promptly clearing returned byte arrays when done. */
    fun load(id: UUID): SshAuth? = checked {
        synchronized(lock) {
            val file = file(id)
            val raw = try {
                file.openRead().use { stream ->
                    val data = ByteArray(SshCredentialEnvelope.MAX_ENVELOPE + 1)
                    try {
                        var count = 0
                        while (count < data.size) {
                            val read = stream.read(data, count, data.size - count)
                            if (read < 0) break
                            count += read
                        }
                        check(count <= SshCredentialEnvelope.MAX_ENVELOPE)
                        data.copyOf(count)
                    } finally { data.fill(0) }
                }
            } catch (_: FileNotFoundException) {
                if (file.baseFile.exists()) throw SshCredentialUnavailable()
                return@synchronized null
            }
            try { SshCredentialEnvelope.open(id, raw, key(create = false)) }
            finally { raw.fill(0) }
        }
    }

    fun forget(id: UUID) = checked {
        synchronized(lock) {
            val file = file(id)
            file.delete()
            check(!file.baseFile.exists())
        }
    }

    private fun file(id: UUID) = AtomicFile(File(dir, "$id.bin"))

    private fun key(create: Boolean): SecretKey {
        val ks = KeyStore.getInstance("AndroidKeyStore").apply { load(null) }
        if (ks.containsAlias(alias)) {
            return (ks.getKey(alias, null) as? SecretKey) ?: throw SshCredentialUnavailable()
        }
        if (!create) throw SshCredentialUnavailable()
        val spec = KeyGenParameterSpec.Builder(alias, KeyProperties.PURPOSE_ENCRYPT or KeyProperties.PURPOSE_DECRYPT)
            .setBlockModes(KeyProperties.BLOCK_MODE_GCM)
            .setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE)
            .setRandomizedEncryptionRequired(true)
            .setKeySize(256)
            .build()
        return KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, "AndroidKeyStore").apply { init(spec) }.generateKey()
    }

    private inline fun <T> checked(block: () -> T): T = try { block() } catch (_: Exception) { throw SshCredentialUnavailable() }

    private companion object {
        const val alias = "rdpsync.ssh.device.local.v1"
        val lock = Any()
    }
}

internal object SshCredentialEnvelope {
    private const val ivSize = 12
    private const val maxKey = 65_536
    private const val maxPassword = 4096
    private const val version: Byte = 1
    const val MAX_ENVELOPE = 1 + ivSize + 9 + maxKey + maxPassword + 16

    fun seal(id: UUID, auth: SshAuth, key: SecretKey): ByteArray {
        val raw = when (auth) {
            is SshAuth.Password -> {
                require(auth.bytes.size in 1..maxPassword)
                ByteBuffer.allocate(5 + auth.bytes.size).put(1).putInt(auth.bytes.size).put(auth.bytes).array()
            }
            is SshAuth.PrivateKey -> {
                val passphrase = auth.passphrase
                val passSize = passphrase?.size ?: -1
                require(auth.encoded.size in 1..maxKey && passSize <= maxPassword)
                ByteBuffer.allocate(9 + auth.encoded.size + passSize.coerceAtLeast(0))
                    .put(2).putInt(auth.encoded.size).put(auth.encoded).putInt(passSize)
                    .apply { if (passphrase != null) put(passphrase) }.array()
            }
        }
        return try {
            val cipher = Cipher.getInstance("AES/GCM/NoPadding")
            cipher.init(Cipher.ENCRYPT_MODE, key)
            val iv = cipher.iv
            check(iv.size == ivSize)
            cipher.updateAAD(aad(id))
            byteArrayOf(version) + iv + cipher.doFinal(raw)
        } finally { raw.fill(0) }
    }

    fun open(id: UUID, sealed: ByteArray, key: SecretKey): SshAuth {
        require(sealed.size in (1 + ivSize + 16)..MAX_ENVELOPE && sealed[0] == version)
        val cipher = Cipher.getInstance("AES/GCM/NoPadding")
        cipher.init(Cipher.DECRYPT_MODE, key, GCMParameterSpec(128, sealed, 1, ivSize))
        cipher.updateAAD(aad(id))
        val raw = cipher.doFinal(sealed, 1 + ivSize, sealed.size - 1 - ivSize)
        try {
            val data = ByteBuffer.wrap(raw)
            val type = data.get().toInt()
            val len = data.int
            if (type == 1) {
                require(len in 1..maxPassword && data.remaining() == len)
                return SshAuth.Password(ByteArray(len).also { data.get(it) })
            }
            require(type == 2 && len in 1..maxKey && data.remaining() >= len + 4)
            val offset = data.position()
            val passSize = data.getInt(offset + len)
            require(passSize in -1..maxPassword && data.remaining() == len + 4 + passSize.coerceAtLeast(0))
            val privateKey = raw.copyOfRange(offset, offset + len)
            val passStart = offset + len + 4
            return SshAuth.PrivateKey(privateKey, if (passSize < 0) null else raw.copyOfRange(passStart, passStart + passSize))
        } finally { raw.fill(0) }
    }

    private fun aad(id: UUID) = ByteBuffer.allocate(17).put(version)
        .putLong(id.mostSignificantBits).putLong(id.leastSignificantBits).array()
}

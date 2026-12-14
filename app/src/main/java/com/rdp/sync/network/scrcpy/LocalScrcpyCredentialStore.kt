// SPDX-License-Identifier: MIT
package com.rdp.sync.network.scrcpy

import android.content.Context
import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import android.util.AtomicFile
import com.rdp.sync.network.ssh.LocalSshCredentialStore
import com.rdp.sync.network.ssh.SshAuth
import com.rdp.sync.network.ssh.SshCredentialEnvelope
import com.rdp.sync.network.ssh.SshCredentialUnavailable
import java.io.File
import java.io.FileNotFoundException
import java.security.KeyStore
import java.util.UUID
import javax.crypto.KeyGenerator
import javax.crypto.SecretKey

interface ScrcpyCredentialStore {
    fun save(profileId: UUID, auth: SshAuth)
    fun load(profileId: UUID): SshAuth?
    fun forget(profileId: UUID)
    fun hasSavedCredential(profileId: UUID): Boolean
}

/**
 * Local-only Android Keystore AES-256-GCM credential store for Scrcpy SSH tunnel credentials.
 * Reuses `SshCredentialEnvelope` and resolves `linkedSshProfileId` through `LocalSshCredentialStore`
 * when a Scrcpy profile links to an existing SSH profile.
 */
class LocalScrcpyCredentialStore(context: Context) : ScrcpyCredentialStore {
    private val directory = File(context.applicationContext.noBackupFilesDir, "scrcpy-credentials")

    override fun save(profileId: UUID, auth: SshAuth) = synchronized(storeLock) {
        if (!directory.exists() && !directory.mkdirs() && !directory.isDirectory) {
            throw SshCredentialUnavailable()
        }
        val sealed = try {
            SshCredentialEnvelope.seal(profileId, auth, secretKey())
        } catch (_: Exception) {
            throw SshCredentialUnavailable()
        }
        val file = AtomicFile(entry(profileId))
        val out = file.startWrite()
        try {
            out.write(sealed)
            file.finishWrite(out)
        } catch (_: Exception) {
            file.failWrite(out)
            throw SshCredentialUnavailable()
        } finally {
            sealed.fill(0)
        }
    }

    override fun load(profileId: UUID): SshAuth? = synchronized(storeLock) {
        val file = entry(profileId)
        val raw = try {
            AtomicFile(file).readFully()
        } catch (_: FileNotFoundException) {
            if (file.exists()) throw SshCredentialUnavailable()
            return@synchronized null
        } catch (_: Exception) {
            throw SshCredentialUnavailable()
        }
        try {
            val key = existingKey() ?: throw SshCredentialUnavailable()
            SshCredentialEnvelope.open(profileId, raw, key)
        } catch (ex: SshCredentialUnavailable) {
            throw ex
        } catch (_: Exception) {
            throw SshCredentialUnavailable()
        } finally {
            raw.fill(0)
        }
    }

    override fun forget(profileId: UUID) = synchronized(storeLock) {
        AtomicFile(entry(profileId)).delete()
    }

    override fun hasSavedCredential(profileId: UUID): Boolean = synchronized(storeLock) {
        entry(profileId).isFile
    }

    /**
     * Resolves the SSH authentication for a Scrcpy profile:
     * if `linkedSshProfileId` is set, delegates to `LocalSshCredentialStore`; otherwise loads from this store.
     */
    fun resolveSshAuth(profile: ScrcpyProfile, sshCredentialStore: LocalSshCredentialStore): SshAuth? {
        val linked = profile.linkedSshProfileId
        return if (!linked.isNullOrBlank()) {
            sshCredentialStore.load(UUID.fromString(linked))
        } else {
            load(UUID.fromString(profile.id))
        }
    }

    private fun entry(profileId: UUID): File = File(directory, "$profileId.bin")

    private fun existingKey(): SecretKey? {
        val ks = KeyStore.getInstance(KEYSTORE_PROVIDER).apply { load(null) }
        return ks.getKey(KEY_ALIAS, null) as? SecretKey
    }

    private fun secretKey(): SecretKey {
        existingKey()?.let { return it }
        val generator = KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, KEYSTORE_PROVIDER)
        val spec = KeyGenParameterSpec.Builder(
            KEY_ALIAS,
            KeyProperties.PURPOSE_ENCRYPT or KeyProperties.PURPOSE_DECRYPT,
        )
            .setBlockModes(KeyProperties.BLOCK_MODE_GCM)
            .setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE)
            .setKeySize(256)
            .setRandomizedEncryptionRequired(true)
            .build()
        generator.init(spec)
        return generator.generateKey()
    }

    companion object {
        private const val KEYSTORE_PROVIDER = "AndroidKeyStore"
        private const val KEY_ALIAS = "rdpsync.scrcpy.credentials.v1"
        private val storeLock = Any()
    }
}

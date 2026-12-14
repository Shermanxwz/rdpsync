// SPDX-License-Identifier: MIT
package com.rdp.sync.network.scrcpy

import android.content.Context
import android.util.AtomicFile
import com.rdp.sync.network.ssh.SshAuth
import java.io.ByteArrayOutputStream
import java.io.File
import java.io.FileNotFoundException
import java.nio.ByteBuffer
import java.util.UUID

/**
 * Process-safe local catalog and three-way merge ancestor store for Scrcpy profiles.
 * Metadata only; SSH credentials remain in `LocalScrcpyCredentialStore` or `LocalSshCredentialStore`.
 */
class LocalScrcpyProfiles(context: Context) {
    private val path = AtomicFile(File(context.applicationContext.noBackupFilesDir, "scrcpy-profile-list.json"))

    fun list(): List<ScrcpyProfile> = synchronized(lock) { read().profiles }

    fun getById(id: String): ScrcpyProfile? = synchronized(lock) {
        read().profiles.firstOrNull { it.id == id }
    }

    fun saveProfile(
        profile: ScrcpyProfile,
        standaloneAuth: SshAuth? = null,
        clearStandaloneAuth: Boolean = false,
        credentials: LocalScrcpyCredentialStore? = null,
    ): List<ScrcpyProfile> = synchronized(lock) {
        val current = read()
        val next = current.saveRow(profile)
        val encoded = ScrcpyLocalStateCodec.encode(next)
        if (credentials != null) {
            val uuid = UUID.fromString(profile.id)
            if (standaloneAuth != null) {
                credentials.save(uuid, standaloneAuth)
            } else if (clearStandaloneAuth) {
                credentials.forget(uuid)
            }
        }
        write(encoded)
        next.profiles
    }

    fun updateProfile(id: String, transform: (ScrcpyProfile) -> ScrcpyProfile): ScrcpyProfile? = synchronized(lock) {
        val current = read()
        val existing = current.profiles.firstOrNull { it.id == id } ?: return@synchronized null
        val updated = transform(existing)
        val next = current.saveRow(updated)
        write(ScrcpyLocalStateCodec.encode(next))
        updated
    }

    fun removeProfile(id: String, credentials: LocalScrcpyCredentialStore? = null): List<ScrcpyProfile> = synchronized(lock) {
        val current = read()
        if (current.profiles.none { it.id == id }) return@synchronized current.profiles
        val next = current.removeRow(id)
        val encoded = ScrcpyLocalStateCodec.encode(next)
        credentials?.forget(UUID.fromString(id))
        write(encoded)
        next.profiles
    }

    fun syncProfiles(
        davUrl: String,
        davUsername: String,
        davPassword: String,
        mode: ScrcpySyncMode = ScrcpySyncMode.MERGE,
        credentials: LocalScrcpyCredentialStore,
    ): ScrcpyManualSyncResult = synchronized(lock) {
        val dav = ScrcpyProfileDav(davUrl, davUsername, davPassword)
        val coordinator = ScrcpySyncCoordinator(
            readState = ::read,
            writeState = ::write,
            loadCredential = credentials::load,
            saveCredential = credentials::save,
            forgetCredential = credentials::forget,
        )
        coordinator.syncProfiles(
            dav = dav,
            scopeTarget = dav.profilesUrl().toString(),
            davUsername = davUsername,
            mode = mode,
        )
    }

    fun syncWithPasswords(
        davUrl: String,
        davUsername: String,
        davPassword: String,
        mode: ScrcpySyncMode = ScrcpySyncMode.MERGE,
        credentials: LocalScrcpyCredentialStore,
    ): ScrcpyManualSyncResult = synchronized(lock) {
        val dav = ScrcpyProfileDav(davUrl, davUsername, davPassword)
        val coordinator = ScrcpySyncCoordinator(
            readState = ::read,
            writeState = ::write,
            loadCredential = credentials::load,
            saveCredential = credentials::save,
            forgetCredential = credentials::forget,
        )
        coordinator.syncWithPasswords(dav = dav, mode = mode)
    }

    private fun read(): ScrcpyLocalSyncState = try {
        path.openRead().use { input ->
            val out = ByteArrayOutputStream()
            val buffer = ByteArray(8192)
            var total = 0
            while (true) {
                val n = input.read(buffer)
                if (n < 0) break
                total += n
                require(total <= ScrcpyLocalStateCodec.MAX_BYTES)
                out.write(buffer, 0, n)
            }
            val text = Charsets.UTF_8.newDecoder().decode(ByteBuffer.wrap(out.toByteArray())).toString()
            ScrcpyLocalStateCodec.decode(text)
        }
    } catch (ex: FileNotFoundException) {
        if (path.baseFile.exists()) throw ex
        ScrcpyLocalSyncState()
    }

    private fun write(payload: ByteArray) {
        val out = path.startWrite()
        try {
            out.write(payload)
            path.finishWrite(out)
        } catch (ex: Exception) {
            path.failWrite(out)
            throw ex
        }
    }

    private companion object {
        val lock = Any()
    }
}

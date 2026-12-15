// SPDX-License-Identifier: MIT
package com.rdp.sync.network.scrcpy

import com.rdp.sync.network.ssh.SshAuth
import com.rdp.sync.network.ssh.SshCredentialUnavailable
import java.io.IOException
import java.util.UUID

class ScrcpyPasswordFileMissing : IOException("No Scrcpy password file exists yet")

/**
 * Transactional password batch for Scrcpy SSH tunnel passwords.
 * Private keys and ADB RSA keys are never exported or overwritten.
 */
class ScrcpyPasswordBatch(
    private val load: (UUID) -> SshAuth?,
    private val save: (UUID, SshAuth) -> Unit,
    private val forget: (UUID) -> Unit,
) {
    private val originals = mutableMapOf<String, String?>()
    private val keys = mutableSetOf<String>()
    private val pending = mutableMapOf<String, String>()
    val changed: Int get() = pending.size
    var skippedKeys: Int = 0
        private set

    private fun inspect(id: String): String? {
        if (id in originals) return originals[id]
        val value = when (val auth = load(UUID.fromString(id))) {
            is SshAuth.Password -> try {
                auth.bytes.decodeToString(throwOnInvalidSequence = true)
            } finally {
                auth.bytes.fill(0)
            }
            is SshAuth.PrivateKey -> {
                auth.encoded.fill(0)
                auth.passphrase?.fill(0)
                keys.add(id)
                null
            }
            null -> null
        }
        originals[id] = value
        return value
    }

    fun readPasswords(rows: List<ScrcpyProfile>): Map<String, String> = buildMap {
        rows.forEach { row -> inspect(row.id)?.let { put(row.id, it) } }
    }

    fun stage(id: String, password: String, replacePassword: Boolean) {
        val previous = inspect(id)
        if (id in keys) {
            skippedKeys++
            return
        }
        if (previous == password || (!replacePassword && previous != null)) return
        require(password.encodeToByteArray(throwOnInvalidSequence = true).size in 1..4096)
        pending[id] = password
    }

    private fun write(id: String, value: String?) {
        val uuid = UUID.fromString(id)
        if (value == null) return forget(uuid)
        val bytes = value.toByteArray(Charsets.UTF_8)
        try {
            save(uuid, SshAuth.Password(bytes))
        } finally {
            bytes.fill(0)
        }
    }

    fun commit(persistMetadata: () -> Unit) {
        val written = mutableListOf<String>()
        try {
            pending.forEach { (id, value) ->
                write(id, value)
                written.add(id)
            }
            persistMetadata()
        } catch (failure: Exception) {
            var rollbackFailed = false
            written.asReversed().forEach { id ->
                try {
                    write(id, originals[id])
                } catch (_: Exception) {
                    rollbackFailed = true
                }
            }
            if (rollbackFailed) throw SshCredentialUnavailable()
            throw failure
        }
    }
}

fun syncScrcpyPasswords(
    current: ScrcpyLocalSyncState,
    dav: ScrcpyProfileDav,
    mode: ScrcpySyncMode,
    batch: ScrcpyPasswordBatch,
    persist: (ByteArray) -> Unit,
): ScrcpyManualSyncResult {
    val snapshot = dav.loadDevices(replaceDamaged = mode == ScrcpySyncMode.UPLOAD && current.profiles.isNotEmpty())
    if (snapshot.missing && mode == ScrcpySyncMode.DOWNLOAD) throw ScrcpyPasswordFileMissing()
    val remote = ScrcpyDeviceDocument(snapshot.profiles, snapshot.passwords)
    val local = if (mode == ScrcpySyncMode.DOWNLOAD) emptyMap() else batch.readPasswords(current.profiles)
    val combined = ScrcpyDeviceDocument(current.profiles, local).combine(remote, mode)
    val encoded = ScrcpyLocalStateCodec.encode(current.withProfiles(combined.profiles))
    if (mode != ScrcpySyncMode.UPLOAD) {
        remote.passwords.forEach { (id, password) ->
            batch.stage(id, password, replacePassword = mode == ScrcpySyncMode.DOWNLOAD)
        }
    }
    val push = mode != ScrcpySyncMode.DOWNLOAD &&
        (snapshot.version?.needsRepair == true || combined.encode() != remote.encode() || (snapshot.missing && combined.profiles.isNotEmpty()))
    if (push) {
        try {
            dav.saveDevices(combined, snapshot)
        } catch (conflict: ScrcpyDavConflict) {
            throw conflict
        } catch (_: ScrcpyDavFailure) {
            throw ScrcpyManualSyncWriteUncertain()
        }
    }
    try {
        batch.commit { persist(encoded) }
    } catch (failure: Exception) {
        if (push) throw ScrcpyManualSyncWriteUncertain()
        throw failure
    }
    return ScrcpyManualSyncResult(
        profiles = combined.profiles,
        uploaded = push,
        passwordCount = combined.passwords.size,
        changedPasswords = batch.changed,
        skippedKeys = batch.skippedKeys,
    )
}

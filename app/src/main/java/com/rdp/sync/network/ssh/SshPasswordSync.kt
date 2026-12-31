// SPDX-License-Identifier: MIT
package com.rdp.sync.network.ssh

import java.io.IOException
import java.util.UUID

internal class SshPasswordFileMissing : IOException("No SSH credential file exists yet")
internal class SshKeyAlreadySaved : IOException("This host already uses a local private key")

private sealed class SshAuthSnapshot {
    class Password(val value: String) : SshAuthSnapshot() {
        override fun equals(other: Any?) = other is Password && value == other.value
        override fun hashCode() = value.hashCode()
        override fun toString() = "SshAuthSnapshot.Password(redacted)"
    }

    class PrivateKey(val payload: SshPrivateKeyPayload) : SshAuthSnapshot() {
        override fun equals(other: Any?) = other is PrivateKey && payload == other.payload
        override fun hashCode() = payload.hashCode()
        override fun toString() = "SshAuthSnapshot.PrivateKey(redacted)"
    }

    class RawKey(val encoded: ByteArray, val passphrase: ByteArray?) : SshAuthSnapshot() {
        override fun toString() = "SshAuthSnapshot.RawKey(redacted)"
    }
}

/** One operation under the local credential lock. Never project a private key or its passphrase as a password. */
internal class SshPasswordBatch(
    private val load: (UUID) -> SshAuth?,
    private val save: (UUID, SshAuth) -> Unit,
    private val forget: (UUID) -> Unit,
) {
    private val originals = mutableMapOf<String, SshAuthSnapshot?>()
    private val pending = mutableMapOf<String, SshAuthSnapshot>()
    val changed get() = pending.size
    var skippedKeys = 0
        private set

    private fun inspect(id: String): SshAuthSnapshot? {
        if (id in originals) return originals[id]
        val snapshot = when (val auth = load(UUID.fromString(id))) {
            is SshAuth.Password -> try {
                SshAuthSnapshot.Password(auth.bytes.decodeToString(throwOnInvalidSequence = true))
            } finally { auth.bytes.fill(0) }
            is SshAuth.PrivateKey -> try {
                val payload = if (isValidSshPrivateKeyBytes(auth.encoded)) {
                    val keyText = auth.encoded.decodeToString(throwOnInvalidSequence = true)
                    val passText = auth.passphrase?.takeIf { it.isNotEmpty() }
                        ?.decodeToString(throwOnInvalidSequence = true)
                    SshPrivateKeyPayload(keyText, passText).also { it.validate() }
                } else null
                if (payload != null) SshAuthSnapshot.PrivateKey(payload)
                else SshAuthSnapshot.RawKey(auth.encoded.copyOf(), auth.passphrase?.copyOf())
            } catch (_: Exception) {
                SshAuthSnapshot.RawKey(auth.encoded.copyOf(), auth.passphrase?.copyOf())
            } finally {
                auth.encoded.fill(0)
                auth.passphrase?.fill(0)
            }
            null -> null
        }
        originals[id] = snapshot
        return snapshot
    }

    fun readPasswords(rows: List<SshProfileWire>): Map<String, String> = buildMap {
        rows.forEach { row ->
            (inspect(row.id) as? SshAuthSnapshot.Password)?.let { put(row.id, it.value) }
        }
    }

    fun readCredentials(rows: List<SshProfileWire>): Pair<Map<String, String>, Map<String, SshPrivateKeyPayload>> {
        val passwords = linkedMapOf<String, String>()
        val privateKeys = linkedMapOf<String, SshPrivateKeyPayload>()
        rows.forEach { row ->
            when (val snapshot = inspect(row.id)) {
                is SshAuthSnapshot.Password -> passwords[row.id] = snapshot.value
                is SshAuthSnapshot.PrivateKey -> privateKeys[row.id] = snapshot.payload
                is SshAuthSnapshot.RawKey, null -> Unit
            }
        }
        return passwords to privateKeys
    }

    fun stage(id: String, password: String, replacePassword: Boolean, allowReplaceKey: Boolean = false) {
        val previous = inspect(id)
        if ((previous is SshAuthSnapshot.PrivateKey || previous is SshAuthSnapshot.RawKey) && !allowReplaceKey) {
            skippedKeys++
            return
        }
        if (previous is SshAuthSnapshot.Password && (previous.value == password || !replacePassword)) return
        val bytes = password.encodeToByteArray(throwOnInvalidSequence = true)
        try { require(bytes.size in 1..4096) } finally { bytes.fill(0) }
        pending[id] = SshAuthSnapshot.Password(password)
    }

    fun stagePrivateKey(id: String, payload: SshPrivateKeyPayload, replaceCredential: Boolean) {
        val previous = inspect(id)
        if (previous is SshAuthSnapshot.PrivateKey && previous.payload == payload) return
        if (previous != null && !replaceCredential) return
        payload.validate()
        pending[id] = SshAuthSnapshot.PrivateKey(payload)
    }

    private fun write(id: String, value: SshAuthSnapshot?) {
        val uuid = UUID.fromString(id)
        when (value) {
            null -> forget(uuid)
            is SshAuthSnapshot.Password -> {
                val bytes = value.value.encodeToByteArray(throwOnInvalidSequence = true)
                try { save(uuid, SshAuth.Password(bytes)) } finally { bytes.fill(0) }
            }
            is SshAuthSnapshot.PrivateKey -> {
                val keyBytes = value.payload.key.encodeToByteArray(throwOnInvalidSequence = true)
                val passBytes = value.payload.passphrase?.encodeToByteArray(throwOnInvalidSequence = true)
                try { save(uuid, SshAuth.PrivateKey(keyBytes, passBytes)) }
                finally {
                    keyBytes.fill(0)
                    passBytes?.fill(0)
                }
            }
            is SshAuthSnapshot.RawKey -> {
                val keyBytes = value.encoded.copyOf()
                val passBytes = value.passphrase?.copyOf()
                try { save(uuid, SshAuth.PrivateKey(keyBytes, passBytes)) }
                finally {
                    keyBytes.fill(0)
                    passBytes?.fill(0)
                }
            }
        }
    }

    private fun wipeRawOriginals() {
        originals.values.forEach { snapshot ->
            if (snapshot is SshAuthSnapshot.RawKey) {
                snapshot.encoded.fill(0)
                snapshot.passphrase?.fill(0)
            }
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
            var failed = false
            written.asReversed().forEach { id ->
                try { write(id, originals[id]) } catch (_: Exception) { failed = true }
            }
            if (failed) throw SshCredentialUnavailable()
            throw failure
        } finally {
            wipeRawOriginals()
        }
    }
}

internal fun syncSshPasswords(
    current: SshLocalSyncState,
    dav: SshProfileDav,
    mode: SshSyncMode,
    batch: SshPasswordBatch,
    persist: (ByteArray) -> Unit,
): SshManualSyncResult {
    val snapshot = dav.loadDevices(replaceDamaged = mode == SshSyncMode.UPLOAD && current.profiles.isNotEmpty())
    if (snapshot.missing && mode == SshSyncMode.DOWNLOAD) throw SshPasswordFileMissing()
    // Detect redirected IDs, including previously deleted rows, before loading credentials or writing anything.
    val bound = current.withProfiles(current.profiles).withProfiles(snapshot.profiles)
    val remote = SshDeviceDocument(snapshot.profiles, snapshot.passwords, snapshot.privateKeys)
    val (localPasswords, localPrivateKeys) = if (mode == SshSyncMode.DOWNLOAD) {
        emptyMap<String, String>() to emptyMap<String, SshPrivateKeyPayload>()
    } else {
        batch.readCredentials(current.profiles)
    }
    val combined = SshDeviceDocument(current.profiles, localPasswords, localPrivateKeys).combine(remote, mode)
    // The metadata-only file keeps its own independent ancestor.
    val encoded = SshLocalStateCodec.encode(bound.withProfiles(combined.profiles))
    if (mode != SshSyncMode.UPLOAD) {
        val replace = mode == SshSyncMode.DOWNLOAD
        remote.passwords.forEach { (id, password) ->
            batch.stage(id, password, replacePassword = replace, allowReplaceKey = replace)
        }
        remote.privateKeys.forEach { (id, payload) ->
            batch.stagePrivateKey(id, payload, replaceCredential = replace)
        }
    }
    val push = mode != SshSyncMode.DOWNLOAD &&
        (snapshot.needsRepair || combined.encode() != remote.encode() || snapshot.missing && combined.profiles.isNotEmpty())
    if (push) {
        try { dav.saveDevices(combined, snapshot) }
        catch (_: SshDavFailure) { throw SshManualSyncWriteUncertain() }
    }
    try { batch.commit { persist(encoded) } }
    catch (failure: Exception) {
        if (push) throw SshManualSyncWriteUncertain()
        throw failure
    }
    return SshManualSyncResult(
        combined.profiles,
        push,
        combined.passwords.size + combined.privateKeys.size,
        batch.changed,
        batch.skippedKeys,
        combined.privateKeys.size,
    )
}

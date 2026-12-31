// SPDX-License-Identifier: MIT
package com.rdp.sync.network.ssh

import android.content.Context
import android.util.AtomicFile
import java.io.File
import java.io.FileNotFoundException
import java.io.IOException

internal class SshManualSyncWriteUncertain : IOException(
    "The remote SSH write may have succeeded. Reconcile explicitly; no automatic retry was performed.",
)

/** The local catalog and three-way merge ancestors contain metadata only. */
internal class LocalSshProfiles(context: Context) {
    private val path = AtomicFile(File(context.applicationContext.noBackupFilesDir, "ssh-profile-list.json"))

    fun list(): List<SshProfileWire> = synchronized(lock) { read().profiles }

    fun update(
        expected: List<SshProfileWire>,
        change: (SshLocalSyncState) -> SshLocalSyncState,
    ): List<SshProfileWire> = synchronized(lock) {
        val current = read()
        check(current.profiles == expected)
        val next = change(current)
        write(SshLocalStateCodec.encode(next))
        next.profiles
    }

    fun saveHost(
        expected: List<SshProfileWire>, profile: SshProfileWire, password: String,
        credentials: LocalSshCredentialStore,
    ): List<SshProfileWire> = synchronized(lock) {
        if (password.isEmpty()) return@synchronized update(expected) { it.saveRow(profile) }
        val current = read()
        check(current.profiles == expected)
        val next = current.saveRow(profile)
        val encoded = SshLocalStateCodec.encode(next)
        credentials.withPasswordBatch { batch ->
            batch.stage(profile.id, password, replacePassword = true)
            if (batch.skippedKeys != 0) throw SshKeyAlreadySaved()
            batch.commit { write(encoded) }
        }
        next.profiles
    }

    fun syncWithPasswords(
        expected: List<SshProfileWire>, mode: SshSyncMode, credentials: LocalSshCredentialStore,
        davUrl: String, davUsername: String, davPassword: String,
    ): SshManualSyncResult = synchronized(lock) {
        val current = read()
        if (current.profiles != expected) throw SshDavConflict()
        val dav = SshProfileDav(davUrl, davUsername, davPassword)
        credentials.withPasswordBatch { batch -> syncSshPasswords(current, dav, mode, batch, ::write) }
    }

    fun remove(
        expected: List<SshProfileWire>, id: String, credentials: LocalSshCredentialStore,
    ): List<SshProfileWire> = synchronized(lock) {
        val current = read()
        check(current.profiles == expected)
        val next = current.removeRow(id)
        val encoded = SshLocalStateCodec.encode(next)
        // Keep the row accessible for retry if its credential cannot be removed.
        credentials.forget(java.util.UUID.fromString(id))
        write(encoded)
        next.profiles
    }

    /**
     * Explicit/manual operation, called off main. The one process-wide lock covers
     * snapshot through durable commit so concurrent local edits cannot get lost.
     * No automatic network on app load, profile edit, or reconnect.
     */
    fun syncNow(
        davUrl: String, davUsername: String, davPassword: String,
        mode: SshSyncMode = SshSyncMode.MERGE, expected: List<SshProfileWire>? = null,
    ): SshManualSyncResult = synchronized(lock) {
        val current = read()
        if (expected != null && expected != current.profiles) throw SshDavConflict()
        val remote = SshProfileDav(davUrl, davUsername, davPassword)
        val replaceDamaged = mode == SshSyncMode.UPLOAD && current.profiles.isNotEmpty()
        val transaction = prepareSshManualSync(current, remote.ancestorScope, remote.load(replaceDamaged), mode)
        // Verify that state fits and serializes before touching the remote document.
        val encoded = SshLocalStateCodec.encode(transaction.state)
        if (transaction.push) {
            try { remote.save(transaction.state.profiles, transaction.snapshot) }
            catch (failure: SshDavFailure) { throw SshManualSyncWriteUncertain() }
        }
        try { write(encoded) }
        catch (failure: IOException) {
            if (transaction.push) throw SshManualSyncWriteUncertain()
            throw failure
        }
        catch (failure: SecurityException) {
            if (transaction.push) throw SshManualSyncWriteUncertain()
            throw failure
        }
        SshManualSyncResult(transaction.state.profiles, transaction.push)
    }

    private fun read(): SshLocalSyncState = try {
        path.openRead().use { input ->
            val out = java.io.ByteArrayOutputStream()
            val buffer = ByteArray(8192)
            var total = 0
            while (true) {
                val size = input.read(buffer)
                if (size == -1) break
                total += size
                require(total <= SshLocalStateCodec.MAX_BYTES)
                out.write(buffer, 0, size)
            }
            SshLocalStateCodec.decode(Charsets.UTF_8.newDecoder().decode(java.nio.ByteBuffer.wrap(out.toByteArray())).toString())
        }
    } catch (ex: FileNotFoundException) {
        if (path.baseFile.exists()) throw ex
        SshLocalSyncState()
    }

    private fun write(payload: ByteArray) {
        val out = path.startWrite()
        try {
            out.write(payload)
            path.finishWrite(out)
        } catch (failure: Exception) {
            path.failWrite(out)
            throw failure
        }
    }

    private companion object { val lock = Any() }
}

// SPDX-License-Identifier: MIT
package com.rdp.sync.network.ssh

import android.content.Context
import android.util.AtomicFile
import java.io.File
import java.io.FileNotFoundException

/** Local SSH host metadata, separate from both RDP and Android Keystore credentials. */
internal class LocalSshProfiles(context: Context) {
    private val path = AtomicFile(File(context.applicationContext.noBackupFilesDir, "ssh-profile-list.json"))

    fun list(): List<SshProfileWire> = synchronized(lock) { read() }

    fun save(profile: SshProfileWire) = synchronized(lock) {
        val all = read()
        val existing = all.firstOrNull { it.id == profile.id }
        // The saved credential slot is keyed by profile ID. Never redirect it to a new endpoint.
        require(existing == null || (existing.host == profile.host &&
            existing.port == profile.port && existing.username == profile.username))
        val sort = existing?.sortOrder ?: ((all.maxOfOrNull { it.sortOrder } ?: -1) + 1)
        write(all.filterNot { it.id == profile.id } + profile.copy(sortOrder = sort))
    }

    private fun read(): List<SshProfileWire> = try {
        path.openRead().use {
            val bytes = it.readBytesBounded(maxBytes)
            SshProfileCodec.decode(bytes.toString(Charsets.UTF_8))
                .sortedWith(compareBy<SshProfileWire> { p -> p.sortOrder }.thenBy { p -> p.id })
        }
    } catch (ex: FileNotFoundException) {
        if (path.baseFile.exists()) throw ex
        emptyList()
    }

    private fun write(rows: List<SshProfileWire>) {
        val payload = SshProfileCodec.encode(rows).toByteArray(Charsets.UTF_8)
        val out = path.startWrite()
        try {
            out.write(payload)
            path.finishWrite(out)
        } catch (failure: Exception) {
            path.failWrite(out)
            throw failure
        }
    }

    private companion object {
        val lock = Any()
        const val maxBytes = 1_048_576
    }
}

private fun java.io.InputStream.readBytesBounded(max: Int): ByteArray {
    val out = java.io.ByteArrayOutputStream()
    val buffer = ByteArray(8192)
    var total = 0
    while (true) {
        val size = read(buffer)
        if (size == -1) return out.toByteArray()
        total += size
        require(total <= max)
        out.write(buffer, 0, size)
    }
}

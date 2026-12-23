// SPDX-License-Identifier: MIT
package com.rdp.sync.vnc

import android.content.Context
import android.util.AtomicFile
import com.rdp.sync.security.AndroidCredentialCipher
import com.rdp.sync.security.WebDavSettings
import org.json.JSONObject
import java.io.File
import java.io.FileNotFoundException

/** Serialize one authenticated catalog so a failed commit cannot separate credentials from their endpoints. */
internal class LocalVncProfiles(context: Context) {
    private val file = AtomicFile(File(context.applicationContext.noBackupFilesDir, "vnc-catalog.bin"))
    private val cipher = AndroidCredentialCipher(AAD)

    fun snapshot() = synchronized(lock) { read() }

    fun edit(expected: List<VncProfile>, change: (VncState) -> VncState): List<VncProfile> = synchronized(lock) {
        val current = read()
        if (current.profiles != expected) throw VncDavConflict()
        val next = change(current)
        prepare(next).invoke()
        next.profiles
    }

    fun sync(expected: List<VncProfile>, settings: WebDavSettings, mode: VncSyncMode, devices: Boolean) =
        synchronized(lock) {
            val current = read()
            if (current.profiles != expected) throw VncDavConflict()
            val dav = VncProfileDav(settings.url, settings.username, settings.password)
            VncSyncCoordinator.reconcile(current, dav, mode, devices, ::prepare).profiles
        }

    private fun read(): VncState {
        val input = try { file.openRead() } catch (e: FileNotFoundException) {
            if (file.baseFile.exists()) throw e
            return VncState()
        }
        val envelope = input.use { require(it.channel.size() <= LIMIT); it.readBytes().decodeToString() }
        val json = JSONObject(cipher.decrypt(envelope, AAD))
        val doc = VncDeviceDocument.decode(json.getString("catalog"))
        val history = json.getJSONObject("history")
        fun map(o: JSONObject) = o.keys().asSequence().associateWith { o.getString(it) }
        val ancestors = history.keys().asSequence().associateWith {
            val item = history.getJSONObject(it)
            VncAncestor(VncProfileCodec.decode(item.getString("rows")), map(item.getJSONObject("hashes")))
        }
        return VncState(bindings = map(json.getJSONObject("bindings")), ancestors = ancestors)
            .update(doc.profiles, doc.passwords, observed = ancestors.values.flatMap { it.rows })
    }

    private fun prepare(state: VncState): () -> Unit {
        val history = JSONObject()
        state.ancestors.forEach { (scope, item) ->
            history.put(scope, JSONObject().put("rows", VncProfileCodec.encode(item.rows)).put("hashes", JSONObject(item.hashes)))
        }
        val json = JSONObject().put("catalog", VncDeviceDocument(state.profiles, state.passwords).encode())
            .put("bindings", JSONObject(state.bindings)).put("history", history)
        val bytes = cipher.encrypt(json.toString(), AAD).toByteArray()
        require(bytes.size <= LIMIT)
        return {
            val out = file.startWrite()
            try {
                out.write(bytes)
                file.finishWrite(out)
            } catch (failure: Exception) {
                file.failWrite(out)
                throw failure
            }
        }
    }

    private companion object {
        const val AAD = "rdpsync.vnc.catalog.v1"
        const val LIMIT = 48 * 1024 * 1024
        val lock = Any()
    }
}

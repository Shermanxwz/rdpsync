// SPDX-License-Identifier: MIT
package com.rdp.sync.network.ssh

import com.google.gson.Strictness
import com.google.gson.stream.JsonReader
import com.google.gson.stream.JsonToken
import org.json.JSONObject

internal enum class SshSyncMode { MERGE, UPLOAD, DOWNLOAD }

/** Non-data class so toString() never leaks private key or passphrase material. */
internal class SshPrivateKeyPayload(
    val key: String,
    val passphrase: String? = null,
) {
    fun validate() {
        val keyBytes = key.encodeToByteArray(throwOnInvalidSequence = true)
        try {
            require(isValidSshPrivateKeyBytes(keyBytes))
        } finally {
            keyBytes.fill(0)
        }
        if (passphrase != null) {
            val passBytes = passphrase.encodeToByteArray(throwOnInvalidSequence = true)
            try {
                require(passBytes.size in 1..4096)
            } finally {
                passBytes.fill(0)
            }
        }
    }

    override fun equals(other: Any?): Boolean =
        other is SshPrivateKeyPayload && key == other.key && passphrase == other.passphrase

    override fun hashCode(): Int = 31 * key.hashCode() + (passphrase?.hashCode() ?: 0)

    override fun toString(): String = "SshPrivateKeyPayload(redacted)"
}

/** Separate, opt-in wire document. Never a data class, local catalog or sync ancestor. */
internal class SshDeviceDocument(
    val profiles: List<SshProfileWire>,
    val passwords: Map<String, String>,
    val privateKeys: Map<String, SshPrivateKeyPayload> = emptyMap(),
) {
    private fun checkCredentials() {
        val ids = profiles.mapTo(hashSetOf()) { it.id }
        require(passwords.size <= 500 && privateKeys.size <= 500)
        passwords.forEach { (id, value) ->
            require(id in ids && id !in privateKeys)
            val bytes = value.encodeToByteArray(throwOnInvalidSequence = true)
            try { require(bytes.size in 1..4096) } finally { bytes.fill(0) }
        }
        privateKeys.forEach { (id, payload) ->
            require(id in ids && id !in passwords)
            payload.validate()
        }
    }

    fun encode(): String {
        val root = JSONObject(SshProfileCodec.encode(profiles))
        checkCredentials()
        val values = JSONObject()
        profiles.forEach { row -> passwords[row.id]?.let { values.put(row.id, it) } }
        root.put("format", FORMAT).put("passwords", values)
        if (privateKeys.isNotEmpty()) {
            val keyValues = JSONObject()
            profiles.forEach { row ->
                privateKeys[row.id]?.let { payload ->
                    val entry = JSONObject().put("key", payload.key)
                    if (payload.passphrase != null) entry.put("passphrase", payload.passphrase)
                    keyValues.put(row.id, entry)
                }
            }
            root.put("privateKeys", keyValues)
        }
        return root.toString().also { require(it.toByteArray().size <= MAX_BYTES) }
    }

    // The caller validates UUID history before combining lists. Missing credentials never erase local ones.
    // The preferred side overrides the other side and may switch a host between password and private key.
    fun combine(remote: SshDeviceDocument, mode: SshSyncMode): SshDeviceDocument {
        if (mode == SshSyncMode.UPLOAD) return this
        val preferred = if (mode == SshSyncMode.DOWNLOAD) remote else this
        val other = if (mode == SshSyncMode.DOWNLOAD) this else remote
        val rows = (preferred.profiles + other.profiles).distinctBy { it.id }
            .sortedWith(compareBy({ it.sortOrder }, { it.id }))
        val mergedPasswords = linkedMapOf<String, String>()
        val mergedPrivateKeys = linkedMapOf<String, SshPrivateKeyPayload>()
        rows.forEach { row ->
            val id = row.id
            when {
                id in preferred.passwords -> mergedPasswords[id] = preferred.passwords.getValue(id)
                id in preferred.privateKeys -> mergedPrivateKeys[id] = preferred.privateKeys.getValue(id)
                id in other.passwords -> mergedPasswords[id] = other.passwords.getValue(id)
                id in other.privateKeys -> mergedPrivateKeys[id] = other.privateKeys.getValue(id)
            }
        }
        return SshDeviceDocument(rows, mergedPasswords, mergedPrivateKeys)
    }

    companion object {
        const val FILE_NAME = "rdpsync_ssh_devices.json"
        const val MAX_BYTES = 4_194_304L
        private const val FORMAT = "rdpsync-ssh-devices"

        fun decode(payload: String): SshDeviceDocument = try {
            require(payload.toByteArray().size <= MAX_BYTES)
            // Android's JSONObject silently accepts duplicate keys. Reject ambiguous documents first.
            JsonReader(payload.reader()).use { reader ->
                reader.strictness = Strictness.STRICT
                checkKeys(reader, 0)
                require(reader.peek() == JsonToken.END_DOCUMENT)
            }
            val root = JSONObject(payload)
            require(root.get("format") == FORMAT)
            val values = root.remove("passwords") as JSONObject
            require(values.length() <= 500)
            val rawKeys = if (root.has("privateKeys")) root.remove("privateKeys") as JSONObject else null
            if (rawKeys != null) require(rawKeys.length() <= 500)
            val rows = SshProfileCodec.decode(root.put("format", SshProfileCodec.PROTOCOL).toString())
            val passwords = values.keys().asSequence().associateWith { values.get(it) as String }
            val privateKeys = if (rawKeys == null) emptyMap() else rawKeys.keys().asSequence().associateWith { id ->
                val entry = rawKeys.get(id) as JSONObject
                val entryKeys = entry.keys().asSequence().toSet()
                require(entryKeys == setOf("key") || entryKeys == setOf("key", "passphrase"))
                val key = entry.get("key") as String
                val passphrase = if (entry.has("passphrase")) entry.get("passphrase") as String else null
                SshPrivateKeyPayload(key, passphrase)
            }
            SshDeviceDocument(rows, passwords, privateKeys).also { it.checkCredentials() }
        } catch (_: Exception) {
            // Never relay parser details that may quote a password, private key, or passphrase.
            throw IllegalArgumentException("Invalid SSH credential document")
        }

        private fun checkKeys(reader: JsonReader, depth: Int) {
            require(depth <= 8)
            when (reader.peek()) {
                JsonToken.BEGIN_OBJECT -> {
                    reader.beginObject()
                    val seen = hashSetOf<String>()
                    while (reader.hasNext()) {
                        require(seen.add(reader.nextName()) && seen.size <= 500)
                        checkKeys(reader, depth + 1)
                    }
                    reader.endObject()
                }
                JsonToken.BEGIN_ARRAY -> {
                    reader.beginArray()
                    while (reader.hasNext()) checkKeys(reader, depth + 1)
                    reader.endArray()
                }
                else -> reader.skipValue()
            }
        }
    }
}

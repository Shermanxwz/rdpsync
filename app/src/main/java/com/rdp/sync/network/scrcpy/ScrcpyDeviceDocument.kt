// SPDX-License-Identifier: MIT
package com.rdp.sync.network.scrcpy

import org.json.JSONObject

enum class ScrcpySyncMode { MERGE, UPLOAD, DOWNLOAD }

/**
 * Separate, opt-in password sync wire document (`rdpsync_scrcpy_devices.json`).
 * Mirrors SshDeviceDocument:
 * - Never a data class, local catalog, or sync ancestor.
 * - Private keys and ADB RSA keys are NEVER included.
 * - On MERGE, local password wins for the same profile ID, and missing remote passwords never erase local ones.
 */
class ScrcpyDeviceDocument(
    val profiles: List<ScrcpyProfile>,
    val passwords: Map<String, String>,
) {
    private fun checkPasswords() {
        val ids = profiles.mapTo(hashSetOf()) { it.id }
        passwords.forEach { (id, value) ->
            require(id in ids && value.encodeToByteArray(throwOnInvalidSequence = true).size in 1..4096)
        }
    }

    fun encode(): String {
        val root = JSONObject(ScrcpyProfileCodec.encode(profiles))
        checkPasswords()
        val values = JSONObject()
        profiles.sortedWith(compareBy({ it.sortOrder }, { it.id })).forEach { row ->
            passwords[row.id]?.let { values.put(row.id, it) }
        }
        return root
            .put("format", FORMAT)
            .put("passwords", values)
            .toString()
            .also { require(it.toByteArray(Charsets.UTF_8).size <= MAX_BYTES) }
    }

    fun combine(remote: ScrcpyDeviceDocument, mode: ScrcpySyncMode): ScrcpyDeviceDocument {
        if (mode == ScrcpySyncMode.UPLOAD) return this
        val preferred = if (mode == ScrcpySyncMode.DOWNLOAD) remote else this
        val other = if (mode == ScrcpySyncMode.DOWNLOAD) this else remote
        val rows = (preferred.profiles + other.profiles)
            .distinctBy { it.id }
            .sortedWith(compareBy({ it.sortOrder }, { it.id }))
        // Missing remote passwords never erase local passwords; on MERGE local wins on same ID.
        return ScrcpyDeviceDocument(rows, other.passwords + preferred.passwords)
    }

    companion object {
        const val FILE_NAME = "rdpsync_scrcpy_devices.json"
        const val MAX_BYTES = 4_194_304L
        const val FORMAT = "rdpsync-scrcpy-devices"

        fun decode(payload: String): ScrcpyDeviceDocument = try {
            require(payload.toByteArray(Charsets.UTF_8).size <= MAX_BYTES)
            ScrcpyProfileCodec.verifyNoDuplicateKeys(payload)
            val root = JSONObject(payload)
            require(root.get("format") == FORMAT)
            val values = root.remove("passwords") as JSONObject
            require(values.length() <= ScrcpyProfileCodec.MAX_PROFILES)
            val rows = ScrcpyProfileCodec.decode(
                root.put("format", ScrcpyProfileCodec.PROTOCOL).toString()
            )
            val passwords = values.keys().asSequence().associateWith { values.get(it) as String }
            ScrcpyDeviceDocument(rows, passwords).also { it.checkPasswords() }
        } catch (_: Exception) {
            throw IllegalArgumentException("Invalid Scrcpy password document")
        }
    }
}

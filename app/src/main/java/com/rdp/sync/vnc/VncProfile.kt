// SPDX-License-Identifier: MIT
package com.rdp.sync.vnc

import com.google.gson.Strictness
import com.google.gson.stream.JsonReader
import com.google.gson.stream.JsonToken
import java.net.URI
import java.util.UUID

data class VncProfile(
    val id: String = UUID.randomUUID().toString(),
    val name: String = "",
    val connectionMode: String = "direct",
    val host: String = "",
    val port: Int = 5900,
    val sshProfileId: String? = null,
    val username: String = "",
    val targetOs: String = "generic",
    val viewOnly: Boolean = false,
    val scaleMode: String = "fit",
    val qualityPreset: String = "auto",
    val clipboardSync: Boolean = false,
    val inputMode: String = "touch",
    val group: String = "",
    val tags: List<String> = emptyList(),
    val sortOrder: Int = 0,
) {
    val tunneled get() = connectionMode == "ssh_tunnel"
    val binding get() = listOf(connectionMode, host, port, sshProfileId.orEmpty(), username).joinToString("\u0000")
    val osLabel get() = when (targetOs) { "ios" -> "iPhone"; "macos" -> "macOS"; "linux" -> "Linux"; else -> "通用" }
    val address get() = if (':' in host) "[$host]:$port" else "$host:$port"

    fun validate() {
        fun text(s: String, max: Int) = s.length <= max && s.none { it.isISOControl() }
        require(uuid.matches(id) && name.isNotBlank() && text(name, 128))
        require(connectionMode in setOf("direct", "ssh_tunnel"))
        require(if (tunneled) sshProfileId != null && uuid.matches(sshProfileId) else sshProfileId == null)
        require(validHost(host) && port in 1..65535 && text(username, 128))
        require(targetOs in setOf("generic", "ios", "macos", "linux"))
        require(scaleMode in setOf("fit", "fill", "original"))
        require(qualityPreset in setOf("auto", "balanced", "high", "low"))
        require(inputMode in setOf("touch", "trackpad") && sortOrder in 0..1_000_000)
        require(text(group, 128) && tags.size <= 32 && tags.all { it.isNotBlank() && text(it, 64) })
    }

    companion object {
        internal val uuid = Regex("[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}")
        private val label = Regex("[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?")
        private val ipv6 = Regex("[A-Fa-f0-9:.]+")
        // Validate the authority before the session creates its pin scope. Never resolve a tunnel target locally.
        private fun validHost(host: String): Boolean {
            if (host.length !in 1..253) return false
            if (':' in host) return ipv6.matches(host) && runCatching { URI("rfb://[$host]").host != null }.getOrDefault(false)
            return host.removeSuffix(".").split('.').all(label::matches)
        }
        val order = compareBy<VncProfile>({ it.sortOrder }, { it.id })
    }
}

internal class VncDeviceDocument(val profiles: List<VncProfile>, val passwords: Map<String, String>) {
    fun encode() = VncProfileCodec.write(profiles, passwords)
    companion object {
        const val FILE_NAME = "rdpsync_vnc_devices.json"
        const val MAX_BYTES = 4_194_304L
        fun decode(payload: String) = VncProfileCodec.read(payload, true)
    }
}

/** Explicit field allow-list. Identical canonical UTF-8 output on both platforms, including supplementary text. */
internal object VncProfileCodec {
    const val FILE_NAME = "rdpsync_vnc_profiles.json"
    const val MAX_BYTES = 2_097_152L
    private const val METADATA = "rdpsync-vnc-profiles"
    private const val DEVICES = "rdpsync-vnc-devices"
    fun encode(profiles: List<VncProfile>) = write(profiles, null)
    fun decode(payload: String) = read(payload, false).profiles

    private fun quote(s: String) = buildString {
        append('"')
        for (c in s) when {
            c == '"' || c == '\\' -> append('\\').append(c)
            c.code < 32 -> append("\\u").append(c.code.toString(16).padStart(4, '0'))
            else -> append(c)
        }
        append('"')
    }

    internal fun write(rows: List<VncProfile>, secrets: Map<String, String>?): String {
        require(rows.size <= 500)
        val ids = hashSetOf<String>()
        val metadata = buildString {
            append("{\"format\":").append(quote(METADATA)).append(",\"schema\":1,\"profiles\":[")
            rows.sortedWith(VncProfile.order).forEachIndexed { i, p ->
                p.validate()
                require(ids.add(p.id))
                if (i > 0) append(',')
                append("{\"id\":").append(quote(p.id)).append(",\"name\":").append(quote(p.name))
                append(",\"connectionMode\":").append(quote(p.connectionMode))
                append(",\"host\":").append(quote(p.host)).append(",\"port\":").append(p.port)
                append(",\"sshProfileId\":").append(p.sshProfileId?.let(::quote) ?: "null")
                append(",\"username\":").append(quote(p.username)).append(",\"targetOs\":").append(quote(p.targetOs))
                append(",\"viewOnly\":").append(p.viewOnly).append(",\"scaleMode\":").append(quote(p.scaleMode))
                append(",\"qualityPreset\":").append(quote(p.qualityPreset)).append(",\"clipboardSync\":").append(p.clipboardSync)
                append(",\"inputMode\":").append(quote(p.inputMode)).append(",\"group\":").append(quote(p.group))
                append(",\"tags\":").append(p.tags.joinToString(",", "[", "]", transform = ::quote))
                append(",\"sortOrder\":").append(p.sortOrder).append('}')
            }
            append("]}")
        }
        require(metadata.encodeToByteArray(throwOnInvalidSequence = true).size <= MAX_BYTES)
        if (secrets == null) return metadata
        val values = secrets.toSortedMap().entries.joinToString(",", "{", "}") { (id, s) ->
            require(id in ids && s.encodeToByteArray(throwOnInvalidSequence = true).size in 1..4096)
            quote(id) + ":" + quote(s)
        }
        return (metadata.replaceFirst(METADATA, DEVICES).dropLast(1) + ",\"passwords\":" + values + "}")
            .also { require(it.toByteArray().size <= VncDeviceDocument.MAX_BYTES) }
    }

    private fun JsonReader.fields(max: Int, accept: (String) -> Unit) {
        beginObject()
        val seen = hashSetOf<String>()
        while (hasNext()) {
            val key = nextName()
            require(seen.add(key) && seen.size <= max)
            accept(key)
        }
        endObject()
    }
    private fun JsonReader.string(): String { require(peek() == JsonToken.STRING); return nextString() }
    private fun JsonReader.integer(): Int { require(peek() == JsonToken.NUMBER); return nextString().toInt() }

    private fun JsonReader.profile(): VncProfile {
        val values = mutableMapOf<String, Any?>()
        val tags = mutableListOf<String>()
        fields(16) { k ->
            values[k] = when (k) {
                "id", "name", "connectionMode", "host", "username", "targetOs", "scaleMode",
                "qualityPreset", "inputMode", "group" -> string()
                "port", "sortOrder" -> integer()
                "sshProfileId" -> if (peek() == JsonToken.NULL) { nextNull(); null } else string()
                "viewOnly", "clipboardSync" -> nextBoolean()
                "tags" -> {
                    beginArray()
                    while (hasNext()) { require(tags.size < 32); tags.add(string()) }
                    endArray()
                }
                else -> error("Unknown field")
            }
        }
        require(values.size == 16)
        return VncProfile(values["id"] as String, values["name"] as String, values["connectionMode"] as String,
            values["host"] as String, values["port"] as Int, values["sshProfileId"] as String?,
            values["username"] as String, values["targetOs"] as String, values["viewOnly"] as Boolean,
            values["scaleMode"] as String, values["qualityPreset"] as String, values["clipboardSync"] as Boolean,
            values["inputMode"] as String, values["group"] as String, tags, values["sortOrder"] as Int)
    }

    internal fun read(payload: String, devices: Boolean): VncDeviceDocument = try {
        val limit = if (devices) VncDeviceDocument.MAX_BYTES else MAX_BYTES
        require(payload.encodeToByteArray(throwOnInvalidSequence = true).size <= limit && !payload.startsWith('\uFEFF'))
        val rows = mutableListOf<VncProfile>()
        val secrets = mutableMapOf<String, String>()
        JsonReader(payload.reader()).use { r ->
            r.strictness = Strictness.STRICT
            var count = 0
            val total = if (devices) 4 else 3
            r.fields(total) { key ->
                count++
                when (key) {
                    "schema" -> require(r.integer() == 1)
                    "format" -> require(r.string() == if (devices) DEVICES else METADATA)
                    "profiles" -> {
                        r.beginArray()
                        while (r.hasNext()) { require(rows.size < 500); rows.add(r.profile()) }
                        r.endArray()
                    }
                    "passwords" -> { require(devices); r.fields(500) { secrets[it] = r.string() } }
                    else -> error("Unknown field")
                }
            }
            require(count == total && r.peek() == JsonToken.END_DOCUMENT)
        }
        write(rows, if (devices) secrets else null)
        VncDeviceDocument(rows.sortedWith(VncProfile.order), secrets)
    } catch (_: Exception) {
        throw IllegalArgumentException("Invalid VNC document")
    }
}

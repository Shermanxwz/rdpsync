// SPDX-License-Identifier: MIT
package com.rdp.sync.network.ssh

import com.google.gson.Strictness
import com.google.gson.stream.JsonReader
import com.google.gson.stream.JsonToken
import org.json.JSONArray
import org.json.JSONObject
import java.util.UUID

/** Deliberately has no credentials, remote scripts, or trusted host pins. */
data class SshProfileWire(
    val id: String, val name: String, val host: String, val port: Int,
    val username: String, val group: String, val tags: List<String>,
    val icon: String, val color: String, val sortOrder: Int,
)

object SshProfileCodec {
    const val FILE_NAME = "rdpsync_ssh_profiles.json"
    internal const val PROTOCOL = "rdpsync-ssh-profiles"
    private val fields = setOf("id", "name", "host", "port", "username", "group", "tags", "icon", "color", "sortOrder")
    private val safeHost = Regex("[A-Za-z0-9:.\\-]{1,253}")
    private val uuid = Regex("[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}")

    fun encode(profiles: List<SshProfileWire>): String {
        checkSet(profiles)
        val rows = JSONArray()
        profiles.forEach { p ->
            rows.put(JSONObject().put("id", p.id).put("name", p.name).put("host", p.host)
                .put("port", p.port).put("username", p.username).put("group", p.group)
                .put("tags", JSONArray(p.tags)).put("icon", p.icon).put("color", p.color)
                .put("sortOrder", p.sortOrder))
        }
        return JSONObject().put("schema", 1).put("format", PROTOCOL).put("profiles", rows).toString()
            .also { require(it.toByteArray(Charsets.UTF_8).size <= 1_048_576) }
    }

    fun decode(payload: String): List<SshProfileWire> {
        try {
            require(payload.toByteArray(Charsets.UTF_8).size <= 1_048_576)
            JsonReader(payload.reader()).use { reader ->
                reader.strictness = Strictness.STRICT
                checkKeys(reader, 0)
                require(reader.peek() == JsonToken.END_DOCUMENT)
            }
            val root = JSONObject(payload)
            require(root.keys().asSequence().toSet() == setOf("schema", "format", "profiles"))
            require(root.get("schema") == 1 && root.get("format") == PROTOCOL)
            val rows = root.getJSONArray("profiles")
            require(rows.length() <= 500)
            val profiles = (0 until rows.length()).map { i ->
                val row = rows.getJSONObject(i)
                require(row.keys().asSequence().toSet() == fields)
                val tags = row.getJSONArray("tags")
                require(tags.length() <= 32)
                SshProfileWire(row.get("id") as String, row.get("name") as String, row.get("host") as String,
                    row.get("port") as Int, row.get("username") as String, row.get("group") as String,
                    (0 until tags.length()).map { tags.get(it) as String }, row.get("icon") as String,
                    row.get("color") as String, row.get("sortOrder") as Int)
            }
            checkSet(profiles)
            return profiles
        } catch (_: Exception) {
            throw IllegalArgumentException("Invalid SSH profile file")
        }
    }

    private fun checkSet(profiles: List<SshProfileWire>) {
        require(profiles.size <= 500 && profiles.map { it.id }.distinct().size == profiles.size)
        profiles.forEach { p ->
            require(uuid.matches(p.id) && UUID.fromString(p.id).toString() == p.id)
            require(safeHost.matches(p.host) && p.port in 1..65535 && p.sortOrder in 0..1_000_000)
            require(p.name.isNotBlank() && p.username.isNotBlank())
            require(text(p.name, 128) && text(p.username, 128) && text(p.group, 128))
            require(text(p.icon, 64) && text(p.color, 32) && p.tags.size <= 32 && p.tags.all { text(it, 64) })
        }
    }

    private fun text(s: String, max: Int) = s.length <= max && s.none { it.isISOControl() }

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

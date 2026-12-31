// SPDX-License-Identifier: MIT
package com.rdp.sync.network.ssh

import java.io.IOException
import java.security.MessageDigest
import org.json.JSONObject

internal fun sshDavAncestorScope(target: String, username: String): String {
    require(username.isNotBlank() && username.none { it == ':' || it.isISOControl() })
    // DAV user names are case sensitive. Password rotation must not reset the ancestor.
    return MessageDigest.getInstance("SHA-256").digest((target + "\u0000" + username).toByteArray(Charsets.UTF_8))
        .joinToString("") { "%02x".format(it.toInt() and 0xff) }
}

internal class SshProfileIdentityConflict : IOException(
    "The SSH profile ID was reused for another host, port or user. No data was written."
)

internal data class SshBoundHost(val host: String, val port: Int, val username: String)
internal data class SshManualSyncResult(
    val profiles: List<SshProfileWire>, val uploaded: Boolean,
    val passwordCount: Int? = null, val changedPasswords: Int = 0, val skippedKeys: Int = 0,
    val privateKeyCount: Int = 0,
)

internal data class SshLocalSyncState(
    val profiles: List<SshProfileWire> = emptyList(),
    val ancestors: Map<String, List<SshProfileWire>> = emptyMap(),
    // Keep bindings even after remote deletion; local credential files may still exist.
    val bindings: Map<String, SshBoundHost> = emptyMap(),
) {
    fun saveRow(profile: SshProfileWire): SshLocalSyncState {
        val old = profiles.firstOrNull { it.id == profile.id }
        if (old != null) return withProfiles(profiles.map {
            if (it.id == old.id) profile.copy(sortOrder = old.sortOrder) else it
        })
        val last = profiles.maxOfOrNull { it.sortOrder } ?: -1
        if (last < 1_000_000) return withProfiles(profiles + profile.copy(sortOrder = last + 1))
        return withProfiles((profiles + profile).mapIndexed { index, p -> p.copy(sortOrder = index) })
    }

    fun moveRow(id: String, to: Int): SshLocalSyncState {
        val from = profiles.indexOfFirst { it.id == id }
        require(from >= 0 && to in profiles.indices)
        val reordered = profiles.toMutableList()
        reordered.add(to, reordered.removeAt(from))
        return withProfiles(reordered.mapIndexed { index, row -> row.copy(sortOrder = index) })
    }

    fun exchangeRows(id: String, neighborId: String): SshLocalSyncState {
        val a = profiles.indexOfFirst { it.id == id }
        val b = profiles.indexOfFirst { it.id == neighborId }
        require(a >= 0 && b >= 0 && a != b)
        val swapped = profiles.toMutableList()
        java.util.Collections.swap(swapped, a, b)
        // Swapping visible neighbors leaves hidden rows in their original positions.
        val distinct = profiles.map { it.sortOrder }.distinct().size == profiles.size
        return withProfiles(swapped.mapIndexed { i, p ->
            p.copy(sortOrder = if (distinct) profiles[i].sortOrder else i)
        })
    }

    fun removeRow(id: String): SshLocalSyncState {
        require(profiles.any { it.id == id })
        // Preserve the ancestor for three-way deletion and the original UUID binding.
        return withProfiles(profiles.filterNot { it.id == id })
    }

    fun withProfiles(rows: List<SshProfileWire>): SshLocalSyncState {
        SshProfileCodec.encode(rows)
        val next = bindings.toMutableMap()
        rows.forEach { p ->
            val binding = SshBoundHost(p.host, p.port, p.username)
            val prior = next.putIfAbsent(p.id, binding)
            if (prior != null && prior != binding) throw SshProfileIdentityConflict()
        }
        return copy(profiles = rows, bindings = next)
    }
}

internal data class SshManualSyncTransaction(
    val state: SshLocalSyncState,
    val snapshot: SshDavSnapshot,
    val push: Boolean,
)

/** Pure prepare step. The same snapshot must be used for conditional PUT. */
internal fun prepareSshManualSync(
    current: SshLocalSyncState,
    scope: String,
    snapshot: SshDavSnapshot,
    mode: SshSyncMode = SshSyncMode.MERGE,
): SshManualSyncTransaction {
    val ancestor = current.ancestors[scope]
    // A vanished file is not deliberate remote deletion, including when the stored ancestor was empty.
    if (snapshot.missing && (ancestor != null || mode == SshSyncMode.DOWNLOAD)) throw SshDavConflict()
    if (mode != SshSyncMode.DOWNLOAD && !snapshot.canUpdate) throw SshDavReadOnly()
    // Reject attempts to redirect a reused UUID even if the merge would otherwise hide the row.
    val bound = current.withProfiles(current.profiles).withProfiles(snapshot.profiles)
    val order = compareBy<SshProfileWire>({ it.sortOrder }, { it.id })
    val remote = snapshot.profiles.sortedWith(order)
    val merged = when (mode) {
        SshSyncMode.MERGE -> SshProfileMerge.merge(ancestor.orEmpty(), current.profiles, remote)
        SshSyncMode.UPLOAD -> current.profiles.sortedWith(order)
        SshSyncMode.DOWNLOAD -> (remote + current.profiles).distinctBy { it.id }.sortedWith(order)
    }
    val push = mode != SshSyncMode.DOWNLOAD && (snapshot.needsRepair || merged != remote)
    val updated = bound.withProfiles(merged)
    // Record only what exists remotely. A download retains local-only rows for the next merge.
    val common = if (push) merged else remote
    val next = if (!snapshot.missing || push) updated.copy(ancestors = updated.ancestors + (scope to common)) else updated
    return SshManualSyncTransaction(next, snapshot, push)
}

internal object SshLocalStateCodec {
    const val MAX_BYTES = 12 * 1024 * 1024
    private const val MAX_SCOPES = 8
    private const val MAX_BINDINGS = 4096
    private val hash = Regex("[0-9a-f]{64}")
    private val uuid = Regex("[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}")
    private val hostname = Regex("[A-Za-z0-9:.\\-]{1,253}")

    fun encode(state: SshLocalSyncState): ByteArray {
        require(state.ancestors.size <= MAX_SCOPES && state.bindings.size <= MAX_BINDINGS)
        require(state.withProfiles(state.profiles).bindings == state.bindings)
        val scopes = JSONObject()
        state.ancestors.forEach { (scope, rows) ->
            require(hash.matches(scope))
            require(state.withProfiles(rows).bindings == state.bindings)
            scopes.put(scope, JSONObject(SshProfileCodec.encode(rows)))
        }
        val binds = JSONObject()
        state.bindings.forEach { (id, endpoint) ->
            require(uuid.matches(id) && hostname.matches(endpoint.host) && endpoint.port in 1..65535)
            require(endpoint.username.isNotBlank() && endpoint.username.length <= 128 && endpoint.username.none { it.isISOControl() })
            binds.put(id, JSONObject().put("host", endpoint.host).put("port", endpoint.port).put("username", endpoint.username))
        }
        return JSONObject().put("localSchema", 2).put("profiles", JSONObject(SshProfileCodec.encode(state.profiles)))
            .put("ancestors", scopes).put("bindings", binds).toString().toByteArray(Charsets.UTF_8)
            .also { require(it.size <= MAX_BYTES) }
    }

    fun decode(wire: String): SshLocalSyncState {
        require(wire.toByteArray(Charsets.UTF_8).size <= MAX_BYTES)
        val root = JSONObject(wire)
        // Preserve in-place migration of the previous metadata-only disk format.
        if (!root.has("localSchema")) {
            val rows = SshProfileCodec.decode(wire).sortedWith(compareBy({ it.sortOrder }, { it.id }))
            return SshLocalSyncState().withProfiles(rows)
        }
        require(root.keys().asSequence().toSet() == setOf("localSchema", "profiles", "ancestors", "bindings"))
        require(root.get("localSchema") == 2)
        val scopes = root.getJSONObject("ancestors")
        val binds = root.getJSONObject("bindings")
        require(scopes.length() <= MAX_SCOPES && binds.length() <= MAX_BINDINGS)
        val state = SshLocalSyncState(
            profiles = SshProfileCodec.decode(root.getJSONObject("profiles").toString()),
            ancestors = scopes.keys().asSequence().associateWith { SshProfileCodec.decode(scopes.getJSONObject(it).toString()) },
            bindings = binds.keys().asSequence().associateWith { id ->
                val row = binds.getJSONObject(id)
                require(row.keys().asSequence().toSet() == setOf("host", "port", "username"))
                SshBoundHost(row.get("host") as String, row.get("port") as Int, row.get("username") as String)
            },
        )
        encode(state) // Validate invariants before use, including tombstones and scoped ancestor relationships.
        return state
    }
}

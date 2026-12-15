// SPDX-License-Identifier: MIT
package com.rdp.sync.network.scrcpy

import org.json.JSONObject
import java.io.IOException
import java.security.MessageDigest

internal fun scrcpyDavAncestorScope(target: String, username: String): String {
    require(username.isNotBlank() && username.none { it == ':' || it.isISOControl() })
    return MessageDigest.getInstance("SHA-256")
        .digest((target + "\u0000" + username).toByteArray(Charsets.UTF_8))
        .joinToString("") { "%02x".format(it.toInt() and 0xff) }
}

class ScrcpyManualSyncResult(
    val profiles: List<ScrcpyProfile>,
    val uploaded: Boolean,
    val passwordCount: Int? = null,
    val changedPasswords: Int = 0,
    val skippedKeys: Int = 0,
)

class ScrcpyManualSyncWriteUncertain : IOException(
    "Scrcpy WebDAV upload completed or timed out with uncertain state; re-sync before retrying."
)

object ScrcpyProfileMerge {
    /**
     * Three-way merge on ScrcpyProfile lists keyed by UUID `id`.
     * - Deletions made only on one side are respected.
     * - Additions from both sides are kept.
     * - When both sides modify the same profile concurrently, local wins.
     */
    fun merge(
        ancestor: List<ScrcpyProfile>,
        local: List<ScrcpyProfile>,
        remote: List<ScrcpyProfile>,
    ): List<ScrcpyProfile> {
        val base = ancestor.associateBy { it.id }
        val left = local.associateBy { it.id }
        val right = remote.associateBy { it.id }
        val ids = linkedSetOf<String>()
        ids.addAll(left.keys)
        ids.addAll(right.keys)

        val merged = ArrayList<ScrcpyProfile>(ids.size)
        for (id in ids) {
            val a = base[id]
            val l = left[id]
            val r = right[id]
            val chosen = when {
                l != null && r != null -> when {
                    l == r -> l
                    a != null && l == a -> r
                    else -> l
                }
                l != null && r == null -> if (a != null && l == a) null else l
                l == null && r != null -> if (a != null && r == a) null else r
                else -> null
            }
            if (chosen != null) merged.add(chosen)
        }
        return merged.sortedWith(compareBy({ it.sortOrder }, { it.id }))
    }
}

data class ScrcpyLocalSyncState(
    val profiles: List<ScrcpyProfile> = emptyList(),
    val ancestors: Map<String, List<ScrcpyProfile>> = emptyMap(),
) {
    fun saveRow(profile: ScrcpyProfile): ScrcpyLocalSyncState {
        val old = profiles.firstOrNull { it.id == profile.id }
        if (old != null) {
            return withProfiles(profiles.map {
                if (it.id == old.id) profile.copy(sortOrder = old.sortOrder) else it
            })
        }
        val last = profiles.maxOfOrNull { it.sortOrder } ?: -1
        if (last < 1_000_000) {
            return withProfiles(profiles + profile.copy(sortOrder = last + 1))
        }
        return withProfiles((profiles + profile).mapIndexed { index, p -> p.copy(sortOrder = index) })
    }

    fun removeRow(id: String): ScrcpyLocalSyncState {
        require(profiles.any { it.id == id })
        return withProfiles(profiles.filterNot { it.id == id })
    }

    fun withProfiles(rows: List<ScrcpyProfile>): ScrcpyLocalSyncState {
        ScrcpyProfileCodec.encode(rows)
        return copy(profiles = rows.sortedWith(compareBy({ it.sortOrder }, { it.id })))
    }
}

data class ScrcpyManualSyncTransaction(
    val state: ScrcpyLocalSyncState,
    val snapshot: ScrcpyDavSnapshot,
    val push: Boolean,
)

fun prepareScrcpyManualSync(
    current: ScrcpyLocalSyncState,
    scope: String,
    snapshot: ScrcpyDavSnapshot,
    mode: ScrcpySyncMode = ScrcpySyncMode.MERGE,
): ScrcpyManualSyncTransaction {
    val ancestor = current.ancestors[scope]
    if (snapshot.missing && (ancestor != null || mode == ScrcpySyncMode.DOWNLOAD)) throw ScrcpyDavConflict()
    if (mode != ScrcpySyncMode.DOWNLOAD && !snapshot.canUpdate) throw ScrcpyDavReadOnly()
    val order = compareBy<ScrcpyProfile>({ it.sortOrder }, { it.id })
    val remote = snapshot.profiles.sortedWith(order)
    val merged = when (mode) {
        ScrcpySyncMode.MERGE -> ScrcpyProfileMerge.merge(ancestor.orEmpty(), current.profiles, remote)
        ScrcpySyncMode.UPLOAD -> current.profiles.sortedWith(order)
        ScrcpySyncMode.DOWNLOAD -> (remote + current.profiles).distinctBy { it.id }.sortedWith(order)
    }
    val push = mode != ScrcpySyncMode.DOWNLOAD && (snapshot.version?.needsRepair == true || merged != remote)
    val updated = current.withProfiles(merged)
    val common = if (push) merged else remote
    val next = if (!snapshot.missing || push) {
        updated.copy(ancestors = updated.ancestors + (scope to common))
    } else {
        updated
    }
    return ScrcpyManualSyncTransaction(next, snapshot, push)
}

object ScrcpyLocalStateCodec {
    const val MAX_BYTES = 12 * 1024 * 1024
    private const val MAX_SCOPES = 8
    private val hashRegex = Regex("[0-9a-f]{64}")

    fun encode(state: ScrcpyLocalSyncState): ByteArray {
        require(state.ancestors.size <= MAX_SCOPES)
        val scopes = JSONObject()
        state.ancestors.forEach { (scope, rows) ->
            require(hashRegex.matches(scope))
            scopes.put(scope, JSONObject(ScrcpyProfileCodec.encode(rows)))
        }
        return JSONObject()
            .put("localSchema", 1)
            .put("profiles", JSONObject(ScrcpyProfileCodec.encode(state.profiles)))
            .put("ancestors", scopes)
            .toString()
            .toByteArray(Charsets.UTF_8)
            .also { require(it.size <= MAX_BYTES) }
    }

    fun decode(wire: String): ScrcpyLocalSyncState {
        require(wire.toByteArray(Charsets.UTF_8).size <= MAX_BYTES)
        val root = JSONObject(wire)
        if (!root.has("localSchema")) {
            return ScrcpyLocalSyncState().withProfiles(ScrcpyProfileCodec.decode(wire))
        }
        require(root.get("localSchema") == 1)
        val scopes = root.getJSONObject("ancestors")
        require(scopes.length() <= MAX_SCOPES)
        val state = ScrcpyLocalSyncState(
            profiles = ScrcpyProfileCodec.decode(root.getJSONObject("profiles").toString()),
            ancestors = scopes.keys().asSequence().associateWith {
                ScrcpyProfileCodec.decode(scopes.getJSONObject(it).toString())
            },
        )
        encode(state)
        return state
    }
}

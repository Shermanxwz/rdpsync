// SPDX-License-Identifier: MIT
package com.rdp.sync.vnc

import java.security.MessageDigest
import java.util.Base64

internal enum class VncSyncMode { MERGE, UPLOAD, DOWNLOAD }

internal fun digest(text: String): String = Base64.getEncoder().encodeToString(
    MessageDigest.getInstance("SHA-256").digest(text.toByteArray())
)
internal fun vncScope(target: String, account: String) = digest("$target\u0000$account")

// The encrypted common snapshot retains only a comparison digest for each password.
internal class VncAncestor(val rows: List<VncProfile>, val hashes: Map<String, String>)

internal class VncState(
    val profiles: List<VncProfile> = emptyList(),
    val passwords: Map<String, String> = emptyMap(),
    val bindings: Map<String, String> = emptyMap(),
    val ancestors: Map<String, VncAncestor> = emptyMap(),
) {
    fun update(
        rows: List<VncProfile>, secrets: Map<String, String> = passwords,
        history: Map<String, VncAncestor> = ancestors, observed: List<VncProfile> = emptyList(),
    ): VncState {
        val ids = rows.mapTo(hashSetOf()) { it.id }
        val retained = secrets.filterKeys { it in ids }
        VncDeviceDocument(rows, retained).encode()
        val next = bindings.toMutableMap()
        for (row in profiles + observed + rows) {
            val binding = digest(row.binding)
            val prior = next.putIfAbsent(row.id, binding)
            if (prior != null && prior != binding) throw VncDavConflict()
        }
        require(history.size <= 8 && next.size <= 4096)
        return VncState(rows.sortedWith(VncProfile.order), retained, next, history)
    }

    fun upsert(row: VncProfile, password: String?): VncState {
        val existing = profiles.find { it.id == row.id }
        val order = existing?.sortOrder ?: ((profiles.maxOfOrNull { it.sortOrder } ?: -1) + 1)
        val next = profiles.filterNot { it.id == row.id } + row.copy(sortOrder = order)
        return update(if (order > 1_000_000) next.mapIndexed { i, p -> p.copy(sortOrder = i) } else next,
            when { password == null -> passwords; password.isEmpty() -> passwords - row.id; else -> passwords + (row.id to password) })
    }
}

internal object VncSyncCoordinator {
    private fun <T> merge(base: T?, local: T?, remote: T?): T? = when {
        local == remote || remote == base -> local
        local == base -> remote
        else -> throw VncDavConflict()
    }

    fun reconcile(
        state: VncState, dav: VncProfileDav, mode: VncSyncMode, devices: Boolean,
        prepareCommit: (VncState) -> (() -> Unit),
    ): VncState {
        val replaceDamaged = mode == VncSyncMode.UPLOAD && state.profiles.isNotEmpty()
        val snapshot = if (devices) dav.loadDevices(replaceDamaged) else dav.load(replaceDamaged)
        val scope = dav.scope(devices)
        val base = state.ancestors[scope]
        if (snapshot.missing && (base != null || mode == VncSyncMode.DOWNLOAD)) throw VncDavConflict()
        val before = base?.rows.orEmpty().associateBy { it.id }
        val local = state.profiles.associateBy { it.id }
        val remote = snapshot.profiles.associateBy { it.id }
        val next = mutableListOf<VncProfile>()
        val secrets = state.passwords.toMutableMap()
        for (id in before.keys + local.keys + remote.keys) {
            val row = when (mode) {
                VncSyncMode.MERGE -> merge(before[id], local[id], remote[id])
                VncSyncMode.UPLOAD -> local[id]
                VncSyncMode.DOWNLOAD -> remote[id] ?: local[id]
            }
            if (devices && mode != VncSyncMode.UPLOAD) {
                val ours = state.passwords[id]
                val theirs = snapshot.passwords[id]
                val value = if (mode == VncSyncMode.DOWNLOAD) theirs ?: ours else {
                    val hash = merge(base?.hashes?.get(id), ours?.let(::digest), theirs?.let(::digest))
                    if (hash == ours?.let(::digest)) ours else theirs
                }
                // An edit to a secret conflicts with deletion of its row on the other peer.
                if (value != null && row == null) throw VncDavConflict()
                if (value == null) secrets.remove(id) else secrets[id] = value
            }
            row?.let(next::add)
        }
        val merged = state.update(next, secrets, observed = snapshot.profiles)
        val push = mode != VncSyncMode.DOWNLOAD && (snapshot.needsRepair || merged.profiles != snapshot.profiles ||
            devices && merged.passwords != snapshot.passwords || snapshot.missing && mode == VncSyncMode.UPLOAD)
        val ancestor = VncAncestor(if (push) merged.profiles else snapshot.profiles,
            if (devices) (if (push) merged.passwords else snapshot.passwords).mapValues { digest(it.value) } else emptyMap())
        val updated = if (!snapshot.missing || push)
            merged.update(merged.profiles, history = merged.ancestors + (scope to ancestor)) else merged
        val commit = prepareCommit(updated)
        if (push) {
            if (devices) dav.saveDevices(VncDeviceDocument(updated.profiles, updated.passwords), snapshot)
            else dav.save(updated.profiles, snapshot)
        }
        commit()
        return updated
    }
}

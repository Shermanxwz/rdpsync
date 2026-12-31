// SPDX-License-Identifier: MIT
package com.rdp.sync.network.ssh

class SshProfileMergeConflict(val conflicts: Int) :
    IllegalStateException("SSH profiles were changed on both devices. No data was written.")

object SshProfileMerge {
    /**
     * Uses the last successful sync as the ancestor. A concurrent edit vs delete
     * is a conflict, not a resurrection or a silent deletion. No prior sync
     * means an empty ancestor; existing rows on either side are preserved.
     */
    fun merge(
        ancestor: List<SshProfileWire>,
        local: List<SshProfileWire>,
        remote: List<SshProfileWire>,
    ): List<SshProfileWire> {
        // Validate before indexing: duplicate IDs and malformed metadata cannot be hidden by a map.
        listOf(ancestor, local, remote).forEach { SshProfileCodec.encode(it) }
        val before = ancestor.associateBy { it.id }
        val ours = local.associateBy { it.id }
        val theirs = remote.associateBy { it.id }
        val merged = mutableListOf<SshProfileWire>()
        var conflicts = 0
        for (id in before.keys + ours.keys + theirs.keys) {
            val b = before[id]
            val l = ours[id]
            val r = theirs[id]
            val row = when {
                l == r -> l
                l == b -> r
                r == b -> l
                else -> { conflicts++; null }
            }
            if (row != null) merged.add(row.copy(tags = row.tags.toList()))
        }
        if (conflicts > 0) throw SshProfileMergeConflict(conflicts)
        return merged.sortedWith(compareBy({ it.sortOrder }, { it.id }))
            .also { SshProfileCodec.encode(it) }
    }
}

/** Returns the next ancestor only after a successful update; the caller commits it atomically with local rows. */
class SshProfileSync(private val dav: SshProfileDav) {
    fun reconcile(ancestor: List<SshProfileWire>, local: List<SshProfileWire>): List<SshProfileWire> {
        val remote = dav.load()
        // A 404 after earlier successful sync is not proof of deliberate deletes.
        // Preserve local data and require an explicit recovery workflow.
        if (remote.missing && ancestor.isNotEmpty()) throw SshDavConflict()
        val merged = SshProfileMerge.merge(ancestor, local, remote.profiles)
        val sortedRemote = remote.profiles.sortedWith(compareBy({ it.sortOrder }, { it.id }))
        if (remote.needsRepair || merged != sortedRemote) dav.save(merged, remote)
        return merged
    }
}

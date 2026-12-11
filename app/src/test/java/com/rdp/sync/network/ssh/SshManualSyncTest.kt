// SPDX-License-Identifier: MIT
package com.rdp.sync.network.ssh

import org.junit.Assert.*
import org.junit.Test

class SshManualSyncTest {
    private val target = "https://example.invalid/share/rdpsync_ssh_profiles.json"
    private val scope = sshDavAncestorScope(target, "dav-account")
    private val other = sshDavAncestorScope(target, "another-account")
    private val row = SshProfileWire("3ef88986-ac19-4cc4-9e17-5915bfade691", "Local", "fixture.invalid", 22,
        "synthetic", "", emptyList(), "", "", 1)

    private fun remote(rows: List<SshProfileWire>, missing: Boolean = false, tag: String? = "\"test-etag\"") =
        SshDavSnapshot(rows, Any(), missing, tag)

    @Test fun oldFileMigratesAndScopedAncestorSurvivesSerialization() {
        val old = SshProfileCodec.encode(listOf(row))
        val initial = SshLocalStateCodec.decode(old)
        val snapshot = remote(emptyList(), missing = true, tag = null)
        val planned = prepareSshManualSync(initial, scope, snapshot)
        assertTrue(planned.push)
        assertSame(snapshot, planned.snapshot)
        val restored = SshLocalStateCodec.decode(SshLocalStateCodec.encode(planned.state).toString(Charsets.UTF_8))
        assertEquals(listOf(row), restored.ancestors[scope])
        assertNull(restored.ancestors[other])
        assertNotEquals(scope, sshDavAncestorScope(target.replace("/share/", "/other/"), "dav-account"))
        assertNotEquals(scope, sshDavAncestorScope(target, "DAV-ACCOUNT"))
    }

    @Test fun bothChangingOntoDifferentNamesDoesNotProduceAWritePlan() {
        val initial = SshLocalSyncState(ancestors = mapOf(scope to listOf(row))).withProfiles(listOf(row.copy(name = "Local edit")))
        val conflict = assertThrows(SshProfileMergeConflict::class.java) {
            prepareSshManualSync(initial, scope, remote(listOf(row.copy(name = "Other edit"))))
        }
        assertEquals(1, conflict.conflicts)
    }

    @Test fun noStrongTagIsExplicitAndMissingPriorEmptyFileIsAConflict() {
        val local = SshLocalSyncState().withProfiles(listOf(row))
        assertThrows(SshDavReadOnly::class.java) { prepareSshManualSync(local, scope, remote(listOf(row), tag = null)) }
        val previousEmpty = SshLocalSyncState(ancestors = mapOf(scope to emptyList()))
        assertThrows(SshDavConflict::class.java) {
            prepareSshManualSync(previousEmpty, scope, remote(emptyList(), missing = true, tag = null))
        }
        val firstEmpty = prepareSshManualSync(SshLocalSyncState(), scope, remote(emptyList(), missing = true, tag = null))
        assertFalse(firstEmpty.push)
        assertNull(firstEmpty.state.ancestors[scope])
    }

    @Test fun rememberedBindingPreventsReuseAfterADeletionAndRestart() {
        val initial = SshLocalSyncState(ancestors = mapOf(scope to listOf(row))).withProfiles(listOf(row))
        val deleting = prepareSshManualSync(initial, scope, remote(emptyList()))
        assertFalse(deleting.push)
        assertTrue(deleting.state.profiles.isEmpty())
        val restarted = SshLocalStateCodec.decode(SshLocalStateCodec.encode(deleting.state).toString(Charsets.UTF_8))
        assertThrows(SshProfileIdentityConflict::class.java) {
            prepareSshManualSync(restarted, other, remote(listOf(row.copy(host = "different.invalid"))))
        }
        assertThrows(SshProfileIdentityConflict::class.java) {
            prepareSshManualSync(restarted, scope, remote(listOf(row.copy(username = "other-user"))))
        }
    }

    @Test fun separateScopeFirstSyncPreservesDisjointRowsAndPasswordCannotEnterScopeOrState() {
        val local = SshLocalSyncState(ancestors = mapOf(scope to listOf(row))).withProfiles(listOf(row))
        val remoteOnly = row.copy(id = "3ef88986-ac19-4cc4-9e17-5915bfade692", name = "Other row")
        val transaction = prepareSshManualSync(local, other, remote(listOf(remoteOnly)))
        assertTrue(transaction.push)
        assertEquals(listOf(row, remoteOnly), transaction.state.profiles)
        val encoded = SshLocalStateCodec.encode(transaction.state).toString(Charsets.UTF_8)
        assertFalse(encoded.contains("dav-account"))
        assertFalse(encoded.contains("another-account"))
        assertFalse(encoded.contains(target))
    }
}

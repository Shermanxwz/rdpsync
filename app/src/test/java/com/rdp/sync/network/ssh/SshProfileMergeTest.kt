package com.rdp.sync.network.ssh

import org.junit.Assert.*
import org.junit.Test

class SshProfileMergeTest {
    private val original = SshProfileWire("300824fd-5358-4b29-9bb7-82d0ffc875de",
        "before", "ssh.example.invalid", 2222, "fixture", "", listOf("test"), "", "", 2)
    private val other = original.copy(id = "8e78ce76-616a-4ba9-b550-2dad4c585810", name = "other", sortOrder = 1)

    @Test fun firstSyncKeepsDistinctRowsAndStableOrder() {
        assertEquals(listOf(other, original), SshProfileMerge.merge(emptyList(), listOf(original), listOf(other)))
    }

    @Test fun matchingRemoteOrOriginalOnOneSideDoesNotLoseEdit() {
        val edited = original.copy(name = "new")
        assertEquals(listOf(edited), SshProfileMerge.merge(listOf(original), listOf(original), listOf(edited)))
        assertEquals(listOf(edited), SshProfileMerge.merge(listOf(original), listOf(edited), listOf(edited.copy(tags = listOf("test")))))
    }

    @Test fun concurrentDeleteAndEditIsAConflictButUnchangedCanBeDeleted() {
        assertThrows(SshProfileMergeConflict::class.java) {
            SshProfileMerge.merge(listOf(original), emptyList(), listOf(original.copy(name = "edited")))
        }
        assertTrue(SshProfileMerge.merge(listOf(original), emptyList(), listOf(original)).isEmpty())
    }
}

// SPDX-License-Identifier: MIT
package com.rdp.sync.network.ssh

import org.junit.Assert.*
import org.junit.Test

class SftpDirectoryBoundaryTest {
    @Test fun pathIsHomeRelativeAndRejectsTraversalGlobsAndSpoofingControls() {
        val root = SftpPath.Root
        assertEquals("/home/fixture", root.under("/home/fixture"))
        val child = requireNotNull(root.child("资料")).child("safe dir")
        assertEquals("/home/fixture/资料/safe dir", child?.under("/home/fixture"))
        assertEquals("~/资料", child?.parent?.label)
        listOf("..", ".", "/absolute", "file/name", "a\\b", "*", "a[0]", "?", "raw\u0000", "dir\u202E")
            .forEach { assertNull(root.child(it)) }
        assertThrows(IllegalArgumentException::class.java) { root.under("/home/../other") }
        assertThrows(IllegalArgumentException::class.java) { root.under("/home/*") }
    }

    @Test fun budgetCountsBadAndDuplicateRowsAndNeverFollowsLinkDirectory() {
        val budget = SftpListingBudget(SftpPath.Root, limit = 4)
        assertTrue(budget.offer(SftpItem("bad\\name", true, false, null)))
        assertTrue(budget.offer(SftpItem("link", true, true, -3)))
        assertTrue(budget.offer(SftpItem("folder", true, false, null)))
        assertTrue(budget.offer(SftpItem("folder", true, false, null)))
        assertFalse(budget.offer(SftpItem("tail", true, false, null)))
        val listing = budget.result()
        assertTrue(listing.limited)
        assertEquals(listOf("folder", "link"), listing.items.map { it.name })
        assertFalse(listing.items[1].folder)
        assertNull(listing.items[1].byteSize)
    }

    @Test fun nestedPathDepthIsBounded() {
        var path = SftpPath.Root
        repeat(24) { path = requireNotNull(path.child("folder")) }
        assertNull(path.child("extra"))
    }
}

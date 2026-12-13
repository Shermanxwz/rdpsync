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

    @Test fun permissionsAndReadableSizeFormatAndParseCleanly() {
        assertEquals("drwxr-xr-x", formatUnixPermissions(0x1ed, folder = true))
        assertEquals("-rw-r--r--", formatUnixPermissions(0x1a4, folder = false))
        assertEquals("lrwxrwxrwx", formatUnixPermissions(0x1ff, folder = false, link = true))
        assertEquals("0755", formatOctalPermissions(0x1ed))
        assertEquals("0644", formatOctalPermissions(0x1a4))
        assertEquals(0x1ed, parseOctalPermissions("755"))
        assertEquals(0x1a4, parseOctalPermissions("0644"))
        assertNull(parseOctalPermissions("999"))
        assertNull(parseOctalPermissions("rwx"))
        assertEquals("0 B", formatReadableSize(0))
        assertEquals("512 B", formatReadableSize(512))
        assertEquals("2.0 KB", formatReadableSize(2048))
        assertEquals("3.0 MB", formatReadableSize(3L * 1024 * 1024))
    }
}

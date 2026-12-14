// SPDX-License-Identifier: MIT
package com.rdp.sync.network.scrcpy

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertThrows
import org.junit.Test

class ScrcpyDeviceDocumentTest {
    private val p1 = ScrcpyProfile(id = "10000000-0000-0000-0000-000000000001", name = "Dev1", sortOrder = 0)
    private val p2 = ScrcpyProfile(id = "10000000-0000-0000-0000-000000000002", name = "Dev2", sortOrder = 1)
    private val p3 = ScrcpyProfile(id = "10000000-0000-0000-0000-000000000003", name = "Dev3", sortOrder = 2)

    @Test
    fun encodeDecodeRoundTrip() {
        val doc = ScrcpyDeviceDocument(listOf(p1, p2), mapOf(p1.id to "secret-1", p2.id to "secret-2"))
        val wire = doc.encode()
        val parsed = ScrcpyDeviceDocument.decode(wire)
        assertEquals(listOf(p1, p2), parsed.profiles)
        assertEquals(mapOf(p1.id to "secret-1", p2.id to "secret-2"), parsed.passwords)
    }

    @Test
    fun mergePreservesLocalPasswordAndNeverErasesMissingRemotePassword() {
        val local = ScrcpyDeviceDocument(listOf(p1, p2), mapOf(p1.id to "local-pw-1", p2.id to "local-pw-2"))
        val remote = ScrcpyDeviceDocument(listOf(p1, p2, p3), mapOf(p1.id to "remote-pw-1", p3.id to "remote-pw-3"))

        val merged = local.combine(remote, ScrcpySyncMode.MERGE)
        assertEquals(3, merged.profiles.size)
        assertEquals("local-pw-1", merged.passwords[p1.id])
        assertEquals("local-pw-2", merged.passwords[p2.id])
        assertEquals("remote-pw-3", merged.passwords[p3.id])
    }

    @Test
    fun downloadPrefersRemotePasswordWithoutErasingLocalOnlyPasswords() {
        val local = ScrcpyDeviceDocument(listOf(p1, p2), mapOf(p1.id to "local-pw-1", p2.id to "local-only"))
        val remote = ScrcpyDeviceDocument(listOf(p1, p3), mapOf(p1.id to "remote-pw-1", p3.id to "remote-pw-3"))

        val downloaded = local.combine(remote, ScrcpySyncMode.DOWNLOAD)
        assertEquals("remote-pw-1", downloaded.passwords[p1.id])
        assertEquals("local-only", downloaded.passwords[p2.id])
        assertEquals("remote-pw-3", downloaded.passwords[p3.id])
    }

    @Test
    fun rejectsOrphanPasswordOrDuplicateKeys() {
        assertThrows(IllegalArgumentException::class.java) {
            ScrcpyDeviceDocument(listOf(p1), mapOf(p2.id to "orphan")).encode()
        }
        val dup = """{"format":"rdpsync-scrcpy-devices","schema":1,"profiles":[],"passwords":{"a":"1","a":"2"}}"""
        val ex = assertThrows(IllegalArgumentException::class.java) {
            ScrcpyDeviceDocument.decode(dup)
        }
        assertFalse(ex.message.orEmpty().contains("1"))
    }
}

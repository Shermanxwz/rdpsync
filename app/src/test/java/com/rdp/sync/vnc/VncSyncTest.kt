// SPDX-License-Identifier: MIT
package com.rdp.sync.vnc

import okhttp3.mockwebserver.MockResponse
import okhttp3.mockwebserver.MockWebServer
import org.junit.Assert.*
import org.junit.Test
import java.util.UUID
import java.util.concurrent.TimeUnit

class VncSyncTest {
    private fun MockWebServer.request() = checkNotNull(takeRequest(5, TimeUnit.SECONDS))
    private val row = VncProfile(name = "显示 🔑", host = "example.invalid", tags = listOf("测试", "\\\""))
    private val secret = UUID.randomUUID().toString()

    @Test fun endpointAuthorityUsesOneHostAndASeparatePort() {
        for (host in listOf("localhost", "host-1.invalid.", "127.0.0.1", "::1"))
            row.copy(host = host).validate()
        for (host in listOf(".invalid", "-host", "bad..invalid", "abc:5900", "localhost:5900", "127.0.0.1:5900",
            "[::1]", ":::", "a".repeat(64) + ".invalid"))
            assertThrows(IllegalArgumentException::class.java) { row.copy(host = host).validate() }
    }

    @Test fun strictSchemaSizeAndSecrets() {
        val wire = VncProfileCodec.encode(listOf(row))
        assertEquals(row, VncProfileCodec.decode(wire).single())
        assertFalse("password" in wire)
        listOf(wire.replace("\"schema\":1", "\"schema\":1,\"schema\":1"),
            wire.replace("\"port\":5900", "\"port\":\"5900\""),
            wire.replace("\"viewOnly\":false", "\"viewOnly\":0"),
            wire.replace("\"profiles\"", "\"passwords\":{},\"profiles\""),
            wire.replace("\"host\"", "\"secret\":null,\"host\""),
            wire + " ".repeat(2 * 1024 * 1024)).forEach { payload ->
            assertThrows(IllegalArgumentException::class.java) { VncProfileCodec.decode(payload) }
        }
        val rows = List(500) { row.copy(id = UUID.randomUUID().toString(), sortOrder = it) }
        assertEquals(rows, VncProfileCodec.decode(VncProfileCodec.encode(rows)))
        assertThrows(IllegalArgumentException::class.java) { VncProfileCodec.encode(rows + row) }
        assertThrows(IllegalArgumentException::class.java) { VncProfileCodec.encode(listOf(row, row)) }
        val value = "🔑".repeat(1024)
        val payload = VncDeviceDocument(listOf(row), mapOf(row.id to value)).encode()
        check(VncDeviceDocument.decode(payload).passwords[row.id] == value)
        for (v in listOf("", value + " ")) assertThrows(IllegalArgumentException::class.java) {
            VncDeviceDocument(listOf(row), mapOf(row.id to v)).encode()
        }
        assertThrows(IllegalArgumentException::class.java) { VncDeviceDocument(emptyList(), mapOf(row.id to secret)).encode() }
    }

    @Test fun threeWayConditionalWritesAndTombstones() {
        MockWebServer().use { web ->
            val dav = VncProfileDav(web.url("/").toString(), "fixture", secret)
            fun get(vararg rows: VncProfile) = web.enqueue(MockResponse().setHeader("ETag", "\"one\"")
                .setBody(VncProfileCodec.encode(rows.toList())))
            fun merge(state: VncState, mode: VncSyncMode = VncSyncMode.MERGE) =
                VncSyncCoordinator.reconcile(state, dav, mode, false) { { } }
            val another = row.copy(id = UUID.randomUUID().toString(), name = "Second")
            get(row)
            val initial = merge(VncState().upsert(another, secret), VncSyncMode.DOWNLOAD)
            assertEquals(2, initial.profiles.size)
            get(row.copy(name = "Peer"))
            web.enqueue(MockResponse().setResponseCode(204))
            val merged = merge(initial)
            assertEquals("Peer", merged.profiles.single { it.id == row.id }.name)
            web.request()
            web.request()
            val put = web.request()
            assertEquals("\"one\"", put.getHeader("If-Match"))
            assertFalse(secret in put.body.readUtf8())
            get(row.copy(name = "Other"), another)
            assertThrows(VncDavConflict::class.java) { merge(merged.upsert(row.copy(name = "Local"), null)) }
            get(row.copy(port = 5901))
            assertThrows(VncDavConflict::class.java) { merge(merged.update(emptyList()), VncSyncMode.DOWNLOAD) }
            web.enqueue(MockResponse().setResponseCode(404))
            assertThrows(VncDavConflict::class.java) { merge(merged) }
        }
    }

    @Test fun weakTagRechecksPasswordOnlyChangesAndRedirectsAreRejected() {
        MockWebServer().use { web ->
            val dav = VncProfileDav(web.url("/").toString(), "fixture", secret)
            repeat(2) {
                web.enqueue(MockResponse().setHeader("ETag", "W/\"one\"").setBody(
                    VncDeviceDocument(listOf(row), mapOf(row.id to UUID.randomUUID().toString())).encode()))
            }
            val from = dav.loadDevices()
            assertThrows(VncDavConflict::class.java) { dav.saveDevices(VncDeviceDocument(from.profiles, from.passwords), from) }
            web.enqueue(MockResponse().setResponseCode(302).setHeader("Location", web.url("/else")))
            assertThrows(VncDavFailure::class.java) { dav.load() }
            assertEquals(3, web.requestCount)
        }
    }

    @Test fun credentialMergeIsIndependentAndConflictsCannotCommit() {
        MockWebServer().use { web ->
            val dav = VncProfileDav(web.url("/").toString(), "fixture", UUID.randomUUID().toString())
            val rotated = UUID.randomUUID().toString()
            val updated = row.copy(name = "Renamed")
            var commits = 0
            fun sync(state: VncState) =
                VncSyncCoordinator.reconcile(state, dav, VncSyncMode.MERGE, true) { { commits++ } }
            fun offer(profile: VncProfile?, value: String?) {
                val doc = VncDeviceDocument(listOfNotNull(profile), if (value == null) emptyMap() else mapOf(row.id to value))
                web.enqueue(MockResponse().setHeader("ETag", "\"current\"").setBody(doc.encode()))
            }
            offer(row, secret)
            val initial = sync(VncState())
            check(initial.passwords[row.id] == secret)
            offer(row, rotated)
            web.enqueue(MockResponse().setResponseCode(204))
            val merged = sync(initial.upsert(updated, null))
            check(merged.passwords[row.id] == rotated)
            assertEquals(updated, merged.profiles.single())
            repeat(2) { assertEquals("/" + VncDeviceDocument.FILE_NAME, web.request().path) }
            val put = web.request()
            assertEquals("PUT", put.method)
            assertEquals("\"current\"", put.getHeader("If-Match"))
            val uploaded = VncDeviceDocument.decode(put.body.readUtf8())
            check(uploaded.passwords[row.id] == rotated && uploaded.profiles.single() == updated)
            val local = merged.upsert(updated, UUID.randomUUID().toString())
            offer(updated, UUID.randomUUID().toString())
            assertThrows(VncDavConflict::class.java) { sync(local) }
            offer(null, null)
            assertThrows(VncDavConflict::class.java) { sync(local) }
            assertEquals(2, commits)
            assertEquals(5, web.requestCount)
            offer(updated, null)
            assertTrue(sync(merged).passwords.isEmpty())
            assertEquals(3, commits)
        }
    }
}

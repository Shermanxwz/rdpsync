// SPDX-License-Identifier: MIT
package com.rdp.sync.network.scrcpy

import com.rdp.sync.network.ssh.SshAuth
import okhttp3.mockwebserver.Dispatcher
import okhttp3.mockwebserver.MockResponse
import okhttp3.mockwebserver.MockWebServer
import okhttp3.mockwebserver.RecordedRequest
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Assert.assertThrows
import org.junit.Test
import java.util.UUID
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.atomic.AtomicInteger

class ScrcpySyncCoordinatorTest {
    private val row = ScrcpyProfile(id = "20000000-0000-0000-0000-000000000001", name = "测试手机")
    private fun document(password: String) = ScrcpyDeviceDocument(listOf(row), mapOf(row.id to password))
    private fun ok(body: String) = MockResponse().setResponseCode(200).setBody(body).addHeader("ETag", "\"A\"")

    @Test fun duplicateSuffixRecoveredAndRewrittenWithoutChangingSecrets() {
        val body = document("fixture-5").encode()
        val broken = body + body.takeLast(4)
        MockWebServer().use { server ->
            server.enqueue(ok(broken))
            server.enqueue(MockResponse().setResponseCode(204))
            server.enqueue(ok(body + "    "))
            val dav = ScrcpyProfileDav(server.url("/dav").toString(), "u", "p")
            val state = ScrcpyLocalSyncState().withProfiles(listOf(row))
            val batch = ScrcpyPasswordBatch({ SshAuth.Password("fixture-5".toByteArray()) }, { _, _ -> }, {})
            val result = syncScrcpyPasswords(state, dav, ScrcpySyncMode.MERGE, batch) {}
            assertTrue(result.uploaded)
            assertEquals(1, result.passwordCount)
            assertEquals("GET", server.takeRequest().method)
            val put = server.takeRequest()
            assertEquals("\"A\"", put.getHeader("If-Match"))
            assertEquals(body + "    ", put.body.readUtf8())
            assertEquals("GET", server.takeRequest().method)
        }
    }

    @Test fun invalidFileNeedsExplicitUploadAndReadbackBeforeLocalCommit() {
        MockWebServer().use { server ->
            val dav = ScrcpyProfileDav(server.url("/dav").toString(), "u", "p")
            val broken = document("previous").encode() + "unexpected"
            server.enqueue(ok(broken))
            assertThrows(ScrcpyDamagedDocument::class.java) { dav.loadDevices() }
            server.enqueue(ok(broken))
            server.enqueue(MockResponse().setResponseCode(204))
            repeat(3) { server.enqueue(ok(broken)) }
            val batch = ScrcpyPasswordBatch({ SshAuth.Password("1".toByteArray()) }, { _, _ -> }, {})
            assertThrows(ScrcpyUnverifiedUpload::class.java) {
                syncScrcpyPasswords(ScrcpyLocalSyncState().withProfiles(listOf(row)), dav,
                    ScrcpySyncMode.UPLOAD, batch) { error("Unverified write committed locally") }
            }
            assertEquals(6, server.requestCount)
        }
    }

    @Test fun missingTagRequiresFreshMatchingBodyBeforePut() {
        MockWebServer().use { server ->
            server.enqueue(MockResponse().setBody(document("old").encode()))
            server.enqueue(MockResponse().setBody(document("concurrent").encode()))
            val dav = ScrcpyProfileDav(server.url("/dav").toString(), "u", "p")
            val snapshot = dav.loadDevices()
            assertThrows(ScrcpyDavConflict::class.java) { dav.saveDevices(document("local"), snapshot) }
            assertEquals(2, server.requestCount)
        }
    }

    @Test
    fun syncProfilesAndOptInPasswordsOverWebDav() {
        val server = MockWebServer()
        val files = ConcurrentHashMap<String, Pair<String, String>>()
        val etagSeq = AtomicInteger(1)

        server.dispatcher = object : Dispatcher() {
            override fun dispatch(request: RecordedRequest): MockResponse {
                val path = request.path.orEmpty()
                return when (request.method) {
                    "GET" -> {
                        val entry = files[path]
                        if (entry == null) MockResponse().setResponseCode(404)
                        else MockResponse().setResponseCode(200).addHeader("ETag", entry.first).setBody(entry.second)
                    }
                    "PUT" -> {
                        val existing = files[path]
                        val ifNoneMatch = request.getHeader("If-None-Match")
                        val ifMatch = request.getHeader("If-Match")
                        if (ifNoneMatch == "*" && existing != null) return MockResponse().setResponseCode(412)
                        if (ifMatch != null && (existing == null || existing.first != ifMatch)) {
                            return MockResponse().setResponseCode(412)
                        }
                        val nextTag = "\"v${etagSeq.getAndIncrement()}\""
                        files[path] = nextTag to request.body.readUtf8()
                        MockResponse().setResponseCode(200).addHeader("ETag", nextTag)
                    }
                    else -> MockResponse().setResponseCode(405)
                }
            }
        }
        server.start()
        try {
            val baseUrl = server.url("/dav/").toString()
            val dav = ScrcpyProfileDav(baseUrl, "fixture-user", "fixture-pass")

            val pLocal = ScrcpyProfile(id = "20000000-0000-0000-0000-000000000001", name = "Redroid SG", sortOrder = 0)
            val pKey = ScrcpyProfile(
                id = "20000000-0000-0000-0000-000000000002",
                name = "KeyHost",
                sortOrder = 1,
                sshAuthMethod = ScrcpySshAuthMethod.PRIVATE_KEY,
            )
            var state = ScrcpyLocalSyncState().withProfiles(listOf(pLocal, pKey))
            val credStore = ConcurrentHashMap<UUID, SshAuth>()
            credStore[UUID.fromString(pLocal.id)] = SshAuth.Password("pw-local".toByteArray())
            credStore[UUID.fromString(pKey.id)] = SshAuth.PrivateKey("fake-key-bytes".toByteArray(), null)

            val coordinator = ScrcpySyncCoordinator(
                readState = { state },
                writeState = { bytes -> state = ScrcpyLocalStateCodec.decode(bytes.toString(Charsets.UTF_8)) },
                loadCredential = { id ->
                    when (val a = credStore[id]) {
                        is SshAuth.Password -> SshAuth.Password(a.bytes.copyOf())
                        is SshAuth.PrivateKey -> SshAuth.PrivateKey(a.encoded.copyOf(), a.passphrase?.copyOf())
                        null -> null
                    }
                },
                saveCredential = { id, auth ->
                    credStore[id] = when (auth) {
                        is SshAuth.Password -> SshAuth.Password(auth.bytes.copyOf())
                        is SshAuth.PrivateKey -> SshAuth.PrivateKey(auth.encoded.copyOf(), auth.passphrase?.copyOf())
                    }
                },
                forgetCredential = { id -> credStore.remove(id) },
            )

            // 1. Metadata-only sync uploads rdpsync_scrcpy_profiles.json
            val r1 = coordinator.syncProfiles(dav, baseUrl, "fixture-user", ScrcpySyncMode.MERGE)
            assertTrue(r1.uploaded)
            assertEquals(2, r1.profiles.size)

            // 2. Second sync with no changes does not re-upload
            val r2 = coordinator.syncProfiles(dav, baseUrl, "fixture-user", ScrcpySyncMode.MERGE)
            assertFalse(r2.uploaded)

            // 3. Opt-in password sync uploads passwords for password-auth profile ONLY (never private key!)
            val r3 = coordinator.syncWithPasswords(dav, ScrcpySyncMode.MERGE)
            assertTrue(r3.uploaded)
            assertEquals(1, r3.passwordCount)
            val remoteDevices = dav.loadDevices()
            assertEquals("pw-local", remoteDevices.passwords[pLocal.id])
            assertFalse(remoteDevices.passwords.containsKey(pKey.id))
        } finally {
            server.shutdown()
        }
    }
}

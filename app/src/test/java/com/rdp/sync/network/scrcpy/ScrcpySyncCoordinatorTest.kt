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
import org.junit.Test
import java.util.UUID
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.atomic.AtomicInteger

class ScrcpySyncCoordinatorTest {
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

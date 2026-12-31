// SPDX-License-Identifier: MIT
package com.rdp.sync.network.ssh

import java.io.IOException
import java.util.UUID
import okhttp3.mockwebserver.Dispatcher
import okhttp3.mockwebserver.MockResponse
import okhttp3.mockwebserver.MockWebServer
import okhttp3.mockwebserver.RecordedRequest
import okio.Buffer
import org.junit.Assert.*
import org.junit.Test

class SshPasswordSyncTest {
    private fun host() = SshProfileWire(UUID.randomUUID().toString(), "Fixture", "host.invalid", 22,
        "tester", "", emptyList(), "", "", 0)
    private val row = host()
    private val value = " 密码 🔐 \\\" " + UUID.randomUUID() + " "
    private fun sampleKey(marker: String = UUID.randomUUID().toString()) =
        "-----BEGIN OPENSSH PRIVATE KEY-----\n$marker\n-----END OPENSSH PRIVATE KEY-----\n"
    private fun doc(
        p: SshProfileWire = row,
        password: String = value,
        privateKeys: Map<String, SshPrivateKeyPayload> = emptyMap(),
    ) = SshDeviceDocument(listOf(p), mapOf(p.id to password), privateKeys)

    @Test fun strictFieldsLimitsNoPasswordInMetadataOrErrors() {
        val encoded = doc().encode()
        assertFalse("\"privateKeys\"" in encoded)
        val decoded = SshDeviceDocument.decode(encoded)
        assertTrue(decoded.passwords[row.id] == value)
        assertTrue(decoded.privateKeys.isEmpty())
        assertFalse(decoded.toString().contains(value))
        assertThrows(IllegalArgumentException::class.java) { SshProfileCodec.decode(encoded) }
        assertThrows(IllegalArgumentException::class.java) { doc(password = "密".repeat(1366)).encode() }
        assertThrows(IllegalArgumentException::class.java) { doc(password = "").encode() }
        val marker = UUID.randomUUID().toString()
        val source = doc(password = marker).encode()
        val field = "\"passwords\":{"
        listOf(
            source.replace(field, field + "\"unknown\":\"bad\","),
            source.replace(field, field + "\"" + row.id + "\":\"duplicate\","),
            source.replace(field, "\"privateKey\":\"bad\"," + field),
            source.replace("\"$marker\"", "42"),
            source + "bad",
            SshProfileCodec.encode(listOf(row)),
        ).forEach { invalid ->
            val failure = assertThrows(IllegalArgumentException::class.java) { SshDeviceDocument.decode(invalid) }
            assertFalse(failure.toString().contains(marker))
            assertNull(failure.cause)
        }
    }

    @Test fun privateKeysWireValidationAndBackwardCompatibility() {
        val keyRow = host()
        val keyMarker = UUID.randomUUID().toString()
        val passMarker = " 口令 🔐 " + UUID.randomUUID() + " "
        val keyText = sampleKey(keyMarker)
        val payload = SshPrivateKeyPayload(keyText, passMarker)
        assertFalse(payload.toString().contains(keyMarker))
        assertFalse(payload.toString().contains(passMarker))

        val withKey = SshDeviceDocument(
            listOf(row, keyRow),
            mapOf(row.id to value),
            mapOf(keyRow.id to payload),
        )
        val encoded = withKey.encode()
        val decoded = SshDeviceDocument.decode(encoded)
        assertEquals(value, decoded.passwords[row.id])
        assertEquals(payload, decoded.privateKeys[keyRow.id])
        assertThrows(IllegalArgumentException::class.java) { SshProfileCodec.decode(encoded) }

        // Empty privateKeys object decodes identically to omitted field.
        val legacyWithEmptyKeys = doc().encode().replace("\"passwords\":{", "\"privateKeys\":{},\"passwords\":{")
        assertTrue(SshDeviceDocument.decode(legacyWithEmptyKeys).privateKeys.isEmpty())

        // Key without passphrase omits passphrase field.
        val bareKey = SshPrivateKeyPayload(sampleKey())
        val bareEncoded = SshDeviceDocument(listOf(keyRow), emptyMap(), mapOf(keyRow.id to bareKey)).encode()
        assertFalse("\"passphrase\"" in bareEncoded)
        assertNull(SshDeviceDocument.decode(bareEncoded).privateKeys[keyRow.id]?.passphrase)

        // Same profile-id in both passwords and privateKeys is rejected.
        assertThrows(IllegalArgumentException::class.java) {
            SshDeviceDocument(listOf(row), mapOf(row.id to value), mapOf(row.id to bareKey)).encode()
        }
        // Invalid header, oversized key, empty passphrase, oversized passphrase are rejected.
        assertThrows(IllegalArgumentException::class.java) {
            SshDeviceDocument(listOf(keyRow), emptyMap(), mapOf(keyRow.id to SshPrivateKeyPayload("not-a-key"))).encode()
        }
        assertThrows(IllegalArgumentException::class.java) {
            SshDeviceDocument(listOf(keyRow), emptyMap(),
                mapOf(keyRow.id to SshPrivateKeyPayload("-----BEGIN OPENSSH PRIVATE KEY-----\n" + "A".repeat(65_537)))).encode()
        }
        assertThrows(IllegalArgumentException::class.java) {
            SshDeviceDocument(listOf(keyRow), emptyMap(), mapOf(keyRow.id to SshPrivateKeyPayload(keyText, ""))).encode()
        }
        assertThrows(IllegalArgumentException::class.java) {
            SshDeviceDocument(listOf(keyRow), emptyMap(), mapOf(keyRow.id to SshPrivateKeyPayload(keyText, "密".repeat(1366)))).encode()
        }

        // Unknown fields, unknown profile IDs, overlap on wire, and malformed entries are rejected without leaking secrets.
        val unknownField = encoded.replace("\"passphrase\":", "\"extra\":\"x\",\"passphrase\":")
        val unknownId = encoded.replace("\"privateKeys\":{", "\"privateKeys\":{\"unknown\":{\"key\":\"-----BEGIN PRIVATE KEY-----\\nabc\"},")
        val overlap = encoded.replace("\"passwords\":{", "\"passwords\":{\"" + keyRow.id + "\":\"pw\",")
        val emptyPassWire = encoded.replace(passMarker, "")
        listOf(unknownField, unknownId, overlap, emptyPassWire).forEach { bad ->
            val failure = assertThrows(IllegalArgumentException::class.java) { SshDeviceDocument.decode(bad) }
            assertFalse(failure.toString().contains(keyMarker))
            assertFalse(failure.toString().contains(passMarker))
            assertNull(failure.cause)
        }
    }

    @Test fun distinctSnapshotsTargetOnlyTheConfirmedFile() {
        val url = "https://example.invalid/path/rdpsync_ssh_devices.json"
        val target = checkNotNull(SshDavConfirmationTarget.from(url, "fixture"))
        assertEquals(url, target.passwordFileUrl)
        assertEquals("https://example.invalid/path/rdpsync_ssh_profiles.json", target.fileUrl)
        MockWebServer().use { server ->
            server.enqueue(MockResponse().setResponseCode(404))
            server.enqueue(MockResponse().setBody(doc().encode()).setHeader("ETag", "W/broken"))
            val dav = SshProfileDav(server.url("/path/").toString(), "test", "fixture")
            val meta = dav.load()
            assertThrows(SshDavReadOnly::class.java) { dav.saveDevices(doc(), meta) }
            val devices = dav.loadDevices()
            assertThrows(SshDavReadOnly::class.java) { dav.save(listOf(row), devices) }
            assertThrows(SshDavReadOnly::class.java) { dav.saveDevices(doc(), devices) }
            assertEquals(2, server.requestCount)
            assertEquals("/path/rdpsync_ssh_profiles.json", server.takeRequest().path)
            assertEquals("/path/rdpsync_ssh_devices.json", server.takeRequest().path)
        }
    }

    @Test fun repeatPasswordUploadRechecksTheExactDeviceFileIncludingPasswordOnlyEdits() {
        for (changed in listOf(false, true)) MockWebServer().use { server ->
            val original = doc().encode()
            val recheck = if (changed) doc(password = "changed-on-peer").encode() else original
            val local = doc(password = "changed-here")
            val localRaw = local.encode()
            val origBytes = original.toByteArray(Charsets.UTF_8).size
            val localBytes = localRaw.toByteArray(Charsets.UTF_8).size
            val expectedWire = if (origBytes > localBytes) localRaw + " ".repeat(origBytes - localBytes) else localRaw
            server.enqueue(MockResponse().setBody(original))
            server.enqueue(MockResponse().setBody(recheck))
            server.enqueue(MockResponse().setResponseCode(204))
            server.enqueue(MockResponse().setBody(expectedWire))
            val dav = SshProfileDav(server.url("/").toString(), "test", "fixture")
            val snapshot = dav.loadDevices()
            if (changed) assertThrows(SshDavConflict::class.java) { dav.saveDevices(local, snapshot) }
            else dav.saveDevices(local, snapshot)
            assertEquals(if (changed) 2 else 4, server.requestCount)
            repeat(2) {
                val read = server.takeRequest()
                assertEquals("GET", read.method)
                assertEquals("/rdpsync_ssh_devices.json", read.path)
            }
            if (!changed) {
                val write = server.takeRequest()
                assertEquals("PUT", write.method)
                assertEquals("/rdpsync_ssh_devices.json", write.path)
                assertEquals("*", write.getHeader("If-Match"))
                val body = write.body.readUtf8()
                assertEquals(expectedWire, body)
                assertEquals(localRaw, body.trimEnd(' '))
                assertEquals("GET", server.takeRequest().method)
            }
        }
    }

    @Test fun uploadMergeAndDownloadSyncPrivateKeysAndAllowMutualReplacement() {
        val keyRow = host()
        val remoteKeyRow = host()
        val missing = host()
        val rowId = UUID.fromString(row.id)
        val keyId = UUID.fromString(keyRow.id)
        val remoteKeyId = UUID.fromString(remoteKeyRow.id)
        val otherId = UUID.fromString(missing.id)
        val localKeyText = sampleKey("local-key")
        val localPhrase = "local-phrase-" + UUID.randomUUID()
        val remoteKeyText = sampleKey("remote-key")
        val remotePhrase = "remote-phrase-" + UUID.randomUUID()

        val remote = SshDeviceDocument(
            listOf(row, keyRow, remoteKeyRow, missing),
            passwords = mapOf(row.id to "remote-pw", keyRow.id to "remote-replaces-key", missing.id to "other"),
            privateKeys = mapOf(remoteKeyRow.id to SshPrivateKeyPayload(remoteKeyText, remotePhrase)),
        )
        val local = SshLocalSyncState().withProfiles(listOf(row, keyRow, remoteKeyRow))
        for (mode in SshSyncMode.entries) MockWebServer().use { server ->
            val currentWire = java.util.concurrent.atomic.AtomicReference(remote.encode())
            val lastIfMatch = java.util.concurrent.atomic.AtomicReference<String?>(null)
            val lastPutBody = java.util.concurrent.atomic.AtomicReference<String?>(null)
            server.dispatcher = object : Dispatcher() {
                override fun dispatch(request: RecordedRequest): MockResponse = when (request.method) {
                    "GET" -> MockResponse().setResponseCode(200).setHeader("ETag", "\"v1\"").setBody(currentWire.get())
                    "PUT" -> {
                        lastIfMatch.set(request.getHeader("If-Match"))
                        val body = request.body.readUtf8()
                        lastPutBody.set(body)
                        currentWire.set(body)
                        MockResponse().setResponseCode(204)
                    }
                    else -> MockResponse().setResponseCode(405)
                }
            }
            server.start()
            val dav = SshProfileDav(server.url("/").toString(), "test", "fixture")
            val changes = mutableMapOf<UUID, SshAuth>()
            val batch = SshPasswordBatch({ id ->
                when (id) {
                    keyId -> SshAuth.PrivateKey(localKeyText.toByteArray(), localPhrase.toByteArray())
                    remoteKeyId -> SshAuth.Password("local-pw".toByteArray())
                    otherId -> null
                    else -> SshAuth.Password(value.toByteArray())
                }
            }, { id, auth ->
                changes[id] = when (auth) {
                    is SshAuth.Password -> SshAuth.Password(auth.bytes.copyOf())
                    is SshAuth.PrivateKey -> SshAuth.PrivateKey(auth.encoded.copyOf(), auth.passphrase?.copyOf())
                }
            }, { error("delete") })
            val result = syncSshPasswords(local, dav, mode, batch) { bytes ->
                val catalog = bytes.decodeToString()
                assertFalse(listOf(localKeyText, localPhrase, remoteKeyText, remotePhrase, value, "passwords", "privateKeys").any { it in catalog })
                assertTrue(SshLocalStateCodec.decode(catalog).ancestors.isEmpty())
            }
            assertEquals("GET", server.takeRequest().method)
            when (mode) {
                SshSyncMode.DOWNLOAD -> {
                    assertEquals(1, server.requestCount)
                    assertEquals("remote-pw", (changes[rowId] as SshAuth.Password).bytes.decodeToString())
                    assertEquals("remote-replaces-key", (changes[keyId] as SshAuth.Password).bytes.decodeToString())
                    val switched = changes[remoteKeyId] as SshAuth.PrivateKey
                    assertEquals(remoteKeyText, switched.encoded.decodeToString())
                    assertEquals(remotePhrase, switched.passphrase?.decodeToString())
                    assertEquals("other", (changes[otherId] as SshAuth.Password).bytes.decodeToString())
                    assertEquals(0, result.skippedKeys)
                    assertEquals(1, result.privateKeyCount)
                }
                SshSyncMode.MERGE -> {
                    assertEquals(3, server.requestCount)
                    assertEquals("\"v1\"", lastIfMatch.get())
                    val wire = SshDeviceDocument.decode(checkNotNull(lastPutBody.get()))
                    // Local wins on MERGE: keyRow keeps local key (replaces remote password), remoteKeyRow keeps local password.
                    assertEquals(value, wire.passwords[row.id])
                    assertEquals("local-pw", wire.passwords[remoteKeyRow.id])
                    assertEquals("other", wire.passwords[missing.id])
                    assertFalse(keyRow.id in wire.passwords)
                    assertEquals(SshPrivateKeyPayload(localKeyText, localPhrase), wire.privateKeys[keyRow.id])
                    assertFalse(remoteKeyRow.id in wire.privateKeys)
                    assertEquals(setOf(otherId), changes.keys)
                    assertEquals(1, result.privateKeyCount)
                }
                SshSyncMode.UPLOAD -> {
                    assertEquals(3, server.requestCount)
                    val wire = SshDeviceDocument.decode(checkNotNull(lastPutBody.get()))
                    assertEquals(setOf(row.id, remoteKeyRow.id), wire.passwords.keys)
                    assertEquals(mapOf(keyRow.id to SshPrivateKeyPayload(localKeyText, localPhrase)), wire.privateKeys)
                    assertTrue(changes.isEmpty())
                    assertEquals(1, result.privateKeyCount)
                }
            }
        }
    }

    @Test fun rejectIdReuseMissingFileAndConcurrentWriteBeforePersistingCredentials() {
        val local = SshLocalSyncState().withProfiles(listOf(row)).removeRow(row.id)
        val batch = SshPasswordBatch({ null }, { _, _ -> error("write") }, { error("delete") })
        MockWebServer().use { server ->
            val dav = SshProfileDav(server.url("/").toString(), "test", "fixture")
            server.enqueue(MockResponse().setBody(doc(row.copy(host = "different.invalid")).encode()))
            assertThrows(SshProfileIdentityConflict::class.java) {
                syncSshPasswords(local, dav, SshSyncMode.MERGE, batch) { error("persist") }
            }
            server.enqueue(MockResponse().setResponseCode(404))
            assertThrows(SshPasswordFileMissing::class.java) {
                syncSshPasswords(local, dav, SshSyncMode.DOWNLOAD, batch) { error("persist") }
            }
            server.enqueue(MockResponse().setBody(doc().encode()).setHeader("ETag", "\"stale\""))
            server.enqueue(MockResponse().setResponseCode(412))
            assertThrows(SshDavConflict::class.java) {
                syncSshPasswords(local.withProfiles(listOf(host())), dav, SshSyncMode.MERGE, batch) { error("persist") }
            }
            assertEquals(4, server.requestCount)
        }
    }

    @Test fun localFailureRestoresExistingPasswordAndPrivateKeyAndRemovesNewOnes() {
        val oldPwId = UUID.fromString(row.id)
        val oldKeyRow = host()
        val oldKeyId = UUID.fromString(oldKeyRow.id)
        val newKeyRow = host()
        val oldKeyText = sampleKey("old-key")
        val newKeyText = sampleKey("new-key")
        val stored = mutableMapOf<UUID, Any>(
            oldPwId to value,
            oldKeyId to SshPrivateKeyPayload(oldKeyText, "old-pass"),
        )
        val batch = SshPasswordBatch({ id ->
            when (val cur = stored[id]) {
                is String -> SshAuth.Password(cur.toByteArray())
                is SshPrivateKeyPayload -> SshAuth.PrivateKey(cur.key.toByteArray(), cur.passphrase?.toByteArray())
                else -> null
            }
        }, { id, auth ->
            stored[id] = when (auth) {
                is SshAuth.Password -> auth.bytes.decodeToString()
                is SshAuth.PrivateKey -> SshPrivateKeyPayload(auth.encoded.decodeToString(), auth.passphrase?.decodeToString())
            }
        }, { stored.remove(it) })
        batch.stagePrivateKey(row.id, SshPrivateKeyPayload(newKeyText, null), replaceCredential = true)
        batch.stage(oldKeyRow.id, "changed-pw", replacePassword = true, allowReplaceKey = true)
        batch.stagePrivateKey(newKeyRow.id, SshPrivateKeyPayload(newKeyText, "p"), replaceCredential = true)
        assertThrows(IOException::class.java) { batch.commit { throw IOException() } }
        assertEquals(2, stored.size)
        assertEquals(value, stored[oldPwId])
        assertEquals(SshPrivateKeyPayload(oldKeyText, "old-pass"), stored[oldKeyId])
    }

    @Test fun nonTruncatingServerPadsShorterCredentialWritesAndRecoversDamagedRemoteOnUpload() {
        val rawFile = java.util.concurrent.atomic.AtomicReference<ByteArray?>(null)
        val retiredMarker = "retired-key-" + UUID.randomUUID()
        val retiredKey = sampleKey(retiredMarker)
        val extraHost = host()
        MockWebServer().use { server ->
            server.dispatcher = object : Dispatcher() {
                override fun dispatch(request: RecordedRequest): MockResponse = when (request.method) {
                    "GET" -> {
                        val cur = rawFile.get() ?: return MockResponse().setResponseCode(404)
                        MockResponse().setResponseCode(200).setHeader("ETag", "\"v1\"").setBody(Buffer().write(cur))
                    }
                    "PUT" -> {
                        val incoming = request.body.readByteArray()
                        val prev = rawFile.get()
                        rawFile.set(if (prev != null && prev.size > incoming.size) {
                            prev.copyOf().also { System.arraycopy(incoming, 0, it, 0, incoming.size) }
                        } else incoming)
                        MockResponse().setResponseCode(204)
                    }
                    else -> MockResponse().setResponseCode(405)
                }
            }
            server.start()
            val dav = SshProfileDav(server.url("/").toString(), "test", "fixture")
            val rowId = UUID.fromString(row.id)
            val extraId = UUID.fromString(extraHost.id)
            fun makeBatch() = SshPasswordBatch({ id ->
                when (id) {
                    rowId -> SshAuth.Password(value.toByteArray())
                    extraId -> SshAuth.PrivateKey(retiredKey.toByteArray(), null)
                    else -> null
                }
            }, { _, _ -> }, { })

            syncSshPasswords(SshLocalSyncState().withProfiles(listOf(row, extraHost)), dav, SshSyncMode.UPLOAD, makeBatch()) { }
            val initialSize = checkNotNull(rawFile.get()).size

            syncSshPasswords(SshLocalSyncState().withProfiles(listOf(row)), dav, SshSyncMode.UPLOAD, makeBatch()) { }
            val padded = checkNotNull(rawFile.get())
            assertEquals(initialSize, padded.size)
            assertEquals(' '.code.toByte(), padded.last())
            assertFalse(String(padded, Charsets.UTF_8).contains(retiredMarker))
            assertEquals(listOf(row), dav.loadDevices().profiles)

            rawFile.set(padded + "}corrupted-tail".toByteArray(Charsets.UTF_8))
            assertThrows(SshDavFailure::class.java) {
                syncSshPasswords(SshLocalSyncState().withProfiles(listOf(row)), dav, SshSyncMode.MERGE, makeBatch()) { }
            }
            syncSshPasswords(SshLocalSyncState().withProfiles(listOf(row)), dav, SshSyncMode.UPLOAD, makeBatch()) { }
            assertEquals(listOf(row), dav.loadDevices().profiles)
        }
    }
}

package com.rdp.sync.manager

import com.rdp.sync.data.Device
import com.rdp.sync.network.SyncFile
import com.rdp.sync.network.WebDavSyncService
import com.rdp.sync.network.safeOperationMessage
import okhttp3.mockwebserver.Dispatcher
import okhttp3.mockwebserver.MockResponse
import okhttp3.mockwebserver.MockWebServer
import okhttp3.mockwebserver.RecordedRequest
import org.json.JSONArray
import org.json.JSONObject
import org.junit.After
import org.junit.Assert.*
import org.junit.Before
import org.junit.Test

class SafeSyncTest {
    private val server = MockWebServer()
    private val paths = java.util.Collections.synchronizedList(mutableListOf<String>())
    private val storedBodies = java.util.Collections.synchronizedMap(mutableMapOf<String, String>())
    private var _getResponse = MockResponse().setResponseCode(404)
    private var getResponse: MockResponse
        get() = _getResponse
        set(value) {
            storedBodies.clear()
            _getResponse = value
        }
    private var uploaded = ""
    private val device = Device(id=7, name="Fixture", host="fixture.invalid", username="Alice", password="synthetic-secret")
    @Before fun setup() {
        server.dispatcher = object : Dispatcher() {
            override fun dispatch(request: RecordedRequest): MockResponse {
                paths += "${request.method} ${request.path}"
                return when (request.method) {
                    "PROPFIND" -> MockResponse().setResponseCode(207)
                    "GET" -> {
                        val stored = storedBodies[request.path.orEmpty()]
                        if (stored != null) MockResponse().setResponseCode(200).setBody(stored)
                        else getResponse.clone()
                    }
                    "PUT" -> {
                        val body = request.body.readUtf8()
                        uploaded = body
                        storedBodies[request.path.orEmpty()] = body
                        MockResponse().setResponseCode(201)
                    }
                    else -> MockResponse().setResponseCode(500)
                }
            }
        }
        server.start()
        SyncManager.configureWebDav(server.url("/fixtures/").toString(), "fixture", "fake-webdav")
    }
    @After fun cleanup() { server.shutdown() }

    @Test fun connectionTestOnlyDeletesItsOwnVerifiedRandomResource() {
        val probes = mutableSetOf<String>()
        var rejected = false
        var changed = false
        var marker = ""
        val deletes = mutableListOf<String?>()
        val expected = okhttp3.Credentials.basic("测试", "临时-ß", Charsets.UTF_8)
        server.dispatcher = object : Dispatcher() {
            override fun dispatch(request: RecordedRequest): MockResponse = when (request.method) {
                "PROPFIND" -> MockResponse().setResponseCode(if (request.getHeader("Authorization") == expected) 207 else 401)
                "PUT" -> {
                    val path = request.path.orEmpty()
                    if (request.getHeader("If-None-Match") == "*" && path.startsWith("/fixtures/.rdpsync_webdav_test-"))
                        probes.add(path)
                    marker = request.body.readUtf8()
                    MockResponse().setResponseCode(if (rejected) 412 else 201)
                }
                "GET" -> MockResponse().setHeader("ETag", "\"owned\"").setBody(if (changed) "unrelated" else marker)
                "DELETE" -> {
                    deletes.add(request.getHeader("If-Match"))
                    MockResponse().setResponseCode(204)
                }
                else -> MockResponse().setResponseCode(500)
            }
        }
        fun probe() = WebDavSyncService.testConnection(server.url("/fixtures/").toString(), "测试", "临时-ß")
        assertTrue(probe().isSuccess)
        rejected = true
        assertTrue(probe().isFailure)
        rejected = false
        changed = true
        assertTrue(probe().isFailure)
        assertEquals(3, probes.size)
        assertEquals(listOf("\"owned\""), deletes)
    }

    @Test fun errorProbingACollectionNeverCreatesOrVisitsAnotherPath() {
        for (code in listOf(301, 401, 403, 429, 500)) {
            paths.clear()
            server.dispatcher = object : Dispatcher() {
                override fun dispatch(request: RecordedRequest): MockResponse {
                    paths.add(request.method + " " + request.path)
                    return MockResponse().setResponseCode(code)
                }
            }
            val result = WebDavSyncService.testConnection(server.url("/dav/folder/").toString(), "test", "fixture")
            assertTrue(result.isFailure)
            assertEquals(listOf("PROPFIND /dav/folder/"), paths.toList())
        }
    }

    @Test fun collectionCreationKeepsEscapedSeparatorsInTheirOriginalSegment() {
        val available = mutableSetOf("/dav/")
        server.dispatcher = object : Dispatcher() {
            override fun dispatch(request: RecordedRequest): MockResponse {
                val path = request.path.orEmpty()
                paths.add(request.method + " " + path)
                return when (request.method) {
                    "PROPFIND" -> MockResponse().setResponseCode(if (path in available) 207 else 404)
                    "MKCOL" -> { available.add(path); MockResponse().setResponseCode(201) }
                    "GET" -> MockResponse().setBody("[]")
                    else -> MockResponse().setResponseCode(500)
                }
            }
        }
        val url = server.url("/dav/a%2Fb/final/").toString()
        assertTrue(WebDavSyncService.syncFromCloud(url, "test", "fixture").isSuccess)
        assertEquals(listOf("MKCOL /dav/a%2Fb/", "MKCOL /dav/a%2Fb/final/"), paths.filter { it.startsWith("MKCOL") })
    }

    @Test fun multilineMetadataCannotBecomeAdditionalDesktopSettings() {
        for (field in listOf("host", "name", "domain", "username", "rdpServerName")) {
            val item = JSONObject().put("host", "fixture.invalid").put("username", "test")
                .put(field, "first\r\nsecond")
            assertTrue(runCatching { SyncManager.parseDevices(listOf(item), false) }.isFailure)
        }
    }

    @Test fun mixedProtocolsCannotBeImportedAsRdpOrReuploaded() {
        val mixed = JSONObject().put("host", "fixture.invalid").put("username", "tester")
            .put("password", "local-only").put("windowsMeta", JSONObject().put("protocol", "SSH"))
        for (secrets in listOf(false, true)) {
            assertTrue(runCatching { SyncManager.parseDevices(listOf(mixed), secrets) }.isFailure)
        }
        getResponse = MockResponse().setBody(JSONObject().put("devices", JSONArray().put(mixed)).toString())
        assertTrue(SyncManager.mergeDevices(listOf(device)).isFailure)
        assertFalse(paths.any { it.startsWith("PUT") })
    }

    @Test fun remoteHttpAndUserInfoAreRejectedWithoutNetwork() {
        listOf("http://fixture.invalid/files", "https://fake-user:do-not-echo@fixture.invalid/files",
            "https://fixture.invalid/files?token=do-not-echo", "https://fixture.invalid/files#fragment").forEach { url ->
            val failure = WebDavSyncService.testConnection(url, "fixture", "fake-webdav").exceptionOrNull()
            assertNotNull(failure)
            assertFalse(failure!!.message.orEmpty().contains("do-not-echo"))
            assertTrue(failure.message.orEmpty().contains("HTTPS"))
        }
        assertTrue(paths.isEmpty())
    }

    @Test fun webDavDoesNotFollowRedirectsOrSendCredentialsToAnotherOrigin() {
        MockWebServer().use { target ->
            target.start()
            getResponse = MockResponse().setResponseCode(302).addHeader("Location", target.url("/target"))
            assertTrue(SyncManager.downloadDevices().isFailure)
            assertEquals(0, target.requestCount)
        }
    }

    @Test fun defaultUploadNeverSendsPasswordOrTouchesLegacyFile() {
        assertTrue(SyncManager.uploadDevices(listOf(device)).isSuccess)
        assertFalse(uploaded.contains("synthetic-secret"))
        assertFalse(JSONObject(uploaded).getJSONArray("devices").getJSONObject(0).has("password"))
        assertTrue(paths.contains("PUT /fixtures/rdpsync_profiles.json"))
        assertFalse(paths.any { it.contains("rdpsync_devices.json") })
    }
    @Test fun explicitLegacyUploadRemainsCompatibleAndOptIn() {
        assertTrue(SyncManager.uploadDevices(listOf(device), true).isSuccess)
        assertEquals("synthetic-secret", JSONObject(uploaded).getJSONArray("devices").getJSONObject(0).getString("password"))
        assertTrue(paths.contains("PUT /fixtures/rdpsync_devices.json"))
    }
    @Test fun missingProfileDownloadFailsWithoutFallbackOrEmptyReplacement() {
        val result = SyncManager.downloadDevices()
        assertTrue(result.isFailure); assertTrue(result.exceptionOrNull()!!.message!!.contains("旧版"))
        assertFalse(paths.any { it.contains("rdpsync_devices.json") || it.startsWith("PUT") })
    }
    @Test fun emptyAndMalformedFilesAreDistinguished() {
        getResponse = MockResponse().setBody("{\"devices\":[]}")
        assertEquals(emptyList<Device>(), SyncManager.downloadDevices().getOrThrow().devicesToStore)
        getResponse = MockResponse().setBody("{}")
        assertTrue(SyncManager.downloadDevices().isFailure)
        getResponse = MockResponse().setBody("not-json")
        assertTrue(SyncManager.downloadDevices().isFailure)
        assertFalse(paths.any { it.startsWith("PUT") })
    }
    @Test fun missingAndExplicitEmptyPasswordsRemainDifferentAndSafeModeIgnoresInjectedSecret() {
        val base = JSONObject().put("host", "fixture.invalid").put("username", "Alice")
        assertFalse(SyncManager.parseDevices(listOf(base), true).single().passwordProvided)
        val explicit = JSONObject(base.toString()).put("password", "")
        assertTrue(SyncManager.parseDevices(listOf(explicit), true).single().passwordProvided)
        val injected = JSONObject(base.toString()).put("password", "injected")
        val safe = SyncManager.parseDevices(listOf(injected), false).single()
        assertFalse(safe.passwordProvided); assertEquals("", safe.password)
    }

    @Test fun mergeUsesTheObservedRevisionAndDoesNotRetryAsAnOverwrite() {
        val writes = mutableListOf<Pair<String?, String?>>()
        var missing = false
        server.dispatcher = object : Dispatcher() {
            override fun dispatch(request: RecordedRequest): MockResponse = when (request.method) {
                "PROPFIND" -> MockResponse().setResponseCode(207)
                "GET" -> if (missing) MockResponse().setResponseCode(404)
                    else MockResponse().setBody("[]").setHeader("ETag", "\"v1\"")
                "PUT" -> {
                    writes.add(request.getHeader("If-Match") to request.getHeader("If-None-Match"))
                    MockResponse().setResponseCode(412)
                }
                else -> MockResponse().setResponseCode(500)
            }
        }
        assertTrue(SyncManager.mergeDevices(listOf(device)).isFailure)
        missing = true
        assertTrue(SyncManager.mergeDevices(listOf(device)).isFailure)
        assertEquals(listOf("\"v1\"" to null, null to "*"), writes)
    }

    @Test fun malformedMergeNeverOverwritesRemoteOrLocalAndMissingFileCreatesOnlySafeFile() {
        getResponse = MockResponse().setBody("{}")
        assertTrue(SyncManager.mergeDevices(listOf(device)).isFailure)
        assertFalse(paths.any { it.startsWith("PUT") })
        getResponse = MockResponse().setResponseCode(404)
        assertTrue(SyncManager.mergeDevices(listOf(device)).isSuccess)
        assertTrue(paths.contains("PUT /fixtures/rdpsync_profiles.json"))
        assertFalse(uploaded.contains("synthetic-secret"))
    }
    @Test fun lockedCredentialCannotBeExportedAsEmptyLegacyPassword() {
        val locked = device.copy(password="").apply { credentialUnavailable = true; passwordProvided = false }
        assertTrue(SyncManager.uploadDevices(listOf(locked), true).isFailure)
        assertFalse(paths.any { it.startsWith("PUT") })
        assertTrue(SyncManager.uploadDevices(listOf(locked), false).isSuccess)
    }
    @Test fun explicitLegacyDownloadDoesNotGetShadowedByProfilesFile() {
        getResponse = MockResponse().setBody(JSONArray().put(JSONObject().put("host", "fixture.invalid").put("username", "Alice").put("password", "new-secret")).toString())
        assertEquals("new-secret", SyncManager.downloadDevices(true).getOrThrow().devicesToStore!!.single().password)
        assertTrue(paths.contains("GET /fixtures/rdpsync_devices.json"))
        assertFalse(paths.any { it.contains("rdpsync_profiles.json") })
    }
    @Test fun fileSelectionNormalizesLegacyOrNewFileUrlsWithoutChangingRequestedMode() {
        assertEquals("https://fixture.invalid/x/rdpsync_profiles.json", WebDavSyncService.buildFileUrl("https://fixture.invalid/x/RDPSYNC_DEVICES.JSON", SyncFile.PROFILES))
        assertEquals("https://fixture.invalid/x/rdpsync_devices.json", WebDavSyncService.buildFileUrl("https://fixture.invalid/x/rdpsync_profiles.json", SyncFile.LEGACY_WITH_PASSWORDS))
    }
    @Test fun mergeIdentityDoesNotShareSecretsAcrossCaseSensitiveAccountsOrServerNames() {
        val variants = listOf(device.copy(username="alice"), device.copy(rdpServerName="other"))
        assertEquals(3, SyncPolicy.merge(listOf(device), variants).size)
        assertSame(device, SyncPolicy.merge(listOf(device), listOf(device.copy(password="remote"))).single())
    }
    @Test fun malformedLegacyPayloadCannotEscapeThroughErrorMessagesOrCauseChains() {
        val secret = "SYNTHETIC-DO-NOT-ECHO-71b4"
        listOf(
            "{\"password\":\"$secret\",",
            JSONObject().put("devices", secret).toString(),
            JSONObject().put("devices", JSONArray().put(secret)).toString(),
            JSONObject().put("devices", JSONArray().put(JSONObject().put("host", "fixture.invalid").put("username", JSONObject().put("nested", secret)))).toString(),
            JSONObject().put("devices", JSONArray().put(JSONObject().put("host", "fixture.invalid").put("username", "fixture").put("password", JSONObject().put("nested", secret)))).toString()
        ).forEach { body ->
            getResponse = MockResponse().setBody(body)
            val failure = SyncManager.mergeDevices(listOf(device), includePasswords = true).exceptionOrNull()
            assertNotNull("malformed input must fail closed", failure)
            assertFalse(failure!!.stackTraceToString().contains(secret))
            assertFalse(safeOperationMessage(failure).contains(secret))
            assertTrue(safeOperationMessage(failure).contains("格式"))
            assertNull(failure.cause)
            assertEquals(0, failure.suppressed.size)
        }
        assertFalse(paths.any { it.startsWith("PUT") })
    }

    @Test fun untrustedHttpReasonAndUnknownUiExceptionAreNotEchoed() {
        val secret = "SYNTHETIC-HTTP-REASON-SECRET"
        getResponse = MockResponse().setStatus("HTTP/1.1 500 $secret")
        val failure = SyncManager.downloadDevices(true).exceptionOrNull()!!
        assertTrue(failure.message!!.contains("500"))
        assertFalse(failure.stackTraceToString().contains(secret))
        assertFalse(safeOperationMessage(IllegalStateException(secret)).contains(secret))
        assertNull(failure.cause)
    }

    @Test fun shorterOverwritePadsTrailingSpacesAndRecoversDamagedRemoteOnUpload() {
        val rawFiles = java.util.Collections.synchronizedMap(mutableMapOf<String, ByteArray>())
        val tamperReadBack = java.util.concurrent.atomic.AtomicBoolean(false)
        server.dispatcher = object : Dispatcher() {
            override fun dispatch(request: RecordedRequest): MockResponse {
                val path = request.path.orEmpty()
                return when (request.method) {
                    "PROPFIND" -> MockResponse().setResponseCode(207)
                    "PUT" -> {
                        val incoming = request.body.readByteArray()
                        val prev = rawFiles[path]
                        rawFiles[path] = if (prev != null && prev.size > incoming.size) {
                            prev.copyOf().also { System.arraycopy(incoming, 0, it, 0, incoming.size) }
                        } else incoming
                        MockResponse().setResponseCode(204)
                    }
                    "GET" -> {
                        val data = rawFiles[path] ?: return MockResponse().setResponseCode(404)
                        val buf = okio.Buffer().write(data)
                        if (tamperReadBack.get()) buf.writeUtf8("!")
                        MockResponse().setResponseCode(200).setHeader("ETag", "\"v1\"").setBody(buf)
                    }
                    else -> MockResponse().setResponseCode(500)
                }
            }
        }
        val extra = device.copy(
            id = 8,
            name = "Second Fixture Host With Extra Padding Length",
            host = "second.fixture.invalid",
            password = "retired-secret-must-not-linger",
        )
        assertTrue(SyncManager.uploadDevices(listOf(device, extra), true).isSuccess)
        val path = "/fixtures/rdpsync_devices.json"
        val initialLen = checkNotNull(rawFiles[path]).size

        assertTrue(SyncManager.uploadDevices(listOf(device), true).isSuccess)
        val padded = checkNotNull(rawFiles[path])
        assertEquals(initialLen, padded.size)
        assertEquals(' '.code.toByte(), padded.last())
        assertFalse(String(padded, Charsets.UTF_8).contains("retired-secret-must-not-linger"))
        assertEquals(1, SyncManager.downloadDevices(true).getOrThrow().devicesToStore!!.size)

        val cleanBytes = String(padded, Charsets.UTF_8).trimEnd(' ').toByteArray(Charsets.UTF_8)
        rawFiles[path] = cleanBytes + cleanBytes.copyOfRange(cleanBytes.size - 8, cleanBytes.size)
        assertEquals(1, SyncManager.downloadDevices(true).getOrThrow().devicesToStore!!.size)

        rawFiles[path] = padded + "}damaged-tail".toByteArray(Charsets.UTF_8)
        assertTrue(SyncManager.downloadDevices(true).isFailure)
        assertTrue(SyncManager.uploadDevices(listOf(device), true).isSuccess)
        assertEquals(padded.size + 13, checkNotNull(rawFiles[path]).size)
        assertEquals(1, SyncManager.downloadDevices(true).getOrThrow().devicesToStore!!.size)

        tamperReadBack.set(true)
        val mismatch = SyncManager.uploadDevices(listOf(device), false).exceptionOrNull()
        assertNotNull(mismatch)
        assertTrue(safeOperationMessage(mismatch!!).contains("回读校验"))
    }

}

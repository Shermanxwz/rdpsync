// SPDX-License-Identifier: MIT
package com.rdp.sync.network.ssh

import com.rdp.sync.vnc.*
import com.rdp.sync.data.Device
import com.rdp.sync.manager.SyncManager
import com.rdp.sync.network.SyncFile
import com.rdp.sync.network.SyncFailure
import com.rdp.sync.network.WebDavSyncService
import okhttp3.Credentials
import okhttp3.mockwebserver.Dispatcher
import okhttp3.mockwebserver.MockResponse
import okhttp3.mockwebserver.MockWebServer
import okhttp3.mockwebserver.RecordedRequest
import org.apache.sshd.common.config.keys.KeyUtils
import org.apache.sshd.common.digest.BuiltinDigests
import org.apache.sshd.common.file.virtualfs.VirtualFileSystemFactory
import org.apache.sshd.common.keyprovider.KeyPairProvider
import org.apache.sshd.server.SshServer
import org.apache.sshd.sftp.server.SftpSubsystemFactory
import org.junit.Assert.*
import org.junit.Assume.assumeTrue
import org.junit.Rule
import org.junit.Test
import org.junit.rules.TemporaryFolder
import java.net.InetAddress
import java.nio.file.Files
import java.security.KeyPairGenerator
import java.util.UUID
import java.util.concurrent.CompletableFuture
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicInteger
import java.util.concurrent.atomic.AtomicReference

/** Both real clients use one disposable network peer. No published probe, real profile or user-selected URL. */
class CrossClientLoopbackTest {
    @get:Rule val tmp = TemporaryFolder()

    @Test(timeout = 90_000)
    fun androidWindowsAndroid() = roundTrip(deviceTags = true)

    @Test(timeout = 90_000)
    fun androidWindowsAndroidWithoutPasswordFileETags() = roundTrip(deviceTags = false)

    private fun roundTrip(deviceTags: Boolean) {
        val dll = System.getenv("RDPSYNC_PROTOCOL_PROBE")
        if (System.getenv("GITHUB_WORKFLOW") == "Android CI") check(!dll.isNullOrBlank())
        assumeTrue("Build RdpSync.ProtocolProbe to run both clients", !dll.isNullOrBlank())
        val secret = UUID.randomUUID().toString()
        val sshSecret = " 临时 🔑 \\\" " + UUID.randomUUID().toString() + "  "
        val sshKeyMarker = UUID.randomUUID().toString()
        val sshPrivateKey = "-----BEGIN OPENSSH PRIVATE KEY-----\n$sshKeyMarker\n-----END OPENSSH PRIVATE KEY-----\n"
        val sshPassphrase = " 口令 🔑 " + UUID.randomUUID() + " "
        val accepted = AtomicReference(sshSecret)
        val key = KeyPairGenerator.getInstance("RSA").apply { initialize(2048) }.generateKeyPair()
        val pin = KeyUtils.getFingerPrint(BuiltinDigests.sha256, key.public)
        val root = tmp.newFolder("home").toPath()
        Files.write(root.resolve("roundtrip.txt"), "hello".toByteArray())
        val attempts = AtomicInteger()
        val opened = CompletableFuture<Triple<String?, String?, String?>>()
        val resized = CompletableFuture<Pair<String?, String?>>()
        val receipt = CompletableFuture<String>()
        val peer = SshServer.setUpDefaultServer().apply {
            setHost("127.0.0.1")
            setPort(0)
            setKeyPairProvider(KeyPairProvider.wrap(key))
            setFileSystemFactory(VirtualFileSystemFactory(root))
            setSubsystemFactories(listOf(SftpSubsystemFactory.Builder().build()))
            setPasswordAuthenticator { user, value, _ ->
                attempts.incrementAndGet()
                user == "fixture" && value == accepted.get()
            }
            setShellFactory { AndroidSshPtyLoopbackTest.FixtureShell(opened, resized, receipt) }
        }
        val fixture = Dav(secret, deviceTags)
        val web = MockWebServer().apply {
            dispatcher = fixture
            start(InetAddress.getByName("127.0.0.1"), 0)
        }
        try {
            peer.start()
            val url = "http://127.0.0.1:" + web.port + "/shared/"
            val device = Device(name = "Android 远程", host = "desktop.invalid", port = 3390, username = "fixture",
                password = secret, domain = "LAB", rdpServerName = "farm")
            WebDavSyncService.syncToCloud(SyncManager.devicesToJsonArray(listOf(device)), url, "fixture", secret).getOrThrow()
            val dav = SshProfileDav(url, "fixture", secret)
            val original = SshProfileWire(UUID.randomUUID().toString(), "Android 终端", "shell.invalid", 2222,
                "fixture", "lab", listOf("one", "两"), "terminal", "teal", 1)
            dav.save(listOf(original), dav.load())
            val vnc = VncProfileDav(url, "fixture", secret)
            val screen = VncProfile(name = "Android 屏幕", host = "desktop.invalid", connectionMode = "ssh_tunnel",
                sshProfileId = original.id, username = "fixture", tags = listOf("🍎", "两"), targetOs = "macos",
                inputMode = "trackpad", scaleMode = "original", qualityPreset = "high", clipboardSync = true)
            val screenSecret = " 临时 🔑 \n" + UUID.randomUUID() + "  "
            vnc.save(listOf(screen), vnc.load())
            vnc.saveDevices(VncDeviceDocument(listOf(screen), mapOf(screen.id to screenSecret)), vnc.loadDevices())
            val staleScreen = vnc.loadDevices()
            val stale = dav.load()
            val pins = object : SshHostPins {
                override fun read(endpoint: SshEndpoint) = pin
                override fun compareAndSet(endpoint: SshEndpoint, previous: String?, replacement: String) = false
            }
            val target = SshEndpoint.of("127.0.0.1", peer.port)
            val login = original.copy(host = target.host, port = target.port, id = UUID.randomUUID().toString(), sortOrder = 0)
            val keyLogin = original.copy(
                id = UUID.randomUUID().toString(), name = "Android 私钥主机",
                host = "key.invalid", port = 2222, sortOrder = 1,
            )
            val local = SshLocalSyncState().withProfiles(listOf(login, keyLogin))
            val exporter = SshPasswordBatch({ id ->
                when (id.toString()) {
                    login.id -> SshAuth.Password(sshSecret.toByteArray())
                    keyLogin.id -> SshAuth.PrivateKey(sshPrivateKey.toByteArray(), sshPassphrase.toByteArray())
                    else -> null
                }
            }, { _, _ -> error("Unexpected local change") }, { error("Unexpected deletion") })
            val uploaded = syncSshPasswords(local, dav, SshSyncMode.UPLOAD, exporter) { catalog ->
                val text = catalog.decodeToString()
                assertFalse(text.contains(sshSecret))
                assertFalse(text.contains(sshKeyMarker))
                assertFalse(text.contains(sshPassphrase))
            }
            assertTrue(uploaded.uploaded)
            assertEquals(1, uploaded.privateKeyCount)
            val staleDevices = dav.loadDevices()
            val bytes = sshSecret.toByteArray()
            try {
                AndroidSshTransport(pins).connect(target, "fixture", SshAuth.Password(bytes)).use { session ->
                    session.withSftp { channel -> assertEquals(5L, channel.stat("roundtrip.txt").size) }
                }
            } finally { bytes.fill(0) }
            assertEquals(1, attempts.get())

            fun runWindowsClient() {
                // Never place ephemeral secrets in argv, GitHub output, the workspace, or an artifact.
                val process = ProcessBuilder("dotnet", checkNotNull(dll)).redirectErrorStream(true).start()
                try {
                    process.outputStream.bufferedWriter(Charsets.UTF_8).use { pipe ->
                        listOf(peer.port.toString(), web.port.toString(), pin, secret).forEach { pipe.appendLine(it) }
                    }
                    check(process.waitFor(55, TimeUnit.SECONDS)) { "Cross-client probe timed out" }
                    val result = process.inputStream.bufferedReader().readText().trim()
                    if (process.exitValue() != 0 || !result.endsWith("RDP_SSH_INTEROP_OK")) {
                        val stage = Regex("Interop failed at [a-z-]+ [(][a-zA-Z0-9]+[)]").find(result)?.value
                        error(stage ?: "Probe did not confirm interoperation")
                    }
                } finally { if (process.isAlive) process.destroyForcibly().waitFor(5, TimeUnit.SECONDS) }
            }

            // Deterministically interleave two real merges against a shared HTTP resource.
            // Windows reads v1 and writes v2 while Kotlin is still preparing its v1 PUT.
            val staleRdp = WebDavSyncService.mergeCloud(url, "fixture", secret, SyncFile.PROFILES) { rows ->
                val originalRdp = SyncManager.parseDevices(rows, false).single()
                assertEquals(device.name, originalRdp.name)
                try { runWindowsClient() } catch (failure: Exception) {
                    throw AssertionError("Windows client did not complete the concurrent edit", failure)
                }
                SyncManager.devicesToJsonArray(listOf(device.copy(name = "Stale change"))) to Unit
            }
            assertTrue(staleRdp.exceptionOrNull() is SyncFailure)
            assertEquals(1, fixture.staleRdpWrites)
            val screenAfter = screen.copy(name = "Windows 屏幕", sortOrder = 12)
            assertEquals(screenAfter, vnc.load().profiles.single())
            val vncDevices = vnc.loadDevices()
            assertEquals(screenAfter, vncDevices.profiles.single())
            check(vncDevices.passwords[screen.id] == screenSecret + " 新 ")
            assertThrows(VncDavConflict::class.java) {
                vnc.saveDevices(VncDeviceDocument(staleScreen.profiles, staleScreen.passwords), staleScreen)
            }
            assertEquals(2, fixture.vncWrites.values.count { it == 2 })

            assertEquals(Triple("xterm-256color", "80", "24"), opened.get(3, TimeUnit.SECONDS))
            assertEquals("105" to "36", resized.get(3, TimeUnit.SECONDS))
            assertEquals("abc", receipt.get(3, TimeUnit.SECONDS))
            // One Android auth, one .NET PTY and one .NET SFTP. Neither probe nor changed key may authenticate.
            assertEquals(3, attempts.get())
            accepted.set(sshSecret + " 新 ")
            var restored: ByteArray? = null
            var restoredKey: ByteArray? = null
            var restoredPassphrase: ByteArray? = null
            val importer = SshPasswordBatch({ null }, { id, value ->
                when (id.toString()) {
                    login.id -> restored = (value as SshAuth.Password).bytes.copyOf()
                    keyLogin.id -> {
                        val pk = value as SshAuth.PrivateKey
                        restoredKey = pk.encoded.copyOf()
                        restoredPassphrase = pk.passphrase?.copyOf()
                    }
                    else -> error("Unexpected host id")
                }
            }, { error("Unexpected deletion") })
            val received = syncSshPasswords(SshLocalSyncState(), dav, SshSyncMode.DOWNLOAD, importer) {
                val text = it.decodeToString()
                assertFalse(text.contains(sshSecret))
                assertFalse(text.contains(sshKeyMarker))
                assertFalse(text.contains(sshPassphrase))
            }
            assertEquals(listOf(login, keyLogin), received.profiles)
            assertEquals(2, received.changedPasswords)
            assertEquals(1, received.privateKeyCount)
            val restoredBytes = checkNotNull(restored)
            val restoredKeyBytes = checkNotNull(restoredKey)
            val restoredPassBytes = checkNotNull(restoredPassphrase)
            try {
                check(restoredBytes.decodeToString() == accepted.get())
                check(restoredKeyBytes.decodeToString() == sshPrivateKey.replace("OPENSSH PRIVATE KEY", "PRIVATE KEY"))
                check(restoredPassBytes.decodeToString() == sshPassphrase + " 新 ")
                AndroidSshTransport(pins).connect(target, login.username, SshAuth.Password(restoredBytes)).use { session ->
                    session.withSftp { channel -> assertEquals(5L, channel.stat("roundtrip.txt").size) }
                }
            } finally {
                restoredBytes.fill(0)
                restoredKeyBytes.fill(0)
                restoredPassBytes.fill(0)
            }
            assertEquals(4, attempts.get())
            assertThrows(SshDavConflict::class.java) {
                dav.saveDevices(SshDeviceDocument(staleDevices.profiles, staleDevices.passwords, staleDevices.privateKeys), staleDevices)
            }
            assertEquals(2, fixture.deviceWrites)
            if (!deviceTags) {
                // A stale Android upload was stopped before PUT, even though only the credential changed.
                assertEquals(2, fixture.deviceAttempts)
                val latest = dav.loadDevices()
                dav.saveDevices(SshDeviceDocument(latest.profiles, latest.passwords, latest.privateKeys), latest)
                assertEquals(3, fixture.deviceWrites)
            }
            val rdp = SyncManager.parseDevices(WebDavSyncService.syncFromCloud(url, "fixture", secret).getOrThrow(), false)
            assertEquals(listOf("First", "Windows 远程"), rdp.map { it.name })
            assertTrue(rdp.all { it.password.isEmpty() && !it.passwordProvided })
            assertEquals("farm", rdp.last().rdpServerName)
            assertEquals(3390, rdp.last().port)
            assertThrows(SshDavConflict::class.java) { dav.save(listOf(original), stale) }
            val after = dav.load().profiles.single()
            assertEquals(original.copy(name = "Windows 终端", sortOrder = 9), after)
            assertThrows(SshProfileMergeConflict::class.java) {
                SshProfileSync(dav).reconcile(listOf(original), listOf(original.copy(name = "Concurrent edit")))
            }
            assertEquals(2, fixture.rejected)
            assertEquals(2, fixture.sshWrites)
            assertEquals(2, fixture.rdpWrites)
            assertEquals("hello", Files.readAllBytes(root.resolve("roundtrip.txt")).toString(Charsets.UTF_8))
        } finally {
            try { peer.stop(true) } finally { web.shutdown() }
        }
    }

    private class Dav(private val secret: String, private val deviceTags: Boolean) : Dispatcher() {
        private val auth = Credentials.basic("fixture", secret)
        private var rdp: String? = null
        private var ssh: String? = null
        private var devices: String? = null
        val vncWrites = mutableMapOf<String, Int>()
        private val vnc = mutableMapOf<String, String>()
        @Volatile var deviceAttempts = 0
        @Volatile var deviceWrites = 0
        @Volatile var sshWrites = 0
        @Volatile var rdpWrites = 0
        @Volatile var staleRdpWrites = 0
        @Volatile var rejected = 0

        @Synchronized
        override fun dispatch(request: RecordedRequest): MockResponse {
            fun response(code: Int) = MockResponse().setResponseCode(code)
            if (request.getHeader("Authorization") != auth) return response(401)
            if (request.method == "PROPFIND" && request.path == "/shared/") return response(207)
            val path = request.path.orEmpty()
            if (path == "/shared/rdpsync_vnc_profiles.json" || path == "/shared/rdpsync_vnc_devices.json") {
                val devices = path.endsWith("_devices.json")
                val n = vncWrites[path] ?: 0
                val tag = "\"vnc-$n\""
                if (request.method == "GET") {
                    val data = vnc[path] ?: return response(404)
                    return response(200).setHeader("ETag", if (deviceTags) tag else "W/$tag").setBody(data)
                }
                if (request.method != "PUT") return response(405)
                if (if (n == 0) request.getHeader("If-None-Match") != "*"
                    else request.getHeader("If-Match") != (if (deviceTags) tag else "*")) return response(412)
                val wire = request.body.readUtf8()
                if (secret in wire || (!devices && "password" in wire)) return response(400)
                val canonical = if (devices) VncDeviceDocument.decode(wire).encode()
                    else VncProfileCodec.encode(VncProfileCodec.decode(wire))
                if (wire.trimEnd(' ') != canonical || wire.length < canonical.length) return response(400)
                vnc[path] = wire
                vncWrites[path] = n + 1
                return response(201)
            }
            if (request.path == "/shared/rdpsync_ssh_devices.json") {
                val version = "\"devices-$deviceWrites\""
                if (request.method == "GET") {
                    val payload = devices ?: return response(404)
                    return response(200).setBody(payload).apply { if (deviceTags) setHeader("ETag", version) }
                }
                if (request.method != "PUT") return response(405)
                deviceAttempts++
                val valid = if (devices == null) request.getHeader("If-None-Match") == "*"
                    else request.getHeader("If-Match") == (if (deviceTags) version else "*")
                if (!valid) return response(412)
                val data = request.body.readUtf8()
                if (secret in data || "fingerprint" in data) return response(400)
                devices = data
                deviceWrites++
                return response(201)
            }
            val profile = when (request.path) {
                "/shared/rdpsync_ssh_profiles.json" -> true
                "/shared/rdpsync_profiles.json" -> false
                else -> return response(403)
            }
            val etag = if (profile) "\"ssh-" + sshWrites + "\"" else "\"rdp-" + rdpWrites + "\""
            if (request.method == "GET") {
                val body = (if (profile) ssh else rdp) ?: return response(404)
                return response(200).setHeader("ETag", etag).setBody(body)
            }
            if (request.method != "PUT") return response(405)
            val data = request.body.readUtf8()
            if (secret in data || listOf("password", "privateKey", "fingerprint", "passphrase").any {
                    data.contains(it, ignoreCase = true)
                }) return response(400)
            if (profile) {
                val valid = if (ssh == null) request.getHeader("If-None-Match") == "*"
                    else request.getHeader("If-Match") == etag
                if (!valid) { rejected++; return response(412) }
                ssh = data
                sshWrites++
            } else {
                if (rdp != null && request.getHeader("If-Match") != etag) {
                    if (rdpWrites == 2 && request.getHeader("If-Match") == "\"rdp-1\"") staleRdpWrites++
                    return response(412)
                }
                rdp = data
                rdpWrites++
            }
            return response(201)
        }
    }
}

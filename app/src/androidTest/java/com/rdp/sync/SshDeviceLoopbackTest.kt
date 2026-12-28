// SPDX-License-Identifier: MIT
package com.rdp.sync

import androidx.compose.runtime.mutableStateOf
import androidx.compose.ui.test.assertCountEquals
import androidx.compose.ui.test.assertIsEnabled
import androidx.compose.ui.test.hasSetTextAction
import androidx.compose.ui.test.junit4.createComposeRule
import androidx.compose.ui.test.onNodeWithTag
import androidx.compose.ui.test.onAllNodesWithText
import androidx.compose.ui.test.onNodeWithText
import androidx.compose.ui.test.performClick
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import com.rdp.sync.network.ssh.*
import com.rdp.sync.ui.screens.SshHostKeyDialog
import com.rdp.sync.ui.vnc.VncFiles
import com.rdp.sync.vnc.VncProfile
import java.io.DataInputStream
import java.net.InetSocketAddress
import java.net.Socket
import java.util.UUID
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import org.junit.Assert.*
import org.junit.Assume.assumeTrue
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith

// Android Emulator alias for 127.0.0.1 on the disposable GitHub runner.
internal const val FIXTURE_HOST_LOOPBACK = "10.0.2.2"

internal fun fixturePort(name: String): Int =
    requireNotNull(InstrumentationRegistry.getArguments().getString(name)?.toIntOrNull()?.takeIf { it in 1..65535 }) {
        "Missing disposable emulator port $name"
    }

/** Real Android crypto, known-host persistence, PTY grid, resize and read-only directory listing. */
@RunWith(AndroidJUnit4::class)
class SshDeviceLoopbackTest {
    @get:Rule val compose = createComposeRule()

    private val desktop = mutableStateOf<VncProfile?>(null)

    private fun reviewKey(prompt: HostPinPrompt) {
        val shown = mutableStateOf<HostPinPrompt?>(prompt)
        val approved = mutableListOf<HostPinPrompt>()
        compose.setContent {
            desktop.value?.let { VncFiles(it) { desktop.value = null } }
            shown.value?.let { current ->
                SshHostKeyDialog(current, busy = false, onCancel = { shown.value = null }) {
                    approved.add(current)
                    shown.value = null
                }
            }
        }
        fun accept() {
            compose.onAllNodes(hasSetTextAction()).assertCountEquals(0)
            compose.onNodeWithTag("ssh_fingerprint_confirm").assertIsEnabled().performClick()
            compose.waitForIdle()
            compose.onNodeWithTag("ssh_fingerprint_confirm").assertDoesNotExist()
        }
        accept()
        assertEquals(listOf(prompt), approved)
        // Exercise the changed-key layout without persisting the synthetic replacement.
        val replacement = prompt.copy(previousFingerprint = prompt.presentedFingerprint,
            presentedFingerprint = "SHA256:" + "A".repeat(43))
        compose.runOnIdle { shown.value = replacement }
        compose.onNodeWithText(prompt.presentedFingerprint, substring = true).assertExists()
        compose.onNodeWithText(replacement.presentedFingerprint, substring = true).assertExists()
        accept()
        assertEquals(listOf(prompt, replacement), approved)
    }

    @Test fun verifiedTerminalAndSftpWithDeviceKeystore() {
        assumeTrue(InstrumentationRegistry.getArguments().getString("disposableSsh") == "true")
        val context = InstrumentationRegistry.getInstrumentation().targetContext
        val profileId = UUID.randomUUID()
        val ed25519ProfileId = UUID.randomUUID()
        val endpoint = SshEndpoint.of("127.0.0.1", fixturePort("sshTestPort"))
        val pins = LocalSshHostPins(context)
        val secrets = LocalSshCredentialStore(context)
        val transport = AndroidSshTransport(pins)
        val profile = SshProfileWire(profileId.toString(), "Fixture", endpoint.host, endpoint.port,
            "fixture", "", emptyList(), "", "", 0)
        val ed25519Profile = SshProfileWire(ed25519ProfileId.toString(), "Fixture Ed25519", endpoint.host, endpoint.port,
            "fixture-ed25519", "", emptyList(), "", "", 1)

        runBlocking(Dispatchers.IO) {
            val (expected, login, ed25519Pem) = Socket().use { socket ->
                socket.soTimeout = 5_000
                socket.connect(InetSocketAddress(FIXTURE_HOST_LOOPBACK, fixturePort("loginTestPort")), 5_000)
                DataInputStream(socket.getInputStream()).use { Triple(it.readUTF(), it.readUTF().toByteArray(), it.readUTF()) }
            }
            val auth = SshAuth.Password(login)
            try {
                assertNull(pins.read(endpoint))
                val required = assertThrows(HostPinRequired::class.java) {
                    transport.connect(endpoint, profile.username, auth).close()
                }
                assertFalse(required.prompt.changed)
                assertTrue("Independent host fingerprint mismatch", expected == required.prompt.presentedFingerprint)
                reviewKey(required.prompt)
                assertTrue(transport.trustDisplayedPin(required.prompt))
                assertTrue(LocalSshHostPins(context).read(endpoint) == expected)

                SshTerminalSession { cols, rows ->
                    transport.openTerminal(endpoint, profile.username, auth, cols, rows)
                }.use { terminal ->
                    suspend fun awaitText(text: String) {
                        withTimeout(20_000) {
                            terminal.frame.first { frame ->
                                frame.lines.any { line -> text in line.joinToString("") { it.text } }
                            }
                        }
                    }
                    terminal.start(SshTerminalSession.Size(96, 24))
                    awaitText("ready")
                    terminal.resize(SshTerminalSession.Size(105, 36))
                    assertTrue(terminal.send("abc"))
                    awaitText("fixture:abc")
                    assertEquals(36, terminal.frame.value.lines.size)
                    assertEquals(105, terminal.frame.value.lines.first().size)
                }
                secrets.save(profileId, auth)
                login.fill(0)
                val reopened = SavedSftpDirectoryReader(LocalSshCredentialStore(context),
                    AndroidSshTransport(LocalSshHostPins(context)))
                val listing = reopened.list(profile, SftpPath.Root)
                assertFalse(listing.limited)
                val file = listing.items.single()
                assertEquals("roundtrip.txt", file.name)
                assertFalse(file.link || file.folder)
                assertEquals(5L, file.byteSize)

                // Verify OpenSSH Ed25519 private key WebDAV document round-trip, Android Keystore persistence,
                // and real Android ART JSch + Bouncy Castle public-key SSH/SFTP authentication.
                val encodedDoc = SshDeviceDocument(
                    listOf(ed25519Profile),
                    emptyMap(),
                    mapOf(ed25519Profile.id to SshPrivateKeyPayload(ed25519Pem)),
                ).encode()
                val decodedDoc = SshDeviceDocument.decode(encodedDoc)
                val syncedKeyBytes = decodedDoc.privateKeys.getValue(ed25519Profile.id).key.toByteArray(Charsets.UTF_8)
                try {
                    assertTrue(isValidSshPrivateKeyBytes(syncedKeyBytes))
                    secrets.save(ed25519ProfileId, SshAuth.PrivateKey(syncedKeyBytes, null))
                } finally {
                    syncedKeyBytes.fill(0)
                }
                val edListing = reopened.list(ed25519Profile, SftpPath.Root)
                assertFalse(edListing.limited)
                val edFile = edListing.items.single()
                assertEquals("roundtrip.txt", edFile.name)
                assertEquals(5L, edFile.byteSize)

                // The VNC action must open a third, independent verified connection using the saved login.
                val profiles = LocalSshProfiles(context)
                profiles.update(profiles.list()) { it.saveRow(profile) }
                try {
                    compose.runOnIdle {
                        desktop.value = VncProfile(name = "Screen", host = endpoint.host,
                            connectionMode = "ssh_tunnel", sshProfileId = profile.id)
                    }
                    compose.waitUntil(15_000) { compose.onAllNodesWithText(file.name).fetchSemanticsNodes().size == 1 }
                    compose.onNodeWithTag("sftp_close_preview").performClick()
                    compose.waitForIdle()
                    assertNull(desktop.value)
                } finally {
                    profiles.update(profiles.list()) { it.removeRow(profile.id) }
                }
            } finally {
                login.fill(0)
                secrets.forget(profileId)
                secrets.forget(ed25519ProfileId)
                assertNull(secrets.load(profileId))
                assertNull(secrets.load(ed25519ProfileId))
            }
        }
    }
}

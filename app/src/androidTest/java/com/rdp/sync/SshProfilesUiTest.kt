// SPDX-License-Identifier: MIT
package com.rdp.sync

import androidx.compose.ui.test.hasTestTag
import androidx.compose.ui.test.hasText
import androidx.compose.ui.test.isEnabled
import androidx.compose.ui.test.junit4.createAndroidComposeRule
import androidx.compose.ui.test.onAllNodesWithTag
import androidx.compose.ui.test.onNodeWithContentDescription
import androidx.compose.ui.test.onNodeWithTag
import androidx.compose.ui.test.onNodeWithText
import androidx.compose.ui.test.performClick
import androidx.compose.ui.test.performScrollTo
import androidx.compose.ui.test.performScrollToNode
import androidx.compose.ui.test.performTextInput
import androidx.test.ext.junit.runners.AndroidJUnit4
import com.rdp.sync.network.ssh.LocalSshProfiles
import com.rdp.sync.network.ssh.LocalSshCredentialStore
import com.rdp.sync.network.ssh.SshAuth
import com.rdp.sync.ui.MainActivity
import java.util.UUID
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith

/** Drives the SSH route with a temporary credential and no network access. */
@RunWith(AndroidJUnit4::class)
class SshProfilesUiTest {
    @get:Rule val compose = createAndroidComposeRule<MainActivity>()

    private fun saveEditor() {
        // A real IME is enabled on the same runner. The dialog moves as it
        // opens, even after Compose itself is idle. Click once it has settled.
        var previous: androidx.compose.ui.geometry.Rect? = null
        var since = 0L
        compose.waitUntil(8_000) {
            val bounds = compose.onAllNodes(hasTestTag("ssh_save_host") and isEnabled())
                .fetchSemanticsNodes().singleOrNull()?.boundsInWindow
            val now = android.os.SystemClock.uptimeMillis()
            if (previous != bounds) {
                previous = bounds
                since = now
            }
            bounds != null && !bounds.isEmpty && now - since >= 300
        }
        compose.onNodeWithTag("ssh_save_host").performClick()
    }

    @Test fun localMetadataPersistsWhenReopeningItsRoute() {
        val name = "SSH UI fixture " + UUID.randomUUID().toString().take(8)
        fun label(id: Int) = compose.activity.getString(id)
        fun open() {
            compose.onNodeWithContentDescription(label(R.string.ssh_hosts_title)).performClick()
            compose.waitUntil(10_000) {
                compose.onAllNodes(hasTestTag("ssh_add_host") and isEnabled()).fetchSemanticsNodes().size == 1
            }
        }

        open()
        compose.onNodeWithTag("ssh_add_host").performClick()
        compose.onNodeWithTag("ssh_host_name").performTextInput(name)
        compose.onNodeWithTag("ssh_host_address").performTextInput("fixture.invalid")
        compose.onNodeWithTag("ssh_host_username").performTextInput("fixture")
        saveEditor()
        compose.waitUntil(10_000) { compose.onAllNodesWithTag("ssh_status").fetchSemanticsNodes().size == 1 }
        compose.onNodeWithTag("ssh_profiles_list").performScrollToNode(hasText(name))
        compose.onNodeWithText(name).assertExists()
        compose.onNodeWithContentDescription(label(R.string.ssh_hosts_back)).performClick()
        open()
        compose.onNodeWithTag("ssh_profiles_list").performScrollToNode(hasText(name))
        compose.onNodeWithText(name).assertExists()
        compose.onNodeWithText("fixture.invalid").assertExists()
        compose.onNodeWithText(":22").assertExists()
        compose.onNodeWithContentDescription(label(R.string.sync)).performClick()
        compose.onNodeWithText(label(R.string.sync_upload)).assertExists()
        compose.onNodeWithText(label(R.string.sync_download)).assertExists()
        compose.onNodeWithText(label(R.string.sync_merge)).performClick()
        // An unconfigured account opens the same settings dialog as the RDP screen.
        compose.onNodeWithText(label(R.string.cancel)).performClick()
        compose.onNodeWithText("rdpsync_ssh_profiles.json", substring = true).assertDoesNotExist()
        // A host without credentials goes straight to login. No preview or connection attempt.
        fun cancelLogin() {
            compose.waitUntil(10_000) { compose.onAllNodesWithTag("ssh_auth_method").fetchSemanticsNodes().size == 1 }
            compose.onNodeWithText(label(R.string.ssh_hosts_save_continue)).assertExists()
            compose.onNodeWithText(label(R.string.ssh_hosts_forget)).assertDoesNotExist()
            compose.onNodeWithTag("ssh_terminal_confirm").assertDoesNotExist()
            compose.onNodeWithTag("sftp_confirm_browse").assertDoesNotExist()
            compose.onNodeWithTag("ssh_fingerprint_confirm").assertDoesNotExist()
            compose.onNodeWithText(label(R.string.ssh_hosts_cancel)).performClick()
        }
        compose.onNodeWithText(name).performClick()
        cancelLogin()
        compose.onNodeWithContentDescription(label(R.string.sftp_open_preview)).performScrollTo().performClick()
        cancelLogin()

        val store = LocalSshProfiles(compose.activity.applicationContext)
        val other = name + " second"
        fun names() = store.list().map { it.name }
        fun menuForOther() {
            val list = compose.onNodeWithTag("ssh_profiles_list")
            list.performScrollToNode(hasText(other))
            compose.onNodeWithContentDescription(label(R.string.ssh_host_actions).format(other))
                .performScrollTo().performClick()
        }
        compose.onNodeWithTag("ssh_add_host").performClick()
        compose.onNodeWithTag("ssh_host_name").performTextInput(other)
        compose.onNodeWithTag("ssh_host_address").performTextInput("second.invalid")
        compose.onNodeWithTag("ssh_host_username").performTextInput("fixture")
        val password = UUID.randomUUID().toString()
        compose.onNodeWithTag("ssh_host_password").performScrollTo().performTextInput(password)
        saveEditor()
        compose.waitUntil(10_000) { names() == listOf(name, other) }
        val id = UUID.fromString(store.list().single { it.name == other }.id)
        val credentials = LocalSshCredentialStore(compose.activity.applicationContext)
        fun checkStoredPassword() {
            val login = credentials.load(id) as SshAuth.Password
            try { check(login.bytes.decodeToString() == password) } finally { login.bytes.fill(0) }
        }
        checkStoredPassword()
        // Exercise another save while the keyboard is visible. The host rows must stay usable
        // as the editor closes, and a blank login field must preserve the saved password.
        menuForOther()
        compose.onNodeWithText(label(R.string.ssh_hosts_edit)).performClick()
        compose.onNodeWithTag("ssh_host_group").performScrollTo().performTextInput("Lab")
        saveEditor()
        compose.waitUntil(10_000) { store.list().singleOrNull { it.name == other }?.group == "Lab" }
        compose.onNodeWithTag("ssh_profiles_list").performScrollToNode(hasText("Lab"))
        checkStoredPassword()
        compose.onNodeWithContentDescription(label(R.string.reorder_devices)).performClick()
        fun move(labelId: Int) {
            compose.onNodeWithTag("ssh_profiles_list").performScrollToNode(hasText(other))
            compose.onNodeWithContentDescription(label(labelId).format(other)).performScrollTo().performClick()
        }
        move(R.string.reorder_move_up)
        compose.waitUntil(10_000) { names() == listOf(other, name) }
        compose.waitForIdle()
        move(R.string.reorder_move_down)
        compose.waitUntil(10_000) { names() == listOf(name, other) }
        compose.onNodeWithContentDescription(label(R.string.reorder_done)).performClick()
        menuForOther()
        compose.onNodeWithText(label(R.string.delete)).performClick()
        compose.onNodeWithTag("ssh_delete_cancel").performClick()
        check(names() == listOf(name, other))
        menuForOther()
        compose.onNodeWithText(label(R.string.delete)).performClick()
        compose.onNodeWithTag("ssh_delete_confirm").performClick()
        compose.waitUntil(10_000) { names() == listOf(name) }
        check(credentials.load(id) == null)
        compose.onNodeWithContentDescription(label(R.string.ssh_hosts_back)).performClick()
        open()
        compose.onNodeWithText(other).assertDoesNotExist()
        check(names() == listOf(name))
    }
}

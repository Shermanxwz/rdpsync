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
import com.rdp.sync.ui.MainActivity
import java.util.UUID
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith

/** Drives the real production SSH route without credentials, host negotiation or network access. */
@RunWith(AndroidJUnit4::class)
class SshProfilesUiTest {
    @get:Rule val compose = createAndroidComposeRule<MainActivity>()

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
        compose.onNodeWithTag("ssh_save_host").performClick()
        compose.waitUntil(10_000) { compose.onAllNodesWithTag("ssh_status").fetchSemanticsNodes().size == 1 }
        compose.onNodeWithTag("ssh_profiles_list").performScrollToNode(hasText("SSH  ·  " + name))
        compose.onNodeWithText("SSH  ·  " + name).assertExists()
        compose.onNodeWithContentDescription(label(R.string.ssh_hosts_back)).performClick()
        open()
        compose.onNodeWithTag("ssh_profiles_list").performScrollToNode(hasText("SSH  ·  " + name))
        compose.onNodeWithText("SSH  ·  " + name).assertExists()
        compose.onNodeWithText("fixture @ [fixture.invalid]:22").assertExists()
        // The preview is an explicit second step. Cancel without creating an SSH attempt or key prompt.
        compose.onNodeWithContentDescription(label(R.string.ssh_terminal_label)).performScrollTo().performClick()
        compose.onNodeWithTag("ssh_terminal_confirm").assertExists()
        compose.onNodeWithText(label(R.string.ssh_terminal_endpoint).format("fixture", "fixture.invalid", 22)).assertExists()
        compose.onNodeWithTag("ssh_terminal_review_cancel").performClick()
        compose.onNodeWithTag("ssh_terminal_preview").assertDoesNotExist()
        compose.onNodeWithContentDescription(label(R.string.sftp_open_preview)).performScrollTo().performClick()
        compose.onNodeWithTag("sftp_confirm_browse").assertExists()
        compose.onNodeWithText(label(R.string.sftp_target).format("fixture", "fixture.invalid", 22)).assertExists()
        compose.onNodeWithTag("sftp_browse_error").assertDoesNotExist()
        compose.onNodeWithTag("sftp_close_preview").performClick()
        compose.onNodeWithTag("sftp_directory_preview").assertDoesNotExist()
        compose.onNodeWithTag("ssh_fingerprint_confirm").assertDoesNotExist()

        val store = LocalSshProfiles(compose.activity.applicationContext)
        val other = name + " second"
        fun names() = store.list().map { it.name }
        fun menuForOther() {
            val list = compose.onNodeWithTag("ssh_profiles_list")
            list.performScrollToNode(hasText("SSH  ·  " + other))
            compose.onNodeWithContentDescription(label(R.string.ssh_host_actions).format(other))
                .performScrollTo().performClick()
        }
        compose.onNodeWithTag("ssh_add_host").performClick()
        compose.onNodeWithTag("ssh_host_name").performTextInput(other)
        compose.onNodeWithTag("ssh_host_address").performTextInput("second.invalid")
        compose.onNodeWithTag("ssh_host_username").performTextInput("fixture")
        compose.onNodeWithTag("ssh_save_host").performClick()
        compose.waitUntil(10_000) { names() == listOf(name, other) }
        menuForOther()
        compose.onNodeWithText(label(R.string.ssh_move_up)).performClick()
        compose.waitUntil(10_000) { names() == listOf(other, name) }
        menuForOther()
        compose.onNodeWithText(label(R.string.ssh_move_down)).performClick()
        compose.waitUntil(10_000) { names() == listOf(name, other) }
        menuForOther()
        compose.onNodeWithText(label(R.string.delete)).performClick()
        compose.onNodeWithTag("ssh_delete_cancel").performClick()
        check(names() == listOf(name, other))
        menuForOther()
        compose.onNodeWithText(label(R.string.delete)).performClick()
        compose.onNodeWithTag("ssh_delete_confirm").performClick()
        compose.waitUntil(10_000) { names() == listOf(name) }
        compose.onNodeWithContentDescription(label(R.string.ssh_hosts_back)).performClick()
        open()
        compose.onNodeWithText("SSH  ·  " + other).assertDoesNotExist()
        check(names() == listOf(name))
    }
}

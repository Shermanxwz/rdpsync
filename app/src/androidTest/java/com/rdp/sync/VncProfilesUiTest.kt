// SPDX-License-Identifier: MIT
package com.rdp.sync

import android.os.SystemClock
import androidx.compose.ui.geometry.Rect
import androidx.compose.ui.semantics.SemanticsProperties
import androidx.compose.ui.test.ExperimentalTestApi
import androidx.compose.ui.test.assertIsDisplayed
import androidx.compose.ui.test.assertIsNotEnabled
import androidx.compose.ui.test.hasContentDescription
import androidx.compose.ui.test.hasTestTag
import androidx.compose.ui.test.isEnabled
import androidx.compose.ui.test.junit4.createAndroidComposeRule
import androidx.core.view.ViewCompat
import androidx.core.view.WindowInsetsCompat
import androidx.compose.ui.test.onAllNodesWithTag
import androidx.compose.ui.test.onAllNodesWithText
import androidx.compose.ui.test.onNodeWithContentDescription
import androidx.compose.ui.test.onNodeWithTag
import androidx.compose.ui.test.onNodeWithText
import androidx.compose.ui.test.performScrollTo
import com.rdp.sync.network.ssh.LocalSshProfiles
import com.rdp.sync.network.ssh.SshProfileWire
import androidx.compose.ui.test.performClick
import androidx.compose.ui.test.performTextReplacement
import androidx.test.ext.junit.runners.AndroidJUnit4
import com.rdp.sync.ui.MainActivity
import com.rdp.sync.vnc.LocalVncProfiles
import com.rdp.sync.vnc.VncProfile
import java.util.UUID
import kotlinx.coroutines.ExperimentalCoroutinesApi
import kotlinx.coroutines.test.StandardTestDispatcher
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith

@RunWith(AndroidJUnit4::class)
@OptIn(ExperimentalTestApi::class, ExperimentalCoroutinesApi::class)
class VncProfilesUiTest {
    // Only the profile editor test queues IO completions on the test clock.
    // This keeps background saves from reentering measure during card placement.
    @get:Rule val compose = createAndroidComposeRule<MainActivity>(effectContext = StandardTestDispatcher())

    private fun button(label: Int) = compose.onNodeWithContentDescription(compose.activity.getString(label))

    @Test fun vncCardOrderSearchAndEdit() {
        val store = LocalVncProfiles(compose.activity.applicationContext)
        val ssh = LocalSshProfiles(compose.activity.applicationContext)
        val jump = SshProfileWire(UUID.randomUUID().toString(), "Jump", "127.0.0.1", 22, "fixture", "", emptyList(), "", "", 0)
        val first = VncProfile(name = "First screen", host = "127.0.0.1")
        val next = VncProfile(name = "Second screen", host = "127.0.0.1", port = 5901,
            connectionMode = "ssh_tunnel", sshProfileId = jump.id, targetOs = "ios", tags = listOf("lab,west", "rotation"))
        val secret = UUID.randomUUID().toString()
        store.edit(store.snapshot().profiles) { it.upsert(first, null).upsert(next, secret) }
        fun awaitText(name: String) = compose.waitUntil(10_000) {
            compose.onAllNodesWithText(name).fetchSemanticsNodes().size == 1
        }
        try {
            ssh.update(ssh.list()) { it.saveRow(jump) }
            val vnc = hasTestTag("open_vnc") and hasContentDescription(compose.activity.getString(R.string.vnc_hosts))
            compose.onNode(vnc).assertIsDisplayed().performClick()
            awaitText(next.name)
            button(R.string.reorder_devices).performClick()
            compose.onNodeWithContentDescription(compose.activity.getString(R.string.reorder_pin_top, next.name)).performClick()
            compose.waitUntil(10_000) {
                SemanticsProperties.Disabled !in button(R.string.reorder_done).fetchSemanticsNode().config
            }
            check(store.snapshot().profiles.first().id == next.id)
            compose.onNodeWithContentDescription(compose.activity.getString(R.string.reorder_move_up, next.name)).assertIsNotEnabled()
            button(R.string.reorder_done).performClick()
            button(R.string.vnc_search).performClick()
            compose.onNodeWithTag("vnc_query").performTextReplacement("ROTATION")
            compose.onNodeWithTag("vnc_card_" + first.id).assertDoesNotExist()
            button(R.string.vnc_more).performClick()
            compose.waitUntil(10_000) { compose.onAllNodesWithTag("vnc_files_" + next.id).fetchSemanticsNodes().size == 1 }
            compose.onNodeWithTag("vnc_files_" + next.id).performClick()
            // No SSH login is saved. The native SFTP browser must ask for one before it can connect.
            compose.waitUntil(10_000) { compose.onAllNodesWithTag("ssh_password_entry").fetchSemanticsNodes().size == 1 }
            compose.onNodeWithText(compose.activity.getString(R.string.ssh_hosts_cancel)).performClick()
            compose.onNodeWithTag("vnc_card_" + next.id).performClick()
            awaitText(compose.activity.getString(R.string.vnc_connect))
            compose.waitUntil(10_000) { compose.onAllNodesWithTag("vnc_detail_files").fetchSemanticsNodes().size == 1 }
            compose.onNodeWithTag("vnc_detail_files").performScrollTo().assertIsDisplayed()
            button(R.string.edit).performClick()
            compose.waitUntil(10_000) { compose.onAllNodesWithTag("vnc_name").fetchSemanticsNodes().size == 1 }
            compose.onNodeWithTag("vnc_host").assertIsNotEnabled()
            compose.onNodeWithTag("vnc_name").performTextReplacement("Updated screen")
            // Wait for the real IME inset animation to finish moving the bottom save bar before clicking.
            var previous: Rect? = null
            var since = 0L
            val started = SystemClock.uptimeMillis()
            compose.waitUntil(8_000) {
                val imeVisible = ViewCompat.getRootWindowInsets(compose.activity.window.decorView)
                    ?.isVisible(WindowInsetsCompat.Type.ime()) == true
                val bounds = compose.onAllNodes(hasTestTag("vnc_save") and isEnabled())
                    .fetchSemanticsNodes().singleOrNull()?.boundsInWindow
                val now = SystemClock.uptimeMillis()
                if (previous != bounds) {
                    previous = bounds
                    since = now
                }
                bounds != null && !bounds.isEmpty && (imeVisible || now - started >= 2_000) && now - since >= 400
            }
            compose.onNodeWithTag("vnc_save").assertIsDisplayed().performClick()
            awaitText(compose.activity.getString(R.string.vnc_connect))
            awaitText("Updated screen")
            val state = store.snapshot()
            check(state.profiles.first() == next.copy(name = "Updated screen", sortOrder = 0))
            check(state.passwords[next.id] == secret)
        } finally {
            ssh.update(ssh.list()) { it.removeRow(jump.id) }
            store.edit(store.snapshot().profiles) { state ->
                state.update(state.profiles.filterNot { it.id == first.id || it.id == next.id })
            }
        }
    }
}

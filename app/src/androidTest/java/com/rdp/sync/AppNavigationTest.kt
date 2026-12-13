// SPDX-License-Identifier: MIT
package com.rdp.sync

import androidx.compose.ui.semantics.SemanticsActions
import androidx.compose.ui.test.assertIsDisplayed
import androidx.compose.ui.test.doubleClick
import androidx.compose.ui.test.junit4.createAndroidComposeRule
import androidx.compose.ui.test.onAllNodesWithText
import androidx.compose.ui.test.onNodeWithContentDescription
import androidx.compose.ui.test.onNodeWithText
import androidx.compose.ui.test.performClick
import androidx.compose.ui.test.performTouchInput
import androidx.test.ext.junit.runners.AndroidJUnit4
import com.rdp.sync.data.Device
import com.rdp.sync.database.DeviceDatabase
import com.rdp.sync.repository.DeviceRepository
import com.rdp.sync.ui.MainActivity
import java.util.UUID
import kotlinx.coroutines.runBlocking
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith

@RunWith(AndroidJUnit4::class)
class AppNavigationTest {
    @get:Rule val compose = createAndroidComposeRule<MainActivity>()

    private fun button(label: Int) = compose.onNodeWithContentDescription(compose.activity.getString(label))

    private fun backAction(label: Int) =
        requireNotNull(button(label).fetchSemanticsNode().config[SemanticsActions.OnClick].action)

    @Test fun repeatedSshBackKeepsHomeUsable() {
        button(R.string.ssh_hosts_title).performClick()
        // Dispatch both taps before Compose can dispose the exiting toolbar.
        button(R.string.ssh_hosts_back).performTouchInput { doubleClick() }
        button(R.string.ssh_hosts_title).assertIsDisplayed().performClick()
        button(R.string.ssh_hosts_back).assertIsDisplayed()
        val activity = compose.activity
        compose.runOnIdle { activity.onBackPressedDispatcher.onBackPressed() }
        button(R.string.ssh_hosts_title).assertIsDisplayed()
    }

    @Test fun oldBackCallbackCannotCloseAnotherVisitToTheSameRoute() {
        button(R.string.ssh_hosts_title).performClick()
        val oldBack = backAction(R.string.ssh_hosts_back)
        button(R.string.ssh_hosts_back).performClick()
        button(R.string.ssh_hosts_title).performClick()
        compose.runOnIdle { oldBack() }
        button(R.string.ssh_hosts_back).assertIsDisplayed()
    }

    @Test fun repeatedEditorBackReturnsToDetailsBeforeHome() {
        val repository = DeviceRepository(DeviceDatabase.getDatabase(compose.activity.applicationContext))
        val device = Device(name = "Nav-${UUID.randomUUID()}", host = "test.invalid", username = "", password = "")
        val id = runBlocking { repository.insertDevice(device) }
        try {
            compose.waitUntil(10_000) { compose.onAllNodesWithText(device.name).fetchSemanticsNodes().size == 1 }
            compose.onNodeWithText(device.name).performClick()
            button(R.string.edit).performClick()
            // The detail toolbar has its own Back button at the same coordinates.
            // Replay the editor action itself even when animations are disabled.
            val editorBack = backAction(R.string.back)
            compose.runOnIdle {
                editorBack()
                editorBack()
            }
            button(R.string.edit).assertIsDisplayed()
            button(R.string.back).performTouchInput { doubleClick() }
            button(R.string.ssh_hosts_title).assertIsDisplayed()
        } finally {
            runBlocking { repository.deleteDevice(device.copy(id = id)) }
        }
    }
}

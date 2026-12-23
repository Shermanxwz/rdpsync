// SPDX-License-Identifier: MIT
package com.rdp.sync

import androidx.compose.ui.semantics.SemanticsProperties
import androidx.compose.ui.test.ExperimentalTestApi
import androidx.compose.ui.test.assertIsDisplayed
import androidx.compose.ui.test.assertIsNotEnabled
import androidx.compose.ui.test.hasContentDescription
import androidx.compose.ui.test.hasTestTag
import androidx.compose.ui.test.junit4.createAndroidComposeRule
import androidx.compose.ui.test.onAllNodesWithTag
import androidx.compose.ui.test.onAllNodesWithText
import androidx.compose.ui.test.onNodeWithContentDescription
import androidx.compose.ui.test.onNodeWithTag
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
        val first = VncProfile(name = "First screen", host = "127.0.0.1")
        val next = VncProfile(name = "Second screen", host = "127.0.0.1", port = 5901,
            targetOs = "ios", tags = listOf("lab,west", "rotation"))
        val secret = UUID.randomUUID().toString()
        store.edit(store.snapshot().profiles) { it.upsert(first, null).upsert(next, secret) }
        fun awaitText(name: String) = compose.waitUntil(10_000) {
            compose.onAllNodesWithText(name).fetchSemanticsNodes().size == 1
        }
        try {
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
            compose.onNodeWithTag("vnc_card_" + next.id).performClick()
            awaitText(compose.activity.getString(R.string.vnc_connect))
            button(R.string.edit).performClick()
            compose.waitUntil(10_000) { compose.onAllNodesWithTag("vnc_name").fetchSemanticsNodes().size == 1 }
            compose.onNodeWithTag("vnc_host").assertIsNotEnabled()
            compose.onNodeWithTag("vnc_name").performTextReplacement("Updated screen")
            compose.onNodeWithTag("vnc_save").performClick()
            awaitText(compose.activity.getString(R.string.vnc_connect))
            awaitText("Updated screen")
            val state = store.snapshot()
            check(state.profiles.first() == next.copy(name = "Updated screen", sortOrder = 0))
            check(state.passwords[next.id] == secret)
        } finally {
            store.edit(store.snapshot().profiles) { state ->
                state.update(state.profiles.filterNot { it.id == first.id || it.id == next.id })
            }
        }
    }
}

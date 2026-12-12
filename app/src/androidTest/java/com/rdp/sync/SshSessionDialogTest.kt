// SPDX-License-Identifier: MIT
package com.rdp.sync

import android.graphics.Rect
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.ui.Modifier
import androidx.compose.ui.layout.onGloballyPositioned
import androidx.compose.ui.layout.positionInRoot
import androidx.compose.ui.platform.LocalView
import androidx.compose.ui.test.junit4.createComposeRule
import androidx.test.ext.junit.runners.AndroidJUnit4
import com.rdp.sync.ui.screens.SshSessionDialog
import kotlin.math.roundToInt
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith

@RunWith(AndroidJUnit4::class)
class SshSessionDialogTest {
    @get:Rule val compose = createComposeRule()

    @Test fun sessionContentFitsTheVisibleWindow() {
        // A node can be "displayed" even when only a sliver of the send button is visible.
        // Compare the full client area in screen coordinates against the OS window frame.
        var frame: Pair<Rect, Rect>? = null
        compose.setContent {
            SshSessionDialog(onClose = {}) {
                val view = LocalView.current
                Box(Modifier.fillMaxSize().onGloballyPositioned { layout ->
                    val origin = IntArray(2).also(view::getLocationOnScreen)
                    val offset = layout.positionInRoot()
                    val x = origin[0] + offset.x.roundToInt()
                    val y = origin[1] + offset.y.roundToInt()
                    val content = Rect(x, y, x + layout.size.width, y + layout.size.height)
                    frame = Rect().also(view::getWindowVisibleDisplayFrame) to content
                })
            }
        }
        compose.runOnIdle {
            val (visible, content) = checkNotNull(frame)
            assertTrue("Empty SSH content area", !content.isEmpty)
            assertTrue("SSH content $content extends beyond $visible", visible.contains(content))
        }
    }
}

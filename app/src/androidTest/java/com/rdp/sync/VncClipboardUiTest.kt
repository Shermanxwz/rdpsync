// SPDX-License-Identifier: MIT
package com.rdp.sync

import android.content.ClipData
import android.content.ClipboardManager
import androidx.activity.ComponentActivity
import androidx.compose.material3.Text
import androidx.compose.runtime.CompositionLocalProvider
import androidx.compose.runtime.mutableStateOf
import androidx.compose.ui.test.junit4.createAndroidComposeRule
import androidx.compose.ui.window.Dialog
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.LifecycleOwner
import androidx.lifecycle.LifecycleRegistry
import androidx.lifecycle.compose.LocalLifecycleOwner
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import com.rdp.sync.ui.vnc.SyncVncClipboard
import com.rdp.sync.ui.vnc.VncClipboardGuard
import java.util.concurrent.CopyOnWriteArrayList
import org.junit.Assume.assumeTrue
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith

@RunWith(AndroidJUnit4::class)
class VncClipboardUiTest {
    @get:Rule val compose = createAndroidComposeRule<ComponentActivity>()

    @Test fun foregroundClipboardRequiresResumeAndWindowFocus() {
        // Write only to a disposable emulator. Never read or restore a developer's clipboard.
        assumeTrue(InstrumentationRegistry.getArguments().getString("disposableClipboard") == "true")
        val clipboard = requireNotNull(compose.activity.getSystemService(ClipboardManager::class.java))
        val window = compose.activity.window.decorView
        val owner = object : LifecycleOwner {
            override val lifecycle = LifecycleRegistry(this)
        }
        val guard = VncClipboardGuard()
        val enabled = mutableStateOf(false)
        val covered = mutableStateOf(false)
        val sent = CopyOnWriteArrayList<String>()
        fun copy(text: String) = clipboard.setPrimaryClip(ClipData.newPlainText("VNC", text))
        fun awaitCount(count: Int) = compose.waitUntil(10_000) { sent.size >= count }
        compose.setContent {
            CompositionLocalProvider(LocalLifecycleOwner provides owner) {
                SyncVncClipboard(clipboard, enabled.value, guard) { sent.add(it) }
            }
            // A real dialog owns focus while the underlying session stays resumed.
            if (covered.value) Dialog(onDismissRequest = {}) { Text("Files") }
        }
        compose.waitUntil(10_000) { window.hasWindowFocus() }
        compose.runOnIdle {
            owner.lifecycle.currentState = Lifecycle.State.RESUMED
            copy("initial")
            enabled.value = true
        }
        awaitCount(1)
        compose.runOnIdle {
            owner.lifecycle.currentState = Lifecycle.State.STARTED
            copy("恢复")
        }
        compose.mainClock.advanceTimeBy(300)
        compose.runOnIdle {
            check(sent.size == 1)
            owner.lifecycle.currentState = Lifecycle.State.RESUMED
        }
        awaitCount(2)
        compose.runOnIdle { covered.value = true }
        compose.waitUntil(10_000) { !window.hasWindowFocus() }
        compose.runOnIdle { copy("focus") }
        compose.mainClock.advanceTimeBy(300)
        compose.runOnIdle {
            check(sent.size == 2)
            covered.value = false
        }
        awaitCount(3)
        compose.runOnIdle { guard.remote("remote"); copy("remote") }
        compose.mainClock.advanceTimeBy(300)
        compose.runOnIdle { copy("local") }
        awaitCount(4)
        compose.runOnIdle { enabled.value = false }
        compose.runOnIdle { copy("disabled") }
        compose.mainClock.advanceTimeBy(300)
        compose.runOnIdle {
            check(sent == listOf("initial", "恢复", "focus", "local"))
            owner.lifecycle.currentState = Lifecycle.State.DESTROYED
        }
    }
}

// SPDX-License-Identifier: MIT
package com.rdp.sync.ui.vnc

import android.content.ClipboardManager
import android.view.ViewTreeObserver
import androidx.compose.runtime.*
import androidx.compose.ui.platform.LocalView
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.LifecycleEventObserver
import androidx.lifecycle.compose.LocalLifecycleOwner
import com.rdp.sync.vnc.CLIPBOARD_LIMIT
import kotlinx.coroutines.Job
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch

internal class VncClipboardGuard {
    @Volatile var lastSyncedText: String? = null
        private set

    fun remote(value: String) { lastSyncedText = value }

    fun local(value: String?): String? {
        if (value.isNullOrEmpty() || value == lastSyncedText || value.length > CLIPBOARD_LIMIT) return null
        // Extended text includes CRLF line endings and a terminating zero.
        val text = value.substringBefore('\u0000').replace("\r\n", "\n").replace('\r', '\n')
        if (text.isEmpty() || text.toByteArray().size + text.count { it == '\n' } + 1 > CLIPBOARD_LIMIT) return null
        lastSyncedText = value
        return value
    }
}

internal fun ClipboardManager?.vncText(): String? = runCatching {
    this?.primaryClip?.takeIf { it.itemCount > 0 }?.getItemAt(0)?.text
        ?.takeIf { it.length <= CLIPBOARD_LIMIT }?.toString()
}.getOrNull()

/** Android allows a foreground clipboard read only after the window has regained focus. */
@Composable
internal fun SyncVncClipboard(
    clipboard: ClipboardManager?, enabled: Boolean, guard: VncClipboardGuard, send: (String) -> Unit,
) {
    if (!enabled || clipboard == null) return
    val host = LocalView.current
    val lifecycle = LocalLifecycleOwner.current.lifecycle
    val scope = rememberCoroutineScope()
    val sendLatest by rememberUpdatedState(send)
    DisposableEffect(clipboard, host, lifecycle, guard) {
        var settle: Job? = null
        fun checkClipboard() {
            if (host.hasWindowFocus() && lifecycle.currentState.isAtLeast(Lifecycle.State.RESUMED)) {
                guard.local(clipboard.vncText())?.let { sendLatest(it) }
            }
        }
        fun onForeground() {
            settle?.cancel()
            settle = scope.launch { delay(120); checkClipboard() }
        }
        val listener = ClipboardManager.OnPrimaryClipChangedListener { checkClipboard() }
        val resume = LifecycleEventObserver { _, event ->
            if (event == Lifecycle.Event.ON_RESUME) onForeground()
        }
        val focus = ViewTreeObserver.OnWindowFocusChangeListener { focused -> if (focused) onForeground() }
        val tree = host.viewTreeObserver
        clipboard.addPrimaryClipChangedListener(listener)
        lifecycle.addObserver(resume)
        tree.addOnWindowFocusChangeListener(focus)
        onForeground()
        onDispose {
            settle?.cancel()
            clipboard.removePrimaryClipChangedListener(listener)
            lifecycle.removeObserver(resume)
            if (tree.isAlive) tree.removeOnWindowFocusChangeListener(focus)
        }
    }
}

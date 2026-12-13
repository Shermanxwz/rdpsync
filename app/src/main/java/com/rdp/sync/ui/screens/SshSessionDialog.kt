// SPDX-License-Identifier: MIT
package com.rdp.sync.ui.screens

import android.os.Build
import android.view.WindowManager.LayoutParams
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.imePadding
import androidx.compose.foundation.layout.navigationBarsPadding
import androidx.compose.foundation.layout.statusBarsPadding
import androidx.compose.material3.Surface
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.LocalView
import androidx.compose.ui.window.Dialog
import androidx.compose.ui.window.DialogProperties
import androidx.compose.ui.window.DialogWindowProvider
import androidx.compose.ui.window.SecureFlagPolicy
import androidx.core.view.WindowInsetsControllerCompat

private val TermiusCanvasBg = Color(0xFF0E1320)

@Composable
internal fun SshSessionDialog(
    onClose: () -> Unit,
    forceDarkCanvas: Boolean = true,
    content: @Composable () -> Unit,
) {
    Dialog(
        onDismissRequest = onClose,
        properties = DialogProperties(
            dismissOnClickOutside = false,
            usePlatformDefaultWidth = false,
            securePolicy = SecureFlagPolicy.Inherit,
            decorFitsSystemWindows = false,
        ),
    ) {
        // Compose 1.7 measures a custom-width dialog against the entire display, which
        // can be taller than its actual window on Android 15. Let the window size it.
        val window = (LocalView.current.parent as? DialogWindowProvider)?.window
        LaunchedEffect(window, forceDarkCanvas) {
            window?.let { win ->
                win.setLayout(LayoutParams.MATCH_PARENT, LayoutParams.MATCH_PARENT)
                @Suppress("DEPRECATION")
                win.setSoftInputMode(
                    if (Build.VERSION.SDK_INT >= 31) LayoutParams.SOFT_INPUT_ADJUST_NOTHING
                    else LayoutParams.SOFT_INPUT_ADJUST_RESIZE,
                )
                if (forceDarkCanvas) {
                    @Suppress("DEPRECATION")
                    win.statusBarColor = 0xFF0E1320.toInt()
                    @Suppress("DEPRECATION")
                    win.navigationBarColor = 0xFF161B28.toInt()
                    WindowInsetsControllerCompat(win, win.decorView).apply {
                        isAppearanceLightStatusBars = false
                        isAppearanceLightNavigationBars = false
                    }
                }
            }
        }
        val bg = if (forceDarkCanvas) TermiusCanvasBg else androidx.compose.material3.MaterialTheme.colorScheme.background
        Surface(Modifier.fillMaxSize(), color = bg) {
            Box(
                Modifier
                    .fillMaxSize()
                    .background(bg)
                    .statusBarsPadding()
                    .navigationBarsPadding()
                    .imePadding(),
            ) {
                content()
            }
        }
    }
}

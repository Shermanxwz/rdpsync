package com.rdp.sync.ui.rdp

import android.app.Activity
import android.content.Context
import android.content.ContextWrapper
import android.os.Build
import android.view.ViewTreeObserver
import android.view.WindowManager
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.remember
import androidx.compose.ui.platform.LocalContext
import androidx.core.view.ViewCompat
import androidx.core.view.WindowCompat
import androidx.core.view.WindowInsetsCompat
import androidx.core.view.WindowInsetsControllerCompat

/** Session-only immersive ownership; leaving the screen restores its predecessor. */
@Composable
internal fun SessionSystemBars(fullscreen: Boolean, darkBackdrop: Boolean = true) {
    val activity = LocalContext.current.activity() ?: return
    val window = activity.window
    val decor = window.decorView
    val controller = remember(window) { WindowCompat.getInsetsController(window, decor) }
    val original = remember(window) {
        val insets = ViewCompat.getRootWindowInsets(decor)
        val visibility = SessionInsetPolicy.barVisibility(Build.VERSION.SDK_INT, decor.windowSystemUiVisibility,
            insets?.isVisible(WindowInsetsCompat.Type.statusBars()) ?: true,
            insets?.isVisible(WindowInsetsCompat.Type.navigationBars()) ?: true)
        val cutoutMode = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.P) window.attributes.layoutInDisplayCutoutMode else 0
        OriginalBars(visibility.first, visibility.second,
            insets?.isVisible(WindowInsetsCompat.Type.captionBar()) ?: false, controller.systemBarsBehavior, cutoutMode,
            controller.isAppearanceLightStatusBars, controller.isAppearanceLightNavigationBars)
    }
    DisposableEffect(window) {
        onDispose {
            controller.systemBarsBehavior = original.behavior
            controller.isAppearanceLightStatusBars = original.lightStatusBars
            controller.isAppearanceLightNavigationBars = original.lightNavigationBars
            if (original.status) controller.show(WindowInsetsCompat.Type.statusBars())
            else controller.hide(WindowInsetsCompat.Type.statusBars())
            if (original.navigation) controller.show(WindowInsetsCompat.Type.navigationBars())
            else controller.hide(WindowInsetsCompat.Type.navigationBars())
            if (original.caption) controller.show(WindowInsetsCompat.Type.captionBar())
            else controller.hide(WindowInsetsCompat.Type.captionBar())
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.P && window.attributes.layoutInDisplayCutoutMode != original.cutoutMode) {
                window.attributes = window.attributes.apply { layoutInDisplayCutoutMode = original.cutoutMode }
            }
        }
    }
    DisposableEffect(window, fullscreen, darkBackdrop) {
        fun applyMode() {
            if (darkBackdrop) {
                // Keep system bar clock/icons crisp light on the dark session canvas even in light OS theme.
                controller.isAppearanceLightStatusBars = false
                controller.isAppearanceLightNavigationBars = false
            }
            if (fullscreen) {
                if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.P) {
                    val targetCutout = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
                        WindowManager.LayoutParams.LAYOUT_IN_DISPLAY_CUTOUT_MODE_ALWAYS
                    } else {
                        WindowManager.LayoutParams.LAYOUT_IN_DISPLAY_CUTOUT_MODE_SHORT_EDGES
                    }
                    if (window.attributes.layoutInDisplayCutoutMode != targetCutout) {
                        window.attributes = window.attributes.apply { layoutInDisplayCutoutMode = targetCutout }
                    }
                }
                controller.systemBarsBehavior = WindowInsetsControllerCompat.BEHAVIOR_SHOW_TRANSIENT_BARS_BY_SWIPE
                controller.hide(WindowInsetsCompat.Type.systemBars())
            } else {
                if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.P && window.attributes.layoutInDisplayCutoutMode != original.cutoutMode) {
                    window.attributes = window.attributes.apply { layoutInDisplayCutoutMode = original.cutoutMode }
                }
                controller.systemBarsBehavior = original.behavior
                controller.show(WindowInsetsCompat.Type.systemBars())
            }
        }
        applyMode()
        // Dialogs and app switching may restore bars. No insets listener is replaced,
        // and ordinary edge swipes still reveal Android's transient navigation.
        val listener = ViewTreeObserver.OnWindowFocusChangeListener { focused -> if (focused) applyMode() }
        decor.viewTreeObserver.addOnWindowFocusChangeListener(listener)
        onDispose { if (decor.viewTreeObserver.isAlive) decor.viewTreeObserver.removeOnWindowFocusChangeListener(listener) }
    }
}

private data class OriginalBars(
    val status: Boolean,
    val navigation: Boolean,
    val caption: Boolean,
    val behavior: Int,
    val cutoutMode: Int,
    val lightStatusBars: Boolean,
    val lightNavigationBars: Boolean
)

private tailrec fun Context.activity(): Activity? = when (this) {
    is Activity -> this
    is ContextWrapper -> if (baseContext !== this) baseContext.activity() else null
    else -> null
}

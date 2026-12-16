// SPDX-License-Identifier: MIT
package com.rdp.sync.ui.scrcpy

import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.BoxWithConstraints
import androidx.compose.foundation.layout.BoxWithConstraintsScope
import androidx.compose.foundation.layout.ExperimentalLayoutApi
import androidx.compose.foundation.layout.WindowInsets
import androidx.compose.foundation.layout.displayCutout
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.ime
import androidx.compose.foundation.layout.imePadding
import androidx.compose.foundation.layout.navigationBarsIgnoringVisibility
import androidx.compose.foundation.layout.offset
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.systemBarsIgnoringVisibility
import androidx.compose.foundation.layout.union
import androidx.compose.foundation.layout.windowInsetsPadding
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clipToBounds
import androidx.compose.ui.layout.onSizeChanged
import androidx.compose.ui.unit.IntOffset
import androidx.compose.ui.unit.dp
import kotlin.math.roundToInt

/** The surface is centered in the viewport. Only move an actually covered caret. */
internal fun keyboardPanPx(
    viewportHeight: Int,
    surfaceHeight: Int,
    coveredHeight: Int,
    focusFraction: Float?,
    clearance: Int,
): Int {
    if (focusFraction == null || !focusFraction.isFinite() || coveredHeight <= 0 ||
        viewportHeight <= 0 || surfaceHeight <= 0) return 0
    val visibleBottom = (viewportHeight - coveredHeight).coerceAtLeast(0)
    val target = (viewportHeight - surfaceHeight) / 2 +
        (surfaceHeight * focusFraction.coerceIn(0f, 1f)).roundToInt()
    if (target <= visibleBottom) return 0
    return (target - visibleBottom + clearance).coerceAtMost(target.coerceAtLeast(0))
}

/**
 * Reserve the same dock from first layout through reconnect. The IME only moves the
 * dock and, when necessary, the already sized surface. Its animated insets must never
 * become new_display sizes. AndroidView maps touches in the translated local space.
 */
@OptIn(ExperimentalLayoutApi::class)
@Composable
internal fun ScrcpySessionFrame(
    typing: Boolean,
    focusFraction: Float?,
    onViewport: (Int, Int) -> Unit,
    modifier: Modifier = Modifier,
    edgeToEdge: Boolean = false,
    dock: @Composable () -> Unit,
    content: @Composable BoxWithConstraintsScope.(Modifier) -> Unit,
) {
    val nav = WindowInsets.navigationBarsIgnoringVisibility
    val safeOuter = WindowInsets.systemBarsIgnoringVisibility.union(WindowInsets.displayCutout)
    val outerInsets = if (edgeToEdge) nav else safeOuter
    val ime = WindowInsets.ime
    val dockHeight = 56.dp
    var viewportHeight by remember { mutableIntStateOf(0) }
    var surfaceHeight by remember { mutableIntStateOf(0) }
    Box(modifier.fillMaxSize().windowInsetsPadding(outerInsets)) {
        BoxWithConstraints(
            Modifier.fillMaxSize().padding(bottom = dockHeight).clipToBounds()
                .onSizeChanged {
                    viewportHeight = it.height
                    onViewport(it.width, it.height)
                },
        ) {
            content(
                Modifier.onSizeChanged { surfaceHeight = it.height }.offset {
                    val covered = if (typing) ime.getBottom(this) - nav.getBottom(this) else 0
                    IntOffset(0, -keyboardPanPx(viewportHeight, surfaceHeight, covered, focusFraction, 18.dp.roundToPx()))
                }
            )
        }
        Box(Modifier.align(Alignment.BottomCenter).imePadding().height(dockHeight)) { dock() }
    }
}

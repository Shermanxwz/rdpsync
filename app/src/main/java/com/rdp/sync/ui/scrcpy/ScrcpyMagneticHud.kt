// SPDX-License-Identifier: MIT
package com.rdp.sync.ui.scrcpy

import androidx.compose.animation.AnimatedVisibility
import androidx.compose.animation.fadeIn
import androidx.compose.animation.fadeOut
import androidx.compose.animation.scaleIn
import androidx.compose.animation.scaleOut
import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.gestures.detectDragGestures
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.offset
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.ArrowBack
import androidx.compose.material.icons.filled.Apps
import androidx.compose.material.icons.filled.AspectRatio
import androidx.compose.material.icons.filled.CallEnd
import androidx.compose.material.icons.filled.CameraAlt
import androidx.compose.material.icons.filled.Close
import androidx.compose.material.icons.filled.FiberManualRecord
import androidx.compose.material.icons.filled.FlashlightOff
import androidx.compose.material.icons.filled.FlashlightOn
import androidx.compose.material.icons.filled.FolderOpen
import androidx.compose.material.icons.filled.Home
import androidx.compose.material.icons.filled.Keyboard
import androidx.compose.material.icons.filled.Notifications
import androidx.compose.material.icons.filled.PhoneAndroid
import androidx.compose.material.icons.filled.PowerSettingsNew
import androidx.compose.material.icons.filled.ScreenLockPortrait
import androidx.compose.material.icons.filled.ScreenRotation
import androidx.compose.material.icons.filled.Smartphone
import androidx.compose.material.icons.filled.Speed
import androidx.compose.material.icons.filled.Stop
import androidx.compose.material.icons.filled.ViewCarousel
import androidx.compose.material.icons.automirrored.filled.VolumeOff
import androidx.compose.material.icons.automirrored.filled.VolumeUp
import androidx.compose.material.icons.filled.ZoomIn
import androidx.compose.material.icons.filled.ZoomOut
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableFloatStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.vector.ImageVector
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.IntOffset
import androidx.compose.ui.unit.dp
import com.rdp.sync.R
import com.rdp.sync.network.scrcpy.ScrcpyDisplayScaleMode
import kotlin.math.roundToInt

data class ScrcpyHudActions(
    val onBackKey: () -> Unit = {},
    val onHomeKey: () -> Unit = {},
    val onRecentsKey: () -> Unit = {},
    val onPowerKey: () -> Unit = {},
    val onNotifications: () -> Unit = {},
    val onToggleIme: () -> Unit = {},
    val onOpenFiles: () -> Unit = {},
    val onOpenApps: () -> Unit = {},
    val onScreenshot: () -> Unit = {},
    val onToggleRecord: () -> Unit = {},
    val onToggleDisplayPower: () -> Unit = {},
    val onRotate: () -> Unit = {},
    val onToggleMute: () -> Unit = {},
    val onToggleScaleMode: () -> Unit = {},
    val onToggleStats: () -> Unit = {},
    val onDisconnect: () -> Unit = {},
    val onToggleTorch: () -> Unit = {},
    val onZoomIn: () -> Unit = {},
    val onZoomOut: () -> Unit = {},
    val onSwitchToScreen: () -> Unit = {},
)

/**
 * Magnetic edge capsule + 24dp frosted-glass 3-row HUD for Scrcpy remote phone sessions.
 * Matches RdpSync's Dark/Light palette with high-craft icon rhythm and zero clutter.
 */
@Composable
fun ScrcpyMagneticHud(
    expanded: Boolean,
    onExpandedChange: (Boolean) -> Unit,
    deviceName: String,
    isCameraMode: Boolean,
    isRecording: Boolean,
    recordingSeconds: Long,
    isMuted: Boolean,
    displayPowerOn: Boolean,
    torchEnabled: Boolean,
    scaleMode: ScrcpyDisplayScaleMode,
    showStats: Boolean,
    actions: ScrcpyHudActions,
    modifier: Modifier = Modifier,
) {
    var capsuleOffsetY by remember { mutableFloatStateOf(0f) }

    Box(modifier = modifier) {
        // Collapsed magnetic edge capsule
        AnimatedVisibility(
            visible = !expanded,
            enter = fadeIn() + scaleIn(),
            exit = fadeOut() + scaleOut(),
            modifier = Modifier
                .align(Alignment.CenterEnd)
                .offset { IntOffset(0, capsuleOffsetY.roundToInt()) }
                .padding(end = 6.dp),
        ) {
            Surface(
                shape = RoundedCornerShape(topStart = 20.dp, bottomStart = 20.dp, topEnd = 8.dp, bottomEnd = 8.dp),
                color = Color(0xCC172226),
                border = BorderStroke(1.dp, Color(0x407DDBC9)),
                shadowElevation = 6.dp,
                modifier = Modifier
                    .pointerInput(Unit) {
                        detectDragGestures { change, dragAmount ->
                            change.consume()
                            capsuleOffsetY = (capsuleOffsetY + dragAmount.y).coerceIn(-280f, 280f)
                        }
                    }
                    .clickable { onExpandedChange(true) },
            ) {
                Column(
                    modifier = Modifier.padding(horizontal = 8.dp, vertical = 14.dp),
                    horizontalAlignment = Alignment.CenterHorizontally,
                    verticalArrangement = Arrangement.spacedBy(6.dp),
                ) {
                    if (isRecording) {
                        Box(
                            modifier = Modifier
                                .size(8.dp)
                                .clip(CircleShape)
                                .background(Color(0xFFFF5449)),
                        )
                    }
                    Icon(
                        imageVector = Icons.Default.Smartphone,
                        contentDescription = deviceName,
                        tint = Color(0xFF7DDBC9),
                        modifier = Modifier.size(18.dp),
                    )
                }
            }
        }

        // Expanded 3-row frosted-glass HUD
        AnimatedVisibility(
            visible = expanded,
            enter = fadeIn() + scaleIn(initialScale = 0.94f),
            exit = fadeOut() + scaleOut(targetScale = 0.94f),
            modifier = Modifier
                .align(Alignment.BottomCenter)
                .padding(horizontal = 14.dp, vertical = 18.dp),
        ) {
            Surface(
                shape = RoundedCornerShape(24.dp),
                color = Color(0xE6141E22),
                contentColor = Color(0xFFEAF3F5),
                border = BorderStroke(1.dp, Color(0x389AB4BA)),
                shadowElevation = 14.dp,
                modifier = Modifier
                    .widthIn(max = 520.dp)
                    .fillMaxWidth(),
            ) {
                Column(
                    modifier = Modifier.padding(horizontal = 14.dp, vertical = 12.dp),
                    verticalArrangement = Arrangement.spacedBy(10.dp),
                ) {
                    // Header row: device name + live recording badge + close
                    Row(
                        modifier = Modifier.fillMaxWidth(),
                        verticalAlignment = Alignment.CenterVertically,
                        horizontalArrangement = Arrangement.SpaceBetween,
                    ) {
                        Row(
                            verticalAlignment = Alignment.CenterVertically,
                            horizontalArrangement = Arrangement.spacedBy(8.dp),
                            modifier = Modifier.weight(1f),
                        ) {
                            Icon(
                                Icons.Default.Smartphone,
                                contentDescription = null,
                                tint = Color(0xFF7DDBC9),
                                modifier = Modifier.size(16.dp),
                            )
                            Text(
                                text = deviceName,
                                style = MaterialTheme.typography.labelLarge,
                                color = Color(0xFFEAF3F5),
                                maxLines = 1,
                                overflow = TextOverflow.Ellipsis,
                                modifier = Modifier.weight(1f, fill = false),
                            )
                            if (isRecording) {
                                Surface(
                                    shape = CircleShape,
                                    color = Color(0x33FF5449),
                                    border = BorderStroke(1.dp, Color(0x88FF5449)),
                                ) {
                                    Row(
                                        modifier = Modifier.padding(horizontal = 8.dp, vertical = 2.dp),
                                        verticalAlignment = Alignment.CenterVertically,
                                        horizontalArrangement = Arrangement.spacedBy(4.dp),
                                    ) {
                                        Box(
                                            modifier = Modifier
                                                .size(6.dp)
                                                .clip(CircleShape)
                                                .background(Color(0xFFFF5449)),
                                        )
                                        Text(
                                            text = formatDuration(recordingSeconds),
                                            style = MaterialTheme.typography.labelSmall,
                                            color = Color(0xFFFFB4AB),
                                            maxLines = 1,
                                            softWrap = false,
                                        )
                                    }
                                }
                            }
                        }
                        Row(
                            verticalAlignment = Alignment.CenterVertically,
                            horizontalArrangement = Arrangement.spacedBy(2.dp),
                        ) {
                            IconButton(
                                onClick = actions.onToggleStats,
                                modifier = Modifier.size(30.dp),
                            ) {
                                Icon(
                                    Icons.Default.Speed,
                                    contentDescription = stringResource(R.string.scrcpy_hud_stats),
                                    tint = if (showStats) Color(0xFF7DDBC9) else Color(0xFFAABBC0),
                                    modifier = Modifier.size(18.dp),
                                )
                            }
                            IconButton(
                                onClick = { onExpandedChange(false) },
                                modifier = Modifier.size(30.dp),
                            ) {
                                Icon(
                                    Icons.Default.Close,
                                    contentDescription = null,
                                    tint = Color(0xFFAABBC0),
                                    modifier = Modifier.size(18.dp),
                                )
                            }
                        }
                    }

                    HorizontalDivider(color = Color(0x269AB4BA))

                    // Row 1: Navigation keys (or Camera controls when in Camera mode)
                    if (isCameraMode) {
                        Row(
                            modifier = Modifier.fillMaxWidth(),
                            horizontalArrangement = Arrangement.SpaceBetween,
                        ) {
                            HudTile(
                                icon = if (torchEnabled) Icons.Default.FlashlightOn else Icons.Default.FlashlightOff,
                                label = stringResource(R.string.scrcpy_hud_torch),
                                active = torchEnabled,
                                onClick = actions.onToggleTorch,
                                modifier = Modifier.weight(1f),
                            )
                            HudTile(
                                icon = Icons.Default.ZoomIn,
                                label = stringResource(R.string.scrcpy_hud_zoom_in),
                                onClick = actions.onZoomIn,
                                modifier = Modifier.weight(1f),
                            )
                            HudTile(
                                icon = Icons.Default.ZoomOut,
                                label = stringResource(R.string.scrcpy_hud_zoom_out),
                                onClick = actions.onZoomOut,
                                modifier = Modifier.weight(1f),
                            )
                            HudTile(
                                icon = Icons.Default.PhoneAndroid,
                                label = stringResource(R.string.scrcpy_hud_to_screen),
                                onClick = actions.onSwitchToScreen,
                                modifier = Modifier.weight(1f),
                            )
                            HudTile(
                                icon = Icons.Default.CameraAlt,
                                label = stringResource(R.string.scrcpy_hud_screenshot),
                                onClick = actions.onScreenshot,
                                modifier = Modifier.weight(1f),
                            )
                        }
                    } else {
                        Row(
                            modifier = Modifier.fillMaxWidth(),
                            horizontalArrangement = Arrangement.SpaceBetween,
                        ) {
                            HudTile(
                                icon = Icons.AutoMirrored.Filled.ArrowBack,
                                label = stringResource(R.string.scrcpy_hud_back),
                                onClick = actions.onBackKey,
                                modifier = Modifier.weight(1f),
                            )
                            HudTile(
                                icon = Icons.Default.Home,
                                label = stringResource(R.string.scrcpy_hud_home),
                                onClick = actions.onHomeKey,
                                modifier = Modifier.weight(1f),
                            )
                            HudTile(
                                icon = Icons.Default.ViewCarousel,
                                label = stringResource(R.string.scrcpy_hud_recents),
                                onClick = actions.onRecentsKey,
                                modifier = Modifier.weight(1f),
                            )
                            HudTile(
                                icon = Icons.Default.PowerSettingsNew,
                                label = stringResource(R.string.scrcpy_hud_power),
                                onClick = actions.onPowerKey,
                                modifier = Modifier.weight(1f),
                            )
                            HudTile(
                                icon = Icons.Default.Notifications,
                                label = stringResource(R.string.scrcpy_hud_notifications),
                                onClick = actions.onNotifications,
                                modifier = Modifier.weight(1f),
                            )
                        }
                    }

                    // Row 2: Tools (IME, Files, Apps, Shot, Record)
                    Row(
                        modifier = Modifier.fillMaxWidth(),
                        horizontalArrangement = Arrangement.SpaceBetween,
                    ) {
                        HudTile(
                            icon = Icons.Default.Keyboard,
                            label = stringResource(R.string.scrcpy_hud_keyboard),
                            onClick = actions.onToggleIme,
                            modifier = Modifier.weight(1f),
                        )
                        HudTile(
                            icon = Icons.Default.FolderOpen,
                            label = stringResource(R.string.scrcpy_hud_files),
                            onClick = actions.onOpenFiles,
                            modifier = Modifier.weight(1f),
                        )
                        HudTile(
                            icon = Icons.Default.Apps,
                            label = stringResource(R.string.scrcpy_hud_apps),
                            onClick = actions.onOpenApps,
                            modifier = Modifier.weight(1f),
                        )
                        HudTile(
                            icon = Icons.Default.CameraAlt,
                            label = stringResource(R.string.scrcpy_hud_screenshot),
                            onClick = actions.onScreenshot,
                            modifier = Modifier.weight(1f),
                        )
                        HudTile(
                            icon = if (isRecording) Icons.Default.Stop else Icons.Default.FiberManualRecord,
                            label = stringResource(
                                if (isRecording) R.string.scrcpy_hud_recording_stop else R.string.scrcpy_hud_record
                            ),
                            danger = isRecording,
                            onClick = actions.onToggleRecord,
                            modifier = Modifier.weight(1f),
                        )
                    }

                    // Row 3: Stream & Session (ScreenOff, Rotate, Mute, Fit/Fill, Disconnect)
                    Row(
                        modifier = Modifier.fillMaxWidth(),
                        horizontalArrangement = Arrangement.SpaceBetween,
                    ) {
                        HudTile(
                            icon = Icons.Default.ScreenLockPortrait,
                            label = stringResource(if (displayPowerOn) R.string.scrcpy_hud_screen_off else R.string.scrcpy_hud_screen_on),
                            active = !displayPowerOn,
                            onClick = actions.onToggleDisplayPower,
                            modifier = Modifier.weight(1f),
                        )
                        HudTile(
                            icon = Icons.Default.ScreenRotation,
                            label = stringResource(R.string.scrcpy_hud_rotate),
                            onClick = actions.onRotate,
                            modifier = Modifier.weight(1f),
                        )
                        HudTile(
                            icon = if (isMuted) Icons.AutoMirrored.Filled.VolumeOff else Icons.AutoMirrored.Filled.VolumeUp,
                            label = stringResource(if (isMuted) R.string.scrcpy_hud_unmute else R.string.scrcpy_hud_mute),
                            active = isMuted,
                            onClick = actions.onToggleMute,
                            modifier = Modifier.weight(1f),
                        )
                        HudTile(
                            icon = Icons.Default.AspectRatio,
                            label = stringResource(
                                if (scaleMode == ScrcpyDisplayScaleMode.FIT) R.string.scrcpy_hud_scale_fit else R.string.scrcpy_hud_scale_fill
                            ),
                            onClick = actions.onToggleScaleMode,
                            modifier = Modifier.weight(1f),
                        )
                        HudTile(
                            icon = Icons.Default.CallEnd,
                            label = stringResource(R.string.scrcpy_hud_disconnect),
                            danger = true,
                            onClick = actions.onDisconnect,
                            modifier = Modifier.weight(1f),
                        )
                    }
                }
            }
        }
    }
}

@Composable
private fun HudTile(
    icon: ImageVector,
    label: String,
    active: Boolean = false,
    danger: Boolean = false,
    onClick: () -> Unit,
    modifier: Modifier = Modifier,
) {
    val bg = when {
        danger -> Color(0x33FF5449)
        active -> Color(0x307DDBC9)
        else -> Color.Transparent
    }
    val tint = when {
        danger -> Color(0xFFFF8A80)
        active -> Color(0xFF7DDBC9)
        else -> Color(0xFFD8E6EA)
    }
    Column(
        modifier = modifier
            .clip(RoundedCornerShape(14.dp))
            .background(bg)
            .clickable(onClick = onClick)
            .padding(vertical = 7.dp, horizontal = 2.dp),
        horizontalAlignment = Alignment.CenterHorizontally,
        verticalArrangement = Arrangement.spacedBy(3.dp),
    ) {
        Icon(imageVector = icon, contentDescription = label, tint = tint, modifier = Modifier.size(19.dp))
        Text(
            text = label,
            style = MaterialTheme.typography.labelSmall,
            color = tint,
            maxLines = 1,
            overflow = TextOverflow.Ellipsis,
        )
    }
}

private fun formatDuration(seconds: Long): String {
    val m = seconds / 60
    val s = seconds % 60
    return "%02d:%02d".format(m, s)
}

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
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.navigationBarsPadding
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.ArrowBack
import androidx.compose.material.icons.automirrored.filled.VolumeOff
import androidx.compose.material.icons.automirrored.filled.VolumeUp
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
import androidx.compose.material.icons.filled.Lock
import androidx.compose.material.icons.filled.Notifications
import androidx.compose.material.icons.filled.PhoneAndroid
import androidx.compose.material.icons.filled.ScreenLockPortrait
import androidx.compose.material.icons.filled.ScreenRotation
import androidx.compose.material.icons.filled.Smartphone
import androidx.compose.material.icons.filled.Speed
import androidx.compose.material.icons.filled.Stop
import androidx.compose.material.icons.filled.Tune
import androidx.compose.material.icons.filled.ViewCarousel
import androidx.compose.material.icons.filled.ZoomIn
import androidx.compose.material.icons.filled.ZoomOut
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.vector.ImageVector
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import com.rdp.sync.R
import com.rdp.sync.network.scrcpy.ScrcpyDisplayScaleMode

data class ScrcpyHudActions(
    val onBackKey: () -> Unit = {},
    val onHomeKey: () -> Unit = {},
    val onRecentsKey: () -> Unit = {},
    val onPowerKey: () -> Unit = {},
    val onNotifications: () -> Unit = {},
    val onToggleIme: () -> Unit = {},
    val onToggleLocalImeTakeover: () -> Unit = {},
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
 * Minimalist persistent obsidian bottom navigation dock placed cleanly OUTSIDE the remote video viewport:
 * Back · Home · Recents · Direct Local Keyboard · Tools HUD.
 */
@Composable
fun ScrcpyBottomNavBar(
    keyboardActive: Boolean,
    hudExpanded: Boolean,
    isRecording: Boolean,
    onBackKey: () -> Unit,
    onHomeKey: () -> Unit,
    onRecentsKey: () -> Unit,
    onToggleKeyboard: () -> Unit,
    onToggleTools: () -> Unit,
    modifier: Modifier = Modifier,
) {
    Surface(
        color = Color(0xFF0E1519),
        border = BorderStroke(0.75.dp, Color(0x289AB4BA)),
        modifier = modifier.fillMaxWidth(),
    ) {
        Row(
            modifier = Modifier
                .fillMaxWidth()
                .navigationBarsPadding()
                .padding(horizontal = 8.dp, vertical = 4.dp),
            horizontalArrangement = Arrangement.SpaceEvenly,
            verticalAlignment = Alignment.CenterVertically,
        ) {
            BottomNavItem(
                icon = Icons.AutoMirrored.Filled.ArrowBack,
                label = stringResource(R.string.scrcpy_hud_back),
                onClick = onBackKey,
                modifier = Modifier.weight(1f),
            )
            BottomNavItem(
                icon = Icons.Default.Home,
                label = stringResource(R.string.scrcpy_hud_home),
                onClick = onHomeKey,
                modifier = Modifier.weight(1f),
            )
            BottomNavItem(
                icon = Icons.Default.ViewCarousel,
                label = stringResource(R.string.scrcpy_hud_recents),
                onClick = onRecentsKey,
                modifier = Modifier.weight(1f),
            )
            BottomNavItem(
                icon = Icons.Default.Keyboard,
                label = stringResource(R.string.scrcpy_hud_keyboard),
                active = keyboardActive,
                onClick = onToggleKeyboard,
                modifier = Modifier.weight(1f),
            )
            BottomNavItem(
                icon = Icons.Default.Tune,
                label = stringResource(R.string.scrcpy_hud_tools),
                active = hudExpanded,
                badgeDot = isRecording,
                onClick = onToggleTools,
                modifier = Modifier.weight(1f),
            )
        }
    }
}

@Composable
private fun BottomNavItem(
    icon: ImageVector,
    label: String,
    active: Boolean = false,
    badgeDot: Boolean = false,
    onClick: () -> Unit,
    modifier: Modifier = Modifier,
) {
    val tint = if (active) Color(0xFF7DDBC9) else Color(0xFFC5D6DA)
    val bg = if (active) Color(0x267DDBC9) else Color.Transparent
    Column(
        modifier = modifier
            .clip(RoundedCornerShape(12.dp))
            .background(bg)
            .clickable(onClick = onClick)
            .padding(vertical = 5.dp, horizontal = 2.dp),
        horizontalAlignment = Alignment.CenterHorizontally,
        verticalArrangement = Arrangement.spacedBy(2.dp),
    ) {
        Box {
            Icon(
                imageVector = icon,
                contentDescription = label,
                tint = tint,
                modifier = Modifier.size(19.dp),
            )
            if (badgeDot) {
                Box(
                    modifier = Modifier
                        .align(Alignment.TopEnd)
                        .size(6.dp)
                        .clip(CircleShape)
                        .background(Color(0xFFFF5449)),
                )
            }
        }
        Text(
            text = label,
            style = MaterialTheme.typography.labelSmall,
            color = tint,
            maxLines = 1,
            softWrap = false,
            overflow = TextOverflow.Ellipsis,
        )
    }
}

/**
 * Streamlined 24dp frosted-glass tools HUD for Scrcpy remote phone sessions.
 * High-frequency navigation & keyboard live permanently in `ScrcpyBottomNavBar`, keeping this HUD
 * airy, symmetrical (5x2 grid + bottom Local-IME-Takeover & Disconnect pill row), and completely unambiguous.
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
    localImeTakeover: Boolean,
    scaleMode: ScrcpyDisplayScaleMode,
    showStats: Boolean,
    actions: ScrcpyHudActions,
    modifier: Modifier = Modifier,
) {
    Box(modifier = modifier) {
        AnimatedVisibility(
            visible = expanded,
            enter = fadeIn() + scaleIn(initialScale = 0.94f),
            exit = fadeOut() + scaleOut(targetScale = 0.94f),
            modifier = Modifier
                .align(Alignment.BottomCenter)
                .padding(horizontal = 12.dp, vertical = 10.dp),
        ) {
            Surface(
                shape = RoundedCornerShape(22.dp),
                color = Color(0xEB141E22),
                contentColor = Color(0xFFEAF3F5),
                border = BorderStroke(1.dp, Color(0x389AB4BA)),
                shadowElevation = 14.dp,
                modifier = Modifier
                    .widthIn(max = 520.dp)
                    .fillMaxWidth(),
            ) {
                Column(
                    modifier = Modifier.padding(horizontal = 12.dp, vertical = 11.dp),
                    verticalArrangement = Arrangement.spacedBy(9.dp),
                ) {
                    // Header row: device name + clickable recording timer chip + stats + close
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
                                    color = Color(0x33F59E0B),
                                    border = BorderStroke(1.dp, Color(0x99F59E0B)),
                                    modifier = Modifier
                                        .clip(CircleShape)
                                        .clickable(onClick = actions.onToggleRecord),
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
                                            color = Color(0xFFFDE68A),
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

                    // Row 1: Camera controls OR Primary Tools (Files, Apps, Shot, Record/StopRec, Mute)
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
                                highlightAmber = isRecording,
                                onClick = actions.onToggleRecord,
                                modifier = Modifier.weight(1f),
                            )
                            HudTile(
                                icon = if (isMuted) Icons.AutoMirrored.Filled.VolumeOff else Icons.AutoMirrored.Filled.VolumeUp,
                                label = stringResource(if (isMuted) R.string.scrcpy_hud_unmute else R.string.scrcpy_hud_mute),
                                active = isMuted,
                                onClick = actions.onToggleMute,
                                modifier = Modifier.weight(1f),
                            )
                        }
                    }

                    // Row 2: Device controls (Lock, Blank Physical Screen, Rotate, Fit/Fill, Notifications)
                    Row(
                        modifier = Modifier.fillMaxWidth(),
                        horizontalArrangement = Arrangement.SpaceBetween,
                    ) {
                        HudTile(
                            icon = Icons.Default.Lock,
                            label = stringResource(R.string.scrcpy_hud_power),
                            onClick = actions.onPowerKey,
                            modifier = Modifier.weight(1f),
                        )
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
                            icon = Icons.Default.AspectRatio,
                            label = stringResource(
                                if (scaleMode == ScrcpyDisplayScaleMode.FIT) R.string.scrcpy_hud_scale_fit else R.string.scrcpy_hud_scale_fill
                            ),
                            onClick = actions.onToggleScaleMode,
                            modifier = Modifier.weight(1f),
                        )
                        HudTile(
                            icon = Icons.Default.Notifications,
                            label = stringResource(R.string.scrcpy_hud_notifications),
                            onClick = actions.onNotifications,
                            modifier = Modifier.weight(1f),
                        )
                    }

                    HorizontalDivider(color = Color(0x209AB4BA))

                    // Bottom bar: Global Local IME Takeover pill + Unambiguous Disconnect pill
                    Row(
                        modifier = Modifier.fillMaxWidth(),
                        horizontalArrangement = Arrangement.spacedBy(8.dp),
                        verticalAlignment = Alignment.CenterVertically,
                    ) {
                        Surface(
                            shape = RoundedCornerShape(12.dp),
                            color = if (localImeTakeover) Color(0x2B7DDBC9) else Color(0x1C9AB4BA),
                            border = BorderStroke(
                                1.dp,
                                if (localImeTakeover) Color(0x667DDBC9) else Color(0x339AB4BA),
                            ),
                            modifier = Modifier
                                .weight(1f)
                                .clip(RoundedCornerShape(12.dp))
                                .clickable(onClick = actions.onToggleLocalImeTakeover),
                        ) {
                            Row(
                                modifier = Modifier.padding(horizontal = 10.dp, vertical = 8.dp),
                                verticalAlignment = Alignment.CenterVertically,
                                horizontalArrangement = Arrangement.Center,
                            ) {
                                Icon(
                                    imageVector = Icons.Default.Keyboard,
                                    contentDescription = null,
                                    tint = if (localImeTakeover) Color(0xFF7DDBC9) else Color(0xFFAABBC0),
                                    modifier = Modifier.size(16.dp),
                                )
                                Text(
                                    text = stringResource(
                                        if (localImeTakeover) R.string.scrcpy_hud_local_ime_on else R.string.scrcpy_hud_local_ime_off
                                    ),
                                    style = MaterialTheme.typography.labelMedium,
                                    fontWeight = FontWeight.Medium,
                                    color = if (localImeTakeover) Color(0xFF7DDBC9) else Color(0xFFC5D6DA),
                                    maxLines = 1,
                                    softWrap = false,
                                    overflow = TextOverflow.Ellipsis,
                                    modifier = Modifier.padding(start = 6.dp),
                                )
                            }
                        }

                        Surface(
                            shape = RoundedCornerShape(12.dp),
                            color = Color(0x30FF5449),
                            border = BorderStroke(1.dp, Color(0x66FF5449)),
                            modifier = Modifier
                                .clip(RoundedCornerShape(12.dp))
                                .clickable(onClick = actions.onDisconnect),
                        ) {
                            Row(
                                modifier = Modifier.padding(horizontal = 12.dp, vertical = 8.dp),
                                verticalAlignment = Alignment.CenterVertically,
                                horizontalArrangement = Arrangement.spacedBy(5.dp),
                            ) {
                                Icon(
                                    imageVector = Icons.Default.CallEnd,
                                    contentDescription = null,
                                    tint = Color(0xFFFF8A80),
                                    modifier = Modifier.size(16.dp),
                                )
                                Text(
                                    text = stringResource(R.string.scrcpy_hud_disconnect),
                                    style = MaterialTheme.typography.labelMedium,
                                    fontWeight = FontWeight.SemiBold,
                                    color = Color(0xFFFF8A80),
                                    maxLines = 1,
                                    softWrap = false,
                                )
                            }
                        }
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
    highlightAmber: Boolean = false,
    onClick: () -> Unit,
    modifier: Modifier = Modifier,
) {
    val bg = when {
        highlightAmber -> Color(0x2EF59E0B)
        active -> Color(0x307DDBC9)
        else -> Color.Transparent
    }
    val tint = when {
        highlightAmber -> Color(0xFFFDE68A)
        active -> Color(0xFF7DDBC9)
        else -> Color(0xFFD8E6EA)
    }
    Column(
        modifier = modifier
            .clip(RoundedCornerShape(12.dp))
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
            softWrap = false,
            overflow = TextOverflow.Ellipsis,
        )
    }
}

private fun formatDuration(seconds: Long): String {
    val m = seconds / 60
    val s = seconds % 60
    return "%02d:%02d".format(m, s)
}

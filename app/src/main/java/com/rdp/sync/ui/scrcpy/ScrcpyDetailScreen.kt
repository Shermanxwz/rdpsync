// SPDX-License-Identifier: MIT
package com.rdp.sync.ui.scrcpy

import androidx.compose.animation.AnimatedVisibility
import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.ArrowBack
import androidx.compose.material.icons.filled.Edit
import androidx.compose.material.icons.filled.ExpandLess
import androidx.compose.material.icons.filled.ExpandMore
import androidx.compose.material.icons.filled.FolderOpen
import androidx.compose.material.icons.filled.PlayArrow
import androidx.compose.material.icons.filled.Videocam
import androidx.compose.material3.Button
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Scaffold
import androidx.compose.material3.SegmentedButton
import androidx.compose.material3.SegmentedButtonDefaults
import androidx.compose.material3.SingleChoiceSegmentedButtonRow
import androidx.compose.material3.Surface
import androidx.compose.material3.Switch
import androidx.compose.material3.Text
import androidx.compose.material3.TopAppBar
import androidx.compose.material3.TopAppBarDefaults
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import com.rdp.sync.R
import com.rdp.sync.network.scrcpy.LocalScrcpyProfiles
import com.rdp.sync.network.scrcpy.ScrcpyAudioSource
import com.rdp.sync.network.scrcpy.ScrcpyCameraFacing
import com.rdp.sync.network.scrcpy.ScrcpyInputMode
import com.rdp.sync.network.scrcpy.ScrcpyProfile
import com.rdp.sync.network.scrcpy.ScrcpyQualityPreset
import com.rdp.sync.network.scrcpy.ScrcpyVideoSource
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext

@Composable
fun ScrcpyDetailRoute(
    profileId: String,
    onBack: () -> Unit,
    onEdit: () -> Unit,
    onConnect: () -> Unit,
) {
    val context = LocalContext.current
    val scope = rememberCoroutineScope()
    val store = remember(context) { LocalScrcpyProfiles(context) }
    var profile by remember { mutableStateOf<ScrcpyProfile?>(null) }

    LaunchedEffect(profileId) {
        profile = withContext(Dispatchers.IO) { store.getById(profileId) }
    }

    val current = profile ?: return
    ScrcpyDetailScreen(
        profile = current,
        onBack = onBack,
        onEdit = onEdit,
        onConnect = onConnect,
        onUpdateProfile = { updated ->
            profile = updated
            scope.launch(Dispatchers.IO) {
                store.saveProfile(updated)
            }
        },
    )
}

@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun ScrcpyDetailScreen(
    profile: ScrcpyProfile,
    onBack: () -> Unit,
    onEdit: () -> Unit,
    onConnect: () -> Unit,
    onUpdateProfile: (ScrcpyProfile) -> Unit,
    modifier: Modifier = Modifier,
) {
    var toolsExpanded by remember { mutableStateOf(false) }

    Scaffold(
        modifier = modifier.fillMaxSize(),
        containerColor = MaterialTheme.colorScheme.background,
        topBar = {
            TopAppBar(
                colors = TopAppBarDefaults.topAppBarColors(
                    containerColor = MaterialTheme.colorScheme.background,
                ),
                navigationIcon = {
                    IconButton(onClick = onBack) {
                        Icon(Icons.AutoMirrored.Filled.ArrowBack, contentDescription = null)
                    }
                },
                title = {
                    Text(
                        text = profile.name,
                        style = MaterialTheme.typography.titleLarge,
                        maxLines = 1,
                        overflow = TextOverflow.Ellipsis,
                    )
                },
                actions = {
                    IconButton(onClick = onEdit) {
                        Icon(
                            Icons.Default.Edit,
                            contentDescription = stringResource(R.string.scrcpy_edit_device),
                        )
                    }
                },
            )
        },
    ) { padding ->
        Box(
            modifier = Modifier
                .fillMaxSize()
                .padding(padding),
            contentAlignment = Alignment.TopCenter,
        ) {
            LazyColumn(
                modifier = Modifier
                    .widthIn(max = 720.dp)
                    .fillMaxSize(),
                contentPadding = PaddingValues(horizontal = 20.dp, vertical = 12.dp),
                verticalArrangement = Arrangement.spacedBy(16.dp),
            ) {
                item(key = "connect-primary") {
                    val isCamera = profile.videoSource == ScrcpyVideoSource.CAMERA
                    Button(
                        onClick = onConnect,
                        shape = CircleShape,
                        modifier = Modifier
                            .fillMaxWidth()
                            .height(52.dp),
                    ) {
                        Icon(
                            imageVector = if (isCamera) Icons.Default.Videocam else Icons.Default.PlayArrow,
                            contentDescription = null,
                            modifier = Modifier.size(20.dp),
                        )
                        Spacer(Modifier.width(8.dp))
                        Text(
                            text = stringResource(if (isCamera) R.string.scrcpy_connect_camera else R.string.scrcpy_connect_phone),
                            style = MaterialTheme.typography.labelLarge,
                        )
                    }
                }

                item(key = "av-control-card") {
                    Surface(
                        shape = RoundedCornerShape(22.dp),
                        color = MaterialTheme.colorScheme.surfaceContainerLow,
                        border = BorderStroke(1.dp, MaterialTheme.colorScheme.outlineVariant.copy(alpha = 0.55f)),
                        modifier = Modifier.fillMaxWidth(),
                    ) {
                        Column(
                            modifier = Modifier.padding(18.dp),
                            verticalArrangement = Arrangement.spacedBy(14.dp),
                        ) {
                            Text(
                                text = stringResource(R.string.scrcpy_card_av_control),
                                style = MaterialTheme.typography.titleMedium,
                            )

                            // Video source: Screen / Camera
                            SegmentedRowSection(label = stringResource(R.string.scrcpy_label_video_source)) {
                                SingleChoiceSegmentedButtonRow(modifier = Modifier.fillMaxWidth()) {
                                    SegmentedButton(
                                        selected = profile.videoSource == ScrcpyVideoSource.DISPLAY,
                                        onClick = { onUpdateProfile(profile.copy(videoSource = ScrcpyVideoSource.DISPLAY)) },
                                        shape = SegmentedButtonDefaults.itemShape(0, 2),
                                    ) { Text(stringResource(R.string.scrcpy_source_display)) }
                                    SegmentedButton(
                                        selected = profile.videoSource == ScrcpyVideoSource.CAMERA,
                                        onClick = { onUpdateProfile(profile.copy(videoSource = ScrcpyVideoSource.CAMERA)) },
                                        shape = SegmentedButtonDefaults.itemShape(1, 2),
                                    ) { Text(stringResource(R.string.scrcpy_source_camera)) }
                                }
                            }

                            if (profile.videoSource == ScrcpyVideoSource.CAMERA) {
                                SegmentedRowSection(label = stringResource(R.string.scrcpy_camera_facing_label)) {
                                    SingleChoiceSegmentedButtonRow(modifier = Modifier.fillMaxWidth()) {
                                        SegmentedButton(
                                            selected = profile.cameraFacing == ScrcpyCameraFacing.BACK,
                                            onClick = { onUpdateProfile(profile.copy(cameraFacing = ScrcpyCameraFacing.BACK)) },
                                            shape = SegmentedButtonDefaults.itemShape(0, 2),
                                        ) { Text(stringResource(R.string.scrcpy_camera_back)) }
                                        SegmentedButton(
                                            selected = profile.cameraFacing == ScrcpyCameraFacing.FRONT,
                                            onClick = { onUpdateProfile(profile.copy(cameraFacing = ScrcpyCameraFacing.FRONT)) },
                                            shape = SegmentedButtonDefaults.itemShape(1, 2),
                                        ) { Text(stringResource(R.string.scrcpy_camera_front)) }
                                    }
                                }
                            }

                            // Quality preset: 2x2 capsule grid (Smart Auto / Fast 720p / Balanced 1080p / Original)
                            SegmentedRowSection(label = stringResource(R.string.scrcpy_label_quality)) {
                                val qualityRows = listOf(
                                    listOf(
                                        ScrcpyQualityPreset.AUTO to R.string.scrcpy_quality_auto,
                                        ScrcpyQualityPreset.FAST_720P to R.string.scrcpy_quality_720p,
                                    ),
                                    listOf(
                                        ScrcpyQualityPreset.BALANCED_1080P to R.string.scrcpy_quality_1080p,
                                        ScrcpyQualityPreset.ORIGINAL to R.string.scrcpy_quality_original,
                                    ),
                                )
                                Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
                                    qualityRows.forEach { rowItems ->
                                        Row(
                                            modifier = Modifier.fillMaxWidth(),
                                            horizontalArrangement = Arrangement.spacedBy(10.dp),
                                        ) {
                                            rowItems.forEach { (preset, labelRes) ->
                                                val selected = profile.qualityPreset == preset
                                                Surface(
                                                    shape = RoundedCornerShape(14.dp),
                                                    color = if (selected) {
                                                        MaterialTheme.colorScheme.primaryContainer
                                                    } else {
                                                        MaterialTheme.colorScheme.surfaceContainerHigh
                                                    },
                                                    border = BorderStroke(
                                                        1.dp,
                                                        if (selected) {
                                                            MaterialTheme.colorScheme.primary
                                                        } else {
                                                            MaterialTheme.colorScheme.outlineVariant.copy(alpha = 0.6f)
                                                        },
                                                    ),
                                                    modifier = Modifier
                                                        .weight(1f)
                                                        .clickable { onUpdateProfile(profile.copy(qualityPreset = preset)) },
                                                ) {
                                                    Box(
                                                        modifier = Modifier
                                                            .fillMaxWidth()
                                                            .padding(horizontal = 10.dp, vertical = 11.dp),
                                                        contentAlignment = Alignment.Center,
                                                    ) {
                                                        Text(
                                                            text = stringResource(labelRes),
                                                            style = MaterialTheme.typography.labelLarge,
                                                            fontWeight = if (selected) FontWeight.SemiBold else FontWeight.Normal,
                                                            color = if (selected) {
                                                                MaterialTheme.colorScheme.onPrimaryContainer
                                                            } else {
                                                                MaterialTheme.colorScheme.onSurface
                                                            },
                                                            maxLines = 1,
                                                            overflow = TextOverflow.Ellipsis,
                                                        )
                                                    }
                                                }
                                            }
                                        }
                                    }
                                    if (profile.qualityPreset == ScrcpyQualityPreset.CUSTOM) {
                                        Text(
                                            text = stringResource(
                                                R.string.scrcpy_quality_custom_summary,
                                                profile.maxFps,
                                                (profile.videoBitRate / 1_000_000).coerceAtLeast(1),
                                            ),
                                            style = MaterialTheme.typography.bodySmall,
                                            color = MaterialTheme.colorScheme.primary,
                                        )
                                    }
                                }
                            }

                            // Audio: 2x2 capsule grid (Device audio / Dual output / Device mic / Muted)
                            SegmentedRowSection(label = stringResource(R.string.scrcpy_label_audio)) {
                                val currentAudioIdx = when {
                                    !profile.audioEnabled -> 3
                                    profile.audioSource == ScrcpyAudioSource.MIC -> 2
                                    profile.audioDup -> 1
                                    else -> 0
                                }
                                val audioRows = listOf(
                                    listOf(0 to R.string.scrcpy_audio_output, 1 to R.string.scrcpy_audio_dup),
                                    listOf(2 to R.string.scrcpy_audio_mic, 3 to R.string.scrcpy_audio_mute),
                                )
                                Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
                                    audioRows.forEach { rowItems ->
                                        Row(
                                            modifier = Modifier.fillMaxWidth(),
                                            horizontalArrangement = Arrangement.spacedBy(10.dp),
                                        ) {
                                            rowItems.forEach { (idx, labelRes) ->
                                                val selected = currentAudioIdx == idx
                                                Surface(
                                                    shape = RoundedCornerShape(14.dp),
                                                    color = if (selected) {
                                                        MaterialTheme.colorScheme.primaryContainer
                                                    } else {
                                                        MaterialTheme.colorScheme.surfaceContainerHigh
                                                    },
                                                    border = BorderStroke(
                                                        1.dp,
                                                        if (selected) {
                                                            MaterialTheme.colorScheme.primary
                                                        } else {
                                                            MaterialTheme.colorScheme.outlineVariant.copy(alpha = 0.6f)
                                                        },
                                                    ),
                                                    modifier = Modifier
                                                        .weight(1f)
                                                        .clickable {
                                                            val updated = when (idx) {
                                                                0 -> profile.copy(audioEnabled = true, audioSource = ScrcpyAudioSource.OUTPUT, audioDup = false)
                                                                1 -> profile.copy(audioEnabled = true, audioSource = ScrcpyAudioSource.PLAYBACK, audioDup = true)
                                                                2 -> profile.copy(audioEnabled = true, audioSource = ScrcpyAudioSource.MIC, audioDup = false)
                                                                else -> profile.copy(audioEnabled = false, audioDup = false)
                                                            }
                                                            onUpdateProfile(updated)
                                                        },
                                                ) {
                                                    Box(
                                                        modifier = Modifier
                                                            .fillMaxWidth()
                                                            .padding(horizontal = 10.dp, vertical = 11.dp),
                                                        contentAlignment = Alignment.Center,
                                                    ) {
                                                        Text(
                                                            text = stringResource(labelRes),
                                                            style = MaterialTheme.typography.labelLarge,
                                                            fontWeight = if (selected) FontWeight.SemiBold else FontWeight.Normal,
                                                            color = if (selected) {
                                                                MaterialTheme.colorScheme.onPrimaryContainer
                                                            } else {
                                                                MaterialTheme.colorScheme.onSurface
                                                            },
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

                            if (profile.videoSource == ScrcpyVideoSource.DISPLAY) {
                                HorizontalDivider(color = MaterialTheme.colorScheme.outlineVariant.copy(alpha = 0.5f))

                                DetailSwitchRow(
                                    label = stringResource(R.string.scrcpy_toggle_local_ime),
                                    checked = profile.localImeTakeover,
                                    onCheckedChange = { onUpdateProfile(profile.copy(localImeTakeover = it)) },
                                )
                                DetailSwitchRow(
                                    label = stringResource(R.string.scrcpy_toggle_clipboard),
                                    checked = profile.clipboardAutosync,
                                    onCheckedChange = { onUpdateProfile(profile.copy(clipboardAutosync = it)) },
                                )
                                DetailSwitchRow(
                                    label = stringResource(R.string.scrcpy_toggle_stay_awake),
                                    checked = profile.stayAwake,
                                    onCheckedChange = { onUpdateProfile(profile.copy(stayAwake = it)) },
                                )
                                DetailSwitchRow(
                                    label = stringResource(R.string.scrcpy_toggle_turn_screen_off),
                                    checked = profile.turnScreenOff,
                                    onCheckedChange = { onUpdateProfile(profile.copy(turnScreenOff = it)) },
                                )
                                DetailSwitchRow(
                                    label = stringResource(R.string.scrcpy_toggle_adaptive_resolution),
                                    checked = profile.adaptiveResolution,
                                    onCheckedChange = { onUpdateProfile(profile.copy(adaptiveResolution = it)) },
                                )
                                DetailSwitchRow(
                                    label = stringResource(R.string.scrcpy_toggle_virtual_display),
                                    checked = profile.newDisplayEnabled,
                                    onCheckedChange = { onUpdateProfile(profile.copy(newDisplayEnabled = it)) },
                                )
                                DetailSwitchRow(
                                    label = stringResource(R.string.scrcpy_toggle_uhid),
                                    checked = profile.inputMode == ScrcpyInputMode.UHID,
                                    onCheckedChange = { enabled ->
                                        onUpdateProfile(
                                            profile.copy(inputMode = if (enabled) ScrcpyInputMode.UHID else ScrcpyInputMode.INJECT)
                                        )
                                    },
                                )
                                DetailSwitchRow(
                                    label = stringResource(R.string.scrcpy_toggle_show_touches),
                                    checked = profile.showTouches,
                                    onCheckedChange = { onUpdateProfile(profile.copy(showTouches = it)) },
                                )
                                DetailSwitchRow(
                                    label = stringResource(R.string.scrcpy_toggle_power_off_close),
                                    checked = profile.powerOffOnClose,
                                    onCheckedChange = { onUpdateProfile(profile.copy(powerOffOnClose = it)) },
                                )
                            }
                        }
                    }
                }

                item(key = "tools-section") {
                    Surface(
                        shape = RoundedCornerShape(20.dp),
                        color = MaterialTheme.colorScheme.surfaceContainerLow,
                        border = BorderStroke(1.dp, MaterialTheme.colorScheme.outlineVariant.copy(alpha = 0.55f)),
                        modifier = Modifier.fillMaxWidth(),
                    ) {
                        Column(modifier = Modifier.padding(16.dp)) {
                            Row(
                                modifier = Modifier
                                    .fillMaxWidth()
                                    .clickable { toolsExpanded = !toolsExpanded },
                                verticalAlignment = Alignment.CenterVertically,
                                horizontalArrangement = Arrangement.SpaceBetween,
                            ) {
                                Row(
                                    verticalAlignment = Alignment.CenterVertically,
                                    horizontalArrangement = Arrangement.spacedBy(10.dp),
                                ) {
                                    Icon(
                                        Icons.Default.FolderOpen,
                                        contentDescription = null,
                                        tint = MaterialTheme.colorScheme.primary,
                                        modifier = Modifier.size(20.dp),
                                    )
                                    Text(
                                        text = stringResource(R.string.scrcpy_tools_section),
                                        style = MaterialTheme.typography.titleSmall,
                                    )
                                }
                                Icon(
                                    if (toolsExpanded) Icons.Default.ExpandLess else Icons.Default.ExpandMore,
                                    contentDescription = null,
                                )
                            }
                            AnimatedVisibility(visible = toolsExpanded) {
                                Text(
                                    text = stringResource(R.string.scrcpy_tools_desc),
                                    style = MaterialTheme.typography.bodySmall,
                                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                                    modifier = Modifier.padding(top = 10.dp),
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
private fun SegmentedRowSection(
    label: String,
    content: @Composable () -> Unit,
) {
    Column(verticalArrangement = Arrangement.spacedBy(6.dp)) {
        Text(
            text = label,
            style = MaterialTheme.typography.labelMedium,
            color = MaterialTheme.colorScheme.onSurfaceVariant,
        )
        content()
    }
}

@Composable
private fun DetailSwitchRow(
    label: String,
    checked: Boolean,
    onCheckedChange: (Boolean) -> Unit,
) {
    Row(
        modifier = Modifier
            .fillMaxWidth()
            .clickable { onCheckedChange(!checked) }
            .padding(vertical = 2.dp),
        verticalAlignment = Alignment.CenterVertically,
        horizontalArrangement = Arrangement.SpaceBetween,
    ) {
        Text(
            text = label,
            style = MaterialTheme.typography.bodyMedium,
            modifier = Modifier.weight(1f),
        )
        Switch(checked = checked, onCheckedChange = onCheckedChange)
    }
}

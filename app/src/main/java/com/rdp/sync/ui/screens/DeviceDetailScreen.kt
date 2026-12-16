package com.rdp.sync.ui.screens

import android.Manifest
import android.os.Build
import androidx.activity.compose.LocalActivityResultRegistryOwner
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.selection.toggleable
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.ArrowBack
import androidx.compose.material.icons.filled.*
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.vector.ImageVector
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.semantics.selected
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.unit.dp
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.LifecycleEventObserver
import androidx.lifecycle.compose.LocalLifecycleOwner
import com.rdp.sync.R
import com.rdp.sync.data.Device
import com.rdp.sync.network.SharedDriveMode
import com.rdp.sync.storage.PhoneStorageAccess
import com.rdp.sync.storage.RdpAudioMode
import com.rdp.sync.storage.SessionExperiencePrefs
import com.rdp.sync.ui.components.*
import kotlinx.coroutines.launch

@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun DeviceDetailScreen(
    device: Device,
    onBack: () -> Unit,
    onEdit: () -> Unit,
    onConnect: () -> Unit,
    onDelete: () -> Unit,
    @Suppress("UNUSED_PARAMETER") onConnectWithSharedDrive: ((SharedDriveMode) -> Unit)? = null
) {
    val context = LocalContext.current
    val lifecycleOwner = LocalLifecycleOwner.current
    val scope = rememberCoroutineScope()
    val snackbarHostState = remember { SnackbarHostState() }

    var hasFileAccess by remember { mutableStateOf(PhoneStorageAccess.hasAllFilesAccess(context)) }
    var shareEnabled by remember { mutableStateOf(PhoneStorageAccess.isSharePhoneStorageEnabled(context)) }
    var pendingEnableAfterGrant by remember { mutableStateOf(false) }

    var clipboardSyncEnabled by remember { mutableStateOf(SessionExperiencePrefs.isClipboardSyncEnabled(context)) }
    var audioMode by remember { mutableStateOf(SessionExperiencePrefs.getAudioMode(context)) }
    var hasMicAccess by remember { mutableStateOf(SessionExperiencePrefs.hasMicPermission(context)) }
    var micEnabled by remember { mutableStateOf(SessionExperiencePrefs.isMicRedirectEnabled(context)) }
    var hasCameraAccess by remember { mutableStateOf(SessionExperiencePrefs.hasCameraPermission(context)) }
    var cameraEnabled by remember { mutableStateOf(SessionExperiencePrefs.isCameraRedirectEnabled(context)) }
    var hardwareDecodeEnabled by remember { mutableStateOf(SessionExperiencePrefs.isHardwareDecodeEnabled(context)) }
    var rdpFullscreenEnabled by remember { mutableStateOf(SessionExperiencePrefs.isRdpFullscreenEnabled(context)) }
    var confirmDelete by remember { mutableStateOf(false) }

    val micDeniedMsg = stringResource(R.string.mic_permission_denied)
    val cameraDeniedMsg = stringResource(R.string.camera_permission_denied)

    val registryOwner = LocalActivityResultRegistryOwner.current
    val legacyPermissionLauncher = if (registryOwner != null) {
        rememberLauncherForActivityResult(
            contract = ActivityResultContracts.RequestMultiplePermissions()
        ) { results ->
            val granted = results.values.all { it } || PhoneStorageAccess.hasAllFilesAccess(context)
            hasFileAccess = granted
            if (granted && pendingEnableAfterGrant) {
                shareEnabled = true
                PhoneStorageAccess.setSharePhoneStorageEnabled(context, true)
            }
            pendingEnableAfterGrant = false
        }
    } else null

    val micPermissionLauncher = if (registryOwner != null) {
        rememberLauncherForActivityResult(
            contract = ActivityResultContracts.RequestPermission()
        ) { granted ->
            hasMicAccess = granted || SessionExperiencePrefs.hasMicPermission(context)
            if (hasMicAccess) {
                micEnabled = true
                SessionExperiencePrefs.setMicRedirectEnabled(context, true)
            } else {
                micEnabled = false
                SessionExperiencePrefs.setMicRedirectEnabled(context, false)
                scope.launch { snackbarHostState.showSnackbar(micDeniedMsg) }
            }
        }
    } else null

    val cameraPermissionLauncher = if (registryOwner != null) {
        rememberLauncherForActivityResult(
            contract = ActivityResultContracts.RequestPermission()
        ) { granted ->
            hasCameraAccess = granted || SessionExperiencePrefs.hasCameraPermission(context)
            if (hasCameraAccess) {
                cameraEnabled = true
                SessionExperiencePrefs.setCameraRedirectEnabled(context, true)
            } else {
                cameraEnabled = false
                SessionExperiencePrefs.setCameraRedirectEnabled(context, false)
                scope.launch { snackbarHostState.showSnackbar(cameraDeniedMsg) }
            }
        }
    } else null

    DisposableEffect(lifecycleOwner, context) {
        val observer = LifecycleEventObserver { _, event ->
            if (event == Lifecycle.Event.ON_RESUME) {
                val granted = PhoneStorageAccess.hasAllFilesAccess(context)
                hasFileAccess = granted
                if (granted && pendingEnableAfterGrant) {
                    shareEnabled = true
                    PhoneStorageAccess.setSharePhoneStorageEnabled(context, true)
                    pendingEnableAfterGrant = false
                }
                hasMicAccess = SessionExperiencePrefs.hasMicPermission(context)
                hasCameraAccess = SessionExperiencePrefs.hasCameraPermission(context)
                clipboardSyncEnabled = SessionExperiencePrefs.isClipboardSyncEnabled(context)
                audioMode = SessionExperiencePrefs.getAudioMode(context)
                hardwareDecodeEnabled = SessionExperiencePrefs.isHardwareDecodeEnabled(context)
                rdpFullscreenEnabled = SessionExperiencePrefs.isRdpFullscreenEnabled(context)
            }
        }
        lifecycleOwner.lifecycle.addObserver(observer)
        onDispose { lifecycleOwner.lifecycle.removeObserver(observer) }
    }

    fun togglePhoneStorage(desired: Boolean) {
        if (!desired) {
            pendingEnableAfterGrant = false
            shareEnabled = false
            PhoneStorageAccess.setSharePhoneStorageEnabled(context, false)
            return
        }
        if (PhoneStorageAccess.hasAllFilesAccess(context)) {
            hasFileAccess = true
            shareEnabled = true
            PhoneStorageAccess.setSharePhoneStorageEnabled(context, true)
        } else {
            pendingEnableAfterGrant = true
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
                PhoneStorageAccess.openManageAllFilesSettings(context)
            } else {
                legacyPermissionLauncher?.launch(PhoneStorageAccess.legacyPermissions())
            }
        }
    }

    fun toggleMic(desired: Boolean) {
        if (!desired) {
            micEnabled = false
            SessionExperiencePrefs.setMicRedirectEnabled(context, false)
            return
        }
        if (SessionExperiencePrefs.hasMicPermission(context)) {
            hasMicAccess = true
            micEnabled = true
            SessionExperiencePrefs.setMicRedirectEnabled(context, true)
        } else if (micPermissionLauncher != null) {
            micPermissionLauncher.launch(Manifest.permission.RECORD_AUDIO)
        } else {
            micEnabled = false
            SessionExperiencePrefs.setMicRedirectEnabled(context, false)
            scope.launch { snackbarHostState.showSnackbar(micDeniedMsg) }
        }
    }

    fun toggleCamera(desired: Boolean) {
        if (!desired) {
            cameraEnabled = false
            SessionExperiencePrefs.setCameraRedirectEnabled(context, false)
            return
        }
        if (SessionExperiencePrefs.hasCameraPermission(context)) {
            hasCameraAccess = true
            cameraEnabled = true
            SessionExperiencePrefs.setCameraRedirectEnabled(context, true)
        } else if (cameraPermissionLauncher != null) {
            cameraPermissionLauncher.launch(Manifest.permission.CAMERA)
        } else {
            cameraEnabled = false
            SessionExperiencePrefs.setCameraRedirectEnabled(context, false)
            scope.launch { snackbarHostState.showSnackbar(cameraDeniedMsg) }
        }
    }

    val activeMountReady = shareEnabled && hasFileAccess
    val activeMicReady = micEnabled && hasMicAccess
    val activeCameraReady = cameraEnabled && hasCameraAccess

    Scaffold(
        topBar = {
            TopAppBar(
                title = { Text(stringResource(R.string.connection_title)) },
                navigationIcon = {
                    IconButton(onClick = onBack) {
                        Icon(Icons.AutoMirrored.Filled.ArrowBack, stringResource(R.string.back))
                    }
                },
                actions = {
                    IconButton(onClick = onEdit) {
                        Icon(Icons.Default.Edit, stringResource(R.string.edit))
                    }
                }
            )
        },
        snackbarHost = { SnackbarHost(snackbarHostState) }
    ) { insets ->
        Box(Modifier.fillMaxSize().padding(insets), contentAlignment = Alignment.TopCenter) {
            Column(
                Modifier
                    .widthIn(max = 560.dp)
                    .fillMaxSize()
                    .verticalScroll(rememberScrollState())
                    .padding(24.dp),
                verticalArrangement = Arrangement.spacedBy(20.dp)
            ) {
                ProductIcon(Icons.Default.Computer)
                Column(verticalArrangement = Arrangement.spacedBy(6.dp)) {
                    Text(device.name, style = MaterialTheme.typography.headlineMedium)
                    Text(
                        "${device.host}:${device.port}",
                        style = MaterialTheme.typography.bodyLarge,
                        color = MaterialTheme.colorScheme.onSurfaceVariant
                    )
                }
                if (device.credentialUnavailable) {
                    ProductNotice(
                        stringResource(
                            if (device.passwordFormat == 2) R.string.credential_missing_help
                            else R.string.credential_locked_help
                        ),
                        error = true
                    )
                }
                Button(
                    onClick = if (device.credentialUnavailable) onEdit else onConnect,
                    modifier = Modifier.fillMaxWidth().heightIn(min = 56.dp)
                ) {
                    Icon(if (device.credentialUnavailable) Icons.Default.Edit else Icons.Default.PlayArrow, null)
                    Spacer(Modifier.width(8.dp))
                    Text(stringResource(if (device.credentialUnavailable) R.string.edit_device else R.string.connect))
                }
                if (!device.credentialUnavailable) {
                    Card(
                        colors = CardDefaults.cardColors(containerColor = MaterialTheme.colorScheme.surfaceContainerLow),
                        shape = MaterialTheme.shapes.large,
                        modifier = Modifier.fillMaxWidth().testTag("remote_experience_card")
                    ) {
                        Column(
                            Modifier.fillMaxWidth().padding(horizontal = 20.dp, vertical = 18.dp),
                            verticalArrangement = Arrangement.spacedBy(12.dp)
                        ) {
                            Text(
                                stringResource(R.string.experience_section_title),
                                style = MaterialTheme.typography.titleMedium,
                                color = MaterialTheme.colorScheme.onSurface
                            )

                            // 1. Phone Storage Redirection (RDPDR)
                            ExperienceSwitchRow(
                                icon = Icons.Default.FolderShared,
                                title = stringResource(R.string.phone_storage_share_title),
                                subtitle = stringResource(
                                    if (activeMountReady) R.string.phone_storage_share_ready
                                    else R.string.phone_storage_share_desc
                                ),
                                checked = activeMountReady,
                                onCheckedChange = ::togglePhoneStorage,
                                tag = "toggle_phone_storage"
                            )
                            if (!hasFileAccess && shareEnabled) {
                                OutlinedButton(
                                    onClick = { togglePhoneStorage(true) },
                                    modifier = Modifier.fillMaxWidth().heightIn(min = 44.dp)
                                ) {
                                    Icon(Icons.Default.Security, contentDescription = null, modifier = Modifier.size(18.dp))
                                    Spacer(Modifier.width(8.dp))
                                    Text(stringResource(R.string.phone_storage_grant_action))
                                }
                            }

                            HorizontalDivider(thickness = 0.5.dp, color = MaterialTheme.colorScheme.outlineVariant)

                            // 2. Bidirectional Clipboard Sync (CLIPRDR)
                            ExperienceSwitchRow(
                                icon = Icons.Default.ContentPaste,
                                title = stringResource(R.string.clipboard_sync_title),
                                subtitle = stringResource(R.string.clipboard_sync_desc),
                                checked = clipboardSyncEnabled,
                                onCheckedChange = {
                                    clipboardSyncEnabled = it
                                    SessionExperiencePrefs.setClipboardSyncEnabled(context, it)
                                },
                                tag = "toggle_clipboard_sync"
                            )

                            HorizontalDivider(thickness = 0.5.dp, color = MaterialTheme.colorScheme.outlineVariant)

                            // 3. Remote Sound 3-Way Segmented Pill Selector (RDPSND)
                            Column(
                                Modifier.fillMaxWidth().padding(vertical = 4.dp),
                                verticalArrangement = Arrangement.spacedBy(10.dp)
                            ) {
                                Row(
                                    verticalAlignment = Alignment.CenterVertically,
                                    horizontalArrangement = Arrangement.spacedBy(12.dp)
                                ) {
                                    Icon(
                                        Icons.Default.VolumeUp,
                                        contentDescription = null,
                                        modifier = Modifier.size(20.dp),
                                        tint = if (audioMode != RdpAudioMode.MUTE) MaterialTheme.colorScheme.primary
                                        else MaterialTheme.colorScheme.onSurfaceVariant
                                    )
                                    Text(
                                        stringResource(R.string.remote_audio_title),
                                        style = MaterialTheme.typography.titleSmall
                                    )
                                }
                                AudioModeSegmentedPill(
                                    selected = audioMode,
                                    onSelect = { next ->
                                        audioMode = next
                                        SessionExperiencePrefs.setAudioMode(context, next)
                                    }
                                )
                            }

                            HorizontalDivider(thickness = 0.5.dp, color = MaterialTheme.colorScheme.outlineVariant)

                            // 4. Microphone Redirection (AUDIN)
                            ExperienceSwitchRow(
                                icon = Icons.Default.Mic,
                                title = stringResource(R.string.mic_redirect_title),
                                subtitle = stringResource(R.string.mic_redirect_desc),
                                checked = activeMicReady,
                                onCheckedChange = ::toggleMic,
                                tag = "toggle_mic_redirect"
                            )

                            HorizontalDivider(thickness = 0.5.dp, color = MaterialTheme.colorScheme.outlineVariant)

                            // 5. Camera Redirection (RDPECAM)
                            ExperienceSwitchRow(
                                icon = Icons.Default.Videocam,
                                title = stringResource(R.string.camera_redirect_title),
                                subtitle = stringResource(R.string.camera_redirect_desc),
                                checked = activeCameraReady,
                                onCheckedChange = ::toggleCamera,
                                tag = "toggle_camera_redirect"
                            )

                            HorizontalDivider(thickness = 0.5.dp, color = MaterialTheme.colorScheme.outlineVariant)

                            // 6. Hardware Video Decoding (H.264 / AVC444)
                            ExperienceSwitchRow(
                                icon = Icons.Default.Speed,
                                title = stringResource(R.string.hw_decode_short_title),
                                subtitle = stringResource(R.string.hw_decode_short_desc),
                                checked = hardwareDecodeEnabled,
                                onCheckedChange = {
                                    hardwareDecodeEnabled = it
                                    SessionExperiencePrefs.setHardwareDecodeEnabled(context, it)
                                },
                                tag = "toggle_hw_decode"
                            )

                            HorizontalDivider(thickness = 0.5.dp, color = MaterialTheme.colorScheme.outlineVariant)

                            // 7. Display Area Mode (Normal Safe Area vs Edge-to-Edge Fullscreen)
                            Column(
                                Modifier.fillMaxWidth().padding(vertical = 4.dp),
                                verticalArrangement = Arrangement.spacedBy(10.dp)
                            ) {
                                Row(
                                    verticalAlignment = Alignment.CenterVertically,
                                    horizontalArrangement = Arrangement.spacedBy(12.dp)
                                ) {
                                    Icon(
                                        if (rdpFullscreenEnabled) Icons.Default.Fullscreen else Icons.Default.FitScreen,
                                        contentDescription = null,
                                        modifier = Modifier.size(20.dp),
                                        tint = MaterialTheme.colorScheme.primary
                                    )
                                    Column(Modifier.weight(1f), verticalArrangement = Arrangement.spacedBy(2.dp)) {
                                        Text(
                                            stringResource(R.string.display_area_title),
                                            style = MaterialTheme.typography.titleSmall
                                        )
                                        Text(
                                            stringResource(
                                                if (rdpFullscreenEnabled) R.string.display_area_fullscreen
                                                else R.string.display_area_normal
                                            ),
                                            style = MaterialTheme.typography.bodySmall,
                                            color = MaterialTheme.colorScheme.onSurfaceVariant
                                        )
                                    }
                                }
                                DisplayAreaSegmentedPill(
                                    fullscreen = rdpFullscreenEnabled,
                                    onSelect = { next ->
                                        rdpFullscreenEnabled = next
                                        SessionExperiencePrefs.setRdpFullscreenEnabled(context, next)
                                    }
                                )
                            }
                        }
                    }
                }
                ProductNotice(stringResource(R.string.connection_security))
                TextButton(
                    onClick = { confirmDelete = true },
                    colors = ButtonDefaults.textButtonColors(contentColor = MaterialTheme.colorScheme.error),
                    modifier = Modifier.heightIn(min = 48.dp)
                ) {
                    Icon(Icons.Default.DeleteOutline, null)
                    Spacer(Modifier.width(8.dp))
                    Text(stringResource(R.string.delete_confirm))
                }
            }
        }
    }
    if (confirmDelete) {
        AlertDialog(
            onDismissRequest = { confirmDelete = false },
            icon = { Icon(Icons.Default.DeleteOutline, null) },
            title = { Text(stringResource(R.string.delete_title)) },
            text = { Text(stringResource(R.string.delete_body, device.name), modifier = Modifier.verticalScroll(rememberScrollState())) },
            confirmButton = {
                TextButton(
                    onClick = { confirmDelete = false; onDelete() },
                    modifier = Modifier.heightIn(min = 48.dp),
                    colors = ButtonDefaults.textButtonColors(contentColor = MaterialTheme.colorScheme.error)
                ) { Text(stringResource(R.string.delete_confirm)) }
            },
            dismissButton = {
                TextButton(onClick = { confirmDelete = false }, modifier = Modifier.heightIn(min = 48.dp)) {
                    Text(stringResource(R.string.cancel))
                }
            }
        )
    }
}

@Composable
private fun ExperienceSwitchRow(
    icon: ImageVector,
    title: String,
    subtitle: String,
    checked: Boolean,
    onCheckedChange: (Boolean) -> Unit,
    tag: String
) {
    Row(
        Modifier
            .fillMaxWidth()
            .heightIn(min = 48.dp)
            .toggleable(
                value = checked,
                role = Role.Switch,
                onValueChange = onCheckedChange
            )
            .testTag(tag),
        verticalAlignment = Alignment.CenterVertically,
        horizontalArrangement = Arrangement.spacedBy(12.dp)
    ) {
        Icon(
            icon,
            contentDescription = null,
            modifier = Modifier.size(20.dp),
            tint = if (checked) MaterialTheme.colorScheme.primary else MaterialTheme.colorScheme.onSurfaceVariant
        )
        Column(Modifier.weight(1f), verticalArrangement = Arrangement.spacedBy(2.dp)) {
            Text(title, style = MaterialTheme.typography.titleSmall)
            Text(
                subtitle,
                style = MaterialTheme.typography.bodySmall,
                color = MaterialTheme.colorScheme.onSurfaceVariant
            )
        }
        Switch(checked = checked, onCheckedChange = null)
    }
}

@Composable
internal fun AudioModeSegmentedPill(
    selected: RdpAudioMode,
    onSelect: (RdpAudioMode) -> Unit,
    modifier: Modifier = Modifier
) {
    val options = listOf(
        RdpAudioMode.LOCAL to stringResource(R.string.remote_audio_local),
        RdpAudioMode.REMOTE to stringResource(R.string.remote_audio_remote),
        RdpAudioMode.MUTE to stringResource(R.string.remote_audio_mute),
    )
    Surface(
        modifier = modifier.fillMaxWidth().testTag("audio_mode_selector"),
        shape = RoundedCornerShape(14.dp),
        color = MaterialTheme.colorScheme.surfaceContainerHighest,
        border = BorderStroke(0.5.dp, MaterialTheme.colorScheme.outlineVariant)
    ) {
        Row(
            Modifier.fillMaxWidth().padding(3.dp),
            horizontalArrangement = Arrangement.spacedBy(3.dp),
            verticalAlignment = Alignment.CenterVertically
        ) {
            options.forEach { (mode, label) ->
                val active = selected == mode
                Box(
                    modifier = Modifier
                        .weight(1f)
                        .heightIn(min = 40.dp)
                        .clip(RoundedCornerShape(11.dp))
                        .background(
                            if (active) MaterialTheme.colorScheme.primaryContainer
                            else MaterialTheme.colorScheme.surfaceContainerHighest
                        )
                        .clickable { onSelect(mode) }
                        .semantics { this.selected = active }
                        .testTag("audio_mode_${mode.name.lowercase()}")
                        .padding(horizontal = 6.dp, vertical = 6.dp),
                    contentAlignment = Alignment.Center
                ) {
                    Text(
                        text = label,
                        style = MaterialTheme.typography.labelMedium,
                        fontWeight = if (active) FontWeight.SemiBold else FontWeight.Normal,
                        color = if (active) MaterialTheme.colorScheme.onPrimaryContainer
                        else MaterialTheme.colorScheme.onSurfaceVariant,
                        textAlign = TextAlign.Center,
                        maxLines = 2
                    )
                }
            }
        }
    }
}

@Composable
internal fun DisplayAreaSegmentedPill(
    fullscreen: Boolean,
    onSelect: (Boolean) -> Unit,
    modifier: Modifier = Modifier
) {
    val options = listOf(
        false to stringResource(R.string.display_area_normal_short),
        true to stringResource(R.string.display_area_fullscreen_short),
    )
    Surface(
        modifier = modifier.fillMaxWidth().testTag("display_area_selector"),
        shape = RoundedCornerShape(14.dp),
        color = MaterialTheme.colorScheme.surfaceContainerHighest,
        border = BorderStroke(0.5.dp, MaterialTheme.colorScheme.outlineVariant)
    ) {
        Row(
            Modifier.fillMaxWidth().padding(3.dp),
            horizontalArrangement = Arrangement.spacedBy(3.dp),
            verticalAlignment = Alignment.CenterVertically
        ) {
            options.forEach { (isFull, label) ->
                val active = fullscreen == isFull
                Box(
                    modifier = Modifier
                        .weight(1f)
                        .heightIn(min = 40.dp)
                        .clip(RoundedCornerShape(11.dp))
                        .background(
                            if (active) MaterialTheme.colorScheme.primaryContainer
                            else MaterialTheme.colorScheme.surfaceContainerHighest
                        )
                        .clickable { onSelect(isFull) }
                        .semantics { this.selected = active }
                        .testTag(if (isFull) "display_area_fullscreen" else "display_area_normal")
                        .padding(horizontal = 6.dp, vertical = 6.dp),
                    contentAlignment = Alignment.Center
                ) {
                    Text(
                        text = label,
                        style = MaterialTheme.typography.labelMedium,
                        fontWeight = if (active) FontWeight.SemiBold else FontWeight.Normal,
                        color = if (active) MaterialTheme.colorScheme.onPrimaryContainer
                        else MaterialTheme.colorScheme.onSurfaceVariant,
                        textAlign = TextAlign.Center,
                        maxLines = 2
                    )
                }
            }
        }
    }
}

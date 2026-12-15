// SPDX-License-Identifier: MIT
package com.rdp.sync.ui.scrcpy

import android.content.Context
import android.hardware.usb.UsbManager
import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.ExperimentalLayoutApi
import androidx.compose.foundation.layout.FlowRow
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.navigationBarsPadding
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.ArrowBack
import androidx.compose.material.icons.filled.Add
import androidx.compose.material.icons.filled.CloudSync
import androidx.compose.material.icons.filled.Edit
import androidx.compose.material.icons.filled.PhonelinkSetup
import androidx.compose.material.icons.filled.Usb
import androidx.compose.material.icons.outlined.Smartphone
import androidx.compose.material.icons.outlined.Videocam
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Button
import androidx.compose.material3.Checkbox
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Scaffold
import androidx.compose.material3.SegmentedButton
import androidx.compose.material3.SegmentedButtonDefaults
import androidx.compose.material3.SingleChoiceSegmentedButtonRow
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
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
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import com.rdp.sync.R
import com.rdp.sync.network.scrcpy.LocalScrcpyCredentialStore
import com.rdp.sync.network.scrcpy.LocalScrcpyProfiles
import com.rdp.sync.network.scrcpy.ScrcpyConnectionMode
import com.rdp.sync.network.scrcpy.ScrcpyProfile
import com.rdp.sync.network.scrcpy.ScrcpyDamagedDocument
import com.rdp.sync.network.scrcpy.ScrcpyDavConflict
import com.rdp.sync.network.scrcpy.ScrcpyManualSyncWriteUncertain
import com.rdp.sync.network.scrcpy.ScrcpyUnverifiedUpload
import com.rdp.sync.network.scrcpy.ScrcpySyncMode
import com.rdp.sync.network.scrcpy.ScrcpyVideoSource
import com.rdp.sync.network.ssh.LocalSshCredentialStore
import com.rdp.sync.scrcpy.adb.AdbClient
import com.rdp.sync.scrcpy.adb.AdbKeyStore
import com.rdp.sync.scrcpy.adb.AdbWirelessPairing
import com.rdp.sync.scrcpy.adb.TcpAdbTransport
import com.rdp.sync.scrcpy.adb.UsbOtgAdbTransport
import com.rdp.sync.security.SecureWebDavSettings
import com.rdp.sync.ui.components.ProductIcon
import com.rdp.sync.ui.components.ProductNotice
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import java.util.UUID

@Composable
fun ScrcpyListRoute(
    onBack: () -> Unit,
    onAddDevice: () -> Unit,
    onOpenDevice: (String) -> Unit,
    onEditDevice: (String) -> Unit,
) {
    val context = LocalContext.current
    val scope = rememberCoroutineScope()
    val store = remember(context) { LocalScrcpyProfiles(context) }
    val credStore = remember(context) { LocalScrcpyCredentialStore(context) }
    val sshCredStore = remember(context) { LocalSshCredentialStore(context) }

    var profiles by remember { mutableStateOf<List<ScrcpyProfile>>(emptyList()) }
    var missingAuthIds by remember { mutableStateOf<Set<String>>(emptySet()) }
    var usbDeviceCount by remember { mutableStateOf(0) }
    var statusMessage by remember { mutableStateOf<String?>(null) }
    var statusIsError by remember { mutableStateOf(false) }
    var showSyncDialog by remember { mutableStateOf(false) }
    var showPairDialog by remember { mutableStateOf(false) }
    var syncing by remember { mutableStateOf(false) }

    fun reload() {
        scope.launch {
            val loaded = withContext(Dispatchers.IO) { store.list() }
            val missing = withContext(Dispatchers.IO) {
                loaded.filter { p ->
                    p.connectionMode == ScrcpyConnectionMode.SSH_TUNNEL &&
                        runCatching { credStore.resolveSshAuth(p, sshCredStore) == null }.getOrDefault(true)
                }.map { it.id }.toSet()
            }
            val usbCount = runCatching {
                val mgr = context.getSystemService(Context.USB_SERVICE) as? UsbManager
                mgr?.deviceList?.values?.count { UsbOtgAdbTransport.findAdbInterface(it) != null } ?: 0
            }.getOrDefault(0)
            profiles = loaded
            missingAuthIds = missing
            usbDeviceCount = usbCount
        }
    }

    LaunchedEffect(Unit) { reload() }

    ScrcpyListScreen(
        profiles = profiles,
        missingAuthIds = missingAuthIds,
        usbDeviceCount = usbDeviceCount,
        statusMessage = statusMessage,
        statusIsError = statusIsError,
        onBack = onBack,
        onAddDevice = onAddDevice,
        onOpenDevice = onOpenDevice,
        onEditDevice = onEditDevice,
        onOpenSync = { showSyncDialog = true },
        onOpenWirelessPair = { showPairDialog = true },
    )

    if (showSyncDialog) {
        ScrcpySyncDialog(
            syncing = syncing,
            onDismiss = { if (!syncing) showSyncDialog = false },
            onSync = { withPasswords, mode ->
                scope.launch {
                    syncing = true
                    val dav = SecureWebDavSettings(
                        context.getSharedPreferences("rdpsync_settings", android.content.Context.MODE_PRIVATE)
                    ).load()
                    val url = dav.url
                    val user = dav.username
                    val pass = dav.password
                    if (url.isBlank() || user.isBlank()) {
                        statusMessage = context.getString(R.string.scrcpy_sync_configure_dav)
                        statusIsError = true
                        syncing = false
                        showSyncDialog = false
                        return@launch
                    }
                    val result = withContext(Dispatchers.IO) {
                        runCatching {
                            if (withPasswords) {
                                store.syncWithPasswords(url, user, pass, mode, credStore)
                            } else {
                                store.syncProfiles(url, user, pass, mode, credStore)
                            }
                        }
                    }
                    syncing = false
                    showSyncDialog = false
                    result.onSuccess { res ->
                        statusIsError = false
                        statusMessage = if (res.passwordCount != null) {
                            context.getString(R.string.scrcpy_sync_done_passwords, res.profiles.size, res.passwordCount)
                        } else {
                            context.getString(R.string.scrcpy_sync_done, res.profiles.size)
                        }
                        reload()
                    }.onFailure { err ->
                        statusIsError = true
                        val detail = when (err) {
                            is ScrcpyDamagedDocument -> context.getString(R.string.scrcpy_sync_damaged)
                            is ScrcpyUnverifiedUpload, is ScrcpyManualSyncWriteUncertain ->
                                context.getString(R.string.scrcpy_sync_unverified)
                            is ScrcpyDavConflict -> context.getString(R.string.scrcpy_sync_conflict)
                            else -> err.message ?: err.javaClass.simpleName
                        }
                        statusMessage = context.getString(R.string.scrcpy_sync_failed, detail)
                    }
                }
            },
        )
    }

    if (showPairDialog) {
        ScrcpyWirelessPairDialog(
            onDismiss = { showPairDialog = false },
            onPaired = { msg ->
                statusIsError = false
                statusMessage = msg
                showPairDialog = false
            },
        )
    }
}

@OptIn(ExperimentalMaterial3Api::class, ExperimentalLayoutApi::class)
@Composable
fun ScrcpyListScreen(
    profiles: List<ScrcpyProfile>,
    missingAuthIds: Set<String> = emptySet(),
    usbDeviceCount: Int = 0,
    statusMessage: String? = null,
    statusIsError: Boolean = false,
    onBack: () -> Unit,
    onAddDevice: () -> Unit,
    onOpenDevice: (String) -> Unit,
    onEditDevice: (String) -> Unit,
    onOpenSync: () -> Unit,
    onOpenWirelessPair: () -> Unit,
    modifier: Modifier = Modifier,
) {
    Scaffold(
        modifier = modifier.fillMaxSize(),
        containerColor = MaterialTheme.colorScheme.background,
        topBar = {
            TopAppBar(
                colors = TopAppBarDefaults.topAppBarColors(
                    containerColor = MaterialTheme.colorScheme.background,
                    titleContentColor = MaterialTheme.colorScheme.onBackground,
                ),
                navigationIcon = {
                    IconButton(onClick = onBack) {
                        Icon(Icons.AutoMirrored.Filled.ArrowBack, contentDescription = null)
                    }
                },
                title = {
                    Column {
                        Text(
                            text = stringResource(R.string.scrcpy_hosts_title),
                            style = MaterialTheme.typography.titleLarge,
                            maxLines = 1,
                            overflow = TextOverflow.Ellipsis,
                        )
                        Text(
                            text = stringResource(R.string.scrcpy_device_count, profiles.size),
                            style = MaterialTheme.typography.bodySmall,
                            color = MaterialTheme.colorScheme.onSurfaceVariant,
                        )
                    }
                },
                actions = {
                    IconButton(onClick = onOpenWirelessPair) {
                        Icon(
                            Icons.Default.PhonelinkSetup,
                            contentDescription = stringResource(R.string.scrcpy_wireless_pair),
                        )
                    }
                    IconButton(onClick = onOpenSync) {
                        Icon(
                            Icons.Default.CloudSync,
                            contentDescription = stringResource(R.string.scrcpy_sync_title),
                        )
                    }
                },
            )
        },
        bottomBar = {
            Surface(color = MaterialTheme.colorScheme.background) {
                Box(
                    modifier = Modifier
                        .fillMaxWidth()
                        .navigationBarsPadding()
                        .padding(horizontal = 20.dp, vertical = 14.dp),
                    contentAlignment = Alignment.Center,
                ) {
                    Button(
                        onClick = onAddDevice,
                        shape = CircleShape,
                        modifier = Modifier
                            .widthIn(max = 720.dp)
                            .fillMaxWidth()
                            .height(50.dp)
                            .testTag("scrcpy-add-button"),
                    ) {
                        Icon(Icons.Default.Add, contentDescription = null, modifier = Modifier.size(18.dp))
                        Spacer(Modifier.width(8.dp))
                        Text(
                            text = stringResource(R.string.scrcpy_add_device),
                            style = MaterialTheme.typography.labelLarge,
                        )
                    }
                }
            }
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
                verticalArrangement = Arrangement.spacedBy(12.dp),
            ) {
                if (statusMessage != null) {
                    item(key = "status") {
                        ProductNotice(text = statusMessage, error = statusIsError)
                    }
                }

                if (usbDeviceCount > 0) {
                    item(key = "usb-banner") {
                        Surface(
                            shape = RoundedCornerShape(16.dp),
                            color = MaterialTheme.colorScheme.secondaryContainer,
                            contentColor = MaterialTheme.colorScheme.onSecondaryContainer,
                            modifier = Modifier.fillMaxWidth(),
                        ) {
                            Row(
                                modifier = Modifier.padding(horizontal = 16.dp, vertical = 12.dp),
                                verticalAlignment = Alignment.CenterVertically,
                                horizontalArrangement = Arrangement.spacedBy(10.dp),
                            ) {
                                Icon(Icons.Default.Usb, contentDescription = null, modifier = Modifier.size(20.dp))
                                Text(
                                    text = stringResource(R.string.scrcpy_usb_detected, usbDeviceCount),
                                    style = MaterialTheme.typography.bodyMedium,
                                    fontWeight = FontWeight.Medium,
                                )
                            }
                        }
                    }
                }

                if (profiles.isEmpty()) {
                    item(key = "empty") {
                        Surface(
                            shape = RoundedCornerShape(22.dp),
                            color = MaterialTheme.colorScheme.surfaceContainerLow,
                            border = BorderStroke(1.dp, MaterialTheme.colorScheme.outlineVariant.copy(alpha = 0.6f)),
                            modifier = Modifier.fillMaxWidth(),
                        ) {
                            Column(
                                modifier = Modifier.padding(horizontal = 24.dp, vertical = 32.dp),
                                horizontalAlignment = Alignment.CenterHorizontally,
                                verticalArrangement = Arrangement.spacedBy(12.dp),
                            ) {
                                ProductIcon(Icons.Outlined.Smartphone)
                                Text(
                                    text = stringResource(R.string.scrcpy_empty_title),
                                    style = MaterialTheme.typography.titleMedium,
                                )
                                Text(
                                    text = stringResource(R.string.scrcpy_empty_body),
                                    style = MaterialTheme.typography.bodyMedium,
                                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                                )
                            }
                        }
                    }
                } else {
                    items(profiles, key = { it.id }) { profile ->
                        ScrcpyDeviceCard(
                            profile = profile,
                            needsAuth = profile.id in missingAuthIds,
                            onClick = { onOpenDevice(profile.id) },
                            onEdit = { onEditDevice(profile.id) },
                        )
                    }
                }
            }
        }
    }
}

@OptIn(ExperimentalLayoutApi::class)
@Composable
private fun ScrcpyDeviceCard(
    profile: ScrcpyProfile,
    needsAuth: Boolean,
    onClick: () -> Unit,
    onEdit: () -> Unit,
) {
    Surface(
        shape = RoundedCornerShape(20.dp),
        color = MaterialTheme.colorScheme.surfaceContainerLow,
        border = BorderStroke(1.dp, MaterialTheme.colorScheme.outlineVariant.copy(alpha = 0.55f)),
        modifier = Modifier
            .fillMaxWidth()
            .clickable(onClick = onClick),
    ) {
        Row(
            modifier = Modifier.padding(horizontal = 14.dp, vertical = 12.dp),
            verticalAlignment = Alignment.CenterVertically,
            horizontalArrangement = Arrangement.spacedBy(12.dp),
        ) {
            ProductIcon(
                icon = if (profile.videoSource == ScrcpyVideoSource.CAMERA) {
                    Icons.Outlined.Videocam
                } else {
                    Icons.Outlined.Smartphone
                },
            )
            Column(
                modifier = Modifier.weight(1f),
                verticalArrangement = Arrangement.spacedBy(6.dp),
            ) {
                Text(
                    text = profile.name,
                    style = MaterialTheme.typography.titleMedium,
                    maxLines = 2,
                    overflow = TextOverflow.Ellipsis,
                )
                val endpoint = when (profile.connectionMode) {
                    ScrcpyConnectionMode.SSH_TUNNEL -> {
                        val sshTarget = profile.sshHost?.let { "$it:${profile.sshPort}" } ?: "${profile.adbHost}:${profile.adbPort}"
                        "$sshTarget -> ${profile.adbHost}:${profile.adbPort}"
                    }
                    ScrcpyConnectionMode.TCP -> "${profile.adbHost}:${profile.adbPort}"
                    ScrcpyConnectionMode.USB -> profile.usbSerial?.takeIf { it.isNotBlank() } ?: "USB OTG"
                }
                Text(
                    text = endpoint,
                    style = MaterialTheme.typography.bodySmall,
                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                    maxLines = 1,
                    overflow = TextOverflow.Ellipsis,
                )
                FlowRow(
                    horizontalArrangement = Arrangement.spacedBy(6.dp),
                    verticalArrangement = Arrangement.spacedBy(6.dp),
                ) {
                    val modeBadge = when (profile.connectionMode) {
                        ScrcpyConnectionMode.SSH_TUNNEL -> stringResource(R.string.scrcpy_badge_ssh)
                        ScrcpyConnectionMode.TCP -> stringResource(R.string.scrcpy_badge_tcp)
                        ScrcpyConnectionMode.USB -> stringResource(R.string.scrcpy_badge_usb)
                    }
                    ScrcpyPillBadge(label = modeBadge)
                    if (profile.videoSource == ScrcpyVideoSource.CAMERA) {
                        ScrcpyPillBadge(label = stringResource(R.string.scrcpy_badge_camera), accent = true)
                    }
                    if (profile.newDisplayEnabled && profile.videoSource == ScrcpyVideoSource.DISPLAY) {
                        ScrcpyPillBadge(label = stringResource(R.string.scrcpy_badge_virtual_display), accent = true)
                    }
                    if (needsAuth) {
                        ScrcpyPillBadge(label = stringResource(R.string.scrcpy_badge_needs_auth), warning = true)
                    }
                }
            }
            IconButton(onClick = onEdit, modifier = Modifier.size(36.dp)) {
                Icon(
                    Icons.Default.Edit,
                    contentDescription = stringResource(R.string.scrcpy_edit_device),
                    tint = MaterialTheme.colorScheme.onSurfaceVariant,
                    modifier = Modifier.size(20.dp),
                )
            }
        }
    }
}

@Composable
internal fun ScrcpyPillBadge(
    label: String,
    accent: Boolean = false,
    warning: Boolean = false,
) {
    val bg = when {
        warning -> MaterialTheme.colorScheme.errorContainer
        accent -> MaterialTheme.colorScheme.primaryContainer
        else -> MaterialTheme.colorScheme.surfaceContainerHigh
    }
    val fg = when {
        warning -> MaterialTheme.colorScheme.onErrorContainer
        accent -> MaterialTheme.colorScheme.onPrimaryContainer
        else -> MaterialTheme.colorScheme.onSurfaceVariant
    }
    Surface(shape = CircleShape, color = bg, contentColor = fg) {
        Text(
            text = label,
            style = MaterialTheme.typography.labelSmall,
            modifier = Modifier.padding(horizontal = 9.dp, vertical = 3.dp),
        )
    }
}

@OptIn(ExperimentalMaterial3Api::class)
@Composable
private fun ScrcpySyncDialog(
    syncing: Boolean,
    onDismiss: () -> Unit,
    onSync: (withPasswords: Boolean, mode: ScrcpySyncMode) -> Unit,
) {
    var withPasswords by remember { mutableStateOf(false) }
    var selectedMode by remember { mutableStateOf(ScrcpySyncMode.MERGE) }

    AlertDialog(
        onDismissRequest = onDismiss,
        title = { Text(stringResource(R.string.scrcpy_sync_title)) },
        text = {
            Column(verticalArrangement = Arrangement.spacedBy(14.dp)) {
                SingleChoiceSegmentedButtonRow(modifier = Modifier.fillMaxWidth()) {
                    SegmentedButton(
                        selected = !withPasswords,
                        onClick = { withPasswords = false },
                        shape = SegmentedButtonDefaults.itemShape(0, 2),
                    ) {
                        Text(stringResource(R.string.scrcpy_sync_profiles_only), maxLines = 1)
                    }
                    SegmentedButton(
                        selected = withPasswords,
                        onClick = { withPasswords = true },
                        shape = SegmentedButtonDefaults.itemShape(1, 2),
                    ) {
                        Text(stringResource(R.string.scrcpy_sync_with_passwords), maxLines = 1)
                    }
                }
                SingleChoiceSegmentedButtonRow(modifier = Modifier.fillMaxWidth()) {
                    val modes = listOf(
                        ScrcpySyncMode.MERGE to R.string.scrcpy_sync_merge,
                        ScrcpySyncMode.UPLOAD to R.string.scrcpy_sync_upload,
                        ScrcpySyncMode.DOWNLOAD to R.string.scrcpy_sync_download,
                    )
                    modes.forEachIndexed { idx, (mode, resId) ->
                        SegmentedButton(
                            selected = selectedMode == mode,
                            onClick = { selectedMode = mode },
                            shape = SegmentedButtonDefaults.itemShape(idx, modes.size),
                        ) {
                            Text(stringResource(resId), maxLines = 1)
                        }
                    }
                }
                if (syncing) {
                    Row(
                        verticalAlignment = Alignment.CenterVertically,
                        horizontalArrangement = Arrangement.spacedBy(10.dp),
                    ) {
                        CircularProgressIndicator(modifier = Modifier.size(18.dp), strokeWidth = 2.dp)
                        Text(stringResource(R.string.scrcpy_sync_title), style = MaterialTheme.typography.bodySmall)
                    }
                }
            }
        },
        confirmButton = {
            Button(
                enabled = !syncing,
                onClick = { onSync(withPasswords, selectedMode) },
            ) {
                Text(stringResource(R.string.scrcpy_sync_merge))
            }
        },
        dismissButton = {
            TextButton(enabled = !syncing, onClick = onDismiss) {
                Text(stringResource(R.string.scrcpy_cancel))
            }
        },
    )
}

@Composable
internal fun ScrcpyWirelessPairDialog(
    initialHost: String = "",
    onDismiss: () -> Unit,
    onPaired: (String) -> Unit,
) {
    val context = LocalContext.current
    val scope = rememberCoroutineScope()
    var host by remember { mutableStateOf(initialHost) }
    var port by remember { mutableStateOf("") }
    var code by remember { mutableStateOf("") }
    var enableTcpIp by remember { mutableStateOf(false) }
    var working by remember { mutableStateOf(false) }
    var errorText by remember { mutableStateOf<String?>(null) }

    AlertDialog(
        onDismissRequest = { if (!working) onDismiss() },
        title = { Text(stringResource(R.string.scrcpy_pair_title)) },
        text = {
            Column(verticalArrangement = Arrangement.spacedBy(10.dp)) {
                Text(
                    text = stringResource(R.string.scrcpy_pair_desc),
                    style = MaterialTheme.typography.bodySmall,
                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                )
                OutlinedTextField(
                    value = host,
                    onValueChange = { host = it },
                    label = { Text(stringResource(R.string.scrcpy_pair_host)) },
                    singleLine = true,
                    modifier = Modifier.fillMaxWidth(),
                )
                OutlinedTextField(
                    value = port,
                    onValueChange = { port = it.filter(Char::isDigit) },
                    label = { Text(stringResource(R.string.scrcpy_pair_port)) },
                    keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Number),
                    singleLine = true,
                    modifier = Modifier.fillMaxWidth(),
                )
                OutlinedTextField(
                    value = code,
                    onValueChange = { code = it.filter(Char::isDigit).take(6) },
                    label = { Text(stringResource(R.string.scrcpy_pair_code)) },
                    keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Number),
                    singleLine = true,
                    modifier = Modifier.fillMaxWidth(),
                )
                Row(
                    verticalAlignment = Alignment.CenterVertically,
                    modifier = Modifier
                        .fillMaxWidth()
                        .clickable { enableTcpIp = !enableTcpIp },
                ) {
                    Checkbox(checked = enableTcpIp, onCheckedChange = { enableTcpIp = it })
                    Text(
                        text = stringResource(R.string.scrcpy_pair_enable_tcpip),
                        style = MaterialTheme.typography.bodySmall,
                    )
                }
                if (errorText != null) {
                    Text(
                        text = errorText!!,
                        style = MaterialTheme.typography.bodySmall,
                        color = MaterialTheme.colorScheme.error,
                    )
                }
            }
        },
        confirmButton = {
            Button(
                enabled = !working && host.isNotBlank() && (port.toIntOrNull() ?: 0) in 1..65535 && code.length == 6,
                onClick = {
                    scope.launch {
                        working = true
                        errorText = null
                        val result = withContext(Dispatchers.IO) {
                            runCatching {
                                val kp = AdbKeyStore(context).getOrCreate()
                                AdbWirelessPairing(kp).pair(host.trim(), port.toInt(), code.trim())
                                if (enableTcpIp) {
                                    runCatching {
                                        TcpAdbTransport(host.trim(), 5555).use { tr ->
                                            AdbClient(tr, kp).use { cli ->
                                                cli.connect()
                                                cli.enableTcpIp(5555)
                                            }
                                        }
                                    }
                                }
                            }
                        }
                        working = false
                        result.onSuccess {
                            onPaired(context.getString(R.string.scrcpy_pair_success))
                        }.onFailure { err ->
                            errorText = context.getString(R.string.scrcpy_pair_failed, err.message ?: err.javaClass.simpleName)
                        }
                    }
                },
            ) {
                Text(if (working) stringResource(R.string.scrcpy_pair_working) else stringResource(R.string.scrcpy_pair_action))
            }
        },
        dismissButton = {
            TextButton(enabled = !working, onClick = onDismiss) {
                Text(stringResource(R.string.scrcpy_cancel))
            }
        },
    )
}

package com.rdp.sync.ui.screens

import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.background
import androidx.compose.foundation.horizontalScroll
import androidx.compose.foundation.selection.selectableGroup
import androidx.compose.ui.draw.clip
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.itemsIndexed
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.platform.LocalConfiguration
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.foundation.selection.toggleable
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.ArrowForward
import androidx.compose.material.icons.filled.*
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.vector.ImageVector
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.stateDescription
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.input.PasswordVisualTransformation
import androidx.compose.ui.text.input.VisualTransformation
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.compose.ui.window.DialogProperties
import com.rdp.sync.R
import com.rdp.sync.data.Device
import com.rdp.sync.manager.SyncDirection
import com.rdp.sync.ui.components.*
import com.rdp.sync.viewmodel.UiState

@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun DeviceListScreen(
    uiState: UiState,
    onAddDevice: () -> Unit,
    onDeviceClick: (Long) -> Unit,
    onSync: (SyncDirection) -> Unit,
    onSaveWebDavSettings: (String, String, String) -> Unit,
    onTestWebDavSettings: (String, String, String) -> Unit,
    onMessageShown: () -> Unit,
    onMoveDevice: (Long, Int) -> Unit = { _, _ -> },
    onPinDeviceTop: (Long) -> Unit = {},
    onSshHosts: (() -> Unit)? = null,
    onScrcpyHosts: (() -> Unit)? = null,
    onVncHosts: (() -> Unit)? = null
) {
    val context = LocalContext.current
    val screenWidthDp = LocalConfiguration.current.screenWidthDp
    val compact = screenWidthDp <= 400
    val narrowTopBar = screenWidthDp < 360
    var showSettings by remember { mutableStateOf(false) }
    var pendingSync by remember { mutableStateOf<SyncDirection?>(null) }
    var reorderMode by remember { mutableStateOf(false) }
    val snackbar = remember { SnackbarHostState() }
    LaunchedEffect(uiState.devices.size) {
        if (uiState.devices.size < 2) reorderMode = false
    }
    LaunchedEffect(uiState.error, uiState.message, showSettings) {
        val text = uiState.error ?: uiState.message
        if (!text.isNullOrBlank() && !showSettings) { snackbar.showSnackbar(UiMessages.text(context, text)); onMessageShown() }
    }
    Scaffold(snackbarHost = { SnackbarHost(snackbar) }, topBar = {
        Column(horizontalAlignment = Alignment.CenterHorizontally) {
            TopAppBar(title = {
                Text(
                    text = stringResource(R.string.app_name),
                    maxLines = 1,
                    softWrap = false,
                    style = if (narrowTopBar) MaterialTheme.typography.titleLarge.copy(fontSize = 20.sp) else MaterialTheme.typography.titleLarge,
                )
            }, actions = {
                if (uiState.devices.size >= 2) {
                    IconButton(onClick = { reorderMode = !reorderMode }, modifier = Modifier.size(48.dp)) {
                        Icon(
                            if (reorderMode) Icons.Default.Check else Icons.Default.SwapVert,
                            stringResource(if (reorderMode) R.string.reorder_done else R.string.reorder_devices),
                            modifier = Modifier.size(22.dp),
                        )
                    }
                }
                ProfileSyncMenu(uiState.webDavSettingsLoaded, uiState.isSyncing, Modifier.size(48.dp)) { pendingSync = it }
                IconButton(enabled = uiState.webDavSettingsLoaded, onClick = { showSettings = true }, modifier = Modifier.size(48.dp)) {
                    Icon(Icons.Default.Settings, stringResource(R.string.settings), modifier = Modifier.size(22.dp))
                }
            })
            if (onSshHosts != null || onVncHosts != null || onScrcpyHosts != null) {
                ProtocolStrip(onSshHosts, onVncHosts, onScrcpyHosts)
            }
        }
    }, bottomBar = {
        // Reserve the action's measured height rather than overlaying a profile's
        // credential warning. Text scaling and navigation insets remain intact.
        if (uiState.devices.isNotEmpty() && !reorderMode) Surface(color = MaterialTheme.colorScheme.surface) {
            Box(Modifier.fillMaxWidth().navigationBarsPadding().padding(16.dp), contentAlignment = Alignment.Center) {
                Row(Modifier.widthIn(max = 840.dp).fillMaxWidth(), horizontalArrangement = Arrangement.End) {
                    ExtendedFloatingActionButton(onClick = onAddDevice,
                        modifier = if (compact) Modifier.fillMaxWidth() else Modifier,
                        icon = { Icon(Icons.Default.Add, null) }, text = { Text(stringResource(R.string.add_device)) })
                }
            }
        }
    }) { insets ->
        Box(Modifier.fillMaxSize().padding(insets), contentAlignment = Alignment.TopCenter) {
            LazyColumn(Modifier.widthIn(max = 840.dp).fillMaxSize(), contentPadding = PaddingValues(if (compact) 16.dp else 24.dp),
                verticalArrangement = Arrangement.spacedBy(if (compact) 12.dp else 16.dp)) {
                item {
                    Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
                        Text(stringResource(R.string.profiles_title), style = MaterialTheme.typography.headlineMedium)
                        if (reorderMode) Text(stringResource(R.string.reorder_hint), style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.primary)
                        else if (!compact) Text(stringResource(R.string.profiles_subtitle), style = MaterialTheme.typography.bodyLarge, color = MaterialTheme.colorScheme.onSurfaceVariant)
                        else if (uiState.devices.isNotEmpty()) Text(stringResource(R.string.profiles_count, uiState.devices.size),
                            style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.onSurfaceVariant)
                    }
                }
                if (uiState.isLoading) item {
                    Row(Modifier.fillMaxWidth().padding(vertical = 32.dp), horizontalArrangement = Arrangement.spacedBy(16.dp), verticalAlignment = Alignment.CenterVertically) {
                        CircularProgressIndicator(Modifier.size(24.dp), strokeWidth = 2.dp)
                        Text(stringResource(R.string.loading_profiles))
                    }
                } else if (uiState.devices.isEmpty()) item {
                    Card(colors = CardDefaults.cardColors(containerColor = MaterialTheme.colorScheme.surfaceContainerLowest), shape = MaterialTheme.shapes.large) {
                        Column(Modifier.fillMaxWidth().padding(24.dp), verticalArrangement = Arrangement.spacedBy(20.dp)) {
                            ProductIcon(Icons.Default.Computer)
                            Text(stringResource(R.string.empty_title), style = MaterialTheme.typography.titleLarge)
                            Text(stringResource(R.string.empty_body), style = MaterialTheme.typography.bodyLarge, color = MaterialTheme.colorScheme.onSurfaceVariant)
                            Button(onClick = onAddDevice, modifier = Modifier.heightIn(min = 56.dp).fillMaxWidth()) {
                                Icon(Icons.Default.Add, null); Spacer(Modifier.width(8.dp)); Text(stringResource(R.string.add_device))
                            }
                        }
                    }
                } else {
                    if (!compact) item { SectionHeading(stringResource(R.string.profiles_section), stringResource(R.string.profiles_count, uiState.devices.size)) }
                    itemsIndexed(uiState.devices, key = { _, item -> item.id }) { index, device ->
                        DeviceCard(
                            device = device,
                            compact = compact,
                            reorderMode = reorderMode,
                            canMoveUp = index > 0,
                            canMoveDown = index < uiState.devices.lastIndex,
                            onMoveUp = { onMoveDevice(device.id, -1) },
                            onMoveDown = { onMoveDevice(device.id, 1) },
                            onPinTop = { onPinDeviceTop(device.id) },
                            onClick = { if (!reorderMode) onDeviceClick(device.id) }
                        )
                    }
                }
                item { ProductNotice(stringResource(R.string.sync_hint)) }
            }
        }
    }
    pendingSync?.let { direction -> SyncModeDialog(direction, { pendingSync = null }) { pendingSync = null; onSync(it) } }
    if (showSettings) WebDavSettingsDialog(uiState.webDavUrl, uiState.webDavUsername, uiState.webDavPassword,
        uiState.webDavCredentialUnavailable, uiState.error ?: uiState.message, uiState.error != null,
        onDismiss = { showSettings = false }, onSave = { url, user, password -> onSaveWebDavSettings(url, user, password); showSettings = false }, onTest = onTestWebDavSettings, isTesting = uiState.isSyncing, completionId = uiState.webDavTestCompletion)
}

@Composable
private fun ProtocolStrip(onSsh: (() -> Unit)?, onVnc: (() -> Unit)?, onPhone: (() -> Unit)?) {
    val count = 1 + listOfNotNull(onSsh, onVnc, onPhone).size
    val colors = MaterialTheme.colorScheme
    Box(Modifier.fillMaxWidth().background(colors.surface)
        .windowInsetsPadding(WindowInsets.safeDrawing.only(WindowInsetsSides.Horizontal)),
        contentAlignment = Alignment.Center) {
        BoxWithConstraints(Modifier.widthIn(max = 600.dp).fillMaxWidth().padding(horizontal = 12.dp, vertical = 4.dp)
            .clip(MaterialTheme.shapes.extraLarge).background(colors.surfaceContainerHigh)) {
            // Share the available width. Larger text can grow the row and scroll instead of clipping.
            val tab = Modifier.widthIn(min = maxWidth / count).heightIn(min = 48.dp)
            Row(Modifier.horizontalScroll(rememberScrollState()).selectableGroup()) {
                ProtocolTab("RDP", "RDP", tab, selected = true) {}
                onSsh?.let { ProtocolTab("SSH", stringResource(R.string.ssh_hosts_title), tab, open = it) }
                onVnc?.let {
                    val label = stringResource(R.string.vnc_hosts)
                    ProtocolTab(label, label, tab.testTag("open_vnc"), open = it)
                }
                onPhone?.let {
                    ProtocolTab(stringResource(R.string.protocol_phone), stringResource(R.string.scrcpy_hosts_title), tab, open = it)
                }
            }
        }
    }
}

@Composable
private fun ProtocolTab(label: String, description: String, modifier: Modifier, selected: Boolean = false, open: () -> Unit) {
    val colors = MaterialTheme.colorScheme
    Tab(
        selected = selected, onClick = open,
        modifier = modifier.clip(MaterialTheme.shapes.extraLarge)
            .background(if (selected) colors.primary else colors.surfaceContainerHigh)
            .semantics { contentDescription = description },
        selectedContentColor = colors.onPrimary, unselectedContentColor = colors.onSurfaceVariant,
    ) {
        Text(label, Modifier.padding(horizontal = 6.dp), style = MaterialTheme.typography.labelLarge,
            maxLines = 1, softWrap = false)
    }
}

@Composable
internal fun ProfileSyncMenu(enabled: Boolean, busy: Boolean, modifier: Modifier = Modifier.size(40.dp),
                             onSelect: (SyncDirection) -> Unit) {
    val syncDescription = stringResource(R.string.sync)
    val syncingDescription = stringResource(R.string.sync_in_progress)
    var showSyncMenu by remember { mutableStateOf(false) }
    Box {
        IconButton(enabled = enabled && !busy, onClick = { showSyncMenu = true },
            modifier = modifier.semantics { contentDescription = syncDescription; if (busy) stateDescription = syncingDescription }) {
            if (busy) CircularProgressIndicator(Modifier.size(20.dp), strokeWidth = 2.dp)
            else Icon(Icons.Default.CloudSync, null, modifier = Modifier.size(22.dp))
        }
        DropdownMenu(showSyncMenu, onDismissRequest = { showSyncMenu = false }) {
            listOf(Triple(SyncDirection.MERGE, R.string.sync_merge, Icons.Default.CloudSync),
                Triple(SyncDirection.UPLOAD, R.string.sync_upload, Icons.Default.CloudUpload),
                Triple(SyncDirection.DOWNLOAD, R.string.sync_download, Icons.Default.CloudDownload)).forEach { (mode, label, icon) ->
                DropdownMenuItem(text = { Text(stringResource(label)) }, leadingIcon = { Icon(icon, null) },
                    onClick = { showSyncMenu = false; onSelect(mode) })
            }
        }
    }
}

@Composable
internal fun WebDavSettingsDialog(initialUrl: String, initialUsername: String, initialPassword: String, passwordUnavailable: Boolean,
    resultMessage: String? = null, resultError: Boolean = false, onDismiss: () -> Unit,
    onSave: (String, String, String) -> Unit, onTest: (String, String, String) -> Unit, isTesting: Boolean = false, completionId: Long = 0) {
    val context = LocalContext.current
    var url by remember { mutableStateOf(initialUrl) }
    var username by remember { mutableStateOf(initialUsername) }
    var password by remember { mutableStateOf(initialPassword) }
    var showPassword by remember { mutableStateOf(false) }
    var submitted by remember { mutableStateOf(false) }
    var submittedAtCompletion by remember { mutableLongStateOf(completionId) }
    var showResult by remember { mutableStateOf(true) }
    fun destinationChanged() {
        password = ""
        showPassword = false
        showResult = false
    }
    val busy = isTesting || submitted
    LaunchedEffect(isTesting, completionId) {
        // A completion identity also changes for repeated identical fast results.
        // An old nonblank message is never evidence that this submission ended.
        if (isTesting || completionId != submittedAtCompletion) submitted = false
    }
    AlertDialog(onDismissRequest = onDismiss, icon = { Icon(Icons.Default.CloudSync, null) },
        modifier = Modifier.imePadding(), properties = DialogProperties(decorFitsSystemWindows = false),
        title = { Text(stringResource(R.string.webdav_title)) }, text = {
            Column(Modifier.verticalScroll(rememberScrollState()), verticalArrangement = Arrangement.spacedBy(16.dp)) {
                Text(stringResource(R.string.webdav_subtitle))
                OutlinedTextField(url, { if (url != it) destinationChanged(); url = it }, label = { Text(stringResource(R.string.webdav_url)) },
                    placeholder = { Text("https://example.com/dav/") }, singleLine = true, enabled = !busy, modifier = Modifier.testTag("webdav-url").fillMaxWidth())
                OutlinedTextField(username, { if (username != it) destinationChanged(); username = it }, label = { Text(stringResource(R.string.username)) }, singleLine = true, enabled = !busy, modifier = Modifier.testTag("webdav-username").fillMaxWidth())
                OutlinedTextField(password, { password = it; showResult = false }, label = { Text(stringResource(R.string.password)) }, singleLine = true, enabled = !busy,
                    keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Password),
                    visualTransformation = if (showPassword) VisualTransformation.None else PasswordVisualTransformation(),
                    trailingIcon = { IconButton(onClick = { showPassword = !showPassword }, enabled = !busy) {
                        Icon(if (showPassword) Icons.Default.VisibilityOff else Icons.Default.Visibility,
                            stringResource(if (showPassword) R.string.hide_password else R.string.show_password))
                    } }, modifier = Modifier.testTag("webdav-password").fillMaxWidth())
                if (passwordUnavailable) ProductNotice(stringResource(R.string.webdav_locked), error = true)
                if (showResult && !resultMessage.isNullOrBlank()) ProductNotice(UiMessages.text(context, resultMessage), error = resultError)
                OutlinedButton(onClick = { if (!isTesting && !submitted) { submittedAtCompletion = completionId; submitted = true; showResult = true; onTest(url, username, password) } }, enabled = !busy && url.isNotBlank() && username.isNotBlank(),
                    modifier = Modifier.fillMaxWidth().heightIn(min = 48.dp)) {
                    if (busy) { CircularProgressIndicator(Modifier.size(20.dp), strokeWidth = 2.dp); Spacer(Modifier.width(8.dp)) }
                    Text(stringResource(if (busy) R.string.testing_connection else R.string.test_connection))
                }
                if (busy) Text(stringResource(R.string.testing_connection_close), style = MaterialTheme.typography.bodySmall)
                Text(stringResource(R.string.webdav_security), style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
            }
        }, confirmButton = {
            TextButton(enabled = !busy && url.isNotBlank() && username.isNotBlank() && (!passwordUnavailable || password.isNotEmpty()),
                onClick = { if (!isTesting && !submitted) { submittedAtCompletion = completionId; submitted = true; onSave(url, username, password) } }, modifier = Modifier.heightIn(min = 48.dp)) { Text(stringResource(R.string.save)) }
        }, dismissButton = { TextButton(onClick = onDismiss, modifier = Modifier.heightIn(min = 48.dp)) { Text(stringResource(if (busy) R.string.close else R.string.cancel)) } })
}

@OptIn(ExperimentalLayoutApi::class)
@Composable
fun DeviceCard(
    device: Device,
    compact: Boolean = false,
    reorderMode: Boolean = false,
    canMoveUp: Boolean = false,
    canMoveDown: Boolean = false,
    onMoveUp: () -> Unit = {},
    onMoveDown: () -> Unit = {},
    onPinTop: () -> Unit = {},
    onClick: () -> Unit
) {
    ProfileCard(
        name = device.name, host = device.host, port = device.port, username = device.username,
        icon = Icons.Default.Computer,
        badge = if (device.adminSession) "Admin" else "",
        detail = "",
        compact = compact, reorderMode = reorderMode, canMoveUp = canMoveUp, canMoveDown = canMoveDown,
        onMoveUp = onMoveUp, onMoveDown = onMoveDown, onPinTop = onPinTop, onClick = onClick,
        notice = if (device.credentialUnavailable) {
            {
                Text(
                    stringResource(if (device.passwordFormat == 2) R.string.password_missing else R.string.password_locked),
                    style = MaterialTheme.typography.bodySmall,
                    color = MaterialTheme.colorScheme.error
                )
            }
        } else null,
    )
}

@OptIn(ExperimentalLayoutApi::class)
@Composable
internal fun ProfileCard(
    name: String, host: String, port: Int, username: String,
    icon: ImageVector, badge: String, detail: String, compact: Boolean,
    reorderMode: Boolean, canMoveUp: Boolean, canMoveDown: Boolean,
    onMoveUp: () -> Unit, onMoveDown: () -> Unit, onPinTop: () -> Unit, onClick: () -> Unit,
    modifier: Modifier = Modifier, enabled: Boolean = true,
    actions: (@Composable () -> Unit)? = null, notice: (@Composable () -> Unit)? = null,
) {
    Card(
        onClick = onClick,
        enabled = enabled && !reorderMode,
        modifier = modifier.fillMaxWidth(),
        shape = MaterialTheme.shapes.large,
        border = BorderStroke(
            1.dp,
            if (reorderMode) MaterialTheme.colorScheme.primary.copy(alpha = 0.45f)
            else MaterialTheme.colorScheme.outlineVariant.copy(alpha = 0.55f)
        ),
        colors = CardDefaults.cardColors(
            containerColor = MaterialTheme.colorScheme.surfaceContainerLow,
            disabledContainerColor = MaterialTheme.colorScheme.surfaceContainerLow,
            disabledContentColor = MaterialTheme.colorScheme.onSurface
        )
    ) {
        Column(Modifier.padding(if (compact) 16.dp else 20.dp), verticalArrangement = Arrangement.spacedBy(12.dp)) {
            Row(horizontalArrangement = Arrangement.spacedBy(12.dp), verticalAlignment = Alignment.CenterVertically) {
                Surface(Modifier.size(if (compact) 36.dp else 44.dp), shape = MaterialTheme.shapes.medium,
                    color = MaterialTheme.colorScheme.primaryContainer, contentColor = MaterialTheme.colorScheme.onPrimaryContainer) {
                    Box(contentAlignment = Alignment.Center) { Icon(icon, null, modifier = Modifier.size(if (compact) 20.dp else 24.dp)) }
                }
                Text(name, style = MaterialTheme.typography.titleMedium, maxLines = 2, overflow = TextOverflow.Ellipsis, modifier = Modifier.weight(1f))
                if (reorderMode) {
                    Row(horizontalArrangement = Arrangement.spacedBy(2.dp), verticalAlignment = Alignment.CenterVertically) {
                        IconButton(onClick = onPinTop, enabled = canMoveUp) {
                            Icon(Icons.Default.VerticalAlignTop, stringResource(R.string.reorder_pin_top, name))
                        }
                        IconButton(onClick = onMoveUp, enabled = canMoveUp) {
                            Icon(Icons.Default.KeyboardArrowUp, stringResource(R.string.reorder_move_up, name))
                        }
                        IconButton(onClick = onMoveDown, enabled = canMoveDown) {
                            Icon(Icons.Default.KeyboardArrowDown, stringResource(R.string.reorder_move_down, name))
                        }
                    }
                } else if (actions != null) actions()
                else {
                    Icon(Icons.AutoMirrored.Filled.ArrowForward, null, modifier = Modifier.size(20.dp), tint = MaterialTheme.colorScheme.primary)
                }
            }
            // A port is an indivisible unit. Full identifiers remain in semantics
            // and on the detail/edit route; visual ellipsis never rewrites them.
            Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.spacedBy(8.dp), verticalAlignment = Alignment.CenterVertically) {
                Text(host, style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.onSurfaceVariant,
                    maxLines = 1, overflow = TextOverflow.Ellipsis, modifier = Modifier.weight(1f))
                Text(":${port}", style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.onSurfaceVariant,
                    maxLines = 1, softWrap = false)
            }
            if (badge.isNotEmpty() || detail.isNotEmpty() || username.isNotEmpty()) {
                FlowRow(horizontalArrangement = Arrangement.spacedBy(8.dp), verticalArrangement = Arrangement.spacedBy(6.dp)) {
                    if (badge.isNotEmpty()) Surface(shape = MaterialTheme.shapes.small, color = MaterialTheme.colorScheme.secondaryContainer.copy(alpha = 0.65f)) {
                        Text(badge, style = MaterialTheme.typography.labelSmall,
                            color = MaterialTheme.colorScheme.onSecondaryContainer, modifier = Modifier.padding(horizontal = 8.dp, vertical = 3.dp))
                    }
                    if (detail.isNotEmpty()) Surface(shape = MaterialTheme.shapes.small, color = MaterialTheme.colorScheme.surfaceVariant.copy(alpha = 0.7f)) {
                        Text(detail, style = MaterialTheme.typography.labelSmall,
                            color = MaterialTheme.colorScheme.onSurfaceVariant, modifier = Modifier.padding(horizontal = 8.dp, vertical = 3.dp))
                    }
                    if (username.isNotEmpty()) {
                        Text(username, style = MaterialTheme.typography.bodySmall,
                            color = MaterialTheme.colorScheme.onSurfaceVariant, maxLines = 1, overflow = TextOverflow.Ellipsis,
                            modifier = Modifier.padding(vertical = 2.dp))
                    }
                }
            }
            notice?.invoke()
        }
    }
}

@Composable
internal fun SyncModeDialog(direction: SyncDirection, onDismiss: () -> Unit, onConfirm: (SyncDirection) -> Unit) =
    ProfileSyncDialog(direction, false, onDismiss, onConfirm)

@Composable
internal fun ProfileSyncDialog(
    direction: SyncDirection, ssh: Boolean, onDismiss: () -> Unit, onConfirm: (SyncDirection) -> Unit,
) {
    var includePasswords by remember(direction) { mutableStateOf(false) }
    val download = direction == SyncDirection.DOWNLOAD
    AlertDialog(onDismissRequest = onDismiss, icon = { Icon(Icons.Default.CloudSync, null) }, title = { Text(stringResource(R.string.sync_file_title)) }, text = {
        Column(Modifier.verticalScroll(rememberScrollState()), verticalArrangement = Arrangement.spacedBy(16.dp)) {
            Text(stringResource(when {
                !ssh -> R.string.sync_profile_info
                includePasswords -> R.string.ssh_dav_password_file
                else -> R.string.ssh_dav_profile_info
            }))
            Row(Modifier.fillMaxWidth().heightIn(min = 48.dp).toggleable(includePasswords, role = Role.Checkbox, onValueChange = { includePasswords = it }),
                verticalAlignment = Alignment.CenterVertically) {
                Checkbox(includePasswords, onCheckedChange = null)
                Text(stringResource(if (ssh) R.string.ssh_dav_passwords else R.string.sync_legacy), modifier = Modifier.weight(1f), style = MaterialTheme.typography.bodyMedium)
            }
            if (includePasswords) ProductNotice(stringResource(when {
                ssh && download -> R.string.ssh_dav_password_download
                ssh -> R.string.ssh_dav_password_warning
                download -> R.string.sync_legacy_download
                else -> R.string.sync_legacy_warning
            }), error = !ssh)
            val info = when {
                !ssh -> R.string.sync_merge_info
                direction == SyncDirection.UPLOAD -> R.string.ssh_dav_upload
                direction == SyncDirection.DOWNLOAD -> R.string.ssh_dav_download
                includePasswords -> R.string.ssh_dav_merge
                else -> R.string.ssh_dav_merge_profiles
            }
            Text(stringResource(info), style = MaterialTheme.typography.bodySmall)
        }
    }, confirmButton = {
        TextButton(onClick = { onConfirm(if (includePasswords) direction.withPasswords() else direction) }, modifier = Modifier.heightIn(min = 48.dp)) {
            Text(stringResource(if (includePasswords && !download) R.string.sync_plaintext_confirm else R.string.continue_action))
        }
    }, dismissButton = { TextButton(onClick = onDismiss, modifier = Modifier.heightIn(min = 48.dp)) { Text(stringResource(R.string.cancel)) } })
}

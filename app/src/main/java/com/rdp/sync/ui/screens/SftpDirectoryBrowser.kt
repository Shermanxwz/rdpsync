// SPDX-License-Identifier: MIT
package com.rdp.sync.ui.screens

import android.net.Uri
import android.provider.OpenableColumns
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.horizontalScroll
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.DriveFileMove
import androidx.compose.material.icons.filled.*
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.luminance
import androidx.compose.ui.graphics.vector.ImageVector
import androidx.compose.ui.platform.LocalConfiguration
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.text.TextStyle
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.LifecycleEventObserver
import com.rdp.sync.R
import com.rdp.sync.network.ssh.*
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import java.io.InputStream
import java.io.OutputStream

internal class SftpActions(
    val list: suspend (SftpPath) -> SftpListing,
    val readText: (suspend (SftpPath, String) -> String)? = null,
    val writeText: (suspend (SftpPath, String, String) -> Unit)? = null,
    val download: (suspend (SftpPath, String, OutputStream) -> Unit)? = null,
    val upload: (suspend (SftpPath, String, InputStream) -> Unit)? = null,
    val createFolder: (suspend (SftpPath, String) -> Unit)? = null,
    val rename: (suspend (SftpPath, String, String) -> Unit)? = null,
    val chmod: (suspend (SftpPath, String, Int) -> Unit)? = null,
    val delete: (suspend (SftpPath, String) -> Unit)? = null,
)

@Composable
internal fun SecureSftpDirectoryDialog(
    host: SshProfileWire,
    actions: SftpActions,
    initialPath: SftpPath,
    onPinRequired: (HostPinPrompt, SftpPath) -> Unit,
    onCredentialRequired: () -> Unit,
    onClose: () -> Unit,
) {
    val context = LocalContext.current
    val owner = remember(context) { context.findSshLifecycleOwner() }
    val latestClose by rememberUpdatedState(onClose)
    // The system document picker stops the activity. Keep its registered result callback alive.
    var choosingDocument by remember(host.id) { mutableStateOf(false) }
    if (owner == null || (!choosingDocument && !owner.lifecycle.currentState.isAtLeast(Lifecycle.State.STARTED))) {
        LaunchedEffect(host) { latestClose() }
        return
    }
    DisposableEffect(host, owner) {
        val observer = LifecycleEventObserver { _, event ->
            if (event == Lifecycle.Event.ON_STOP && !choosingDocument) latestClose()
        }
        owner.lifecycle.addObserver(observer)
        onDispose { owner.lifecycle.removeObserver(observer) }
    }
    SshSessionDialog(onClose = onClose, forceDarkCanvas = false) {
        SftpDirectoryBrowser(host, actions, initialPath, onPinRequired, onCredentialRequired, onClose,
            onPickerState = { choosingDocument = it })
    }
}

@Composable
internal fun SftpDirectoryBrowser(
    host: SshProfileWire,
    actions: SftpActions,
    initialPath: SftpPath,
    onPinRequired: (HostPinPrompt, SftpPath) -> Unit,
    onCredentialRequired: () -> Unit,
    onClose: () -> Unit,
    onPickerState: (Boolean) -> Unit = {},
) {
    val context = LocalContext.current
    val configuration = LocalConfiguration.current
    val scope = rememberCoroutineScope()
    var listing by remember(host.id) { mutableStateOf<SftpListing?>(null) }
    var busy by remember(host.id) { mutableStateOf(false) }
    var errorRes by remember(host.id) { mutableStateOf<Int?>(null) }
    var bannerInfo by remember(host.id) { mutableStateOf<String?>(null) }

    var editingItem by remember(host.id) { mutableStateOf<Pair<String, String>?>(null) }
    var chmodItem by remember(host.id) { mutableStateOf<SftpItem?>(null) }
    var renameItem by remember(host.id) { mutableStateOf<SftpItem?>(null) }
    var deleteItem by remember(host.id) { mutableStateOf<SftpItem?>(null) }
    var showNewFolder by remember(host.id) { mutableStateOf(false) }
    var pendingDownloadName by remember(host.id) { mutableStateOf<String?>(null) }

    fun load(path: SftpPath) {
        if (busy) return
        busy = true; errorRes = null
        scope.launch {
            try { listing = actions.list(path) }
            catch (cancel: CancellationException) { throw cancel }
            catch (pin: HostPinRequired) { onPinRequired(pin.prompt, path) }
            catch (_: SshSavedCredentialRequired) { onCredentialRequired() }
            catch (_: Exception) { errorRes = R.string.sftp_browser_failed }
            finally { busy = false }
        }
    }

    fun runOp(onSuccessMsg: String? = null, refreshPath: SftpPath? = listing?.path, block: suspend () -> Unit) {
        if (busy) return
        busy = true; errorRes = null; bannerInfo = null
        scope.launch {
            try {
                block()
                if (onSuccessMsg != null) bannerInfo = onSuccessMsg
                if (refreshPath != null) listing = actions.list(refreshPath)
            } catch (cancel: CancellationException) {
                throw cancel
            } catch (pin: HostPinRequired) {
                onPinRequired(pin.prompt, refreshPath ?: initialPath)
            } catch (_: SshSavedCredentialRequired) {
                onCredentialRequired()
            } catch (_: SftpFileTooLargeException) {
                errorRes = R.string.sftp_file_too_large
            } catch (_: Exception) {
                errorRes = R.string.sftp_action_failed
            } finally {
                busy = false
            }
        }
    }

    fun chooseDocument(launch: () -> Unit) {
        onPickerState(true)
        try { launch() }
        catch (_: android.content.ActivityNotFoundException) {
            onPickerState(false)
            pendingDownloadName = null
            errorRes = R.string.sftp_action_failed
        }
    }

    val downloadLauncher = rememberLauncherForActivityResult(ActivityResultContracts.CreateDocument("*/*")) { uri: Uri? ->
        onPickerState(false)
        val fileName = pendingDownloadName ?: return@rememberLauncherForActivityResult
        pendingDownloadName = null
        val path = listing?.path ?: return@rememberLauncherForActivityResult
        val dl = actions.download ?: return@rememberLauncherForActivityResult
        if (uri == null) return@rememberLauncherForActivityResult
        runOp(onSuccessMsg = context.getString(R.string.sftp_downloaded, fileName), refreshPath = null) {
            withContext(Dispatchers.IO) {
                context.contentResolver.openOutputStream(uri)?.use { out -> dl(path, fileName, out) }
                    ?: throw SftpBrowseFailed()
            }
        }
    }

    val uploadLauncher = rememberLauncherForActivityResult(ActivityResultContracts.OpenDocument()) { uri: Uri? ->
        onPickerState(false)
        val path = listing?.path ?: return@rememberLauncherForActivityResult
        val up = actions.upload ?: return@rememberLauncherForActivityResult
        if (uri == null) return@rememberLauncherForActivityResult
        val displayName = resolveDocumentName(context, uri) ?: "upload.bin"
        runOp(onSuccessMsg = context.getString(R.string.sftp_uploaded, displayName), refreshPath = path) {
            withContext(Dispatchers.IO) {
                context.contentResolver.openInputStream(uri)?.use { input -> up(path, displayName, input) }
                    ?: throw SftpBrowseFailed()
            }
        }
    }

    LaunchedEffect(host.id, initialPath) { load(initialPath) }

    val colors = MaterialTheme.colorScheme
    val isDark = colors.background.luminance() < 0.5f
    val compactWidth = configuration.screenWidthDp < 420
    val folderBadgeBg = if (isDark) Color(0xFF14352A) else Color(0xFFD1FAE5)
    val folderBadgeTint = if (isDark) Color(0xFF34D399) else Color(0xFF047857)
    val fileBadgeBg = if (isDark) Color(0xFF1A2842) else Color(0xFFDBEAFE)
    val fileBadgeTint = if (isDark) Color(0xFF38BDF8) else Color(0xFF1D4ED8)

    Box(Modifier.fillMaxSize().background(colors.background), contentAlignment = Alignment.TopCenter) {
        Column(
            Modifier
                .widthIn(max = 840.dp)
                .fillMaxSize()
                .statusBarsPadding()
                .navigationBarsPadding()
                .imePadding()
                .testTag("sftp_directory_preview")
                .padding(14.dp),
            verticalArrangement = Arrangement.spacedBy(10.dp),
        ) {
            // Modern Header Card
            Surface(
                shape = RoundedCornerShape(16.dp),
                color = colors.surfaceContainer,
                border = BorderStroke(1.dp, colors.outlineVariant.copy(alpha = 0.6f)),
                modifier = Modifier.fillMaxWidth(),
            ) {
                Row(
                    Modifier.fillMaxWidth().padding(start = 14.dp, end = 6.dp, top = 10.dp, bottom = 10.dp),
                    verticalAlignment = Alignment.CenterVertically,
                    horizontalArrangement = Arrangement.spacedBy(6.dp),
                ) {
                    Surface(
                        shape = RoundedCornerShape(10.dp),
                        color = colors.primaryContainer,
                        modifier = Modifier.size(38.dp),
                    ) {
                        Box(contentAlignment = Alignment.Center) {
                            Icon(Icons.Default.FolderShared, null, tint = colors.onPrimaryContainer, modifier = Modifier.size(20.dp))
                        }
                    }
                    Column(Modifier.weight(1f), verticalArrangement = Arrangement.spacedBy(2.dp)) {
                        Text(
                            host.name.ifBlank { stringResource(R.string.sftp_browser_title) },
                            style = MaterialTheme.typography.titleMedium,
                            fontWeight = FontWeight.SemiBold,
                            maxLines = 1,
                            overflow = TextOverflow.Ellipsis,
                        )
                        Text(
                            stringResource(R.string.sftp_target, host.username, host.host, host.port),
                            style = MaterialTheme.typography.bodySmall,
                            color = colors.onSurfaceVariant,
                            maxLines = 1,
                            overflow = TextOverflow.Ellipsis,
                        )
                    }
                    listing?.path?.let { path ->
                        IconButton(onClick = { load(path) }, enabled = !busy) {
                            Icon(Icons.Default.Refresh, contentDescription = stringResource(R.string.sftp_refresh))
                        }
                    }
                    IconButton(onClick = onClose, modifier = Modifier.testTag("sftp_close_preview")) {
                        Icon(Icons.Default.Close, contentDescription = stringResource(R.string.sftp_close))
                    }
                }
            }

            if (busy) LinearProgressIndicator(Modifier.fillMaxWidth().clip(RoundedCornerShape(4.dp)))

            bannerInfo?.let { info ->
                Surface(
                    color = colors.primaryContainer, contentColor = colors.onPrimaryContainer,
                    shape = RoundedCornerShape(12.dp), modifier = Modifier.fillMaxWidth(),
                ) {
                    Text(info, Modifier.padding(horizontal = 12.dp, vertical = 8.dp), style = MaterialTheme.typography.bodySmall)
                }
            }

            errorRes?.let { res ->
                Surface(
                    color = colors.errorContainer, contentColor = colors.onErrorContainer,
                    shape = RoundedCornerShape(12.dp), modifier = Modifier.fillMaxWidth().testTag("sftp_browse_error"),
                ) {
                    Text(stringResource(res), Modifier.padding(12.dp), style = MaterialTheme.typography.bodyMedium)
                }
            }

            val current = listing
            if (current == null) {
                if (!busy && errorRes != null) {
                    Button(onClick = { load(initialPath) }) { Text(stringResource(R.string.sftp_refresh)) }
                }
            } else {
                // Breadcrumb Bar
                Surface(
                    shape = RoundedCornerShape(12.dp),
                    color = colors.surfaceContainerHigh,
                    border = BorderStroke(1.dp, colors.outlineVariant.copy(alpha = 0.5f)),
                    modifier = Modifier.fillMaxWidth(),
                ) {
                    Row(
                        Modifier.fillMaxWidth().padding(horizontal = 10.dp, vertical = 6.dp),
                        verticalAlignment = Alignment.CenterVertically,
                        horizontalArrangement = Arrangement.spacedBy(8.dp),
                    ) {
                        Icon(Icons.Default.FolderOpen, null, tint = colors.primary, modifier = Modifier.size(18.dp))
                        Text(
                            current.path.label,
                            Modifier.weight(1f).horizontalScroll(rememberScrollState()),
                            style = MaterialTheme.typography.labelLarge,
                            fontFamily = FontFamily.Monospace,
                            maxLines = 1,
                        )
                        current.path.parent?.let {
                            FilledTonalIconButton(
                                onClick = { load(SftpPath.Root) }, enabled = !busy, modifier = Modifier.size(30.dp),
                            ) { Icon(Icons.Default.Home, contentDescription = "~", modifier = Modifier.size(16.dp)) }
                        }
                    }
                }

                // Compact Quick-Action Bar (↑ Up, Upload, New Folder)
                Row(
                    Modifier.fillMaxWidth().horizontalScroll(rememberScrollState()),
                    horizontalArrangement = Arrangement.spacedBy(8.dp),
                    verticalAlignment = Alignment.CenterVertically,
                ) {
                    SftpQuickActionChip(
                        icon = Icons.Default.ArrowUpward,
                        label = stringResource(R.string.sftp_up),
                        enabled = !busy && current.path.parent != null,
                        onClick = { current.path.parent?.let { load(it) } },
                    )
                    if (actions.upload != null) {
                        SftpQuickActionChip(
                            icon = Icons.Default.UploadFile,
                            label = stringResource(R.string.sftp_upload),
                            enabled = !busy,
                            highlighted = true,
                            onClick = { chooseDocument { uploadLauncher.launch(arrayOf("*/*")) } },
                        )
                    }
                    if (actions.createFolder != null) {
                        SftpQuickActionChip(
                            icon = Icons.Default.CreateNewFolder,
                            label = stringResource(R.string.sftp_new_folder),
                            enabled = !busy,
                            onClick = { showNewFolder = true },
                        )
                    }
                }

                if (current.limited) Text(stringResource(R.string.sftp_listing_limited), color = colors.onSurfaceVariant, style = MaterialTheme.typography.bodySmall)
                if (current.items.isEmpty()) {
                    Surface(shape = RoundedCornerShape(14.dp), color = colors.surfaceContainerLow, modifier = Modifier.fillMaxWidth()) {
                        Text(stringResource(R.string.sftp_empty), Modifier.padding(16.dp), color = colors.onSurfaceVariant)
                    }
                }

                LazyColumn(Modifier.weight(1f), verticalArrangement = Arrangement.spacedBy(6.dp)) {
                    items(current.items, key = { it.name }) { entry ->
                        val child = if (entry.folder) current.path.child(entry.name) else null
                        var itemMenu by remember(entry.name) { mutableStateOf(false) }

                        val metaParts = buildList {
                            entry.permissions?.let { mode ->
                                if (compactWidth) {
                                    add(formatOctalPermissions(mode))
                                } else {
                                    add("${formatUnixPermissions(mode, entry.folder)} (${formatOctalPermissions(mode)})")
                                }
                            }
                            when {
                                entry.link -> add(stringResource(R.string.sftp_link_unavailable))
                                entry.folder -> add(stringResource(R.string.sftp_folder_kind))
                                entry.byteSize != null -> add(formatReadableSize(entry.byteSize))
                            }
                        }

                        Surface(
                            shape = RoundedCornerShape(13.dp),
                            color = colors.surfaceContainerLow,
                            border = BorderStroke(0.5.dp, colors.outlineVariant.copy(alpha = 0.45f)),
                            modifier = Modifier
                                .fillMaxWidth()
                                .clip(RoundedCornerShape(13.dp))
                                .clickable(enabled = !busy) {
                                    when {
                                        child != null -> load(child)
                                        !entry.folder && !entry.link && actions.readText != null -> {
                                            runOp(refreshPath = null) {
                                                val content = actions.readText.invoke(current.path, entry.name)
                                                editingItem = entry.name to content
                                            }
                                        }
                                    }
                                },
                        ) {
                            Row(
                                Modifier.fillMaxWidth().padding(start = 12.dp, end = 4.dp, top = 10.dp, bottom = 10.dp),
                                verticalAlignment = Alignment.CenterVertically,
                                horizontalArrangement = Arrangement.spacedBy(10.dp),
                            ) {
                                Surface(
                                    shape = RoundedCornerShape(10.dp),
                                    color = when {
                                        entry.folder -> folderBadgeBg
                                        entry.link -> colors.surfaceContainerHighest
                                        else -> fileBadgeBg
                                    },
                                    modifier = Modifier.size(36.dp),
                                ) {
                                    Box(contentAlignment = Alignment.Center) {
                                        Icon(
                                            when {
                                                entry.link -> Icons.Default.Link
                                                entry.folder -> Icons.Default.Folder
                                                else -> Icons.Default.Description
                                            },
                                            contentDescription = null,
                                            tint = when {
                                                entry.folder -> folderBadgeTint
                                                entry.link -> colors.onSurfaceVariant
                                                else -> fileBadgeTint
                                            },
                                            modifier = Modifier.size(19.dp),
                                        )
                                    }
                                }
                                Column(Modifier.weight(1f), verticalArrangement = Arrangement.spacedBy(2.dp)) {
                                    Text(
                                        entry.name,
                                        style = MaterialTheme.typography.bodyMedium,
                                        fontWeight = FontWeight.Medium,
                                        maxLines = 2,
                                        overflow = TextOverflow.Ellipsis,
                                    )
                                    if (metaParts.isNotEmpty()) {
                                        Text(
                                            metaParts.joinToString(" · "),
                                            style = MaterialTheme.typography.labelSmall,
                                            fontFamily = FontFamily.Monospace,
                                            color = colors.onSurfaceVariant,
                                            maxLines = 1,
                                            overflow = TextOverflow.Ellipsis,
                                        )
                                    }
                                }
                                if (!entry.link) {
                                    Box {
                                        IconButton(onClick = { itemMenu = true }, enabled = !busy) {
                                            Icon(Icons.Default.MoreVert, contentDescription = stringResource(R.string.sftp_more_actions))
                                        }
                                        DropdownMenu(expanded = itemMenu, onDismissRequest = { itemMenu = false }) {
                                            if (child != null) {
                                                DropdownMenuItem(
                                                    text = { Text(stringResource(R.string.sftp_open_folder)) },
                                                    leadingIcon = { Icon(Icons.Default.FolderOpen, null) },
                                                    onClick = { itemMenu = false; load(child) },
                                                )
                                            }
                                            if (!entry.folder && actions.readText != null) {
                                                DropdownMenuItem(
                                                    text = { Text(stringResource(R.string.sftp_edit_text)) },
                                                    leadingIcon = { Icon(Icons.Default.Edit, null) },
                                                    onClick = {
                                                        itemMenu = false
                                                        runOp(refreshPath = null) {
                                                            val content = actions.readText.invoke(current.path, entry.name)
                                                            editingItem = entry.name to content
                                                        }
                                                    },
                                                )
                                            }
                                            if (!entry.folder && actions.download != null) {
                                                DropdownMenuItem(
                                                    text = { Text(stringResource(R.string.sftp_download)) },
                                                    leadingIcon = { Icon(Icons.Default.Download, null) },
                                                    onClick = {
                                                        itemMenu = false
                                                        pendingDownloadName = entry.name
                                                        chooseDocument { downloadLauncher.launch(entry.name) }
                                                    },
                                                )
                                            }
                                            if (actions.chmod != null) {
                                                DropdownMenuItem(
                                                    text = { Text(stringResource(R.string.sftp_chmod)) },
                                                    leadingIcon = { Icon(Icons.Default.Security, null) },
                                                    onClick = { itemMenu = false; chmodItem = entry },
                                                )
                                            }
                                            if (actions.rename != null) {
                                                DropdownMenuItem(
                                                    text = { Text(stringResource(R.string.sftp_rename)) },
                                                    leadingIcon = { Icon(Icons.AutoMirrored.Filled.DriveFileMove, null) },
                                                    onClick = { itemMenu = false; renameItem = entry },
                                                )
                                            }
                                            if (actions.delete != null) {
                                                HorizontalDivider()
                                                DropdownMenuItem(
                                                    text = { Text(stringResource(R.string.sftp_delete), color = colors.error) },
                                                    leadingIcon = { Icon(Icons.Default.Delete, null, tint = colors.error) },
                                                    onClick = { itemMenu = false; deleteItem = entry },
                                                )
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }
    }

    // Inline Monospace File Editor Dialog
    editingItem?.let { (fileName, initialContent) ->
        val path = listing?.path ?: initialPath
        var draft by remember(fileName, initialContent) { mutableStateOf(initialContent) }
        AlertDialog(
            onDismissRequest = { if (!busy) editingItem = null },
            title = { Text(fileName, maxLines = 1, overflow = TextOverflow.Ellipsis) },
            text = {
                OutlinedTextField(
                    value = draft,
                    onValueChange = { draft = it },
                    textStyle = TextStyle(fontFamily = FontFamily.Monospace, fontSize = 12.sp),
                    modifier = Modifier.fillMaxWidth().heightIn(min = 240.dp, max = 420.dp),
                )
            },
            confirmButton = {
                Button(
                    enabled = !busy && actions.writeText != null,
                    onClick = {
                        val contentToSave = draft
                        editingItem = null
                        runOp(onSuccessMsg = context.getString(R.string.sftp_saved, fileName), refreshPath = path) {
                            actions.writeText?.invoke(path, fileName, contentToSave)
                        }
                    },
                ) { Text(stringResource(R.string.sftp_save)) }
            },
            dismissButton = {
                TextButton(onClick = { editingItem = null }) { Text(stringResource(R.string.cancel)) }
            },
        )
    }

    // Chmod Dialog (Octal + Interactive R/W/X Checkboxes)
    chmodItem?.let { target ->
        val path = listing?.path ?: initialPath
        var mode by remember(target.name) { mutableIntStateOf(target.permissions ?: if (target.folder) 0b111_101_101 else 0b110_100_100) }
        var octalText by remember(target.name) { mutableStateOf(formatOctalPermissions(mode)) }
        AlertDialog(
            onDismissRequest = { chmodItem = null },
            title = { Text("${stringResource(R.string.sftp_chmod)} · ${target.name}", maxLines = 1, overflow = TextOverflow.Ellipsis) },
            text = {
                Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
                    OutlinedTextField(
                        value = octalText,
                        onValueChange = { v ->
                            octalText = v.filter { it in '0'..'7' }.take(4)
                            parseOctalPermissions(octalText)?.let { mode = it }
                        },
                        singleLine = true,
                        label = { Text(stringResource(R.string.sftp_permissions_octal)) },
                        supportingText = { Text(formatUnixPermissions(mode, target.folder), fontFamily = FontFamily.Monospace) },
                    )
                    listOf(
                        Triple(R.string.sftp_perm_owner, 6, 0),
                        Triple(R.string.sftp_perm_group, 3, 1),
                        Triple(R.string.sftp_perm_other, 0, 2),
                    ).forEach { (labelRes, shift, _) ->
                        Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(6.dp)) {
                            Text(stringResource(labelRes), modifier = Modifier.width(64.dp), style = MaterialTheme.typography.bodySmall)
                            listOf("R" to 4, "W" to 2, "X" to 1).forEach { (bitLabel, bit) ->
                                val mask = bit shl shift
                                FilterChip(
                                    selected = (mode and mask) != 0,
                                    onClick = { mode = mode xor mask; octalText = formatOctalPermissions(mode) },
                                    label = { Text(bitLabel, fontFamily = FontFamily.Monospace) },
                                )
                            }
                        }
                    }
                }
            },
            confirmButton = {
                Button(
                    enabled = parseOctalPermissions(octalText) != null,
                    onClick = {
                        val nextMode = parseOctalPermissions(octalText) ?: return@Button
                        chmodItem = null
                        runOp(refreshPath = path) { actions.chmod?.invoke(path, target.name, nextMode) }
                    },
                ) { Text(stringResource(R.string.sftp_save)) }
            },
            dismissButton = { TextButton(onClick = { chmodItem = null }) { Text(stringResource(R.string.cancel)) } },
        )
    }

    // New Folder Dialog
    if (showNewFolder) {
        val path = listing?.path ?: initialPath
        var folderName by remember { mutableStateOf("") }
        AlertDialog(
            onDismissRequest = { showNewFolder = false },
            title = { Text(stringResource(R.string.sftp_new_folder)) },
            text = {
                OutlinedTextField(
                    value = folderName,
                    onValueChange = { folderName = it.take(128) },
                    singleLine = true,
                    label = { Text(stringResource(R.string.sftp_folder_name)) },
                )
            },
            confirmButton = {
                Button(
                    enabled = SftpPath.safeName(folderName.trim()),
                    onClick = {
                        val name = folderName.trim()
                        showNewFolder = false
                        runOp(refreshPath = path) { actions.createFolder?.invoke(path, name) }
                    },
                ) { Text(stringResource(R.string.sftp_save)) }
            },
            dismissButton = { TextButton(onClick = { showNewFolder = false }) { Text(stringResource(R.string.cancel)) } },
        )
    }

    // Rename Dialog
    renameItem?.let { target ->
        val path = listing?.path ?: initialPath
        var nextName by remember(target.name) { mutableStateOf(target.name) }
        AlertDialog(
            onDismissRequest = { renameItem = null },
            title = { Text(stringResource(R.string.sftp_rename)) },
            text = {
                OutlinedTextField(
                    value = nextName,
                    onValueChange = { nextName = it.take(128) },
                    singleLine = true,
                    label = { Text(stringResource(R.string.sftp_new_name)) },
                )
            },
            confirmButton = {
                Button(
                    enabled = SftpPath.safeName(nextName.trim()) && nextName.trim() != target.name,
                    onClick = {
                        val trimmed = nextName.trim()
                        renameItem = null
                        runOp(refreshPath = path) { actions.rename?.invoke(path, target.name, trimmed) }
                    },
                ) { Text(stringResource(R.string.sftp_save)) }
            },
            dismissButton = { TextButton(onClick = { renameItem = null }) { Text(stringResource(R.string.cancel)) } },
        )
    }

    // Delete Confirmation Dialog
    deleteItem?.let { target ->
        val path = listing?.path ?: initialPath
        AlertDialog(
            onDismissRequest = { deleteItem = null },
            title = { Text(stringResource(R.string.sftp_delete)) },
            text = {
                Text(
                    stringResource(
                        if (target.folder) R.string.sftp_delete_dir_confirm else R.string.sftp_delete_confirm,
                        target.name,
                    ),
                )
            },
            confirmButton = {
                TextButton(
                    onClick = {
                        deleteItem = null
                        runOp(refreshPath = path) { actions.delete?.invoke(path, target.name) }
                    },
                ) { Text(stringResource(R.string.sftp_delete), color = colors.error) }
            },
            dismissButton = { TextButton(onClick = { deleteItem = null }) { Text(stringResource(R.string.cancel)) } },
        )
    }
}

@Composable
private fun SftpQuickActionChip(
    icon: ImageVector,
    label: String,
    enabled: Boolean,
    highlighted: Boolean = false,
    onClick: () -> Unit,
) {
    val colors = MaterialTheme.colorScheme
    val container = when {
        !enabled -> colors.surfaceContainerLow
        highlighted -> colors.primaryContainer
        else -> colors.surfaceContainerHigh
    }
    val content = when {
        !enabled -> colors.onSurfaceVariant.copy(alpha = 0.45f)
        highlighted -> colors.onPrimaryContainer
        else -> colors.onSurface
    }
    Surface(
        shape = RoundedCornerShape(10.dp),
        color = container,
        border = BorderStroke(0.8.dp, if (highlighted && enabled) colors.primary.copy(alpha = 0.35f) else colors.outlineVariant.copy(alpha = 0.5f)),
        modifier = Modifier
            .height(32.dp)
            .clip(RoundedCornerShape(10.dp))
            .clickable(enabled = enabled, onClick = onClick),
    ) {
        Row(
            Modifier.padding(horizontal = 10.dp),
            verticalAlignment = Alignment.CenterVertically,
            horizontalArrangement = Arrangement.spacedBy(5.dp),
        ) {
            Icon(icon, contentDescription = null, tint = content, modifier = Modifier.size(15.dp))
            Text(
                label,
                style = MaterialTheme.typography.labelSmall,
                fontWeight = if (highlighted) FontWeight.SemiBold else FontWeight.Medium,
                color = content,
                maxLines = 1,
                softWrap = false,
            )
        }
    }
}

private fun resolveDocumentName(context: android.content.Context, uri: Uri): String? {
    context.contentResolver.query(uri, arrayOf(OpenableColumns.DISPLAY_NAME), null, null, null)?.use { cursor ->
        if (cursor.moveToFirst()) {
            val idx = cursor.getColumnIndex(OpenableColumns.DISPLAY_NAME)
            if (idx >= 0) {
                val candidate = cursor.getString(idx)?.trim()
                if (!candidate.isNullOrEmpty() && SftpPath.safeName(candidate)) return candidate
            }
        }
    }
    return uri.lastPathSegment?.substringAfterLast('/')?.takeIf { SftpPath.safeName(it) }
}

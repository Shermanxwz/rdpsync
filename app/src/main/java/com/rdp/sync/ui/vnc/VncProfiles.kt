// SPDX-License-Identifier: MIT
package com.rdp.sync.ui.vnc

import androidx.compose.foundation.layout.*
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.itemsIndexed
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.ArrowBack
import androidx.compose.material.icons.filled.*
import androidx.compose.material.icons.outlined.ConnectedTv
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalConfiguration
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.lifecycle.compose.LifecycleResumeEffect
import com.rdp.sync.R
import com.rdp.sync.manager.SyncDirection
import com.rdp.sync.security.WebDavSettings
import com.rdp.sync.ui.components.ProductIcon
import com.rdp.sync.ui.components.ProductNotice
import com.rdp.sync.ui.components.SectionHeading
import com.rdp.sync.ui.screens.ProfileCard
import com.rdp.sync.ui.screens.ProfileSyncMenu
import com.rdp.sync.vnc.*
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext

@Composable
internal fun VncProfile.osName() = if (targetOs == "generic") stringResource(R.string.vnc_generic) else osLabel

@Composable
internal fun VncBack(onBack: () -> Unit) {
    IconButton(onClick = onBack) { Icon(Icons.AutoMirrored.Filled.ArrowBack, stringResource(R.string.back)) }
}

@OptIn(ExperimentalMaterial3Api::class)
@Composable
internal fun VncListScreen(settings: WebDavSettings, onSettings: () -> Unit, onBack: () -> Unit, navigate: (String) -> Unit) {
    val context = LocalContext.current
    val store = remember(context) { LocalVncProfiles(context) }
    val scope = rememberCoroutineScope()
    val compact = LocalConfiguration.current.screenWidthDp <= 400
    var rows by remember { mutableStateOf<List<VncProfile>>(emptyList()) }
    var busy by remember { mutableStateOf(false) }
    var ready by remember { mutableStateOf(false) }
    var query by remember { mutableStateOf("") }
    var search by remember { mutableStateOf(false) }
    var reorder by remember { mutableStateOf(false) }
    var delete by remember { mutableStateOf<VncProfile?>(null) }
    var sync by remember { mutableStateOf<SyncDirection?>(null) }
    val snackbar = remember { SnackbarHostState() }

    fun applyRows(syncing: Boolean = false, action: (List<VncProfile>) -> List<VncProfile>) {
        if (busy) return
        busy = true
        val expected = rows
        scope.launch {
            val result = withContext(Dispatchers.IO) { runCatching { action(expected) } }
            busy = false
            result.onSuccess {
                rows = it
                ready = true
                if (it.size < 2) reorder = false
                if (syncing) snackbar.showSnackbar(context.getString(R.string.vnc_sync_done))
            }.onFailure {
                val message = when {
                    it is VncDavConflict -> R.string.vnc_sync_conflict
                    syncing -> R.string.vnc_sync_failed
                    else -> R.string.vnc_failed
                }
                snackbar.showSnackbar(context.getString(message))
            }
        }
    }

    LifecycleResumeEffect(store) {
        applyRows { store.snapshot().profiles }
        onPauseOrDispose { }
    }
    val sshHosts = rememberVncSshHosts(rows.any { it.tunneled })
    var files by remember { mutableStateOf<VncProfile?>(null) }
    files?.let { VncFiles(it) { files = null } }
    val visible = rows.filter { p ->
        query.isBlank() || (listOf(p.name, p.address, p.username, p.group, p.osLabel, p.targetOs) + p.tags)
            .any { it.contains(query.trim(), ignoreCase = true) }
    }
    Scaffold(snackbarHost = { SnackbarHost(snackbar) }, topBar = {
        TopAppBar(title = { Text(stringResource(R.string.vnc_hosts)) }, navigationIcon = { VncBack(onBack) }, actions = {
            if (rows.isNotEmpty() && !reorder) IconButton(onClick = { search = !search; query = "" }) {
                Icon(if (search) Icons.Default.Close else Icons.Default.Search, stringResource(R.string.vnc_search))
            }
            if (rows.size > 1) IconButton(enabled = !busy, onClick = { search = false; query = ""; reorder = !reorder }) {
                Icon(if (reorder) Icons.Default.Check else Icons.Default.SwapVert,
                    stringResource(if (reorder) R.string.reorder_done else R.string.reorder_devices))
            }
            ProfileSyncMenu(ready && !busy && !reorder, busy) { direction ->
                if (settings.unavailable || settings.url.isBlank() || settings.username.isBlank() || settings.password.isEmpty()) onSettings()
                else sync = direction
            }
            IconButton(enabled = !busy, onClick = onSettings) { Icon(Icons.Default.Settings, stringResource(R.string.settings)) }
        })
    }, bottomBar = {
        if (!reorder) Surface {
            Box(Modifier.fillMaxWidth().navigationBarsPadding().padding(16.dp), contentAlignment = Alignment.Center) {
                Button(onClick = { navigate("vnc_edit") }, enabled = ready && !busy && rows.size < 500,
                    modifier = Modifier.widthIn(max = 840.dp).fillMaxWidth().heightIn(min = 52.dp).testTag("vnc_add")) {
                    Icon(Icons.Default.Add, null)
                    Spacer(Modifier.width(8.dp))
                    Text(stringResource(R.string.vnc_add))
                }
            }
        }
    }) { padding ->
        Box(Modifier.fillMaxSize().padding(padding), contentAlignment = Alignment.TopCenter) {
            LazyColumn(Modifier.widthIn(max = 840.dp).fillMaxSize().testTag("vnc_list"),
                contentPadding = PaddingValues(if (compact) 16.dp else 24.dp), verticalArrangement = Arrangement.spacedBy(12.dp)) {
                item {
                    if (search) OutlinedTextField(query, { query = it.take(128) }, Modifier.fillMaxWidth().testTag("vnc_query"),
                        label = { Text(stringResource(R.string.vnc_search)) }, singleLine = true)
                    else if (rows.isNotEmpty()) Text(if (reorder) stringResource(R.string.reorder_hint)
                        else stringResource(R.string.profiles_count, rows.size), color = MaterialTheme.colorScheme.onSurfaceVariant)
                }
                if (ready && visible.isEmpty()) item {
                    Card(Modifier.fillMaxWidth(), colors = CardDefaults.cardColors(containerColor = MaterialTheme.colorScheme.surfaceContainerLow)) {
                        Column(Modifier.padding(24.dp), verticalArrangement = Arrangement.spacedBy(16.dp)) {
                            ProductIcon(Icons.Outlined.ConnectedTv)
                            Text(stringResource(if (rows.isEmpty()) R.string.vnc_empty else R.string.ssh_hosts_no_matches))
                        }
                    }
                }
                itemsIndexed(visible, key = { _, row -> row.id }) { index, row ->
                    fun move(to: Int) {
                        if (!reorder || to !in rows.indices) return
                        applyRows { expected ->
                            store.edit(expected) { state ->
                                val next = state.profiles.toMutableList()
                                next.add(to, next.removeAt(index))
                                state.update(next.mapIndexed { i, p -> p.copy(sortOrder = i) })
                            }
                        }
                    }
                    ProfileCard(name = row.name, host = row.host, port = row.port, username = row.username,
                        icon = Icons.Outlined.ConnectedTv, badge = stringResource(if (row.tunneled) R.string.vnc_tunnel else R.string.vnc_direct),
                        detail = (listOf(row.osName(), row.group) + row.tags).filter(String::isNotBlank).take(5).joinToString(" · "),
                        compact = compact, reorderMode = reorder, enabled = !busy,
                        canMoveUp = index > 0 && !busy, canMoveDown = index < visible.lastIndex && !busy,
                        onMoveUp = { move(index - 1) }, onMoveDown = { move(index + 1) }, onPinTop = { move(0) },
                        onClick = { navigate("vnc_detail/${row.id}") }, modifier = Modifier.testTag("vnc_card_${row.id}"),
                        actions = {
                            IconButton(onClick = { navigate("vnc_session/${row.id}") }, enabled = !busy) {
                                Icon(Icons.Default.PlayArrow, stringResource(R.string.vnc_connect))
                            }
                            Box {
                                var expanded by remember { mutableStateOf(false) }
                                IconButton(onClick = { expanded = true }, enabled = !busy) {
                                    Icon(Icons.Default.MoreVert, stringResource(R.string.vnc_more))
                                }
                                DropdownMenu(expanded, { expanded = false }) {
                                    if (row.linkedHost(sshHosts) != null) DropdownMenuItem(
                                        text = { Text(stringResource(R.string.vnc_files)) },
                                        leadingIcon = { Icon(Icons.Default.Folder, null) },
                                        modifier = Modifier.testTag("vnc_files_" + row.id),
                                        onClick = { expanded = false; files = row })
                                    DropdownMenuItem(text = { Text(stringResource(R.string.edit)) }, onClick = {
                                        expanded = false; navigate("vnc_edit/${row.id}")
                                    })
                                    DropdownMenuItem(text = { Text(stringResource(R.string.delete), color = MaterialTheme.colorScheme.error) },
                                        onClick = { expanded = false; delete = row })
                                }
                            }
                        })
                }
            }
            if (busy) LinearProgressIndicator(Modifier.fillMaxWidth())
        }
    }
    delete?.let { target ->
        AlertDialog(onDismissRequest = { delete = null }, title = { Text(stringResource(R.string.vnc_remove, target.name)) },
            dismissButton = { TextButton(onClick = { delete = null }) { Text(stringResource(R.string.cancel)) } },
            confirmButton = { TextButton(onClick = {
                delete = null
                applyRows { expected -> store.edit(expected) { state -> state.update(expected.filterNot { it.id == target.id }) } }
            }) { Text(stringResource(R.string.delete)) } })
    }
    sync?.let { direction ->
        val account = remember(direction) { settings }
        var passwords by remember(direction) { mutableStateOf(false) }
        val mode = VncSyncMode.valueOf(direction.name)
        val (title, message) = when (mode) {
            VncSyncMode.MERGE -> R.string.sync_merge to R.string.vnc_merge_hint
            VncSyncMode.UPLOAD -> R.string.sync_upload to R.string.vnc_upload_hint
            VncSyncMode.DOWNLOAD -> R.string.sync_download to R.string.vnc_download_hint
        }
        val target = runCatching { vncDavDocumentUrl(account.url, passwords).toString() }.getOrNull()
        AlertDialog(onDismissRequest = { sync = null },
            title = { Text(stringResource(R.string.vnc_sync_title, stringResource(title))) },
            text = {
                Column(Modifier.verticalScroll(rememberScrollState()), verticalArrangement = Arrangement.spacedBy(10.dp)) {
                    Text(stringResource(message))
                    Text(account.username, style = MaterialTheme.typography.titleSmall)
                    Text(target ?: stringResource(R.string.vnc_sync_failed), style = MaterialTheme.typography.bodySmall)
                    VncToggle(stringResource(R.string.vnc_sync_secret), passwords) { passwords = it }
                    if (passwords) ProductNotice(stringResource(R.string.vnc_sync_warn), error = true)
                }
            },
            dismissButton = { TextButton(onClick = { sync = null }) { Text(stringResource(R.string.cancel)) } },
            confirmButton = { Button(enabled = account == settings && target != null, onClick = {
                sync = null
                val include = passwords
                applyRows(true) { expected -> store.sync(expected, account, mode, include) }
            }) { Text(stringResource(title)) } })
    }
}

@OptIn(ExperimentalMaterial3Api::class)
@Composable
internal fun VncDetailScreen(id: String, onBack: () -> Unit, onEdit: () -> Unit, onConnect: () -> Unit) {
    val context = LocalContext.current
    var row by remember(id) { mutableStateOf<VncProfile?>(null) }
    var error by remember(id) { mutableIntStateOf(0) }
    val scope = rememberCoroutineScope()
    val sshHosts = rememberVncSshHosts(row?.tunneled == true)
    var files by remember(id) { mutableStateOf(false) }
    if (files) row?.let { VncFiles(it) { files = false } }
    LifecycleResumeEffect(id) {
        val job = scope.launch {
            val result = withContext(Dispatchers.IO) { runCatching { LocalVncProfiles(context).snapshot().profiles.find { it.id == id } } }
            row = result.getOrNull()
            error = if (result.isFailure) R.string.vnc_failed else if (row == null) R.string.vnc_missing else 0
        }
        onPauseOrDispose { job.cancel() }
    }
    Scaffold(topBar = {
        TopAppBar(title = { Text("VNC", maxLines = 1, overflow = TextOverflow.Ellipsis) },
            navigationIcon = { VncBack(onBack) }, actions = {
                IconButton(onEdit, enabled = row != null) { Icon(Icons.Default.Edit, stringResource(R.string.edit)) }
            })
    }) { padding ->
        Box(Modifier.fillMaxSize().padding(padding), contentAlignment = Alignment.TopCenter) {
            Column(Modifier.widthIn(max = 720.dp).fillMaxWidth().verticalScroll(rememberScrollState()).padding(20.dp),
                verticalArrangement = Arrangement.spacedBy(16.dp)) {
                if (error != 0) ProductNotice(stringResource(error), true)
                row?.let { p ->
                    ProductIcon(Icons.Outlined.ConnectedTv)
                    Text(p.name, style = MaterialTheme.typography.headlineMedium)
                    SectionHeading(p.address, listOf(p.osName(), stringResource(if (p.tunneled) R.string.vnc_tunnel else R.string.vnc_direct),
                        p.username, p.group).filter(String::isNotBlank).joinToString(" · "))
                    if (p.viewOnly) ProductNotice(stringResource(R.string.vnc_readonly))
                    if (!p.tunneled) ProductNotice(stringResource(R.string.vnc_insecure))
                    Button(onClick = onConnect, modifier = Modifier.fillMaxWidth().heightIn(min = 54.dp)) {
                        Text(stringResource(R.string.vnc_connect))
                    }
                    if (p.linkedHost(sshHosts) != null) OutlinedButton(onClick = { files = true },
                        modifier = Modifier.testTag("vnc_detail_files").fillMaxWidth().heightIn(min = 48.dp)) {
                        Icon(Icons.Default.Folder, null)
                        Spacer(Modifier.width(8.dp))
                        Text(stringResource(R.string.vnc_files))
                    }
                }
            }
        }
    }
}

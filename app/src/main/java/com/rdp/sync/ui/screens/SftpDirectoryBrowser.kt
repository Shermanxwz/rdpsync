// SPDX-License-Identifier: MIT
package com.rdp.sync.ui.screens

import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.clickable
import androidx.compose.foundation.horizontalScroll
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.widthIn
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.Close
import androidx.compose.material.icons.filled.Folder
import androidx.compose.material.icons.filled.InsertDriveFile
import androidx.compose.material.icons.filled.Link
import androidx.compose.material.icons.filled.Refresh
import androidx.compose.material3.AssistChip
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.ListItem
import androidx.compose.material3.ListItemDefaults
import androidx.compose.material3.Surface
import androidx.compose.ui.Alignment
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.material3.Button
import androidx.compose.material3.LinearProgressIndicator
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.rememberUpdatedState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.setValue
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.unit.dp
import androidx.compose.ui.window.Dialog
import androidx.compose.ui.window.DialogProperties
import androidx.compose.ui.window.SecureFlagPolicy
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.LifecycleEventObserver
import com.rdp.sync.R
import com.rdp.sync.network.ssh.HostPinPrompt
import com.rdp.sync.network.ssh.HostPinRequired
import com.rdp.sync.network.ssh.SftpListing
import com.rdp.sync.network.ssh.SftpPath
import com.rdp.sync.network.ssh.SshProfileWire
import com.rdp.sync.network.ssh.SshSavedCredentialRequired
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.launch

@Composable
internal fun SecureSftpDirectoryDialog(
    host: SshProfileWire,
    list: suspend (SftpPath) -> SftpListing,
    onPinRequired: (HostPinPrompt) -> Unit,
    onClose: () -> Unit,
) {
    val context = LocalContext.current
    val owner = remember(context) { context.findSshLifecycleOwner() }
    val latestClose by rememberUpdatedState(onClose)
    if (owner == null || !owner.lifecycle.currentState.isAtLeast(Lifecycle.State.STARTED)) {
        LaunchedEffect(host) { latestClose() }
        return
    }
    DisposableEffect(host, owner) {
        val observer = LifecycleEventObserver { _, event ->
            if (event == Lifecycle.Event.ON_STOP) latestClose()
        }
        owner.lifecycle.addObserver(observer)
        onDispose { owner.lifecycle.removeObserver(observer) }
    }
    Dialog(onDismissRequest = onClose, properties = DialogProperties(
        dismissOnBackPress = true, dismissOnClickOutside = false,
        securePolicy = SecureFlagPolicy.SecureOn, usePlatformDefaultWidth = false,
    )) {
        androidx.compose.material3.Surface(Modifier.fillMaxSize()) {
            SftpDirectoryBrowser(host, list, onPinRequired, onClose)
        }
    }
}

/** Opt-in directory-only surface. Caller should use a SecureOn dialog and forward pins to its existing typed UI. */
@Composable
internal fun SftpDirectoryBrowser(
    host: SshProfileWire,
    list: suspend (SftpPath) -> SftpListing,
    onPinRequired: (HostPinPrompt) -> Unit,
    onClose: () -> Unit,
) {
    var listing by remember(host.id) { mutableStateOf<SftpListing?>(null) }
    var busy by remember(host.id) { mutableStateOf(false) }
    var message by remember(host.id) { mutableStateOf<Int?>(null) }
    val scope = rememberCoroutineScope()
    fun load(path: SftpPath) {
        if (busy) return
        busy = true
        message = null
        scope.launch {
            try { listing = list(path) }
            catch (cancel: CancellationException) { throw cancel }
            catch (pin: HostPinRequired) {
                // Caller closes this browser and shows verification. No retry after approval.
                onPinRequired(pin.prompt)
            }
            catch (_: SshSavedCredentialRequired) { message = R.string.sftp_saved_credential_required }
            catch (_: Exception) { message = R.string.sftp_browser_failed }
            finally { busy = false }
        }
    }

    val colors = MaterialTheme.colorScheme
    Box(Modifier.fillMaxSize(), contentAlignment = Alignment.TopCenter) {
        Column(
            Modifier.widthIn(max = 840.dp).fillMaxSize().testTag("sftp_directory_preview").padding(16.dp),
            verticalArrangement = Arrangement.spacedBy(12.dp),
        ) {
            Row(verticalAlignment = Alignment.CenterVertically, modifier = Modifier.fillMaxWidth()) {
                Column(Modifier.weight(1f), verticalArrangement = Arrangement.spacedBy(4.dp)) {
                    Text(stringResource(R.string.sftp_browser_title), style = MaterialTheme.typography.titleLarge)
                    Text(stringResource(R.string.sftp_target, host.username, host.host, host.port),
                        style = MaterialTheme.typography.bodyMedium, color = colors.onSurfaceVariant)
                }
                listing?.path?.let { path ->
                    IconButton(onClick = { load(path) }, enabled = !busy) {
                        Icon(Icons.Default.Refresh, contentDescription = stringResource(R.string.sftp_refresh))
                    }
                }
                IconButton(onClose, modifier = Modifier.testTag("sftp_close_preview")) {
                    Icon(Icons.Default.Close, contentDescription = stringResource(R.string.sftp_close))
                }
            }
            if (busy) LinearProgressIndicator(Modifier.fillMaxWidth())
            message?.let {
                Surface(color = colors.errorContainer, contentColor = colors.onErrorContainer,
                    shape = MaterialTheme.shapes.medium, modifier = Modifier.fillMaxWidth().testTag("sftp_browse_error")) {
                    Text(stringResource(it), Modifier.padding(12.dp), style = MaterialTheme.typography.bodyMedium)
                }
            }
            val current = listing
            if (current == null) {
                Surface(
                    modifier = Modifier.fillMaxWidth(),
                    shape = MaterialTheme.shapes.large,
                    color = colors.surfaceContainerLow,
                    border = BorderStroke(1.dp, colors.outlineVariant),
                ) {
                    Column(Modifier.padding(16.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                        Icon(Icons.Default.Folder, contentDescription = null, tint = colors.primary)
                        Text(stringResource(R.string.sftp_read_only), style = MaterialTheme.typography.titleMedium)
                        Text(stringResource(R.string.sftp_uses_saved_credential), style = MaterialTheme.typography.bodyMedium,
                            color = colors.onSurfaceVariant)
                        Button(onClick = { load(SftpPath.Root) }, enabled = !busy,
                            modifier = Modifier.testTag("sftp_confirm_browse")) {
                            Text(stringResource(R.string.sftp_browse_home))
                        }
                    }
                }
            } else {
                Surface(shape = MaterialTheme.shapes.medium, color = colors.surfaceContainerHigh,
                    border = BorderStroke(1.dp, colors.outlineVariant), modifier = Modifier.fillMaxWidth()) {
                    Column(Modifier.padding(horizontal = 12.dp, vertical = 4.dp)) {
                        Text(current.path.label, Modifier.horizontalScroll(rememberScrollState()),
                            style = MaterialTheme.typography.titleMedium, maxLines = 1)
                        current.path.parent?.let { parent ->
                            Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                                AssistChip(onClick = { load(SftpPath.Root) }, enabled = !busy, label = { Text("~") })
                                TextButton(onClick = { load(parent) }, enabled = !busy) { Text(stringResource(R.string.sftp_up)) }
                            }
                        }
                    }
                }
                if (current.limited) Text(stringResource(R.string.sftp_listing_limited), color = colors.onSurfaceVariant)
                if (current.items.isEmpty()) {
                    Surface(shape = MaterialTheme.shapes.medium, color = colors.surfaceContainerLow) {
                        Text(stringResource(R.string.sftp_empty), Modifier.fillMaxWidth().padding(12.dp))
                    }
                }
                LazyColumn(Modifier.weight(1f), verticalArrangement = Arrangement.spacedBy(4.dp)) {
                    items(current.items, key = { it.name }) { entry ->
                        val child = if (entry.folder) current.path.child(entry.name) else null
                        val secondary = when {
                            entry.link -> stringResource(R.string.sftp_link_unavailable)
                            entry.folder -> stringResource(R.string.sftp_folder_kind)
                            entry.byteSize != null -> stringResource(R.string.sftp_size_bytes, entry.byteSize)
                            else -> null
                        }
                        val supporting: (@Composable () -> Unit)? = if (secondary == null) null else {
                            { Text(secondary) }
                        }
                        ListItem(
                            headlineContent = { Text(entry.name, maxLines = 2, overflow = TextOverflow.Ellipsis) },
                            supportingContent = supporting,
                            leadingContent = {
                                Icon(when {
                                    entry.link -> Icons.Default.Link
                                    entry.folder -> Icons.Default.Folder
                                    else -> Icons.Default.InsertDriveFile
                                }, contentDescription = null, tint = colors.primary)
                            },
                            colors = ListItemDefaults.colors(containerColor = colors.surfaceContainerLow),
                            modifier = if (child == null) Modifier else Modifier.clickable(enabled = !busy, role = Role.Button) { load(child) },
                        )
                    }
                }
            }
        }
    }
}

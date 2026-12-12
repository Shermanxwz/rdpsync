// SPDX-License-Identifier: MIT
package com.rdp.sync.ui.screens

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

    Column(Modifier.fillMaxSize().testTag("sftp_directory_preview").padding(16.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
        Text(stringResource(R.string.sftp_browser_title), style = MaterialTheme.typography.titleLarge)
        Text(stringResource(R.string.sftp_target, host.username, host.host, host.port))
        Text(stringResource(R.string.sftp_read_only))
        Text(stringResource(R.string.sftp_uses_saved_credential))
        if (busy) LinearProgressIndicator(Modifier.fillMaxWidth())
        message?.let { Text(stringResource(it), Modifier.testTag("sftp_browse_error")) }
        Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
            TextButton(onClose, modifier = Modifier.testTag("sftp_close_preview")) { Text(stringResource(R.string.sftp_close)) }
            if (listing == null) Button(onClick = { load(SftpPath.Root) }, enabled = !busy,
                modifier = Modifier.testTag("sftp_confirm_browse")) { Text(stringResource(R.string.sftp_browse_home)) }
            listing?.path?.parent?.let { parent ->
                TextButton(onClick = { load(parent) }, enabled = !busy) { Text(stringResource(R.string.sftp_up)) }
            }
            listing?.path?.let { path ->
                TextButton(onClick = { load(path) }, enabled = !busy) { Text(stringResource(R.string.sftp_refresh)) }
            }
        }
        listing?.let { current ->
            Text(current.path.label, style = MaterialTheme.typography.titleMedium)
            if (current.limited) Text(stringResource(R.string.sftp_listing_limited))
            if (current.items.isEmpty()) Text(stringResource(R.string.sftp_empty))
            LazyColumn(Modifier.weight(1f)) {
                items(current.items, key = { it.name }) { entry ->
                    val child = if (entry.folder) current.path.child(entry.name) else null
                    if (child != null) {
                        TextButton(onClick = { load(child) }, enabled = !busy, modifier = Modifier.fillMaxWidth()) {
                            Text(stringResource(R.string.sftp_folder, entry.name))
                        }
                    } else {
                        val text = when {
                            entry.link -> stringResource(R.string.sftp_link, entry.name)
                            entry.byteSize != null -> stringResource(R.string.sftp_file, entry.name, entry.byteSize)
                            else -> entry.name
                        }
                        Text(text, Modifier.padding(horizontal = 12.dp, vertical = 8.dp))
                    }
                }
            }
        }
    }
}

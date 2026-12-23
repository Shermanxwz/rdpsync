// SPDX-License-Identifier: MIT
package com.rdp.sync.ui.vnc

import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.res.stringResource
import androidx.lifecycle.compose.LifecycleResumeEffect
import com.rdp.sync.R
import com.rdp.sync.network.ssh.LocalSshProfiles
import com.rdp.sync.network.ssh.SshProfileWire
import com.rdp.sync.ui.screens.SavedSftpDialog
import com.rdp.sync.vnc.VncProfile
import com.rdp.sync.vnc.linkedHost
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext

@Composable
internal fun rememberVncSshHosts(needed: Boolean): List<SshProfileWire> {
    if (!needed) return emptyList()
    val app = LocalContext.current.applicationContext
    val scope = rememberCoroutineScope()
    var hosts by remember { mutableStateOf(emptyList<SshProfileWire>()) }
    LifecycleResumeEffect(app) {
        val load = scope.launch {
            hosts = withContext(Dispatchers.IO) { runCatching { LocalSshProfiles(app).list() }.getOrDefault(emptyList()) }
        }
        onPauseOrDispose { load.cancel() }
    }
    return hosts
}

/** Resolve the link again at open, independently of the card snapshot or the active forward. */
@Composable
internal fun VncFiles(profile: VncProfile, onClose: () -> Unit) {
    val app = LocalContext.current.applicationContext
    var host by remember(profile) { mutableStateOf<SshProfileWire?>(null) }
    var error by remember(profile) { mutableIntStateOf(0) }
    LaunchedEffect(profile) {
        val result = withContext(Dispatchers.IO) { runCatching { profile.linkedHost(LocalSshProfiles(app).list()) } }
        host = result.getOrNull()
        if (host == null) error = if (result.isFailure) R.string.ssh_hosts_storage_error else R.string.vnc_host_missing
    }
    host?.let { SavedSftpDialog(it, onClose) }
    if (error != 0) AlertDialog(onDismissRequest = onClose, text = { Text(stringResource(error)) },
        confirmButton = { TextButton(onClose) { Text(stringResource(R.string.done)) } })
}

// SPDX-License-Identifier: MIT
package com.rdp.sync.ui.screens

import android.content.ActivityNotFoundException
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.lazy.LazyRow
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.ArrowBack
import androidx.compose.material.icons.filled.Add
import androidx.compose.material.icons.filled.Close
import androidx.compose.material.icons.filled.Edit
import androidx.compose.material.icons.filled.Folder
import androidx.compose.material.icons.filled.MoreVert
import androidx.compose.material3.DropdownMenu
import androidx.compose.material3.DropdownMenuItem
import androidx.compose.material.icons.filled.Search
import androidx.compose.material.icons.filled.Terminal
import androidx.compose.material3.CardDefaults
import androidx.compose.material3.FilterChip
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.ui.Alignment
import androidx.compose.ui.text.style.TextOverflow
import com.rdp.sync.ui.components.ProductIcon
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Button
import androidx.compose.material3.Card
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.LinearProgressIndicator
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Scaffold
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.material3.TopAppBar
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.setValue
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.text.input.PasswordVisualTransformation
import androidx.compose.ui.unit.dp
import androidx.compose.ui.window.DialogProperties
import androidx.compose.ui.window.SecureFlagPolicy
import com.rdp.sync.R
import com.rdp.sync.network.ssh.AndroidSshTransport
import com.rdp.sync.network.ssh.HostPinPrompt
import com.rdp.sync.network.ssh.HostPinRequired
import com.rdp.sync.network.ssh.LocalSshCredentialStore
import com.rdp.sync.network.ssh.LocalSshHostPins
import com.rdp.sync.network.ssh.LocalSshProfiles
import com.rdp.sync.network.ssh.SavedSftpDirectoryReader
import com.rdp.sync.network.ssh.SftpBrowseFailed
import com.rdp.sync.network.ssh.SshAuth
import com.rdp.sync.network.ssh.SshDavConfirmationTarget
import com.rdp.sync.network.ssh.SshDavConflict
import com.rdp.sync.network.ssh.SshDavReadOnly
import com.rdp.sync.network.ssh.SshDavSettingsChanged
import com.rdp.sync.network.ssh.SshManualSyncResult
import com.rdp.sync.network.ssh.SshManualSyncWriteUncertain
import com.rdp.sync.network.ssh.SshProfileIdentityConflict
import com.rdp.sync.network.ssh.SshProfileMergeConflict
import com.rdp.sync.network.ssh.SshEndpoint
import com.rdp.sync.network.ssh.SshProfileWire
import com.rdp.sync.network.ssh.SshSavedCredentialRequired
import com.rdp.sync.network.ssh.SshTerminalSession
import com.rdp.sync.network.ssh.openTerminal
import com.rdp.sync.network.ssh.readSshPrivateKey
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineStart
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.flow.collect
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import java.io.IOException
import java.util.UUID
import java.util.concurrent.atomic.AtomicReference

private data class EditHost(val source: SshProfileWire? = null)

@Composable
private fun SshHostFilters(label: String, choices: List<String>, selected: String?, select: (String?) -> Unit) {
    Column(Modifier.padding(horizontal = 16.dp)) {
        Text(label, style = MaterialTheme.typography.labelMedium, color = MaterialTheme.colorScheme.onSurfaceVariant)
        LazyRow(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
            items((listOfNotNull(selected) + choices).distinct(), key = { it }) { value ->
                FilterChip(selected = selected == value, onClick = { select(value.takeUnless { it == selected }) },
                    label = { Text(value, maxLines = 1, overflow = TextOverflow.Ellipsis) })
            }
        }
    }
}

@OptIn(ExperimentalMaterial3Api::class)
@Composable
internal fun SshProfilesScreen(
    onBack: () -> Unit,
    davTarget: SshDavConfirmationTarget? = null,
    onSyncMetadata: (suspend (SshDavConfirmationTarget) -> SshManualSyncResult)? = null,
) {
    val context = LocalContext.current
    val app = context.applicationContext
    val repo = remember(app) { LocalSshProfiles(app) }
    val secrets = remember(app) { LocalSshCredentialStore(app) }
    val transport = remember(app) { AndroidSshTransport(LocalSshHostPins(app)) }
    val scope = rememberCoroutineScope()
    var listings by remember { mutableStateOf(emptyList<SshProfileWire>()) }
    var ready by remember { mutableStateOf(false) }
    var busy by remember { mutableStateOf(false) }
    var edit by remember { mutableStateOf<EditHost?>(null) }
    var deleteTarget by remember { mutableStateOf<SshProfileWire?>(null) }
    var credentialTarget by remember { mutableStateOf<SshProfileWire?>(null) }
    var pin by remember { mutableStateOf<HostPinPrompt?>(null) }
    var terminalReview by remember { mutableStateOf<SshProfileWire?>(null) }
    var sftpProfile by remember { mutableStateOf<SshProfileWire?>(null) }
    var terminalProfile by remember { mutableStateOf<SshProfileWire?>(null) }
    var message by remember { mutableStateOf<Int?>(null) }
    var sshSyncPrompt by remember { mutableStateOf<SshDavConfirmationTarget?>(null) }
    var sshSyncCount by remember { mutableStateOf<Int?>(null) }

    LaunchedEffect(repo) {
        try {
            listings = withContext(Dispatchers.IO) { repo.list() }
            ready = true
        } catch (cancel: CancellationException) { throw cancel }
        catch (_: Exception) { message = R.string.ssh_hosts_storage_error }
    }

    fun test(profile: SshProfileWire, provided: SshAuth?) {
        busy = true
        message = null
        scope.launch(start = CoroutineStart.UNDISPATCHED) {
            try {
                val tested = withContext(Dispatchers.IO) {
                    val auth = provided ?: secrets.load(UUID.fromString(profile.id))
                    if (auth == null) false else {
                        try {
                            transport.connect(SshEndpoint.of(profile.host, profile.port), profile.username, auth).use { }
                            true
                        } finally { auth.clearCredential() }
                    }
                }
                message = if (tested) R.string.ssh_hosts_tested else R.string.ssh_hosts_credential_needed
                if (!tested) credentialTarget = profile
            } catch (challenge: HostPinRequired) {
                pin = challenge.prompt
            } catch (cancel: CancellationException) { throw cancel }
            catch (_: Exception) { message = R.string.ssh_hosts_connection_error }
            finally { provided?.clearCredential(); busy = false }
        }
    }

    fun updateHosts(change: (List<SshProfileWire>) -> List<SshProfileWire>) {
        if (busy) return
        busy = true
        message = null
        val expected = listings
        scope.launch {
            try {
                listings = withContext(Dispatchers.IO) { change(expected) }
                sshSyncCount = null
                message = R.string.ssh_hosts_saved
            } catch (cancel: CancellationException) { throw cancel }
            catch (_: Exception) { message = R.string.ssh_hosts_storage_error }
            finally { busy = false }
        }
    }

    var query by remember { mutableStateOf("") }
    var selectedGroup by remember { mutableStateOf<String?>(null) }
    var selectedTag by remember { mutableStateOf<String?>(null) }
    val groups = remember(listings) { listings.map { it.group }.filter { it.isNotBlank() }.distinct().sorted() }
    val tags = remember(listings) { listings.flatMap { it.tags }.filter { it.isNotBlank() }.distinct().sorted() }
    val visibleHosts = remember(listings, query, selectedGroup, selectedTag) {
        val needle = query.trim()
        val group = selectedGroup
        val tag = selectedTag
        listings.filter { host ->
            (group == null || host.group == group) &&
                (tag == null || tag in host.tags) &&
                (needle.isEmpty() || (listOf(host.name, host.host, host.username, host.group) + host.tags)
                    .any { it.contains(needle, ignoreCase = true) })
        }
    }
    val colors = MaterialTheme.colorScheme
    Scaffold(
        topBar = {
            TopAppBar(
                title = { Text(stringResource(R.string.ssh_hosts_title)) },
                navigationIcon = {
                    IconButton(onBack) {
                        Icon(Icons.AutoMirrored.Filled.ArrowBack, contentDescription = stringResource(R.string.ssh_hosts_back))
                    }
                },
                actions = {
                    IconButton(
                        onClick = { edit = EditHost() },
                        enabled = ready && !busy && listings.size < 500,
                        modifier = Modifier.testTag("ssh_add_host"),
                    ) { Icon(Icons.Default.Add, contentDescription = stringResource(R.string.ssh_hosts_add)) }
                },
            )
        },
    ) { padding ->
        Box(Modifier.fillMaxSize().padding(padding), contentAlignment = Alignment.TopCenter) {
        LazyColumn(
            modifier = Modifier.widthIn(max = 840.dp).fillMaxSize().testTag("ssh_profiles_list"),
            verticalArrangement = Arrangement.spacedBy(12.dp),
        ) {
            item {
                OutlinedTextField(value = query, onValueChange = { query = it.take(128) },
                    modifier = Modifier.padding(horizontal = 16.dp).fillMaxWidth().testTag("ssh_host_search"),
                    label = { Text(stringResource(R.string.ssh_hosts_search)) }, singleLine = true,
                    leadingIcon = { Icon(Icons.Default.Search, contentDescription = null) },
                    trailingIcon = {
                        if (query.isNotEmpty() || selectedGroup != null || selectedTag != null) {
                            IconButton(onClick = { query = ""; selectedGroup = null; selectedTag = null }) {
                                Icon(Icons.Default.Close, contentDescription = stringResource(R.string.ssh_hosts_clear_filters))
                            }
                        }
                    },
                )
            }
            if (groups.isNotEmpty() || selectedGroup != null) item {
                SshHostFilters(stringResource(R.string.ssh_hosts_filter_group), groups, selectedGroup) { selectedGroup = it }
            }
            if (tags.isNotEmpty() || selectedTag != null) item {
                SshHostFilters(stringResource(R.string.ssh_hosts_filter_tag), tags, selectedTag) { selectedTag = it }
            }
            if (busy) item { LinearProgressIndicator(Modifier.fillMaxWidth()) }
            message?.let { id ->
                item { Text(stringResource(id), Modifier.padding(horizontal = 16.dp).testTag("ssh_status")) }
            }
            item {
                Card(Modifier.padding(horizontal = 16.dp).fillMaxWidth()) {
                    Column(Modifier.padding(16.dp), verticalArrangement = Arrangement.spacedBy(6.dp)) {
                        Text(stringResource(R.string.ssh_dav_title), style = MaterialTheme.typography.titleMedium)
                        if (davTarget == null) {
                            Text(stringResource(R.string.ssh_dav_unconfigured))
                        } else {
                            Text(stringResource(R.string.ssh_dav_destination, davTarget.fileUrl))
                            Text(stringResource(R.string.ssh_dav_account, davTarget.username))
                        }
                        sshSyncCount?.let { count -> Text(stringResource(R.string.ssh_dav_count, count)) }
                        TextButton(
                            onClick = { sshSyncPrompt = davTarget },
                            enabled = ready && !busy && davTarget != null && onSyncMetadata != null,
                            modifier = Modifier.testTag("ssh_dav_review"),
                        ) { Text(stringResource(R.string.ssh_dav_review)) }
                    }
                }
            }
            if (ready && visibleHosts.isEmpty()) item {
                Card(Modifier.padding(horizontal = 16.dp).fillMaxWidth(),
                    colors = CardDefaults.cardColors(containerColor = colors.surfaceContainerLow),
                    border = BorderStroke(1.dp, colors.outlineVariant),
                ) {
                    Column(Modifier.padding(20.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                        ProductIcon(Icons.Default.Terminal)
                        Text(stringResource(if (listings.isEmpty()) R.string.ssh_hosts_empty else R.string.ssh_hosts_no_matches),
                            style = MaterialTheme.typography.titleMedium)
                    }
                }
            }
            items(visibleHosts, key = { it.id }) { host ->
                Card(Modifier.padding(horizontal = 16.dp).fillMaxWidth(),
                    colors = CardDefaults.cardColors(containerColor = colors.surfaceContainer),
                    border = BorderStroke(1.dp, colors.outlineVariant),
                ) {
                    Column(Modifier.padding(16.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                        Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(12.dp)) {
                            ProductIcon(Icons.Default.Terminal)
                            Column(Modifier.weight(1f)) {
                                Text("SSH  ·  " + host.name, style = MaterialTheme.typography.titleMedium,
                                    maxLines = 2, overflow = TextOverflow.Ellipsis)
                                Text("${host.username} @ [${host.host}]:${host.port}", fontFamily = FontFamily.Monospace,
                                    style = MaterialTheme.typography.bodySmall, color = colors.onSurfaceVariant)
                            }
                        }
                        val hostLabels = (listOf(host.group).filter { it.isNotBlank() } + host.tags).take(6)
                        if (hostLabels.isNotEmpty()) Text(hostLabels.joinToString("  ·  "),
                            style = MaterialTheme.typography.labelMedium, color = colors.onSurfaceVariant)
                        Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                            IconButton(onClick = { terminalReview = host }, enabled = !busy,
                                modifier = Modifier.testTag("ssh_terminal_review_" + host.id)) {
                                Icon(Icons.Default.Terminal, contentDescription = stringResource(R.string.ssh_terminal_label),
                                    tint = colors.primary)
                            }
                            IconButton(onClick = { sftpProfile = host }, enabled = !busy,
                                modifier = Modifier.testTag("ssh_sftp_open_" + host.id)) {
                                Icon(Icons.Default.Folder, contentDescription = stringResource(R.string.sftp_open_preview))
                            }
                            IconButton(onClick = { edit = EditHost(host) }, enabled = !busy) {
                                Icon(Icons.Default.Edit, contentDescription = stringResource(R.string.ssh_hosts_edit))
                            }
                            Box {
                                var options by remember(host.id) { mutableStateOf(false) }
                                IconButton(onClick = { options = true }, enabled = !busy) {
                                    Icon(Icons.Default.MoreVert,
                                        contentDescription = stringResource(R.string.ssh_host_actions, host.name))
                                }
                                DropdownMenu(expanded = options, onDismissRequest = { options = false }) {
                                    val index = visibleHosts.indexOf(host)
                                    for (offset in listOf(-1, 1)) {
                                        val other = visibleHosts.getOrNull(index + offset)
                                        DropdownMenuItem(
                                            text = { Text(stringResource(if (offset < 0) R.string.ssh_move_up else R.string.ssh_move_down)) },
                                            enabled = !busy && other != null,
                                            onClick = {
                                                options = false
                                                if (other != null) updateHosts { expected ->
                                                    repo.update(expected) { it.exchangeRows(host.id, other.id) }
                                                }
                                            },
                                        )
                                    }
                                    DropdownMenuItem(
                                        text = { Text(stringResource(R.string.delete), color = colors.error) },
                                        enabled = !busy,
                                        onClick = { options = false; deleteTarget = host },
                                    )
                                }
                            }
                        }
                        TextButton(onClick = { credentialTarget = host }, enabled = !busy) {
                            Text(stringResource(R.string.ssh_hosts_credentials_any))
                        }
                        TextButton(onClick = { test(host, null) }, enabled = !busy) {
                            Text(stringResource(R.string.ssh_hosts_test))
                        }
                    }
                }
            }
        }
        }
    }

    sshSyncPrompt?.let { expected ->
        AlertDialog(
            onDismissRequest = { sshSyncPrompt = null },
            title = { Text(stringResource(R.string.ssh_dav_confirm_title)) },
            text = {
                Column(Modifier.verticalScroll(rememberScrollState()), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                    Text(stringResource(R.string.ssh_dav_destination, expected.fileUrl))
                    Text(stringResource(R.string.ssh_dav_account, expected.username))
                    Text(stringResource(R.string.ssh_dav_confirm_body, listings.size))
                }
            },
            confirmButton = {
                TextButton(
                    enabled = !busy && davTarget == expected && onSyncMetadata != null,
                    modifier = Modifier.testTag("ssh_dav_confirm"),
                    onClick = {
                        val sync = onSyncMetadata ?: return@TextButton
                        sshSyncPrompt = null
                        busy = true
                        message = null
                        sshSyncCount = null
                        scope.launch {
                            try {
                                val result = sync(expected)
                                listings = result.profiles
                                sshSyncCount = result.profiles.size
                                message = if (result.uploaded) R.string.ssh_dav_uploaded else R.string.ssh_dav_synced
                            } catch (cancel: CancellationException) { throw cancel }
                            catch (failure: Exception) {
                                message = when (failure) {
                                    is SshDavSettingsChanged -> R.string.ssh_dav_settings_changed
                                    is SshProfileMergeConflict, is SshDavConflict -> R.string.ssh_dav_conflict
                                    is SshProfileIdentityConflict -> R.string.ssh_dav_identity
                                    is SshDavReadOnly -> R.string.ssh_dav_no_etag
                                    is SshManualSyncWriteUncertain -> R.string.ssh_dav_uncertain
                                    else -> R.string.ssh_dav_failed
                                }
                            } finally { busy = false }
                        }
                    },
                ) { Text(stringResource(R.string.ssh_dav_confirm)) }
            },
            dismissButton = { TextButton(onClick = { sshSyncPrompt = null }) { Text(stringResource(R.string.ssh_hosts_cancel)) } },
        )
    }

    terminalReview?.let { profile ->
        AlertDialog(
            onDismissRequest = { terminalReview = null },
            title = { Text(stringResource(R.string.ssh_terminal_label)) },
            text = {
                Column(Modifier.verticalScroll(rememberScrollState()), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                    Text(stringResource(R.string.ssh_terminal_endpoint, profile.username, profile.host, profile.port))
                    Text(stringResource(R.string.ssh_terminal_review_body))
                }
            },
            confirmButton = {
                TextButton(
                    enabled = !busy && listings.any { it == profile },
                    onClick = { terminalReview = null; terminalProfile = profile },
                    modifier = Modifier.testTag("ssh_terminal_confirm"),
                ) { Text(stringResource(R.string.ssh_terminal_open)) }
            },
            dismissButton = {
                TextButton(onClick = { terminalReview = null }, modifier = Modifier.testTag("ssh_terminal_review_cancel")) {
                    Text(stringResource(R.string.ssh_hosts_cancel))
                }
            },
        )
    }

    terminalProfile?.let { profile ->
        // Construct only after explicit confirm. The closure holds no plaintext credentials.
        val session = remember(profile, transport, secrets) {
            SshTerminalSession { columns, rows ->
                // open() is called on Dispatchers.IO. No secret is carried across coroutine dispatch.
                val auth = secrets.load(UUID.fromString(profile.id)) ?: throw SshSavedCredentialRequired()
                try {
                    transport.openTerminal(SshEndpoint.of(profile.host, profile.port), profile.username, auth, columns, rows)
                } finally { auth.clearCredential() }
            }
        }
        LaunchedEffect(session) {
            session.prompt.collect { challenge ->
                if (challenge != null) {
                    // Move to the existing typed fingerprint flow; saving never retries automatically.
                    session.close()
                    terminalProfile = null
                    pin = challenge
                }
            }
        }
        SecureSshTerminalDialog(
            session,
            hostLabel = profile.name,
            endpoint = stringResource(R.string.ssh_terminal_endpoint, profile.username, profile.host, profile.port),
            onClose = { session.close(); terminalProfile = null },
        )
    }

    sftpProfile?.let { profile ->
        val reader = remember(secrets, transport) { SavedSftpDirectoryReader(secrets, transport) }
        SecureSftpDirectoryDialog(
            host = profile,
            list = { path ->
                // Recheck the exact local target before accessing a stored credential.
                if (profile !in withContext(Dispatchers.IO) { repo.list() }) throw SftpBrowseFailed()
                reader.list(profile, path)
            },
            onPinRequired = { challenge -> sftpProfile = null; pin = challenge },
            onClose = { sftpProfile = null },
        )
    }

    deleteTarget?.let { host ->
        AlertDialog(
            onDismissRequest = { deleteTarget = null },
            title = { Text(stringResource(R.string.ssh_delete_title, host.name)) },
            text = { Text(stringResource(R.string.ssh_delete_effects)) },
            confirmButton = {
                TextButton(
                    enabled = !busy,
                    onClick = {
                        deleteTarget = null
                        updateHosts { expected -> repo.remove(expected, host.id, secrets) }
                    },
                    modifier = Modifier.testTag("ssh_delete_confirm"),
                ) { Text(stringResource(R.string.delete), color = colors.error) }
            },
            dismissButton = {
                TextButton(onClick = { deleteTarget = null }, modifier = Modifier.testTag("ssh_delete_cancel")) {
                    Text(stringResource(R.string.cancel))
                }
            },
        )
    }
    edit?.let { draft ->
        HostEditor(
            source = draft.source,
            onDismiss = { edit = null },
            onSave = { profile ->
                edit = null
                updateHosts { expected -> repo.update(expected) { it.saveRow(profile) } }
            },
        )
    }
    credentialTarget?.let { target ->
        CredentialEditor(
            target = target,
            onDismiss = { credentialTarget = null },
            onTest = { auth -> credentialTarget = null; test(target, auth) },
            onSave = { auth ->
                credentialTarget = null
                busy = true
                scope.launch(start = CoroutineStart.UNDISPATCHED) {
                    try {
                        withContext(Dispatchers.IO) { secrets.save(UUID.fromString(target.id), auth) }
                        message = R.string.ssh_hosts_credential_saved
                    } catch (cancel: CancellationException) { throw cancel }
                    catch (_: Exception) { message = R.string.ssh_hosts_storage_error }
                    finally { auth.clearCredential(); busy = false }
                }
            },
            onForget = {
                credentialTarget = null
                busy = true
                scope.launch {
                    try {
                        withContext(Dispatchers.IO) { secrets.forget(UUID.fromString(target.id)) }
                        message = R.string.ssh_hosts_password_forgotten
                    } catch (cancel: CancellationException) { throw cancel }
                    catch (_: Exception) { message = R.string.ssh_hosts_storage_error }
                    finally { busy = false }
                }
            },
        )
    }
    pin?.let { prompt ->
        var independentlyVerified by remember(prompt) { mutableStateOf("") }
        AlertDialog(
            onDismissRequest = { pin = null },
            title = { Text(stringResource(if (prompt.changed) R.string.ssh_hosts_changed_title else R.string.ssh_hosts_unknown_title)) },
            text = {
                Column(Modifier.verticalScroll(rememberScrollState()), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                    Text(prompt.endpoint.pinId, fontFamily = FontFamily.Monospace)
                    Text(stringResource(if (prompt.changed) R.string.ssh_hosts_changed_help else R.string.ssh_hosts_unknown_help))
                    prompt.previousFingerprint?.let { prior ->
                        Text(stringResource(R.string.ssh_hosts_previous, prior), fontFamily = FontFamily.Monospace)
                    }
                    Text(stringResource(R.string.ssh_hosts_presented, prompt.presentedFingerprint), fontFamily = FontFamily.Monospace)
                    OutlinedTextField(independentlyVerified, { independentlyVerified = it.take(60) }, singleLine = true,
                        label = { Text(stringResource(R.string.ssh_hosts_verified_input)) })
                }
            },
            confirmButton = {
                TextButton(
                    onClick = {
                        pin = null
                        busy = true
                        scope.launch {
                            try {
                                val saved = withContext(Dispatchers.IO) { transport.trustDisplayedPin(prompt) }
                                message = if (saved) R.string.ssh_hosts_pin_saved else R.string.ssh_hosts_pin_stale
                            } catch (cancel: CancellationException) { throw cancel }
                            catch (_: Exception) { message = R.string.ssh_hosts_storage_error }
                            finally { busy = false }
                        }
                    },
                    enabled = independentlyVerified.trim() == prompt.presentedFingerprint,
                    modifier = Modifier.testTag("ssh_fingerprint_confirm"),
                ) { Text(stringResource(R.string.ssh_hosts_verify_confirm)) }
            },
            dismissButton = { TextButton(onClick = { pin = null }) { Text(stringResource(R.string.ssh_hosts_cancel)) } },
        )
    }
}

@Composable
private fun HostEditor(source: SshProfileWire?, onDismiss: () -> Unit, onSave: (SshProfileWire) -> Unit) {
    var name by remember { mutableStateOf(source?.name ?: "") }
    var host by remember { mutableStateOf(source?.host ?: "") }
    var port by remember { mutableStateOf(source?.port?.toString() ?: "22") }
    var username by remember { mutableStateOf(source?.username ?: "") }
    var group by remember { mutableStateOf(source?.group ?: "") }
    var tags by remember { mutableStateOf(source?.tags?.joinToString(", ") ?: "") }
    val endpoint = port.toIntOrNull()?.let { runCatching { SshEndpoint.of(host, it) }.getOrNull() }
    val tagList = tags.split(',').map { it.trim() }.filter { it.isNotEmpty() }.distinct()
    val good = endpoint != null && name.isNotBlank() && username.isNotBlank() &&
        (name + username + group + tags).none { it.isISOControl() } &&
        tagList.size <= 32 && tagList.all { it.length <= 64 }
    AlertDialog(
        onDismissRequest = onDismiss,
        title = { Text(stringResource(if (source == null) R.string.ssh_hosts_add else R.string.ssh_hosts_edit)) },
        text = {
            Column(Modifier.verticalScroll(rememberScrollState()), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                OutlinedTextField(name, { name = it.take(128) }, singleLine = true, label = { Text(stringResource(R.string.ssh_hosts_name)) }, modifier = Modifier.testTag("ssh_host_name"))
                OutlinedTextField(host, { host = it.take(255) }, enabled = source == null, singleLine = true, label = { Text(stringResource(R.string.ssh_hosts_address)) }, modifier = Modifier.testTag("ssh_host_address"))
                OutlinedTextField(port, { port = it.filter(Char::isDigit).take(5) }, enabled = source == null, singleLine = true, label = { Text(stringResource(R.string.ssh_hosts_port)) }, keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Number))
                OutlinedTextField(username, { username = it.take(128) }, enabled = source == null, singleLine = true, label = { Text(stringResource(R.string.ssh_hosts_username)) }, modifier = Modifier.testTag("ssh_host_username"))
                OutlinedTextField(group, { group = it.take(128) }, singleLine = true, label = { Text(stringResource(R.string.ssh_hosts_group)) })
                OutlinedTextField(tags, { tags = it.take(2100) }, singleLine = true, label = { Text(stringResource(R.string.ssh_hosts_tags)) })
                if (source != null) Text(stringResource(R.string.ssh_hosts_edit_endpoint_help))
            }
        },
        confirmButton = {
            TextButton(enabled = good, onClick = {
                val ep = endpoint ?: return@TextButton
                onSave(SshProfileWire(
                    id = source?.id ?: UUID.randomUUID().toString(),
                    name = name.trim(), host = ep.host, port = ep.port, username = username.trim(),
                    group = group.trim(), tags = tagList, icon = source?.icon ?: "", color = source?.color ?: "",
                    sortOrder = source?.sortOrder ?: 0,
                ))
            }, modifier = Modifier.testTag("ssh_save_host")) { Text(stringResource(R.string.ssh_hosts_save)) }
        },
        dismissButton = { TextButton(onClick = onDismiss) { Text(stringResource(R.string.ssh_hosts_cancel)) } },
    )
}

@Composable
private fun CredentialEditor(
    target: SshProfileWire,
    onDismiss: () -> Unit,
    onTest: (SshAuth) -> Unit,
    onSave: (SshAuth) -> Unit,
    onForget: () -> Unit,
) {
    val resolver = LocalContext.current.applicationContext.contentResolver
    val scope = rememberCoroutineScope()
    // Never rememberSaveable: neither staged bytes nor typed secrets belong in a saved-state Bundle.
    var password by remember { mutableStateOf("") }
    var passphrase by remember { mutableStateOf("") }
    var key by remember { mutableStateOf<ByteArray?>(null) }
    var useKey by remember { mutableStateOf(false) }
    var loading by remember { mutableStateOf(false) }
    var picking by remember { mutableStateOf(false) }
    var pickError by remember { mutableStateOf(false) }
    var confirmForget by remember { mutableStateOf(false) }

    fun clearDraft() {
        key?.fill(0)
        key = null
        password = ""
        passphrase = ""
    }
    DisposableEffect(Unit) { onDispose { clearDraft() } }

    val picker = rememberLauncherForActivityResult(ActivityResultContracts.OpenDocument()) { uri ->
        picking = false
        if (uri != null && uri.scheme == "content" && useKey && !loading) {
            loading = true
            pickError = false
            scope.launch(start = CoroutineStart.UNDISPATCHED) {
                // withContext can discard its return value on cancellation; publish ownership
                // into this handoff before returning to the UI thread so finally can always wipe it.
                val pending = AtomicReference<ByteArray?>()
                try {
                    withContext(Dispatchers.IO) {
                        resolver.openInputStream(uri)?.use { pending.set(readSshPrivateKey(it)) }
                            ?: throw IOException("Could not read SSH key")
                    }
                    val selected = pending.getAndSet(null) ?: throw IOException("Could not read SSH key")
                    key?.fill(0)
                    key = selected
                } catch (cancel: CancellationException) { throw cancel }
                catch (_: Exception) { pickError = true }
                finally { pending.getAndSet(null)?.fill(0); loading = false }
            }
        } else if (uri != null) {
            pickError = true
        }
    }

    fun submit(action: (SshAuth) -> Unit) {
        val auth = if (useKey) {
            val bytes = key ?: return
            key = null // Hand ownership to the save or test coroutine; this dialog must not wipe it.
            SshAuth.PrivateKey(bytes, passphrase.takeIf { it.isNotEmpty() }?.toByteArray(Charsets.UTF_8))
        } else {
            if (password.isEmpty()) return
            SshAuth.Password(password.toByteArray(Charsets.UTF_8))
        }
        clearDraft()
        try { action(auth) }
        catch (failure: Exception) { auth.clearCredential(); throw failure }
    }
    fun dismiss() { clearDraft(); onDismiss() }
    val canSubmit = !loading && !picking && (if (useKey) key != null else password.isNotEmpty())

    if (confirmForget) {
        AlertDialog(
            onDismissRequest = { confirmForget = false },
            title = { Text(stringResource(R.string.ssh_hosts_forget)) },
            text = { Text(stringResource(R.string.ssh_hosts_forget_confirm)) },
            confirmButton = { TextButton(onClick = onForget) { Text(stringResource(R.string.ssh_hosts_forget)) } },
            dismissButton = { TextButton(onClick = { confirmForget = false }) { Text(stringResource(R.string.ssh_hosts_cancel)) } },
        )
    } else {
        AlertDialog(
            onDismissRequest = { dismiss() },
            title = { Text(stringResource(R.string.ssh_hosts_credentials)) },
            properties = DialogProperties(securePolicy = SecureFlagPolicy.SecureOn),
            text = {
                Column(Modifier.verticalScroll(rememberScrollState()), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                    Text(target.name)
                    Text(stringResource(R.string.ssh_hosts_credential_local_help))
                    TextButton(enabled = !loading && !picking, onClick = {
                        clearDraft(); pickError = false; useKey = !useKey
                    }, modifier = Modifier.testTag("ssh_auth_method")) {
                        Text(stringResource(if (useKey) R.string.ssh_hosts_use_password else R.string.ssh_hosts_use_key))
                    }
                    if (useKey) {
                        TextButton(enabled = !loading && !picking, onClick = {
                            key?.fill(0); key = null; passphrase = ""; pickError = false
                            picking = true
                            try { picker.launch(arrayOf("*/*")) }
                            catch (_: ActivityNotFoundException) { picking = false; pickError = true }
                        }, modifier = Modifier.testTag("ssh_choose_key")) {
                            Text(stringResource(R.string.ssh_hosts_choose_key))
                        }
                        when {
                            loading -> Text(stringResource(R.string.ssh_hosts_key_loading))
                            pickError -> Text(stringResource(R.string.ssh_hosts_key_invalid))
                            key != null -> Text(stringResource(R.string.ssh_hosts_key_selected))
                        }
                        OutlinedTextField(
                            passphrase, { value -> if (value.length <= 1024) passphrase = value },
                            label = { Text(stringResource(R.string.ssh_hosts_passphrase)) }, singleLine = true,
                            visualTransformation = PasswordVisualTransformation(),
                            keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Password),
                            modifier = Modifier.testTag("ssh_passphrase_entry"),
                        )
                    } else {
                        OutlinedTextField(
                            password, { value -> if (value.length <= 1024) password = value },
                            label = { Text(stringResource(R.string.ssh_hosts_password)) }, singleLine = true,
                            visualTransformation = PasswordVisualTransformation(),
                            keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Password),
                            modifier = Modifier.testTag("ssh_password_entry"),
                        )
                    }
                    TextButton(onClick = { submit(onTest) }, enabled = canSubmit) { Text(stringResource(R.string.ssh_hosts_test_once)) }
                    TextButton(onClick = { clearDraft(); confirmForget = true }, enabled = !loading && !picking) { Text(stringResource(R.string.ssh_hosts_forget)) }
                }
            },
            confirmButton = { TextButton(onClick = { submit(onSave) }, enabled = canSubmit) { Text(stringResource(R.string.ssh_hosts_save_password)) } },
            dismissButton = { TextButton(onClick = ::dismiss) { Text(stringResource(R.string.ssh_hosts_cancel)) } },
        )
    }
}

private fun SshAuth.clearCredential() {
    when (this) {
        is SshAuth.Password -> bytes.fill(0)
        is SshAuth.PrivateKey -> { encoded.fill(0); passphrase?.fill(0) }
    }
}


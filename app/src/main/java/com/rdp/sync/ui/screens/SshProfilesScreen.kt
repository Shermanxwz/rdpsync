// SPDX-License-Identifier: MIT
package com.rdp.sync.ui.screens

import android.content.ActivityNotFoundException
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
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
import androidx.compose.material.icons.filled.Check
import androidx.compose.material.icons.filled.Delete
import androidx.compose.material.icons.filled.Key
import androidx.compose.material.icons.filled.NetworkCheck
import androidx.compose.material.icons.filled.Settings
import androidx.compose.material.icons.filled.SwapVert
import androidx.compose.material3.ExtendedFloatingActionButton
import androidx.compose.material3.Snackbar
import androidx.compose.material3.SnackbarHost
import androidx.compose.material3.SnackbarHostState
import androidx.compose.material3.Surface
import androidx.compose.foundation.lazy.itemsIndexed
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.imePadding
import androidx.compose.foundation.layout.navigationBarsPadding
import androidx.compose.ui.platform.LocalConfiguration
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
import com.rdp.sync.manager.SyncDirection
import com.rdp.sync.network.ssh.SftpPath
import com.rdp.sync.network.ssh.SshPasswordFileMissing
import com.rdp.sync.network.ssh.SshKeyAlreadySaved
import com.rdp.sync.network.ssh.SshCredentialUnavailable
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

private class HostKeyRequest(val prompt: HostPinPrompt, val release: () -> Unit = {}, val resume: () -> Unit)

private data class EditHost(val source: SshProfileWire? = null)

@Composable
private fun SshHostFilters(label: String, choices: List<String>, selected: String?, select: (String?) -> Unit) {
    Column {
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
    onSettings: () -> Unit = {},
    onSync: (suspend (SshDavConfirmationTarget, SyncDirection, List<SshProfileWire>) -> SshManualSyncResult)? = null,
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
    var pin by remember { mutableStateOf<HostKeyRequest?>(null) }
    var credentialResume by remember { mutableStateOf<(() -> Unit)?>(null) }
    var sftpStart by remember { mutableStateOf(SftpPath.Root) }
    var sftpProfile by remember { mutableStateOf<SshProfileWire?>(null) }
    var terminalProfile by remember { mutableStateOf<SshProfileWire?>(null) }
    var message by remember { mutableStateOf<Int?>(null) }
    var syncing by remember { mutableStateOf(false) }
    DisposableEffect(Unit) { onDispose { pin?.release?.invoke() } }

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
            var handedOff = false
            try {
                val tested = withContext(Dispatchers.IO) {
                    val auth = provided ?: secrets.load(UUID.fromString(profile.id))
                    if (auth == null) false else {
                        try {
                            transport.connect(SshEndpoint.of(profile.host, profile.port), profile.username, auth).use { }
                            true
                        } finally { if (provided == null) auth.clearCredential() }
                    }
                }
                message = if (tested) R.string.ssh_hosts_tested else R.string.ssh_hosts_credential_needed
                if (!tested) {
                    credentialResume = { test(profile, null) }
                    credentialTarget = profile
                }
            } catch (challenge: HostPinRequired) {
                handedOff = true
                pin = HostKeyRequest(challenge.prompt, release = { provided?.clearCredential() }) {
                    test(profile, provided)
                }
            } catch (cancel: CancellationException) { throw cancel }
            catch (_: Exception) { message = R.string.ssh_hosts_connection_error }
            finally { if (!handedOff) provided?.clearCredential(); busy = false }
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
                message = R.string.ssh_hosts_saved
            } catch (cancel: CancellationException) { throw cancel }
            catch (_: SshKeyAlreadySaved) { message = R.string.ssh_dav_key_in_use }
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
    val compact = LocalConfiguration.current.screenWidthDp <= 400
    val colors = MaterialTheme.colorScheme
    var search by remember { mutableStateOf(false) }
    var reorder by remember { mutableStateOf(false) }
    var syncPrompt by remember { mutableStateOf<Pair<SshDavConfirmationTarget, SyncDirection>?>(null) }
    val snackbar = remember { SnackbarHostState() }
    LaunchedEffect(message) {
        val text = message ?: return@LaunchedEffect
        snackbar.showSnackbar(context.getString(text))
        message = null
    }
    LaunchedEffect(listings.size) { if (listings.size < 2) reorder = false }
    fun clearSearch() { query = ""; selectedGroup = null; selectedTag = null; search = false }
    fun showCredentials(host: SshProfileWire, afterSave: (() -> Unit)? = null) {
        credentialResume = afterSave
        credentialTarget = host
    }
    fun addHost() { clearSearch(); edit = EditHost() }
    val canAdd = ready && !busy && listings.size < 500
    Scaffold(
        snackbarHost = { SnackbarHost(snackbar) { Snackbar(it, Modifier.testTag("ssh_status")) } },
        topBar = {
            TopAppBar(
                title = { Text(stringResource(R.string.ssh_hosts_title), maxLines = 1, overflow = TextOverflow.Ellipsis) },
                navigationIcon = {
                    IconButton(onBack) {
                        Icon(Icons.AutoMirrored.Filled.ArrowBack, contentDescription = stringResource(R.string.ssh_hosts_back))
                    }
                },
                actions = {
                    if (listings.isNotEmpty() && !reorder) {
                        IconButton(onClick = { if (search) clearSearch() else search = true }) {
                            Icon(if (search) Icons.Default.Close else Icons.Default.Search,
                                stringResource(if (search) R.string.ssh_hosts_clear_filters else R.string.ssh_hosts_search))
                        }
                    }
                    if (listings.size > 1) {
                        IconButton(enabled = !busy, onClick = { clearSearch(); reorder = !reorder }) {
                            Icon(if (reorder) Icons.Default.Check else Icons.Default.SwapVert,
                                stringResource(if (reorder) R.string.reorder_done else R.string.reorder_devices))
                        }
                    }
                    ProfileSyncMenu(ready && !busy && !reorder && onSync != null, syncing) { direction ->
                        if (davTarget == null) onSettings() else syncPrompt = davTarget to direction
                    }
                    IconButton(enabled = !busy, onClick = onSettings) {
                        Icon(Icons.Default.Settings, stringResource(R.string.settings))
                    }
                },
            )
        },
        bottomBar = {
            if (listings.isNotEmpty() && !reorder) Surface(color = colors.surface) {
                Box(Modifier.fillMaxWidth().navigationBarsPadding().padding(16.dp), contentAlignment = Alignment.Center) {
                    Row(Modifier.widthIn(max = 840.dp).fillMaxWidth(), horizontalArrangement = Arrangement.End) {
                        ExtendedFloatingActionButton(
                            onClick = { if (canAdd) addHost() },
                            modifier = (if (compact) Modifier.fillMaxWidth() else Modifier).testTag("ssh_add_host"),
                            icon = { Icon(Icons.Default.Add, null) }, text = { Text(stringResource(R.string.ssh_hosts_add)) },
                        )
                    }
                }
            }
        },
    ) { padding ->
        Box(Modifier.fillMaxSize().padding(padding), contentAlignment = Alignment.TopCenter) {
            val inset = if (compact) 16.dp else 24.dp
            val gap = if (compact) 12.dp else 16.dp
            val hostCount = listings.size
            val loading = !ready || (busy && !syncing)
            // The IME can resize the viewport during a save. Keep the header at one stable slot
            // and the busy indicator outside the lazy list so existing rows never shift for a spinner.
            LazyColumn(
                modifier = Modifier.widthIn(max = 840.dp).fillMaxSize().testTag("ssh_profiles_list"),
                contentPadding = PaddingValues(inset),
                verticalArrangement = Arrangement.spacedBy(gap),
            ) {
                item(key = "ssh-controls", contentType = "controls") {
                    Column(Modifier.fillMaxWidth(), verticalArrangement = Arrangement.spacedBy(gap)) {
                        if (search) {
                            OutlinedTextField(value = query, onValueChange = { query = it.take(128) },
                                modifier = Modifier.fillMaxWidth().testTag("ssh_host_search"),
                                label = { Text(stringResource(R.string.ssh_hosts_search)) }, singleLine = true,
                                leadingIcon = { Icon(Icons.Default.Search, contentDescription = null) },
                            )
                            if (groups.isNotEmpty()) {
                                SshHostFilters(stringResource(R.string.ssh_hosts_filter_group), groups, selectedGroup) { selectedGroup = it }
                            }
                            if (tags.isNotEmpty()) {
                                SshHostFilters(stringResource(R.string.ssh_hosts_filter_tag), tags, selectedTag) { selectedTag = it }
                            }
                        } else if (hostCount > 0) {
                            Text(stringResource(if (reorder) R.string.reorder_hint else R.string.profiles_count, hostCount),
                                style = MaterialTheme.typography.bodyMedium, color = if (reorder) colors.primary else colors.onSurfaceVariant)
                        }
                        if (ready && visibleHosts.isEmpty()) {
                            Card(colors = CardDefaults.cardColors(containerColor = colors.surfaceContainerLowest),
                                shape = MaterialTheme.shapes.large) {
                                Column(Modifier.fillMaxWidth().padding(24.dp), verticalArrangement = Arrangement.spacedBy(20.dp)) {
                                    ProductIcon(Icons.Default.Terminal)
                                    Text(stringResource(if (hostCount == 0) R.string.ssh_hosts_empty else R.string.ssh_hosts_no_matches),
                                        style = MaterialTheme.typography.titleMedium)
                                    if (hostCount == 0) Button(
                                        onClick = ::addHost, enabled = canAdd,
                                        modifier = Modifier.heightIn(min = 56.dp).fillMaxWidth().testTag("ssh_add_host"),
                                    ) { Text(stringResource(R.string.ssh_hosts_add)) }
                                }
                            }
                        }
                    }
                }
                itemsIndexed(visibleHosts, key = { _, host -> host.id }, contentType = { _, _ -> "host" }) { index, host ->
                    fun move(to: Int) {
                        if (to !in visibleHosts.indices || !reorder) return
                        updateHosts { expected -> repo.update(expected) { it.moveRow(host.id, to) } }
                    }
                    ProfileCard(
                        name = host.name, host = host.host, port = host.port, username = host.username,
                        icon = Icons.Default.Terminal, badge = "SSH",
                        detail = (listOf(host.group).filter(String::isNotBlank) + host.tags).take(6).joinToString(" · "),
                        compact = compact, reorderMode = reorder, enabled = !busy,
                        canMoveUp = index > 0 && !busy, canMoveDown = index < visibleHosts.lastIndex && !busy,
                        onMoveUp = { move(index - 1) }, onMoveDown = { move(index + 1) }, onPinTop = { move(0) },
                        onClick = { terminalProfile = host }, modifier = Modifier.testTag("ssh_connect_" + host.id),
                        actions = {
                            IconButton(onClick = { sftpStart = SftpPath.Root; sftpProfile = host }, enabled = !busy,
                                modifier = Modifier.testTag("ssh_sftp_open_" + host.id)) {
                                Icon(Icons.Default.Folder, stringResource(R.string.sftp_open_preview))
                            }
                            Box {
                                var options by remember(host.id) { mutableStateOf(false) }
                                IconButton(onClick = { options = true }, enabled = !busy) {
                                    Icon(Icons.Default.MoreVert, stringResource(R.string.ssh_host_actions, host.name))
                                }
                                DropdownMenu(expanded = options, onDismissRequest = { options = false }) {
                                    DropdownMenuItem(text = { Text(stringResource(R.string.ssh_hosts_edit)) },
                                        leadingIcon = { Icon(Icons.Default.Edit, null) },
                                        onClick = { options = false; edit = EditHost(host) })
                                    DropdownMenuItem(text = { Text(stringResource(R.string.ssh_hosts_credentials_any)) },
                                        leadingIcon = { Icon(Icons.Default.Key, null) },
                                        onClick = { options = false; showCredentials(host) })
                                    DropdownMenuItem(text = { Text(stringResource(R.string.ssh_hosts_test)) },
                                        leadingIcon = { Icon(Icons.Default.NetworkCheck, null) },
                                        onClick = { options = false; test(host, null) })
                                    DropdownMenuItem(text = { Text(stringResource(R.string.delete), color = colors.error) },
                                        leadingIcon = { Icon(Icons.Default.Delete, null, tint = colors.error) },
                                        onClick = { options = false; deleteTarget = host })
                                }
                            }
                        },
                    )
                }
            }
            if (loading) LinearProgressIndicator(Modifier.widthIn(max = 840.dp).fillMaxWidth())
        }
    }

    syncPrompt?.let { (expected, direction) ->
        val confirmedRows = remember { listings }
        ProfileSyncDialog(direction, ssh = true, onDismiss = { syncPrompt = null }) { choice ->
            syncPrompt = null
            val sync = onSync ?: return@ProfileSyncDialog
            busy = true
            syncing = true
            message = null
            scope.launch {
                try {
                    val result = sync(expected, choice, confirmedRows)
                    listings = result.profiles
                    clearSearch()
                    val summary = if (result.passwordCount != null) context.getString(
                        R.string.ssh_dav_password_result, result.passwordCount, result.changedPasswords, result.skippedKeys,
                    ) else context.getString(if (result.uploaded) R.string.ssh_dav_uploaded else R.string.ssh_dav_synced)
                    scope.launch { snackbar.showSnackbar(summary) }
                } catch (cancel: CancellationException) { throw cancel }
                catch (failure: Exception) {
                    message = when (failure) {
                        is SshDavSettingsChanged -> R.string.ssh_dav_settings_changed
                        is SshProfileMergeConflict, is SshDavConflict -> R.string.ssh_dav_conflict
                        is SshProfileIdentityConflict -> R.string.ssh_dav_identity
                        is SshDavReadOnly -> R.string.ssh_dav_no_etag
                        is SshPasswordFileMissing -> R.string.ssh_dav_missing
                        is SshCredentialUnavailable -> R.string.ssh_dav_locked
                        is SshManualSyncWriteUncertain -> R.string.ssh_dav_uncertain
                        else -> R.string.ssh_dav_failed
                    }
                } finally { syncing = false; busy = false }
            }
        }
    }

    var terminalReconnectNonce by remember { mutableStateOf(0) }
    terminalProfile?.let { profile ->
        val session = remember(profile, transport, secrets, terminalReconnectNonce) {
            SshTerminalSession { columns, rows ->
                // open() is called on Dispatchers.IO. No secret is carried across coroutine dispatch.
                val auth = secrets.load(UUID.fromString(profile.id)) ?: throw SshSavedCredentialRequired()
                try {
                    transport.openTerminal(SshEndpoint.of(profile.host, profile.port), profile.username, auth, columns, rows)
                } finally { auth.clearCredential() }
            }
        }
        LaunchedEffect(session) {
            session.status.collect { status ->
                when (status) {
                    SshTerminalSession.Status.KEY_CONFIRMATION -> {
                        val challenge = session.prompt.value ?: return@collect
                        session.close()
                        terminalProfile = null
                        pin = HostKeyRequest(challenge) { terminalProfile = profile }
                    }
                    SshTerminalSession.Status.CREDENTIAL_REQUIRED -> {
                        session.close()
                        terminalProfile = null
                        showCredentials(profile) { terminalProfile = profile }
                    }
                    else -> Unit
                }
            }
        }
        SecureSshTerminalDialog(
            session = session,
            hostLabel = profile.name,
            endpoint = stringResource(R.string.ssh_terminal_endpoint, profile.username, profile.host, profile.port),
            activeHostId = profile.id,
            savedHosts = listings,
            onSwitchHost = { next ->
                if (next.id != profile.id) {
                    session.close()
                    terminalProfile = next
                }
            },
            onOpenSftp = {
                sftpStart = SftpPath.Root
                sftpProfile = profile
            },
            onReconnect = {
                session.close()
                terminalReconnectNonce++
            },
            onAddHost = {
                session.close()
                terminalProfile = null
                edit = EditHost()
            },
            onClose = { session.close(); terminalProfile = null },
        )
    }

    sftpProfile?.let { profile ->
        val reader = remember(secrets, transport) { SavedSftpDirectoryReader(secrets, transport) }
        suspend fun verifyProfile() {
            if (profile !in withContext(Dispatchers.IO) { repo.list() }) throw SftpBrowseFailed()
        }
        val actions = remember(profile, reader) {
            SftpActions(
                list = { path ->
                    verifyProfile()
                    reader.list(profile, path)
                },
                readTextFile = { dir, name ->
                    verifyProfile()
                    reader.readTextFile(profile, dir, name)
                },
                writeTextFile = { dir, name, content ->
                    verifyProfile()
                    reader.writeTextFile(profile, dir, name, content)
                },
                downloadFile = { dir, name, out ->
                    verifyProfile()
                    reader.downloadFile(profile, dir, name, out)
                },
                uploadFile = { dir, name, input ->
                    verifyProfile()
                    reader.uploadFile(profile, dir, name, input)
                },
                createDirectory = { dir, name ->
                    verifyProfile()
                    reader.createDirectory(profile, dir, name)
                },
                renameItem = { dir, oldName, newName ->
                    verifyProfile()
                    reader.renameItem(profile, dir, oldName, newName)
                },
                chmodItem = { dir, name, mode ->
                    verifyProfile()
                    reader.chmodItem(profile, dir, name, mode)
                },
                deleteItem = { dir, name, isFolder ->
                    verifyProfile()
                    reader.deleteItem(profile, dir, name, isFolder)
                },
            )
        }
        SecureSftpDirectoryDialog(
            host = profile,
            actions = actions,
            initialPath = sftpStart,
            onPinRequired = { challenge, path ->
                sftpProfile = null
                pin = HostKeyRequest(challenge) { sftpStart = path; sftpProfile = profile }
            },
            onCredentialRequired = {
                sftpProfile = null
                showCredentials(profile) { sftpProfile = profile }
            },
            onClose = { sftpStart = SftpPath.Root; sftpProfile = null },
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
            onSave = { profile, password ->
                edit = null
                updateHosts { expected -> repo.saveHost(expected, profile, password, secrets) }
            },
        )
    }
    credentialTarget?.let { target ->
        CredentialEditor(
            target = target,
            connecting = credentialResume != null,
            onDismiss = { credentialTarget = null; credentialResume = null },
            onTest = { auth -> credentialTarget = null; credentialResume = null; test(target, auth) },
            onSave = { auth ->
                val resume = credentialResume
                credentialResume = null
                credentialTarget = null
                busy = true
                scope.launch(start = CoroutineStart.UNDISPATCHED) {
                    try {
                        withContext(Dispatchers.IO) { secrets.save(UUID.fromString(target.id), auth) }
                    } catch (cancel: CancellationException) { throw cancel }
                    catch (_: Exception) {
                        message = R.string.ssh_hosts_storage_error
                        return@launch
                    } finally { auth.clearCredential(); busy = false }
                    if (resume == null) message = R.string.ssh_hosts_credential_saved else resume()
                }
            },
            onForget = {
                credentialResume = null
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
    pin?.let { request ->
        SshHostKeyDialog(request.prompt, busy, onCancel = {
            pin = null
            request.release()
        }, onTrust = {
            if (busy) return@SshHostKeyDialog
            busy = true
            scope.launch(start = CoroutineStart.UNDISPATCHED) {
                var accepted = false
                try {
                    accepted = withContext(Dispatchers.IO) { transport.trustDisplayedPin(request.prompt) }
                    if (!accepted) message = R.string.ssh_hosts_pin_stale
                } catch (cancel: CancellationException) { throw cancel }
                catch (_: Exception) { message = R.string.ssh_hosts_storage_error }
                finally {
                    pin = null
                    busy = false
                    if (!accepted) request.release()
                }
                if (accepted) request.resume()
            }
        })
    }
}

@Composable
internal fun SshHostKeyDialog(prompt: HostPinPrompt, busy: Boolean, onCancel: () -> Unit, onTrust: () -> Unit) {
    AlertDialog(
        onDismissRequest = { if (!busy) onCancel() },
        properties = DialogProperties(dismissOnClickOutside = false),
        title = { Text(stringResource(if (prompt.changed) R.string.ssh_hosts_changed_title else R.string.ssh_hosts_unknown_title)) },
        text = {
            Column(Modifier.verticalScroll(rememberScrollState()), verticalArrangement = Arrangement.spacedBy(12.dp)) {
                Text(prompt.endpoint.pinId, style = MaterialTheme.typography.titleMedium)
                if (prompt.changed) Text(stringResource(R.string.ssh_hosts_changed_help),
                    color = MaterialTheme.colorScheme.error)
                prompt.previousFingerprint?.let { prior ->
                    Text(stringResource(R.string.ssh_hosts_previous, prior), fontFamily = FontFamily.Monospace)
                }
                Text(stringResource(R.string.ssh_hosts_presented, prompt.presentedFingerprint), fontFamily = FontFamily.Monospace)
            }
        },
        confirmButton = {
            Button(onClick = onTrust, enabled = !busy, modifier = Modifier.testTag("ssh_fingerprint_confirm")) {
                Text(stringResource(if (prompt.changed) R.string.ssh_hosts_replace else R.string.ssh_hosts_verify_confirm))
            }
        },
        dismissButton = {
            TextButton(onClick = onCancel, enabled = !busy) { Text(stringResource(R.string.cancel)) }
        },
    )
}

@Composable
private fun HostEditor(source: SshProfileWire?, onDismiss: () -> Unit, onSave: (SshProfileWire, String) -> Unit) {
    var password by remember { mutableStateOf("") }
    val tooLong = password.toByteArray().size > 4096
    var name by remember { mutableStateOf(source?.name ?: "") }
    var host by remember { mutableStateOf(source?.host ?: "") }
    var port by remember { mutableStateOf(source?.port?.toString() ?: "22") }
    var username by remember { mutableStateOf(source?.username ?: "") }
    var group by remember { mutableStateOf(source?.group ?: "") }
    var tags by remember { mutableStateOf(source?.tags?.joinToString(", ") ?: "") }
    val endpoint = port.toIntOrNull()?.let { runCatching { SshEndpoint.of(host, it) }.getOrNull() }
    val tagList = tags.split(',').map { it.trim() }.filter { it.isNotEmpty() }.distinct()
    val good = !tooLong && endpoint != null && name.isNotBlank() && username.isNotBlank() &&
        (name + username + group + tags).none { it.isISOControl() } &&
        tagList.size <= 32 && tagList.all { it.length <= 64 }
    AlertDialog(
        onDismissRequest = onDismiss,
        modifier = Modifier.imePadding(),
        properties = DialogProperties(securePolicy = SecureFlagPolicy.Inherit, decorFitsSystemWindows = false),
        title = { Text(stringResource(if (source == null) R.string.ssh_hosts_add else R.string.ssh_hosts_edit)) },
        text = {
            Column(Modifier.verticalScroll(rememberScrollState()), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                OutlinedTextField(name, { name = it.take(128) }, singleLine = true, label = { Text(stringResource(R.string.ssh_hosts_name)) }, modifier = Modifier.testTag("ssh_host_name"))
                OutlinedTextField(host, { host = it.take(255) }, enabled = source == null, singleLine = true, label = { Text(stringResource(R.string.ssh_hosts_address)) }, modifier = Modifier.testTag("ssh_host_address"))
                OutlinedTextField(port, { port = it.filter(Char::isDigit).take(5) }, enabled = source == null, singleLine = true, label = { Text(stringResource(R.string.ssh_hosts_port)) }, keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Number))
                OutlinedTextField(username, { username = it.take(128) }, enabled = source == null, singleLine = true, label = { Text(stringResource(R.string.ssh_hosts_username)) }, modifier = Modifier.testTag("ssh_host_username"))
                OutlinedTextField(password, { password = it }, singleLine = true, isError = tooLong,
                    label = { Text(stringResource(R.string.ssh_hosts_password)) },
                    supportingText = { Text(stringResource(if (tooLong) R.string.ssh_dav_too_long else R.string.ssh_dav_edit_hint)) },
                    keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Password),
                    visualTransformation = PasswordVisualTransformation(), modifier = Modifier.testTag("ssh_host_password"))
                OutlinedTextField(group, { group = it.take(128) }, singleLine = true,
                    label = { Text(stringResource(R.string.ssh_hosts_group)) }, modifier = Modifier.testTag("ssh_host_group"))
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
                ), password)
            }, modifier = Modifier.testTag("ssh_save_host")) { Text(stringResource(R.string.ssh_hosts_save)) }
        },
        dismissButton = { TextButton(onClick = onDismiss) { Text(stringResource(R.string.ssh_hosts_cancel)) } },
    )
}

@Composable
private fun CredentialEditor(
    target: SshProfileWire,
    connecting: Boolean,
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
            modifier = Modifier.imePadding(),
            properties = DialogProperties(securePolicy = SecureFlagPolicy.Inherit, decorFitsSystemWindows = false),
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
                    if (!connecting) {
                        TextButton(onClick = { submit(onTest) }, enabled = canSubmit) { Text(stringResource(R.string.ssh_hosts_test_once)) }
                        TextButton(onClick = { clearDraft(); confirmForget = true }, enabled = !loading && !picking) { Text(stringResource(R.string.ssh_hosts_forget)) }
                    }
                }
            },
            confirmButton = {
                TextButton(onClick = { submit(onSave) }, enabled = canSubmit) {
                    Text(stringResource(if (connecting) R.string.ssh_hosts_save_continue else R.string.ssh_hosts_save_password))
                }
            },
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


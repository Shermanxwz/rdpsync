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
import com.rdp.sync.network.ssh.SshAuth
import com.rdp.sync.network.ssh.SshEndpoint
import com.rdp.sync.network.ssh.SshProfileWire
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineStart
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import java.util.UUID

private data class EditHost(val source: SshProfileWire? = null)

@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun SshProfilesScreen(onBack: () -> Unit) {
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
    var credentialTarget by remember { mutableStateOf<SshProfileWire?>(null) }
    var pin by remember { mutableStateOf<HostPinPrompt?>(null) }
    var message by remember { mutableStateOf<Int?>(null) }

    LaunchedEffect(repo) {
        try {
            listings = withContext(Dispatchers.IO) { repo.list() }
            ready = true
        } catch (cancel: CancellationException) { throw cancel }
        catch (_: Exception) { message = R.string.ssh_hosts_storage_error }
    }

    fun test(profile: SshProfileWire, provided: ByteArray?) {
        busy = true
        message = null
        scope.launch(start = CoroutineStart.UNDISPATCHED) {
            try {
                val tested = withContext(Dispatchers.IO) {
                    val auth = if (provided != null) SshAuth.Password(provided)
                        else secrets.load(UUID.fromString(profile.id))
                    if (auth == null) false else {
                        try {
                            transport.connect(SshEndpoint.of(profile.host, profile.port), profile.username, auth).use { }
                            true
                        } finally { auth.clearCredential() }
                    }
                }
                message = if (tested) R.string.ssh_hosts_tested else R.string.ssh_hosts_password_needed
                if (!tested) credentialTarget = profile
            } catch (challenge: HostPinRequired) {
                pin = challenge.prompt
            } catch (cancel: CancellationException) { throw cancel }
            catch (_: Exception) { message = R.string.ssh_hosts_connection_error }
            finally { provided?.fill(0); busy = false }
        }
    }

    Scaffold(
        topBar = {
            TopAppBar(
                title = { Text(stringResource(R.string.ssh_hosts_title)) },
                navigationIcon = { TextButton(onClick = onBack) { Text(stringResource(R.string.ssh_hosts_back)) } },
                actions = {
                    TextButton(
                        onClick = { edit = EditHost() },
                        enabled = ready && !busy && listings.size < 500,
                        modifier = Modifier.testTag("ssh_add_host"),
                    ) { Text(stringResource(R.string.ssh_hosts_add)) }
                },
            )
        },
    ) { padding ->
        LazyColumn(
            modifier = Modifier.fillMaxSize().padding(padding).testTag("ssh_profiles_list"),
            verticalArrangement = Arrangement.spacedBy(12.dp),
        ) {
            if (busy) item { LinearProgressIndicator(Modifier.fillMaxWidth()) }
            message?.let { id ->
                item { Text(stringResource(id), Modifier.padding(horizontal = 16.dp).testTag("ssh_status")) }
            }
            if (ready && listings.isEmpty()) item {
                Text(stringResource(R.string.ssh_hosts_empty), Modifier.padding(horizontal = 16.dp))
            }
            items(listings, key = { it.id }) { host ->
                Card(Modifier.padding(horizontal = 16.dp).fillMaxWidth()) {
                    Column(Modifier.padding(16.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                        Text("SSH  ·  " + host.name, style = MaterialTheme.typography.titleMedium)
                        Text("${host.username} @ [${host.host}]:${host.port}", fontFamily = FontFamily.Monospace)
                        if (host.group.isNotBlank()) Text(host.group, style = MaterialTheme.typography.labelLarge)
                        // Two rows avoid clipping labels at large font settings and on narrow screens.
                        Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                            TextButton(onClick = { edit = EditHost(host) }, enabled = !busy) {
                                Text(stringResource(R.string.ssh_hosts_edit))
                            }
                            TextButton(onClick = { credentialTarget = host }, enabled = !busy) {
                                Text(stringResource(R.string.ssh_hosts_credentials))
                            }
                        }
                        Button(onClick = { test(host, null) }, enabled = !busy) {
                            Text(stringResource(R.string.ssh_hosts_test))
                        }
                    }
                }
            }
        }
    }

    edit?.let { draft ->
        HostEditor(
            source = draft.source,
            onDismiss = { edit = null },
            onSave = { profile ->
                edit = null
                busy = true
                scope.launch {
                    try {
                        listings = withContext(Dispatchers.IO) { repo.save(profile); repo.list() }
                        message = R.string.ssh_hosts_saved
                    } catch (cancel: CancellationException) { throw cancel }
                    catch (_: Exception) { message = R.string.ssh_hosts_storage_error }
                    finally { busy = false }
                }
            },
        )
    }
    credentialTarget?.let { target ->
        PasswordEditor(
            target = target,
            onDismiss = { credentialTarget = null },
            onTest = { bytes -> credentialTarget = null; test(target, bytes) },
            onSave = { bytes ->
                credentialTarget = null
                busy = true
                scope.launch(start = CoroutineStart.UNDISPATCHED) {
                    try {
                        withContext(Dispatchers.IO) { secrets.save(UUID.fromString(target.id), SshAuth.Password(bytes)) }
                        message = R.string.ssh_hosts_password_saved
                    } catch (cancel: CancellationException) { throw cancel }
                    catch (_: Exception) { message = R.string.ssh_hosts_storage_error }
                    finally { bytes.fill(0); busy = false }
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
private fun PasswordEditor(
    target: SshProfileWire,
    onDismiss: () -> Unit,
    onTest: (ByteArray) -> Unit,
    onSave: (ByteArray) -> Unit,
    onForget: () -> Unit,
) {
    var password by remember { mutableStateOf("") } // Never rememberSaveable or write into a profile.
    var confirmForget by remember { mutableStateOf(false) }
    fun submit(action: (ByteArray) -> Unit) {
        val secret = password.toByteArray(Charsets.UTF_8)
        password = ""
        if (secret.size in 1..4096) action(secret) else secret.fill(0)
    }
    if (confirmForget) {
        AlertDialog(onDismissRequest = { confirmForget = false },
            title = { Text(stringResource(R.string.ssh_hosts_forget)) },
            text = { Text(stringResource(R.string.ssh_hosts_forget_confirm)) },
            confirmButton = { TextButton(onClick = onForget) { Text(stringResource(R.string.ssh_hosts_forget)) } },
            dismissButton = { TextButton(onClick = { confirmForget = false }) { Text(stringResource(R.string.ssh_hosts_cancel)) } },
        )
    } else {
        AlertDialog(
            onDismissRequest = { password = ""; onDismiss() },
            title = { Text(stringResource(R.string.ssh_hosts_credentials)) },
            properties = DialogProperties(securePolicy = SecureFlagPolicy.SecureOn),
            text = {
                Column(Modifier.verticalScroll(rememberScrollState()), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                    Text(target.name)
                    Text(stringResource(R.string.ssh_hosts_password_help))
                    OutlinedTextField(
                        password, { value -> if (value.length <= 1024) password = value },
                        label = { Text(stringResource(R.string.ssh_hosts_password)) }, singleLine = true,
                        visualTransformation = PasswordVisualTransformation(),
                        keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Password),
                        modifier = Modifier.testTag("ssh_password_entry"),
                    )
                    TextButton(onClick = { submit(onTest) }, enabled = password.isNotEmpty()) { Text(stringResource(R.string.ssh_hosts_test_once)) }
                    TextButton(onClick = { password = ""; confirmForget = true }) { Text(stringResource(R.string.ssh_hosts_forget)) }
                }
            },
            confirmButton = { TextButton(onClick = { submit(onSave) }, enabled = password.isNotEmpty()) { Text(stringResource(R.string.ssh_hosts_save_password)) } },
            dismissButton = { TextButton(onClick = { password = ""; onDismiss() }) { Text(stringResource(R.string.ssh_hosts_cancel)) } },
        )
    }
}

private fun SshAuth.clearCredential() {
    when (this) {
        is SshAuth.Password -> bytes.fill(0)
        is SshAuth.PrivateKey -> { encoded.fill(0); passphrase?.fill(0) }
    }
}


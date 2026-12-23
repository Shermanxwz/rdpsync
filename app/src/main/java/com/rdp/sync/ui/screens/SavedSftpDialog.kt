// SPDX-License-Identifier: MIT
package com.rdp.sync.ui.screens

import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.res.stringResource
import com.rdp.sync.R
import com.rdp.sync.network.ssh.*
import kotlinx.coroutines.*
import java.util.UUID

/** SSH and tunneled desktops use the same host checks, credential editor and file operations. */
@Composable
internal fun SavedSftpDialog(profile: SshProfileWire, onClose: () -> Unit) {
    val app = LocalContext.current.applicationContext
    val repo = remember(app) { LocalSshProfiles(app) }
    val secrets = remember(app) { LocalSshCredentialStore(app) }
    val transport = remember(app) { AndroidSshTransport(LocalSshHostPins(app)) }
    val scope = rememberCoroutineScope()
    var path by remember(profile) { mutableStateOf(SftpPath.Root) }
    var pin by remember(profile) { mutableStateOf<HostPinPrompt?>(null) }
    var credentials by remember(profile) { mutableStateOf(false) }
    var busy by remember { mutableStateOf(false) }
    var error by remember { mutableIntStateOf(0) }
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
            readText = { dir, name ->
                verifyProfile()
                reader.readTextFile(profile, dir, name)
            },
            writeText = { dir, name, content ->
                verifyProfile()
                reader.writeTextFile(profile, dir, name, content)
            },
            download = { dir, name, out ->
                verifyProfile()
                reader.downloadFile(profile, dir, name, out)
            },
            upload = { dir, name, input ->
                verifyProfile()
                reader.uploadFile(profile, dir, name, input)
            },
            createFolder = { dir, name ->
                verifyProfile()
                reader.createDirectory(profile, dir, name)
            },
            rename = { dir, oldName, newName ->
                verifyProfile()
                reader.renameItem(profile, dir, oldName, newName)
            },
            chmod = { dir, name, mode ->
                verifyProfile()
                reader.chmodItem(profile, dir, name, mode)
            },
            delete = { dir, name ->
                verifyProfile()
                reader.deleteItem(profile, dir, name, recursive = true)
            },
        )
    }

    fun review(auth: SshAuth? = null, operation: () -> Boolean) {
        if (busy) { auth?.clearCredential(); return }
        busy = true
        scope.launch(start = CoroutineStart.UNDISPATCHED) {
            try {
                val accepted = withContext(Dispatchers.IO) {
                    if (profile !in repo.list()) throw SftpBrowseFailed()
                    operation()
                }
                if (!accepted) error = R.string.ssh_hosts_pin_stale
            } catch (cancel: CancellationException) { throw cancel }
            catch (_: Exception) { error = R.string.ssh_hosts_storage_error }
            finally {
                auth?.clearCredential()
                credentials = false
                pin = null
                busy = false
            }
        }
    }

    val challenge = pin
    when {
        error != 0 -> AlertDialog(onDismissRequest = onClose, text = { Text(stringResource(error)) },
            confirmButton = { TextButton(onClose) { Text(stringResource(R.string.done)) } })
        challenge != null -> SshHostKeyDialog(challenge, busy, onCancel = onClose) {
            review { transport.trustDisplayedPin(challenge) }
        }
        busy -> AlertDialog(onDismissRequest = {}, text = { LinearProgressIndicator() }, confirmButton = {})
        credentials -> CredentialEditor(profile, connecting = true, onDismiss = onClose,
            onTest = { it.clearCredential() }, onForget = onClose, onSave = { auth ->
                review(auth) { secrets.save(UUID.fromString(profile.id), auth); true }
            })
        else -> SecureSftpDirectoryDialog(
            host = profile, actions = actions, initialPath = path,
            onPinRequired = { prompt, folder -> path = folder; pin = prompt },
            onCredentialRequired = { credentials = true }, onClose = onClose,
        )
    }
}

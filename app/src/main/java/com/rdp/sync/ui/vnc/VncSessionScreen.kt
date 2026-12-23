// SPDX-License-Identifier: MIT
package com.rdp.sync.ui.vnc

import android.content.ClipData
import android.content.ClipboardManager
import android.content.Context
import androidx.activity.compose.BackHandler
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.ui.platform.LocalView
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.text.input.PasswordVisualTransformation
import androidx.compose.ui.unit.IntSize
import androidx.compose.ui.unit.dp
import androidx.compose.ui.viewinterop.AndroidView
import com.rdp.sync.R
import com.rdp.sync.network.ssh.*
import com.rdp.sync.ui.rdp.*
import com.rdp.sync.ui.screens.SshHostKeyDialog
import com.rdp.sync.vnc.*
import kotlinx.coroutines.*
import javax.net.ssl.SSLException

@Composable
internal fun VncSessionScreen(profileId: String, onExit: () -> Unit) {
    val context = LocalContext.current
    var profile by remember(profileId) { mutableStateOf<VncProfile?>(null) }
    var saved by remember(profileId) { mutableStateOf<String?>(null) }
    var error by remember(profileId) { mutableIntStateOf(0) }
    LaunchedEffect(profileId) {
        runCatching {
            val state = withContext(Dispatchers.IO) { LocalVncProfiles(context).snapshot() }
            saved = state.passwords[profileId]
            profile = state.profiles.singleOrNull { it.id == profileId }
            if (profile == null) error = R.string.vnc_missing
        }.onFailure { error = R.string.vnc_failed }
    }
    profile?.let { VncSession(it, saved, onExit) } ?: Box(Modifier.fillMaxSize(), contentAlignment = Alignment.Center) {
        if (error == 0) CircularProgressIndicator()
        else TextButton(onClick = onExit) { Text(stringResource(error)) }
    }
}

private class SessionOptions(profile: VncProfile, saved: String?) {
    var attempt by mutableIntStateOf(0)
    var user by mutableStateOf(profile.username)
    var password by mutableStateOf(saved)
    var jumpPassword by mutableStateOf<String?>(null)
    var pointer by mutableStateOf(profile.inputMode == "trackpad")
    var scale by mutableStateOf(profile.scaleMode)
    var readonly by mutableStateOf(profile.viewOnly)
    var sync by mutableStateOf(profile.clipboardSync)
}

@Composable
private fun VncSession(profile: VncProfile, saved: String?, onExit: () -> Unit) {
    val options = remember(profile.id) { SessionOptions(profile, saved) }
    val context = LocalContext.current
    val preferences = remember { context.getSharedPreferences("vnc-session", Context.MODE_PRIVATE) }
    var fullscreen by remember { mutableStateOf(preferences.getBoolean("fullscreen", false)) }
    SessionSystemBars(fullscreen)
    val rotate = rememberSessionOrientation(profile.id)
    key(options.attempt) {
        VncAttempt(profile, options, fullscreen, rotate, {
            fullscreen = !fullscreen
            preferences.edit().putBoolean("fullscreen", fullscreen).apply()
        }, onExit)
    }
}

@Composable
private fun VncAttempt(profile: VncProfile, options: SessionOptions, fullscreen: Boolean, rotate: () -> Unit,
                       toggleFullscreen: () -> Unit, onExit: () -> Unit) {
    val context = LocalContext.current
    val host = LocalView.current
    val scope = rememberCoroutineScope()
    val pins = remember { VncCertificatePins.local(context, profile) }
    val frames = remember { VncFrames() }
    val dock = rememberHudDockState(remember { context.getSharedPreferences("session_preferences", Context.MODE_PRIVATE) })
    var info by remember { mutableStateOf<VncStats?>(null) }
    var failure by remember { mutableStateOf<Throwable?>(null) }
    var showInfo by remember { mutableStateOf(false) }
    var sendText by remember { mutableStateOf(false) }
    var reviewing by remember { mutableStateOf(false) }
    var localSize by remember { mutableStateOf(IntSize.Zero) }
    var viewport by remember { mutableStateOf(IntSize.Zero) }
    val clipboard = remember { context.getSystemService(ClipboardManager::class.java) }
    var remoteText by remember { mutableStateOf<String?>(null) }
    val client = remember {
        var last = 0L
        VncClient(profile, VncLogin(options.user, options.password), pins, AndroidVncImage,
            onFrame = { frame, stats ->
                frames.publish(frame)
                val now = System.nanoTime()
                if (last == 0L || now - last > 300_000_000L) {
                    last = now
                    scope.launch { info = stats }
                }
            }, onClipboard = { value ->
                scope.launch(Dispatchers.Main.immediate) {
                    if (options.sync && host.hasWindowFocus()) {
                        remoteText = value
                        runCatching { clipboard?.setPrimaryClip(ClipData.newPlainText("VNC", value)) }
                    }
                }
            }).apply { viewOnly = options.readonly; clipboardSync = options.sync }
    }
    val input = remember { VncInput(client, profile.targetOs == "macos").dispatcher }
    val desktop = remember { RdpDesktopView(context, input, frames) }
    val connected = info != null && failure == null
    val ime = WindowInsets.ime.getBottom(LocalDensity.current) > 0
    fun localText(): String? = runCatching {
        clipboard?.primaryClip?.takeIf { it.itemCount > 0 }?.getItemAt(0)?.text?.toString()
    }.getOrNull()?.takeIf { it.length <= CLIPBOARD_LIMIT }
    fun copyToServer() { localText()?.let { input.enqueueAction { client.sendClipboard(it) } } }
    DisposableEffect(client) {
        onDispose {
            desktop.hideKeyboard()
            input.shutdown()
            client.close()
        }
    }
    DisposableEffect(connected, options.sync, options.readonly) {
        val listener = ClipboardManager.OnPrimaryClipChangedListener {
            if (connected && options.sync && !options.readonly && host.hasWindowFocus()) {
                val value = localText()
                if (value != null && value != remoteText) input.enqueueAction { client.sendClipboard(value) }
                remoteText = null
            }
        }
        if (connected && options.sync && !options.readonly) clipboard?.addPrimaryClipChangedListener(listener)
        onDispose { clipboard?.removePrimaryClipChangedListener(listener) }
    }
    LaunchedEffect(client) {
        try { withContext(Dispatchers.IO) { client.use { VncTransport.run(context, profile, it, options.jumpPassword) } } }
        catch (e: CancellationException) { throw e }
        catch (e: Exception) { failure = e }
    }
    BackHandler { if (ime) desktop.hideKeyboard() else onExit() }
    val quick = buildList<Pair<String, () -> Unit>> {
        fun key(label: String, vararg symbols: Int) {
            add(label to { input.enqueueAction { client.chord(*symbols) } })
        }
        if (!options.readonly) when (profile.targetOs) {
            "ios" -> {
                add("Home" to { input.enqueuePointerClick(0, 0, 2) })
                add(stringResource(R.string.vnc_power) to { input.enqueuePointerClick(0, 0, 3) })
                add(stringResource(R.string.vnc_paste) to {
                    val text = localText()
                    if (text != null) input.enqueueAction { client.pasteOnIos(text) }
                })
            }
            "macos" -> {
                key("⌘ Cmd", VncKeys.META); key("⌥ Option", VncKeys.ALT); key("⌃ Ctrl", VncKeys.CTRL)
                key("⌘C", VncKeys.META, 'c'.code); key("⌘V", VncKeys.META, 'v'.code); key("⌘Space", VncKeys.META, 32)
            }
            else -> {
                key("Ctrl+Alt+Del", VncKeys.CTRL, VncKeys.ALT, VncKeys.DELETE)
                key("Win / Super", VncKeys.SUPER); key("Esc", VncKeys.ESC); key("Tab", VncKeys.TAB)
                key("Ctrl+C", VncKeys.CTRL, 'c'.code); key("Ctrl+V", VncKeys.CTRL, 'v'.code)
            }
        }
    }
    SessionViewportLayout(onLogicalViewport = { viewport = it; desktop.setLogicalViewport(it.width, it.height) },
        fullscreen = fullscreen, floatingHudAlways = true, hudDockState = dock, onLocalDesktopSize = { localSize = it },
        header = {}, toolbar = {}, desktop = {
            Box(Modifier.fillMaxSize(), contentAlignment = Alignment.Center) {
                AndroidView(factory = { desktop }, modifier = Modifier.fillMaxSize(), update = {
                    it.setPointerMode(options.pointer)
                    it.setScaleMode(options.scale)
                    it.setFullscreenGestureExclusion(fullscreen)
                })
                if (!connected) Surface(shape = MaterialTheme.shapes.large) {
                    Column(Modifier.verticalScroll(rememberScrollState()).padding(20.dp),
                        verticalArrangement = Arrangement.spacedBy(12.dp)) {
                        Text(profile.name, style = MaterialTheme.typography.titleLarge)
                        if (failure == null) LinearProgressIndicator()
                        Text(stringResource(status(failure)))
                        val protocolError = failure as? VncProtocolError
                        protocolError?.serverReason?.let { detail ->
                            Text(stringResource(R.string.vnc_server_reason, detail), style = MaterialTheme.typography.bodyMedium,
                                color = MaterialTheme.colorScheme.onSurfaceVariant)
                        }
                        val reason = protocolError?.reason
                        if (reason == VncProtocolError.Reason.LOGIN || reason == VncProtocolError.Reason.APPLE_FIELD) {
                            TextButton(onClick = { options.password = null; options.attempt++ }) {
                                Text(stringResource(R.string.vnc_login))
                            }
                        }
                        (failure as? VncJumpFailed)?.let { ssh ->
                            TextButton(onClick = { failure = VncJumpLoginRequired(ssh.label) }) {
                                Text(stringResource(R.string.vnc_retry_ssh))
                            }
                        }
                        Row {
                            TextButton(onExit) { Text(stringResource(R.string.back)) }
                            TextButton({ showInfo = true }) { Text(stringResource(R.string.settings)) }
                            if (failure != null) TextButton({ options.attempt++ }) { Text(stringResource(R.string.vnc_reconnect)) }
                        }
                    }
                }
            }
        },
        imeQuickBar = { SessionImeQuickBar(ime && connected && !options.readonly, input, desktop::hideKeyboard) },
        imeControls = {
            MagneticEdgeHud(dock, localSize.width.takeIf { it > 0 } ?: viewport.width,
                localSize.height.takeIf { it > 0 } ?: viewport.height, input, profile.name, profile.targetOs == "linux",
                fullscreen, ime, options.pointer, connected,
                onKeyboard = { if (ime || options.readonly) desktop.hideKeyboard() else desktop.showKeyboard() },
                onPointerMode = { options.pointer = !options.pointer }, onSettings = { showInfo = true },
                onPaste = { if (!options.readonly) sendText = true }, onResetZoom = desktop::resetZoom, onExit = onExit,
                onRotateScreen = rotate, onToggleFullscreen = toggleFullscreen, protocolLabel = "VNC · " + profile.osName(),
                quickKeys = quick, showSharedDrive = false)
        })
    if (showInfo) AlertDialog(onDismissRequest = { showInfo = false }, title = { Text(stringResource(R.string.vnc_info)) },
        text = {
            Column(Modifier.verticalScroll(rememberScrollState()), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                Text(profile.address)
                Text(info?.toString() ?: stringResource(status(failure)))
                ScaleOptions(options.scale) { options.scale = it }
                VncToggle(stringResource(R.string.vnc_readonly), options.readonly) { value ->
                    if (value) { desktop.hideKeyboard(); input.releasePressedInputs() }
                    options.readonly = value
                    input.enqueueAction { client.viewOnly = value }
                }
                VncToggle(stringResource(R.string.vnc_clip), options.sync) { value ->
                    options.sync = value
                    input.enqueueAction { client.clipboardSync = value }
                }
                TextButton(enabled = connected && !options.readonly, onClick = { showInfo = false; copyToServer() }) {
                    Text(stringResource(R.string.vnc_clip_send))
                }
            }
        }, confirmButton = { TextButton(onClick = { options.attempt++ }) { Text(stringResource(R.string.vnc_reconnect)) } },
        dismissButton = { TextButton(onClick = { showInfo = false }) { Text(stringResource(R.string.done)) } })
    if (sendText) {
        var text by remember { mutableStateOf("") }
        AlertDialog(onDismissRequest = { sendText = false }, title = { Text(stringResource(R.string.send_text)) },
            text = { OutlinedTextField(text, { text = it.take(65536) }, minLines = 3, maxLines = 8) },
            confirmButton = { TextButton({ input.enqueueText(text); sendText = false }) { Text(stringResource(R.string.vnc_send)) } },
            dismissButton = { TextButton({ sendText = false }) { Text(stringResource(R.string.cancel)) } })
    }
    fun approve(commit: () -> Boolean) {
        if (reviewing) return
        reviewing = true
        scope.launch {
            val ok = withContext(Dispatchers.IO) { runCatching { commit() }.getOrDefault(false) }
            if (ok) options.attempt++ else failure = VncProtocolError("Trust failed")
            reviewing = false
        }
    }
    when (val error = failure) {
        is HostPinRequired -> SshHostKeyDialog(error.prompt, reviewing, onCancel = onExit) {
            approve { AndroidSshTransport(LocalSshHostPins(context)).trustDisplayedPin(error.prompt) }
        }
        is VncPinRequired -> {
            val pending = error.pending
            AlertDialog(onDismissRequest = onExit, title = { Text(stringResource(if (pending.changed) R.string.vnc_changed else R.string.vnc_trust),
                color = if (pending.changed) MaterialTheme.colorScheme.error else MaterialTheme.colorScheme.onSurface) },
                text = {
                    Column(Modifier.verticalScroll(rememberScrollState()), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                        Text(profile.address)
                        Text(stringResource(R.string.vnc_review_pin))
                        pending.previousFingerprint?.let {
                            Text(stringResource(R.string.vnc_previous))
                            Text(it, fontFamily = FontFamily.Monospace)
                        }
                        Text("SHA-256")
                        Text(pending.challenge.fingerprint, fontFamily = FontFamily.Monospace)
                    }
                }, confirmButton = { Button({ approve { pins.approve(pending) } }, enabled = !reviewing) { Text(stringResource(R.string.vnc_pin)) } },
                dismissButton = { TextButton(onExit) { Text(stringResource(R.string.cancel)) } })
        }
        is VncLoginRequired, is VncJumpLoginRequired -> LoginDialog(error, options, onExit)
    }
}

private fun status(error: Throwable?) = when (error) {
    null -> R.string.vnc_connecting
    is VncJumpFailed -> R.string.vnc_ssh_failed
    is SSLException, is java.security.cert.CertificateException -> R.string.vnc_tls_failed
    is VncProtocolError -> when (error.reason) {
        VncProtocolError.Reason.MISSING_SSH -> R.string.vnc_host_missing
        VncProtocolError.Reason.LOGIN -> R.string.vnc_login_failed
        VncProtocolError.Reason.APPLE_FIELD -> R.string.vnc_apple_field
        VncProtocolError.Reason.TLS -> R.string.vnc_tls_failed
        VncProtocolError.Reason.PROTOCOL -> if (error.serverReason != null) R.string.vnc_server_rejected else R.string.vnc_protocol_failed
    }
    else -> R.string.vnc_disconnected
}

@Composable
private fun LoginDialog(error: Throwable, options: SessionOptions, onExit: () -> Unit) {
    var username by remember { mutableStateOf(options.user) }
    var password by remember { mutableStateOf("") }
    val needsUser = (error as? VncLoginRequired)?.usernameRequired == true
    AlertDialog(onDismissRequest = onExit, title = {
        Text(if (error is VncJumpLoginRequired) stringResource(R.string.vnc_login_ssh, error.label) else stringResource(R.string.vnc_login))
    }, text = {
        Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
            if (needsUser) OutlinedTextField(username, { username = it.take(128) }, singleLine = true,
                label = { Text(stringResource(R.string.username)) })
            OutlinedTextField(password, { password = it }, singleLine = true,
                keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Password),
                visualTransformation = PasswordVisualTransformation(), label = { Text(stringResource(R.string.password)) })
        }
    }, confirmButton = { Button(enabled = (!needsUser || username.isNotBlank()) && password.toByteArray().size in 1..4096,
        onClick = {
            if (error is VncJumpLoginRequired) options.jumpPassword = password
            else { options.user = username; options.password = password }
            options.attempt++
        }) { Text(stringResource(R.string.vnc_connect)) } },
        dismissButton = { TextButton(onExit) { Text(stringResource(R.string.cancel)) } })
}

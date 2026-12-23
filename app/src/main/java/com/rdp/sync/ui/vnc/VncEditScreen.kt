// SPDX-License-Identifier: MIT
package com.rdp.sync.ui.vnc

import androidx.compose.foundation.layout.*
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.selection.toggleable
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.ArrowDropDown
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.text.input.PasswordVisualTransformation
import androidx.compose.ui.unit.dp
import com.rdp.sync.R
import com.rdp.sync.network.ssh.LocalSshProfiles
import com.rdp.sync.network.ssh.SshProfileWire
import com.rdp.sync.ui.components.ProductNotice
import com.rdp.sync.ui.components.SectionHeading
import com.rdp.sync.vnc.LocalVncProfiles
import com.rdp.sync.vnc.VncProfile
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext

@Composable
internal fun VncToggle(label: String, checked: Boolean, enabled: Boolean = true, onChange: (Boolean) -> Unit) {
    Row(Modifier.fillMaxWidth().heightIn(min = 48.dp).toggleable(checked, enabled = enabled, role = Role.Switch, onValueChange = onChange),
        verticalAlignment = Alignment.CenterVertically) {
        Text(label, modifier = Modifier.weight(1f))
        Switch(checked, onCheckedChange = null, enabled = enabled)
    }
}

@OptIn(ExperimentalLayoutApi::class)
@Composable
private fun Options(value: String, choices: List<Pair<String, String>>, enabled: Boolean = true, select: (String) -> Unit) {
    FlowRow(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
        choices.forEach { (key, title) ->
            FilterChip(selected = value == key, onClick = { select(key) }, enabled = enabled, label = { Text(title) })
        }
    }
}

@Composable
internal fun QualityOptions(value: String, select: (String) -> Unit) {
    SectionHeading(stringResource(R.string.vnc_quality))
    Options(value, listOf("auto" to stringResource(R.string.vnc_auto), "high" to stringResource(R.string.vnc_high),
        "balanced" to stringResource(R.string.vnc_balanced), "low" to stringResource(R.string.vnc_low)), select = select)
}

@Composable
internal fun ScaleOptions(value: String, select: (String) -> Unit) {
    SectionHeading(stringResource(R.string.vnc_scale))
    Options(value, listOf("fit" to stringResource(R.string.vnc_fit), "fill" to stringResource(R.string.vnc_fill),
        "original" to stringResource(R.string.vnc_original)), select = select)
}

@OptIn(ExperimentalMaterial3Api::class)
@Composable
internal fun VncEditScreen(profileId: String?, onBack: () -> Unit) {
    val context = LocalContext.current
    val store = remember(context) { LocalVncProfiles(context) }
    val scope = rememberCoroutineScope()
    val adding = profileId == null
    var expected by remember { mutableStateOf<List<VncProfile>?>(null) }
    var hosts by remember { mutableStateOf<List<SshProfileWire>>(emptyList()) }
    var draft by remember(profileId) { mutableStateOf(VncProfile()) }
    var port by remember { mutableStateOf("5900") }
    var tags by remember { mutableStateOf("") }
    var password by remember { mutableStateOf("") }
    var saved by remember { mutableStateOf(false) }
    var forget by remember { mutableStateOf(false) }
    var error by remember { mutableIntStateOf(0) }
    var busy by remember { mutableStateOf(false) }
    LaunchedEffect(profileId) {
        runCatching {
            val (state, ssh) = withContext(Dispatchers.IO) {
                store.snapshot() to runCatching { LocalSshProfiles(context).list() }.getOrDefault(emptyList())
            }
            hosts = ssh
            if (!adding) {
                val row = state.profiles.singleOrNull { it.id == profileId }
                if (row == null) { error = R.string.vnc_missing; return@runCatching }
                draft = row
                port = row.port.toString()
                tags = row.tags.joinToString(", ")
                saved = row.id in state.passwords
            }
            expected = state.profiles
        }.onFailure { error = R.string.vnc_failed }
    }
    fun save() {
        val original = expected ?: return
        if (busy) return
        val row = draft.copy(name = draft.name.trim(), host = draft.host.trim().removeSurrounding("[", "]"),
            port = port.toIntOrNull() ?: 0,
            tags = if (tags == draft.tags.joinToString(", ")) draft.tags
                else tags.split(',', '，').map { it.trim() }.filter(String::isNotEmpty))
        val secret = if (forget) "" else password.ifEmpty { null }
        if (runCatching { row.validate() }.isFailure || password.toByteArray().size > 4096) {
            error = R.string.vnc_invalid
            return
        }
        busy = true
        // NavController requires the Android main thread even with a custom Compose frame clock.
        scope.launch(Dispatchers.Main.immediate) {
            val result = withContext(Dispatchers.IO) { runCatching { store.edit(original) { it.upsert(row, secret) } } }
            busy = false
            if (result.isSuccess) { password = ""; onBack() } else error = R.string.vnc_failed
        }
    }
    Scaffold(modifier = Modifier.imePadding(), topBar = {
        TopAppBar(navigationIcon = { VncBack(onBack) }, title = {
            Text(stringResource(if (adding) R.string.vnc_add else R.string.vnc_edit))
        })
    }, bottomBar = {
        Surface {
            Column(Modifier.fillMaxWidth().navigationBarsPadding().padding(16.dp),
                horizontalAlignment = Alignment.CenterHorizontally, verticalArrangement = Arrangement.spacedBy(8.dp)) {
                if (error != 0) ProductNotice(stringResource(error), true)
                Button(onClick = ::save, enabled = expected != null && !busy,
                    modifier = Modifier.widthIn(max = 720.dp).fillMaxWidth().heightIn(min = 52.dp).testTag("vnc_save")) {
                    Text(stringResource(if (busy) R.string.saving else R.string.save))
                }
            }
        }
    }) { padding ->
        Box(Modifier.fillMaxSize().padding(padding), contentAlignment = Alignment.TopCenter) {
            if (expected == null && error == 0) CircularProgressIndicator()
            if (expected == null) return@Box
            Column(Modifier.widthIn(max = 720.dp).fillMaxWidth().verticalScroll(rememberScrollState()).padding(20.dp),
                verticalArrangement = Arrangement.spacedBy(10.dp)) {
                OutlinedTextField(draft.name, { draft = draft.copy(name = it.take(128)) }, Modifier.fillMaxWidth().testTag("vnc_name"),
                    label = { Text(stringResource(R.string.connection_name)) }, singleLine = true)
                SectionHeading(stringResource(R.string.vnc_target))
                Options(draft.targetOs, listOf("generic" to stringResource(R.string.vnc_generic), "ios" to "iPhone",
                    "macos" to "macOS", "linux" to "Linux")) { draft = draft.copy(targetOs = it) }
                SectionHeading(stringResource(R.string.connection_info))
                if (!adding) ProductNotice(stringResource(R.string.vnc_binding))
                Options(draft.connectionMode, listOf("ssh_tunnel" to stringResource(R.string.vnc_tunnel),
                    "direct" to stringResource(R.string.vnc_direct)), adding) { mode ->
                    draft = draft.copy(connectionMode = mode,
                        sshProfileId = if (mode == "direct") null else draft.sshProfileId,
                        host = if (mode == "ssh_tunnel" && draft.host.isBlank()) "127.0.0.1" else draft.host)
                }
                if (draft.tunneled) {
                    var open by remember { mutableStateOf(false) }
                    val jump = hosts.find { it.id == draft.sshProfileId }
                    Box {
                        OutlinedButton(onClick = { open = true }, modifier = Modifier.fillMaxWidth().testTag("vnc_ssh"),
                            enabled = adding && hosts.isNotEmpty()) {
                            Text(jump?.let { "${it.name} · ${it.username}@${it.host}:${it.port}" } ?: stringResource(R.string.vnc_jump),
                                modifier = Modifier.weight(1f))
                            Icon(Icons.Default.ArrowDropDown, null)
                        }
                        DropdownMenu(expanded = open, onDismissRequest = { open = false }) {
                            hosts.forEach { host ->
                                DropdownMenuItem(text = { Text("${host.name} · ${host.username}@${host.host}:${host.port}") },
                                    onClick = { draft = draft.copy(sshProfileId = host.id); open = false })
                            }
                        }
                    }
                    if (hosts.isEmpty() || !adding && jump == null) ProductNotice(stringResource(R.string.vnc_no_jump))
                }
                OutlinedTextField(draft.host, { draft = draft.copy(host = it) }, Modifier.fillMaxWidth().testTag("vnc_host"),
                    label = { Text(stringResource(R.string.host)) }, enabled = adding, singleLine = true)
                OutlinedTextField(port, { port = it.filter(Char::isDigit).take(5) }, Modifier.fillMaxWidth(),
                    keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Number),
                    label = { Text(stringResource(R.string.port)) }, enabled = adding, singleLine = true)
                if (adding) Options(port, listOf("5900" to "5900 · Mac/Linux", "5901" to "5901 · iPhone TrollVNC")) {
                    port = it
                    if (it == "5901") draft = draft.copy(targetOs = "ios")
                }
                if (!draft.tunneled) ProductNotice(stringResource(R.string.vnc_insecure))
                OutlinedTextField(draft.username, { draft = draft.copy(username = it) }, Modifier.fillMaxWidth(),
                    label = { Text(stringResource(R.string.vnc_user)) }, enabled = adding, singleLine = true)
                OutlinedTextField(password, { password = it }, Modifier.fillMaxWidth(), enabled = !forget,
                    label = { Text(stringResource(R.string.password)) }, singleLine = true,
                    visualTransformation = PasswordVisualTransformation(), keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Password))
                if (saved) {
                    Text(stringResource(R.string.vnc_keep), style = MaterialTheme.typography.bodySmall)
                    VncToggle(stringResource(R.string.vnc_forget), forget) { forget = it; password = "" }
                }
                HorizontalDivider()
                ScaleOptions(draft.scaleMode) { draft = draft.copy(scaleMode = it) }
                QualityOptions(draft.qualityPreset) { draft = draft.copy(qualityPreset = it) }
                SectionHeading(stringResource(R.string.vnc_input))
                Options(draft.inputMode, listOf("touch" to stringResource(R.string.direct_touch),
                    "trackpad" to stringResource(R.string.trackpad))) { draft = draft.copy(inputMode = it) }
                VncToggle(stringResource(R.string.vnc_readonly), draft.viewOnly) { draft = draft.copy(viewOnly = it) }
                VncToggle(stringResource(R.string.vnc_clip), draft.clipboardSync) { draft = draft.copy(clipboardSync = it) }
                OutlinedTextField(draft.group, { draft = draft.copy(group = it) }, Modifier.fillMaxWidth(),
                    label = { Text(stringResource(R.string.vnc_group)) }, singleLine = true)
                OutlinedTextField(tags, { tags = it }, Modifier.fillMaxWidth(), label = { Text(stringResource(R.string.vnc_tags)) })
            }
        }
    }
}

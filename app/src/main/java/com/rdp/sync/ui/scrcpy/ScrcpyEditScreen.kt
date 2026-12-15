// SPDX-License-Identifier: MIT
package com.rdp.sync.ui.scrcpy

import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.ArrowBack
import androidx.compose.material.icons.filled.DeleteOutline
import androidx.compose.material.icons.filled.AspectRatio
import androidx.compose.material.icons.filled.Tune
import androidx.compose.material.icons.filled.PhonelinkSetup
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Button
import androidx.compose.material3.DropdownMenuItem
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.ExposedDropdownMenuBox
import androidx.compose.material3.ExposedDropdownMenuDefaults
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Scaffold
import androidx.compose.material3.SegmentedButton
import androidx.compose.material3.SegmentedButtonDefaults
import androidx.compose.material3.SingleChoiceSegmentedButtonRow
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.material3.TopAppBar
import androidx.compose.material3.TopAppBarDefaults
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.text.input.PasswordVisualTransformation
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import com.rdp.sync.R
import com.rdp.sync.network.scrcpy.LocalScrcpyCredentialStore
import com.rdp.sync.network.scrcpy.LocalScrcpyProfiles
import com.rdp.sync.network.scrcpy.ScrcpyConnectionMode
import com.rdp.sync.network.scrcpy.ScrcpyProfile
import com.rdp.sync.network.scrcpy.ScrcpyProfileCodec
import com.rdp.sync.network.scrcpy.ScrcpyQualityPreset
import com.rdp.sync.network.scrcpy.ScrcpyVideoCodec
import com.rdp.sync.network.ssh.LocalSshProfiles
import com.rdp.sync.network.ssh.SshAuth
import com.rdp.sync.network.ssh.SshProfileWire
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import java.util.UUID

@Composable
fun ScrcpyEditRoute(
    profileId: String?,
    onBack: () -> Unit,
    onSaved: () -> Unit,
    onDeleted: () -> Unit,
) {
    val context = LocalContext.current
    val scope = rememberCoroutineScope()
    val store = remember(context) { LocalScrcpyProfiles(context) }
    val credStore = remember(context) { LocalScrcpyCredentialStore(context) }
    val sshStore = remember(context) { LocalSshProfiles(context) }

    var existing by remember { mutableStateOf<ScrcpyProfile?>(null) }
    var sshHosts by remember { mutableStateOf<List<SshProfileWire>>(emptyList()) }
    var loaded by remember { mutableStateOf(false) }

    LaunchedEffect(profileId) {
        withContext(Dispatchers.IO) {
            existing = profileId?.let { store.getById(it) }
            sshHosts = sshStore.list()
        }
        loaded = true
    }

    if (!loaded) return
    var saving by remember { mutableStateOf(false) }

    ScrcpyEditScreen(
        initial = existing,
        sshHosts = sshHosts,
        onBack = onBack,
        onSave = save@{ profile, standalonePassword ->
            if (saving) return@save
            saving = true
            scope.launch {
                try {
                    withContext(Dispatchers.IO) {
                        val auth = standalonePassword.takeIf { it.isNotEmpty() }?.let { SshAuth.Password(it.toByteArray(Charsets.UTF_8)) }
                        store.saveProfile(
                            profile = profile,
                            standaloneAuth = auth,
                            clearStandaloneAuth = !profile.linkedSshProfileId.isNullOrBlank(),
                            credentials = credStore,
                        )
                    }
                    onSaved()
                } catch (ex: java.util.concurrent.CancellationException) {
                    throw ex
                } catch (_: Exception) {
                    android.widget.Toast.makeText(context, R.string.scrcpy_profile_save_failed, android.widget.Toast.LENGTH_SHORT).show()
                } finally {
                    saving = false
                }
            }
        },
        onDelete = if (existing != null) {
            {
                scope.launch {
                    withContext(Dispatchers.IO) { store.removeProfile(existing!!.id, credStore) }
                    onDeleted()
                }
            }
        } else {
            null
        },
    )
}

@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun ScrcpyEditScreen(
    initial: ScrcpyProfile?,
    sshHosts: List<SshProfileWire> = emptyList(),
    onBack: () -> Unit,
    onSave: (ScrcpyProfile, String) -> Unit,
    onDelete: (() -> Unit)? = null,
    modifier: Modifier = Modifier,
) {
    var name by remember(initial) { mutableStateOf(initial?.name.orEmpty()) }
    var mode by remember(initial) { mutableStateOf(initial?.connectionMode ?: ScrcpyConnectionMode.SSH_TUNNEL) }
    var linkedSshId by remember(initial) { mutableStateOf(initial?.linkedSshProfileId) }
    var sshHost by remember(initial) { mutableStateOf(initial?.sshHost.orEmpty()) }
    var sshPort by remember(initial) { mutableStateOf((initial?.sshPort ?: 22).toString()) }
    var sshUsername by remember(initial) { mutableStateOf(initial?.sshUsername.orEmpty()) }
    var sshPassword by remember(initial) { mutableStateOf("") }
    var adbHost by remember(initial) { mutableStateOf(initial?.adbHost ?: "127.0.0.1") }
    var adbPort by remember(initial) { mutableStateOf((initial?.adbPort ?: 5555).toString()) }
    var usbSerial by remember(initial) { mutableStateOf(initial?.usbSerial.orEmpty()) }

    var expanded by remember(initial) { mutableStateOf<String?>(null) }
    var standalone by remember(initial) {
        mutableStateOf(sshHosts.isEmpty() || (initial != null && sshHosts.none { it.id == initial.linkedSshProfileId }))
    }
    val invalidMessage = stringResource(R.string.scrcpy_profile_invalid)
    val context = LocalContext.current
    var qualityPreset by remember(initial) { mutableStateOf(initial?.qualityPreset ?: ScrcpyQualityPreset.AUTO) }
    var videoCodec by remember(initial) { mutableStateOf(initial?.videoCodec ?: ScrcpyVideoCodec.H264) }
    var maxSize by remember(initial) { mutableStateOf((initial?.maxSize ?: 1920).toString()) }
    var maxFps by remember(initial) { mutableStateOf((initial?.maxFps ?: 60).toString()) }
    var bitrateMbps by remember(initial) { mutableStateOf(((initial?.videoBitRate ?: 8_000_000) / 1_000_000).toString()) }
    var displayId by remember(initial) { mutableStateOf((initial?.displayId ?: 0).toString()) }
    var newDisplaySpec by remember(initial) { mutableStateOf(initial?.newDisplaySpec.orEmpty()) }
    var display by remember(initial) {
        mutableStateOf(displayMode(initial?.adaptiveResolution == true, initial?.newDisplayEnabled == true))
    }

    var sshDropdownOpen by remember { mutableStateOf(false) }
    var showPairDialog by remember { mutableStateOf(false) }
    var showDeleteConfirm by remember { mutableStateOf(false) }
    val linkedHost = sshHosts.firstOrNull { it.id == linkedSshId }

    val canSave = name.isNotBlank() && when (mode) {
        ScrcpyConnectionMode.SSH_TUNNEL -> {
            val hasSsh = linkedHost != null || (standalone && sshHost.isNotBlank() && sshUsername.isNotBlank() &&
                (sshPort.toIntOrNull() ?: 0) in 1..65535)
            hasSsh && adbHost.isNotBlank() && (adbPort.toIntOrNull() ?: 0) in 1..65535
        }
        ScrcpyConnectionMode.TCP -> adbHost.isNotBlank() && (adbPort.toIntOrNull() ?: 0) in 1..65535
        ScrcpyConnectionMode.USB -> true
    }

    fun save() {
        val base = initial ?: ScrcpyProfile(id = UUID.randomUUID().toString(), name = name.trim())
        val ssh = mode == ScrcpyConnectionMode.SSH_TUNNEL
        val manual = ssh && standalone
        val updated = base.copy(
            name = name.trim(),
            connectionMode = mode,
            adbHost = adbHost.trim().ifBlank { "127.0.0.1" },
            adbPort = adbPort.toIntOrNull() ?: 5555,
            usbSerial = usbSerial.trim().ifBlank { null },
            linkedSshProfileId = if (ssh && !manual) linkedHost?.id else null,
            sshHost = if (ssh) (linkedHost?.host ?: sshHost).trim().ifBlank { null } else null,
            sshPort = if (ssh) linkedHost?.port ?: sshPort.toIntOrNull() ?: 22 else 22,
            sshUsername = if (ssh) (linkedHost?.username ?: sshUsername).trim().ifBlank { null } else null,
            videoCodec = videoCodec,
            maxSize = maxSize.toIntOrNull() ?: 1920,
            maxFps = maxFps.toIntOrNull() ?: 60,
            videoBitRate = if (initial != null && bitrateMbps == (initial.videoBitRate / 1_000_000).toString())
                initial.videoBitRate else (bitrateMbps.toIntOrNull() ?: 8) * 1_000_000,
            qualityPreset = qualityPreset,
            displayId = displayId.toIntOrNull() ?: 0,
            newDisplaySpec = newDisplaySpec.trim().ifBlank { null },
            newDisplayEnabled = display == PhoneDisplay.VIRTUAL,
            adaptiveResolution = display == PhoneDisplay.FIT,
        )
        try {
            ScrcpyProfileCodec.validate(updated)
            onSave(updated, if (manual) sshPassword else "")
        } catch (_: IllegalArgumentException) {
            android.widget.Toast.makeText(context, invalidMessage, android.widget.Toast.LENGTH_SHORT).show()
        }
    }

    Scaffold(
        modifier = modifier.fillMaxSize(),
        containerColor = MaterialTheme.colorScheme.background,
        topBar = {
            TopAppBar(
                colors = TopAppBarDefaults.topAppBarColors(
                    containerColor = MaterialTheme.colorScheme.background,
                ),
                navigationIcon = {
                    IconButton(onClick = onBack) {
                        Icon(Icons.AutoMirrored.Filled.ArrowBack, stringResource(R.string.back))
                    }
                },
                title = {
                    Text(
                        text = stringResource(if (initial == null) R.string.scrcpy_new_device else R.string.scrcpy_edit_device),
                        style = MaterialTheme.typography.titleLarge,
                    )
                },
                actions = {
                    if (onDelete != null) {
                        IconButton(onClick = { showDeleteConfirm = true }) {
                            Icon(
                                Icons.Default.DeleteOutline,
                                contentDescription = stringResource(R.string.scrcpy_delete),
                                tint = MaterialTheme.colorScheme.error,
                            )
                        }
                    }
                },
            )
        },
        bottomBar = {
            ScrcpyActionDock(stringResource(R.string.scrcpy_save), onClick = ::save, enabled = canSave)
        },
    ) { padding ->
        Box(
            modifier = Modifier
                .fillMaxSize()
                .padding(padding),
            contentAlignment = Alignment.TopCenter,
        ) {
            LazyColumn(
                modifier = Modifier
                    .widthIn(max = 640.dp)
                    .fillMaxSize(),
                contentPadding = PaddingValues(horizontal = 16.dp, vertical = 10.dp),
                verticalArrangement = Arrangement.spacedBy(14.dp),
            ) {
                item(key = "name") {
                    OutlinedTextField(
                        value = name,
                        onValueChange = { name = it.take(128) },
                        label = { Text(stringResource(R.string.scrcpy_field_name)) },
                        singleLine = true,
                        modifier = Modifier.fillMaxWidth(),
                    )
                }

                item(key = "mode") {
                    SingleChoiceSegmentedButtonRow(Modifier.fillMaxWidth()) {
                        val modes = listOf(ScrcpyConnectionMode.SSH_TUNNEL to "SSH",
                            ScrcpyConnectionMode.TCP to "TCP", ScrcpyConnectionMode.USB to "USB")
                        modes.forEachIndexed { index, (option, label) ->
                            SegmentedButton(
                                selected = mode == option,
                                icon = {},
                                onClick = { mode = option },
                                shape = SegmentedButtonDefaults.itemShape(index, modes.size),
                            ) { Text(label) }
                        }
                    }
                }

                if (mode == ScrcpyConnectionMode.SSH_TUNNEL) {
                    item(key = "ssh-tunnel") {
                        Surface(
                            shape = RoundedCornerShape(20.dp),
                            color = MaterialTheme.colorScheme.surfaceContainerLow,
                            border = BorderStroke(1.dp, MaterialTheme.colorScheme.outlineVariant.copy(alpha = 0.55f)),
                            modifier = Modifier.fillMaxWidth(),
                        ) {
                            Column(
                                modifier = Modifier.padding(16.dp),
                                verticalArrangement = Arrangement.spacedBy(12.dp),
                            ) {
                                val linkedName = when {
                                    standalone -> stringResource(R.string.scrcpy_field_standalone_ssh)
                                    linkedHost != null -> linkedHost.name
                                    else -> stringResource(R.string.scrcpy_linked_ssh_select)
                                }
                                if (sshHosts.isNotEmpty()) {
                                    ExposedDropdownMenuBox(
                                        expanded = sshDropdownOpen,
                                        onExpandedChange = { sshDropdownOpen = it },
                                    ) {
                                        OutlinedTextField(
                                            value = linkedName,
                                            singleLine = true,
                                            onValueChange = {},
                                            readOnly = true,
                                            label = { Text(stringResource(R.string.scrcpy_field_linked_ssh)) },
                                            trailingIcon = { ExposedDropdownMenuDefaults.TrailingIcon(expanded = sshDropdownOpen) },
                                            modifier = Modifier
                                                .menuAnchor()
                                                .fillMaxWidth(),
                                        )
                                        ExposedDropdownMenu(
                                            expanded = sshDropdownOpen,
                                            onDismissRequest = { sshDropdownOpen = false },
                                        ) {
                                            DropdownMenuItem(
                                                text = { Text(stringResource(R.string.scrcpy_field_standalone_ssh)) },
                                                onClick = {
                                                    standalone = true
                                                    linkedSshId = null
                                                    sshDropdownOpen = false
                                                },
                                            )
                                            sshHosts.forEach { host ->
                                                DropdownMenuItem(
                                                    text = { Text("${host.name} (${host.host}:${host.port})") },
                                                    onClick = {
                                                        standalone = false
                                                        if (name.isBlank()) name = host.name.take(128)
                                                        linkedSshId = host.id
                                                        sshHost = host.host
                                                        sshPort = host.port.toString()
                                                        sshUsername = host.username
                                                        sshDropdownOpen = false
                                                    },
                                                )
                                            }
                                        }
                                    }
                                }
                                if (standalone) {
                                    Row(horizontalArrangement = Arrangement.spacedBy(10.dp)) {
                                        OutlinedTextField(
                                            value = sshHost,
                                            onValueChange = { sshHost = it },
                                            label = { Text(stringResource(R.string.scrcpy_field_ssh_host), maxLines = 1, softWrap = false, overflow = TextOverflow.Ellipsis) },
                                            singleLine = true,
                                            modifier = Modifier.weight(1f),
                                        )
                                        OutlinedTextField(
                                            value = sshPort,
                                            onValueChange = { sshPort = it.filter(Char::isDigit).take(5) },
                                            label = { Text(stringResource(R.string.scrcpy_field_adb_port), maxLines = 1, softWrap = false) },
                                            keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Number),
                                            singleLine = true,
                                            modifier = Modifier.weight(1f),
                                        )
                                    }
                                    OutlinedTextField(
                                        value = sshUsername,
                                        onValueChange = { sshUsername = it },
                                        label = { Text(stringResource(R.string.scrcpy_field_ssh_user)) },
                                        singleLine = true,
                                        modifier = Modifier.fillMaxWidth(),
                                    )
                                    OutlinedTextField(
                                        value = sshPassword,
                                        onValueChange = { sshPassword = it },
                                        label = { Text(stringResource(R.string.scrcpy_field_ssh_password)) },
                                        placeholder = if (initial != null) {
                                            { Text(stringResource(R.string.scrcpy_field_ssh_password_hint)) }
                                        } else {
                                            null
                                        },
                                        visualTransformation = PasswordVisualTransformation(),
                                        singleLine = true,
                                        modifier = Modifier.fillMaxWidth(),
                                    )
                                }

                                Row(horizontalArrangement = Arrangement.spacedBy(10.dp)) {
                                    OutlinedTextField(
                                        value = adbHost,
                                        onValueChange = { adbHost = it },
                                        label = { Text(stringResource(R.string.scrcpy_field_adb_host), maxLines = 1, softWrap = false, overflow = TextOverflow.Ellipsis) },
                                        singleLine = true,
                                        modifier = Modifier.weight(1f),
                                    )
                                    OutlinedTextField(
                                        value = adbPort,
                                        onValueChange = { adbPort = it.filter(Char::isDigit).take(5) },
                                        label = { Text(stringResource(R.string.scrcpy_field_adb_port), maxLines = 1, softWrap = false) },
                                        keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Number),
                                        singleLine = true,
                                        modifier = Modifier.width(90.dp),
                                    )
                                }
                            }
                        }
                    }
                }

                if (mode == ScrcpyConnectionMode.TCP) {
                    item(key = "tcp-direct") {
                        Surface(
                            shape = RoundedCornerShape(20.dp),
                            color = MaterialTheme.colorScheme.surfaceContainerLow,
                            border = BorderStroke(1.dp, MaterialTheme.colorScheme.outlineVariant.copy(alpha = 0.55f)),
                            modifier = Modifier.fillMaxWidth(),
                        ) {
                            Column(
                                modifier = Modifier.padding(16.dp),
                                verticalArrangement = Arrangement.spacedBy(12.dp),
                            ) {
                                Row(horizontalArrangement = Arrangement.spacedBy(10.dp)) {
                                    OutlinedTextField(
                                        value = adbHost,
                                        onValueChange = { adbHost = it },
                                        label = { Text(stringResource(R.string.scrcpy_field_adb_host), maxLines = 1, softWrap = false, overflow = TextOverflow.Ellipsis) },
                                        singleLine = true,
                                        modifier = Modifier.weight(1f),
                                    )
                                    OutlinedTextField(
                                        value = adbPort,
                                        onValueChange = { adbPort = it.filter(Char::isDigit).take(5) },
                                        label = { Text(stringResource(R.string.scrcpy_field_adb_port), maxLines = 1, softWrap = false) },
                                        keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Number),
                                        singleLine = true,
                                        modifier = Modifier.width(90.dp),
                                    )
                                }
                                OutlinedButton(
                                    onClick = { showPairDialog = true },
                                    shape = CircleShape,
                                    modifier = Modifier.fillMaxWidth(),
                                ) {
                                    Icon(Icons.Default.PhonelinkSetup, contentDescription = null)
                                    Spacer(Modifier.width(8.dp))
                                    Text(stringResource(R.string.scrcpy_wireless_pair))
                                }
                            }
                        }
                    }
                }

                if (mode == ScrcpyConnectionMode.USB) {
                    item(key = "usb-otg") {
                        OutlinedTextField(
                            value = usbSerial,
                            onValueChange = { usbSerial = it },
                            label = { Text(stringResource(R.string.scrcpy_field_usb_serial)) },
                            singleLine = true,
                            modifier = Modifier.fillMaxWidth(),
                        )
                    }
                }

                item(key = "advanced") {
                    Surface(
                        shape = RoundedCornerShape(20.dp),
                        color = MaterialTheme.colorScheme.surfaceContainerLow,
                        border = BorderStroke(1.dp, MaterialTheme.colorScheme.outlineVariant.copy(alpha = .55f)),
                        modifier = Modifier.fillMaxWidth(),
                    ) {
                        Column {
                            ScrcpyOptionRow(
                                stringResource(R.string.scrcpy_display_mode), stringResource(display.label),
                                Icons.Default.AspectRatio, expanded == "display",
                                { expanded = if (expanded == "display") null else "display" },
                            ) {
                                DisplayOptions(display) { display = it }
                                if (display == PhoneDisplay.VIRTUAL) {
                                    OutlinedTextField(
                                        value = newDisplaySpec,
                                        onValueChange = { newDisplaySpec = it.take(16) },
                                        label = { Text(stringResource(R.string.scrcpy_display_spec_short)) },
                                        supportingText = { Text(stringResource(R.string.scrcpy_display_spec_format)) },
                                        singleLine = true, modifier = Modifier.fillMaxWidth().padding(top = 8.dp),
                                    )
                                } else if (display == PhoneDisplay.MIRROR) {
                                    OutlinedTextField(
                                        value = displayId, onValueChange = { displayId = it.filter(Char::isDigit).take(2) },
                                        label = { Text(stringResource(R.string.scrcpy_field_display_id)) },
                                        keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Number),
                                        singleLine = true, modifier = Modifier.fillMaxWidth().padding(top = 8.dp),
                                    )
                                }
                            }
                            OptionDivider()
                            val codecName = when (videoCodec) {
                                ScrcpyVideoCodec.H264 -> "H.264"
                                ScrcpyVideoCodec.H265 -> "H.265"
                                ScrcpyVideoCodec.AV1 -> "AV1"
                            }
                            val quality = stringResource(qualityOptions.first { it.first == qualityPreset }.second)
                            ScrcpyOptionRow(
                                stringResource(R.string.scrcpy_advanced_title),
                                if (qualityPreset == ScrcpyQualityPreset.AUTO) quality else "$quality · $codecName",
                                Icons.Default.Tune, expanded == "quality",
                                { expanded = if (expanded == "quality") null else "quality" },
                            ) {
                                ScrcpyChoices(qualityOptions, qualityPreset) { preset ->
                                    qualityPreset = preset
                                    when (preset) {
                                        ScrcpyQualityPreset.CUSTOM -> Unit
                                        else -> {
                                            maxFps = "60"
                                            maxSize = when (preset) {
                                                ScrcpyQualityPreset.FAST_720P -> "1280"
                                                ScrcpyQualityPreset.ORIGINAL -> "0"
                                                else -> "1920"
                                            }
                                            bitrateMbps = when (preset) {
                                                ScrcpyQualityPreset.FAST_720P -> "4"
                                                ScrcpyQualityPreset.ORIGINAL -> "16"
                                                else -> "8"
                                            }
                                        }
                                    }
                                }
                                if (qualityPreset != ScrcpyQualityPreset.AUTO) {
                                    Text(stringResource(R.string.scrcpy_field_codec),
                                        style = MaterialTheme.typography.labelLarge, modifier = Modifier.padding(top = 10.dp))
                                    SingleChoiceSegmentedButtonRow(Modifier.fillMaxWidth()) {
                                        val codecs = listOf(ScrcpyVideoCodec.H264 to "H.264", ScrcpyVideoCodec.H265 to "H.265",
                                            ScrcpyVideoCodec.AV1 to "AV1")
                                        codecs.forEachIndexed { idx, (codec, label) ->
                                            SegmentedButton(
                                                selected = videoCodec == codec,
                                                icon = {},
                                                onClick = { videoCodec = codec },
                                                shape = SegmentedButtonDefaults.itemShape(idx, codecs.size),
                                            ) { Text(label, maxLines = 1, softWrap = false) }
                                        }
                                    }
                                }
                                if (qualityPreset == ScrcpyQualityPreset.CUSTOM) {
                                    OutlinedTextField(
                                        value = maxSize, onValueChange = { maxSize = it.filter(Char::isDigit).take(4) },
                                        label = { Text(stringResource(R.string.scrcpy_field_max_size)) },
                                        keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Number),
                                        singleLine = true, modifier = Modifier.fillMaxWidth().padding(top = 8.dp),
                                    )
                                    OutlinedTextField(
                                        value = maxFps, onValueChange = { maxFps = it.filter(Char::isDigit).take(3) },
                                        label = { Text(stringResource(R.string.scrcpy_field_max_fps)) },
                                        keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Number),
                                        singleLine = true, modifier = Modifier.fillMaxWidth().padding(top = 8.dp),
                                    )
                                    OutlinedTextField(
                                        value = bitrateMbps, onValueChange = { bitrateMbps = it.filter(Char::isDigit).take(3) },
                                        label = { Text(stringResource(R.string.scrcpy_field_bitrate_mbps)) },
                                        keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Number),
                                        singleLine = true, modifier = Modifier.fillMaxWidth().padding(top = 8.dp),
                                    )
                                }
                            }
                        }
                    }
                }
            }
        }
    }

    if (showPairDialog) {
        ScrcpyWirelessPairDialog(
            initialHost = adbHost.takeIf { it != "127.0.0.1" }.orEmpty(),
            onDismiss = { showPairDialog = false },
            onPaired = { showPairDialog = false },
        )
    }

    if (showDeleteConfirm && onDelete != null) {
        AlertDialog(
            onDismissRequest = { showDeleteConfirm = false },
            title = { Text(stringResource(R.string.scrcpy_delete_confirm_title)) },
            text = { Text(stringResource(R.string.scrcpy_delete_confirm_body, initial?.name.orEmpty())) },
            confirmButton = {
                Button(onClick = {
                    showDeleteConfirm = false
                    onDelete()
                }) {
                    Text(stringResource(R.string.scrcpy_delete))
                }
            },
            dismissButton = {
                TextButton(onClick = { showDeleteConfirm = false }) {
                    Text(stringResource(R.string.scrcpy_cancel))
                }
            },
        )
    }
}

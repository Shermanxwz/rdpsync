// SPDX-License-Identifier: MIT
package com.rdp.sync.ui.scrcpy

import androidx.compose.animation.AnimatedVisibility
import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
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
import androidx.compose.material.icons.filled.ExpandLess
import androidx.compose.material.icons.filled.ExpandMore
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
import androidx.compose.material3.Switch
import androidx.compose.material3.HorizontalDivider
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
import com.rdp.sync.network.scrcpy.ScrcpyQualityPreset
import com.rdp.sync.network.scrcpy.ScrcpyVideoCodec
import com.rdp.sync.network.ssh.LocalSshProfiles
import com.rdp.sync.network.ssh.SshAuth
import com.rdp.sync.network.ssh.SshProfileWire
import com.rdp.sync.ui.components.ProductNotice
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

    ScrcpyEditScreen(
        initial = existing,
        sshHosts = sshHosts,
        onBack = onBack,
        onSave = { profile, standalonePassword ->
            scope.launch {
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

    var advancedExpanded by remember { mutableStateOf(false) }
    var qualityPreset by remember(initial) { mutableStateOf(initial?.qualityPreset ?: ScrcpyQualityPreset.AUTO) }
    var videoCodec by remember(initial) { mutableStateOf(initial?.videoCodec ?: ScrcpyVideoCodec.H264) }
    var maxSize by remember(initial) { mutableStateOf((initial?.maxSize ?: 1920).toString()) }
    var maxFps by remember(initial) { mutableStateOf((initial?.maxFps ?: 60).toString()) }
    var bitrateMbps by remember(initial) { mutableStateOf(((initial?.videoBitRate ?: 8_000_000) / 1_000_000).toString()) }
    var displayId by remember(initial) { mutableStateOf((initial?.displayId ?: 0).toString()) }
    var newDisplaySpec by remember(initial) { mutableStateOf(initial?.newDisplaySpec.orEmpty()) }
    var adaptiveResolution by remember(initial) { mutableStateOf(initial?.adaptiveResolution ?: false) }

    var sshDropdownOpen by remember { mutableStateOf(false) }
    var showPairDialog by remember { mutableStateOf(false) }
    var showDeleteConfirm by remember { mutableStateOf(false) }
    var errorMessage by remember { mutableStateOf<String?>(null) }

    val canSave = name.isNotBlank() && when (mode) {
        ScrcpyConnectionMode.SSH_TUNNEL -> {
            val hasSsh = !linkedSshId.isNullOrBlank() || (sshHost.isNotBlank() && sshUsername.isNotBlank())
            hasSsh && adbHost.isNotBlank() && (adbPort.toIntOrNull() ?: 0) in 1..65535
        }
        ScrcpyConnectionMode.TCP -> adbHost.isNotBlank() && (adbPort.toIntOrNull() ?: 0) in 1..65535
        ScrcpyConnectionMode.USB -> true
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
                        Icon(Icons.AutoMirrored.Filled.ArrowBack, contentDescription = null)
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
    ) { padding ->
        Box(
            modifier = Modifier
                .fillMaxSize()
                .padding(padding),
            contentAlignment = Alignment.TopCenter,
        ) {
            LazyColumn(
                modifier = Modifier
                    .widthIn(max = 720.dp)
                    .fillMaxSize(),
                contentPadding = PaddingValues(horizontal = 20.dp, vertical = 12.dp),
                verticalArrangement = Arrangement.spacedBy(14.dp),
            ) {
                if (errorMessage != null) {
                    item(key = "error") { ProductNotice(text = errorMessage!!, error = true) }
                }

                item(key = "name") {
                    OutlinedTextField(
                        value = name,
                        onValueChange = { name = it },
                        label = { Text(stringResource(R.string.scrcpy_field_name)) },
                        singleLine = true,
                        modifier = Modifier.fillMaxWidth(),
                    )
                }

                item(key = "mode") {
                    Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
                        Text(
                            text = stringResource(R.string.scrcpy_field_mode),
                            style = MaterialTheme.typography.labelLarge,
                            color = MaterialTheme.colorScheme.onSurfaceVariant,
                        )
                        SingleChoiceSegmentedButtonRow(modifier = Modifier.fillMaxWidth()) {
                            val modes = listOf(
                                ScrcpyConnectionMode.SSH_TUNNEL to R.string.scrcpy_badge_ssh,
                                ScrcpyConnectionMode.TCP to R.string.scrcpy_badge_tcp,
                                ScrcpyConnectionMode.USB to R.string.scrcpy_badge_usb,
                            )
                            modes.forEachIndexed { idx, (m, labelRes) ->
                                SegmentedButton(
                                    selected = mode == m,
                                    onClick = {
                                        mode = m
                                        if (m == ScrcpyConnectionMode.SSH_TUNNEL && adbHost.isBlank()) {
                                            adbHost = "127.0.0.1"
                                            adbPort = "5555"
                                        }
                                    },
                                    shape = SegmentedButtonDefaults.itemShape(idx, modes.size),
                                ) {
                                    Text(stringResource(labelRes), maxLines = 1)
                                }
                            }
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
                                val linkedName = sshHosts.firstOrNull { it.id == linkedSshId }?.let { "${it.name} (${it.host}:${it.port})" }
                                    ?: stringResource(R.string.scrcpy_field_standalone_ssh)
                                ExposedDropdownMenuBox(
                                    expanded = sshDropdownOpen,
                                    onExpandedChange = { sshDropdownOpen = it },
                                ) {
                                    OutlinedTextField(
                                        value = linkedName,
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
                                                linkedSshId = null
                                                sshDropdownOpen = false
                                            },
                                        )
                                        sshHosts.forEach { host ->
                                            DropdownMenuItem(
                                                text = { Text("${host.name} (${host.host}:${host.port})") },
                                                onClick = {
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

                                if (linkedSshId.isNullOrBlank()) {
                                    Row(horizontalArrangement = Arrangement.spacedBy(10.dp)) {
                                        OutlinedTextField(
                                            value = sshHost,
                                            onValueChange = { sshHost = it },
                                            label = { Text(stringResource(R.string.scrcpy_field_ssh_host), maxLines = 1, softWrap = false, overflow = TextOverflow.Ellipsis) },
                                            singleLine = true,
                                            modifier = Modifier.weight(1.7f),
                                        )
                                        OutlinedTextField(
                                            value = sshPort,
                                            onValueChange = { sshPort = it.filter(Char::isDigit).take(5) },
                                            label = { Text(stringResource(R.string.scrcpy_field_ssh_port), maxLines = 1, softWrap = false) },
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
                                        modifier = Modifier.weight(1.7f),
                                    )
                                    OutlinedTextField(
                                        value = adbPort,
                                        onValueChange = { adbPort = it.filter(Char::isDigit).take(5) },
                                        label = { Text(stringResource(R.string.scrcpy_field_adb_port), maxLines = 1, softWrap = false) },
                                        keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Number),
                                        singleLine = true,
                                        modifier = Modifier.weight(1f),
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
                                        modifier = Modifier.weight(1.7f),
                                    )
                                    OutlinedTextField(
                                        value = adbPort,
                                        onValueChange = { adbPort = it.filter(Char::isDigit).take(5) },
                                        label = { Text(stringResource(R.string.scrcpy_field_adb_port), maxLines = 1, softWrap = false) },
                                        keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Number),
                                        singleLine = true,
                                        modifier = Modifier.weight(1f),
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
                        border = BorderStroke(1.dp, MaterialTheme.colorScheme.outlineVariant.copy(alpha = 0.55f)),
                        modifier = Modifier.fillMaxWidth(),
                    ) {
                        Column(modifier = Modifier.padding(16.dp)) {
                            Row(
                                modifier = Modifier
                                    .fillMaxWidth()
                                    .padding(bottom = 12.dp),
                                verticalAlignment = Alignment.CenterVertically,
                                horizontalArrangement = Arrangement.spacedBy(12.dp),
                            ) {
                                Column(
                                    modifier = Modifier.weight(1f),
                                    verticalArrangement = Arrangement.spacedBy(2.dp),
                                ) {
                                    Text(
                                        text = stringResource(R.string.scrcpy_toggle_adaptive_resolution),
                                        style = MaterialTheme.typography.titleSmall,
                                        softWrap = true,
                                    )
                                    Text(
                                        text = stringResource(R.string.scrcpy_toggle_adaptive_resolution_desc),
                                        style = MaterialTheme.typography.bodySmall,
                                        color = MaterialTheme.colorScheme.onSurfaceVariant,
                                        softWrap = true,
                                    )
                                }
                                Switch(
                                    checked = adaptiveResolution,
                                    onCheckedChange = { adaptiveResolution = it },
                                )
                            }
                            HorizontalDivider(
                                color = MaterialTheme.colorScheme.outlineVariant.copy(alpha = 0.45f),
                                modifier = Modifier.padding(bottom = 12.dp),
                            )
                            Row(
                                modifier = Modifier
                                    .fillMaxWidth()
                                    .clickable { advancedExpanded = !advancedExpanded },
                                verticalAlignment = Alignment.CenterVertically,
                                horizontalArrangement = Arrangement.spacedBy(12.dp),
                            ) {
                                Column(
                                    modifier = Modifier.weight(1f),
                                    verticalArrangement = Arrangement.spacedBy(2.dp),
                                ) {
                                    Text(
                                        text = stringResource(R.string.scrcpy_advanced_section),
                                        style = MaterialTheme.typography.titleSmall,
                                    )
                                    val summaryText = if (qualityPreset == ScrcpyQualityPreset.AUTO) {
                                        stringResource(R.string.scrcpy_advanced_auto_summary)
                                    } else {
                                        val codecLabel = when (videoCodec) {
                                            ScrcpyVideoCodec.H264 -> "H.264"
                                            ScrcpyVideoCodec.H265 -> "H.265"
                                            ScrcpyVideoCodec.AV1 -> "AV1"
                                        }
                                        stringResource(
                                            R.string.scrcpy_advanced_custom_summary,
                                            codecLabel,
                                            maxFps.toIntOrNull() ?: 60,
                                            bitrateMbps.toIntOrNull() ?: 8,
                                        )
                                    }
                                    Text(
                                        text = summaryText,
                                        style = MaterialTheme.typography.bodySmall,
                                        color = if (qualityPreset == ScrcpyQualityPreset.AUTO) {
                                            MaterialTheme.colorScheme.primary
                                        } else {
                                            MaterialTheme.colorScheme.onSurfaceVariant
                                        },
                                    )
                                }
                                Icon(
                                    if (advancedExpanded) Icons.Default.ExpandLess else Icons.Default.ExpandMore,
                                    contentDescription = null,
                                )
                            }
                            AnimatedVisibility(visible = advancedExpanded) {
                                Column(
                                    modifier = Modifier.padding(top = 14.dp),
                                    verticalArrangement = Arrangement.spacedBy(12.dp),
                                ) {
                                    Text(
                                        text = stringResource(R.string.scrcpy_label_quality),
                                        style = MaterialTheme.typography.labelMedium,
                                        color = MaterialTheme.colorScheme.onSurfaceVariant,
                                    )
                                    val presetRows = listOf(
                                        listOf(
                                            ScrcpyQualityPreset.AUTO to R.string.scrcpy_quality_auto,
                                            ScrcpyQualityPreset.FAST_720P to R.string.scrcpy_quality_720p,
                                        ),
                                        listOf(
                                            ScrcpyQualityPreset.BALANCED_1080P to R.string.scrcpy_quality_1080p,
                                            ScrcpyQualityPreset.ORIGINAL to R.string.scrcpy_quality_original,
                                        ),
                                    )
                                    Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
                                        presetRows.forEach { rowItems ->
                                            Row(
                                                modifier = Modifier.fillMaxWidth(),
                                                horizontalArrangement = Arrangement.spacedBy(8.dp),
                                            ) {
                                                rowItems.forEach { (preset, labelRes) ->
                                                    val selected = qualityPreset == preset
                                                    Surface(
                                                        shape = RoundedCornerShape(12.dp),
                                                        color = if (selected) {
                                                            MaterialTheme.colorScheme.primaryContainer
                                                        } else {
                                                            MaterialTheme.colorScheme.surfaceContainerHigh
                                                        },
                                                        border = BorderStroke(
                                                            1.dp,
                                                            if (selected) MaterialTheme.colorScheme.primary
                                                            else MaterialTheme.colorScheme.outlineVariant.copy(alpha = 0.6f),
                                                        ),
                                                        modifier = Modifier
                                                            .weight(1f)
                                                            .clickable {
                                                                qualityPreset = preset
                                                                when (preset) {
                                                                    ScrcpyQualityPreset.AUTO -> {
                                                                        maxSize = "1920"; maxFps = "60"; bitrateMbps = "8"
                                                                    }
                                                                    ScrcpyQualityPreset.FAST_720P -> {
                                                                        maxSize = "1280"; maxFps = "60"; bitrateMbps = "4"
                                                                    }
                                                                    ScrcpyQualityPreset.BALANCED_1080P -> {
                                                                        maxSize = "1920"; maxFps = "60"; bitrateMbps = "8"
                                                                    }
                                                                    ScrcpyQualityPreset.ORIGINAL -> {
                                                                        maxSize = "0"; maxFps = "60"; bitrateMbps = "16"
                                                                    }
                                                                    ScrcpyQualityPreset.CUSTOM -> Unit
                                                                }
                                                            },
                                                    ) {
                                                        Box(
                                                            modifier = Modifier
                                                                .fillMaxWidth()
                                                                .padding(horizontal = 8.dp, vertical = 9.dp),
                                                            contentAlignment = Alignment.Center,
                                                        ) {
                                                            Text(
                                                                text = stringResource(labelRes),
                                                                style = MaterialTheme.typography.labelMedium,
                                                                color = if (selected) {
                                                                    MaterialTheme.colorScheme.onPrimaryContainer
                                                                } else {
                                                                    MaterialTheme.colorScheme.onSurface
                                                                },
                                                                maxLines = 1,
                                                            )
                                                        }
                                                    }
                                                }
                                            }
                                        }
                                    }
                                    Text(
                                        text = stringResource(R.string.scrcpy_field_codec),
                                        style = MaterialTheme.typography.labelMedium,
                                        color = MaterialTheme.colorScheme.onSurfaceVariant,
                                    )
                                    SingleChoiceSegmentedButtonRow(modifier = Modifier.fillMaxWidth()) {
                                        val codecs = listOf(
                                            ScrcpyVideoCodec.H264 to "H.264",
                                            ScrcpyVideoCodec.H265 to "H.265",
                                            ScrcpyVideoCodec.AV1 to "AV1",
                                        )
                                        codecs.forEachIndexed { idx, (c, label) ->
                                            SegmentedButton(
                                                selected = videoCodec == c,
                                                onClick = { videoCodec = c },
                                                shape = SegmentedButtonDefaults.itemShape(idx, codecs.size),
                                            ) { Text(label) }
                                        }
                                    }
                                    OutlinedTextField(
                                        value = maxSize,
                                        onValueChange = {
                                            maxSize = it.filter(Char::isDigit).take(4)
                                            qualityPreset = ScrcpyQualityPreset.CUSTOM
                                        },
                                        label = { Text(stringResource(R.string.scrcpy_field_max_size)) },
                                        keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Number),
                                        singleLine = true,
                                        modifier = Modifier.fillMaxWidth(),
                                    )
                                    Row(horizontalArrangement = Arrangement.spacedBy(10.dp)) {
                                        OutlinedTextField(
                                            value = maxFps,
                                            onValueChange = {
                                                maxFps = it.filter(Char::isDigit).take(3)
                                                qualityPreset = ScrcpyQualityPreset.CUSTOM
                                            },
                                            label = { Text(stringResource(R.string.scrcpy_field_max_fps)) },
                                            keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Number),
                                            singleLine = true,
                                            modifier = Modifier.weight(1f),
                                        )
                                        OutlinedTextField(
                                            value = bitrateMbps,
                                            onValueChange = {
                                                bitrateMbps = it.filter(Char::isDigit).take(2)
                                                qualityPreset = ScrcpyQualityPreset.CUSTOM
                                            },
                                            label = { Text(stringResource(R.string.scrcpy_field_bitrate_mbps)) },
                                            keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Number),
                                            singleLine = true,
                                            modifier = Modifier.weight(1f),
                                        )
                                    }
                                    Row(horizontalArrangement = Arrangement.spacedBy(10.dp)) {
                                        OutlinedTextField(
                                            value = displayId,
                                            onValueChange = { displayId = it.filter(Char::isDigit).take(2) },
                                            label = { Text(stringResource(R.string.scrcpy_field_display_id)) },
                                            keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Number),
                                            singleLine = true,
                                            modifier = Modifier.weight(1f),
                                        )
                                        OutlinedTextField(
                                            value = newDisplaySpec,
                                            onValueChange = { newDisplaySpec = it },
                                            label = { Text(stringResource(R.string.scrcpy_field_new_display_spec)) },
                                            singleLine = true,
                                            modifier = Modifier.weight(2f),
                                        )
                                    }
                                }
                            }
                        }
                    }
                }

                item(key = "save-button") {
                    Button(
                        enabled = canSave,
                        shape = CircleShape,
                        modifier = Modifier
                            .fillMaxWidth()
                            .height(50.dp),
                        onClick = {
                            try {
                                val parsedMaxSize = (maxSize.toIntOrNull() ?: 1920).coerceIn(0, 8192)
                                val parsedBitrate = ((bitrateMbps.toIntOrNull() ?: 8).coerceIn(1, 100)) * 1_000_000
                                val parsedFps = (maxFps.toIntOrNull() ?: 60).coerceIn(0, 240)
                                val parsedDisplay = (displayId.toIntOrNull() ?: 0).coerceIn(0, 64)
                                val base = initial ?: ScrcpyProfile(id = UUID.randomUUID().toString(), name = name.trim())
                                val updated = base.copy(
                                    name = name.trim(),
                                    connectionMode = mode,
                                    adbHost = adbHost.trim().ifBlank { "127.0.0.1" },
                                    adbPort = (adbPort.toIntOrNull() ?: 5555).coerceIn(1, 65535),
                                    usbSerial = usbSerial.trim().ifBlank { null },
                                    linkedSshProfileId = if (mode == ScrcpyConnectionMode.SSH_TUNNEL) linkedSshId else null,
                                    sshHost = if (mode == ScrcpyConnectionMode.SSH_TUNNEL) sshHost.trim().ifBlank { null } else null,
                                    sshPort = (sshPort.toIntOrNull() ?: 22).coerceIn(1, 65535),
                                    sshUsername = if (mode == ScrcpyConnectionMode.SSH_TUNNEL) sshUsername.trim().ifBlank { null } else null,
                                    videoCodec = videoCodec,
                                    maxSize = parsedMaxSize,
                                    maxFps = parsedFps,
                                    videoBitRate = parsedBitrate,
                                    qualityPreset = qualityPreset,
                                    displayId = parsedDisplay,
                                    newDisplaySpec = newDisplaySpec.trim().ifBlank { null },
                                    adaptiveResolution = adaptiveResolution,
                                )
                                onSave(updated, sshPassword)
                            } catch (ex: Exception) {
                                errorMessage = ex.message ?: ex.javaClass.simpleName
                            }
                        },
                    ) {
                        Text(stringResource(R.string.scrcpy_save), style = MaterialTheme.typography.labelLarge)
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

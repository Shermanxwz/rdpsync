// SPDX-License-Identifier: MIT
package com.rdp.sync.ui.scrcpy

import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.activity.compose.BackHandler
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.ArrowBack
import androidx.compose.material.icons.filled.Edit
import androidx.compose.material.icons.filled.Smartphone
import androidx.compose.material.icons.filled.AspectRatio
import androidx.compose.material.icons.filled.Keyboard
import androidx.compose.material.icons.filled.Tune
import androidx.compose.material.icons.filled.GraphicEq
import androidx.compose.material.icons.filled.PlayArrow
import androidx.compose.material.icons.filled.Videocam
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Scaffold
import androidx.compose.material3.Surface
import androidx.compose.material3.Switch
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.material3.TopAppBar
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.setValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import com.rdp.sync.R
import com.rdp.sync.network.scrcpy.LocalScrcpyProfiles
import com.rdp.sync.network.scrcpy.ScrcpyAudioSource
import com.rdp.sync.network.scrcpy.ScrcpyCameraFacing
import com.rdp.sync.network.scrcpy.ScrcpyConnectionMode
import com.rdp.sync.network.scrcpy.ScrcpyInputMode
import com.rdp.sync.network.scrcpy.ScrcpyProfile
import com.rdp.sync.network.scrcpy.ScrcpyProfileCodec
import com.rdp.sync.network.scrcpy.ScrcpyQualityPreset
import com.rdp.sync.network.scrcpy.ScrcpyVideoSource
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext

@Composable
fun ScrcpyDetailRoute(
    profileId: String,
    onBack: () -> Unit,
    onEdit: () -> Unit,
    onConnect: () -> Unit,
) {
    val context = LocalContext.current
    val scope = rememberCoroutineScope()
    val store = remember(context) { LocalScrcpyProfiles(context) }
    val loaded = rememberPhoneRecord(profileId, onBack) { store.getById(profileId) } ?: return
    var profile by remember(loaded) { mutableStateOf(loaded) }
    var pending by remember(profileId) { mutableStateOf<Job?>(null) }
    var leaving by remember(profileId) { mutableStateOf(false) }
    var writeFailed by remember(profileId) { mutableStateOf(false) }
    fun finish(action: () -> Unit, allowUnsaved: Boolean = false) {
        if (leaving) return
        leaving = true
        scope.launch {
            pending?.join()
            if (!writeFailed || allowUnsaved) action()
            leaving = false
        }
    }
    BackHandler { finish(onBack, allowUnsaved = true) }
    ScrcpyDetailScreen(
        profile = profile,
        onBack = { finish(onBack, allowUnsaved = true) },
        onEdit = { finish(onEdit) },
        onConnect = { finish(onConnect) },
        onUpdateProfile = update@{ updated ->
            if (leaving) return@update
            profile = updated
            // The session reads the saved profile. Order rapid choices and finish
            // the last write before navigating so Connect never uses stale options.
            val previous = pending
            pending = scope.launch {
                previous?.join()
                writeFailed = try {
                    val saved = withContext(Dispatchers.IO) { store.updateProfile(profileId) { updated } }
                    if (saved == null) {
                        android.widget.Toast.makeText(context, R.string.scrcpy_profile_missing, android.widget.Toast.LENGTH_SHORT).show()
                    }
                    saved == null
                } catch (ex: java.util.concurrent.CancellationException) {
                    throw ex
                } catch (_: Exception) {
                    android.widget.Toast.makeText(context, R.string.scrcpy_profile_save_failed, android.widget.Toast.LENGTH_SHORT).show()
                    true
                }
            }
        },
    )
}

@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun ScrcpyDetailScreen(
    profile: ScrcpyProfile,
    onBack: () -> Unit,
    onEdit: () -> Unit,
    onConnect: () -> Unit,
    onUpdateProfile: (ScrcpyProfile) -> Unit,
    modifier: Modifier = Modifier,
) {
    var open by remember(profile.id) { mutableStateOf<String?>(null) }
    fun toggle(key: String) { open = key.takeUnless { open == it } }
    var editQuality by remember(profile.id) { mutableStateOf(false) }
    var editSize by remember(profile.id) { mutableStateOf(false) }
    if (editQuality) {
        var fields by remember(profile.id) { mutableStateOf(VideoFields(profile)) }
        VideoSettingsDialog(R.string.scrcpy_quality_manual, fields.valid, { editQuality = false }, {
            onUpdateProfile(fields.applyTo(profile, ScrcpyQualityPreset.CUSTOM))
            editQuality = false
            open = null
        }) {
            VideoQualityFields(fields, custom = true) { fields = it }
        }
    }
    if (editSize) {
        var spec by remember(profile.id) { mutableStateOf(profile.newDisplaySpec.orEmpty()) }
        VideoSettingsDialog(R.string.scrcpy_display_virtual, ScrcpyProfileCodec.validDisplaySpec(spec.trim()),
            { editSize = false }, {
                onUpdateProfile(profile.copy(newDisplaySpec = spec.trim().ifBlank { null }))
                editSize = false
                open = null
            }) { DisplaySizeField(spec) { spec = it } }
    }
    val camera = profile.videoSource == ScrcpyVideoSource.CAMERA
    val display = displayMode(profile.adaptiveResolution, profile.newDisplayEnabled)
    val audio = when {
        !profile.audioEnabled -> 3
        profile.audioSource in listOf(ScrcpyAudioSource.MIC, ScrcpyAudioSource.MIC_UNPROCESSED,
            ScrcpyAudioSource.MIC_VOICE_COMMUNICATION) -> 2
        profile.audioDup -> 1
        else -> 0
    }
    val audioOptions = listOf(0 to R.string.scrcpy_audio_output, 1 to R.string.scrcpy_audio_dup,
        2 to R.string.scrcpy_audio_mic, 3 to R.string.scrcpy_audio_mute)
    val facing = listOf(
        ScrcpyCameraFacing.BACK to R.string.scrcpy_camera_back,
        ScrcpyCameraFacing.FRONT to R.string.scrcpy_camera_front,
        ScrcpyCameraFacing.EXTERNAL to R.string.scrcpy_camera_external,
    )
    val mode = stringResource(when (profile.connectionMode) {
        ScrcpyConnectionMode.SSH_TUNNEL -> R.string.scrcpy_badge_ssh
        ScrcpyConnectionMode.TCP -> R.string.scrcpy_badge_tcp
        ScrcpyConnectionMode.USB -> R.string.scrcpy_badge_usb
    })
    val endpoint = when (profile.connectionMode) {
        ScrcpyConnectionMode.SSH_TUNNEL -> profile.sshHost ?: profile.adbHost
        ScrcpyConnectionMode.TCP -> profile.adbHost + ":" + profile.adbPort
        ScrcpyConnectionMode.USB -> profile.usbSerial
    }

    Scaffold(
        modifier = modifier.fillMaxSize(),
        containerColor = MaterialTheme.colorScheme.background,
        topBar = {
            TopAppBar(
                navigationIcon = {
                    IconButton(onClick = onBack) {
                        Icon(Icons.AutoMirrored.Filled.ArrowBack, stringResource(R.string.back))
                    }
                },
                title = { Text(stringResource(R.string.scrcpy_hosts_title)) },
                actions = {
                    IconButton(onClick = onEdit) {
                        Icon(Icons.Default.Edit, stringResource(R.string.scrcpy_edit_device))
                    }
                },
            )
        },
        bottomBar = {
            ScrcpyActionDock(
                label = stringResource(if (camera) R.string.scrcpy_connect_camera else R.string.scrcpy_connect_phone),
                onClick = onConnect,
                icon = if (camera) Icons.Default.Videocam else Icons.Default.PlayArrow,
            )
        },
    ) { padding ->
        Box(Modifier.fillMaxSize().padding(padding), contentAlignment = Alignment.TopCenter) {
            LazyColumn(
                modifier = Modifier.widthIn(max = 640.dp).fillMaxSize(),
                contentPadding = PaddingValues(horizontal = 16.dp, vertical = 12.dp),
                verticalArrangement = Arrangement.spacedBy(12.dp),
            ) {
                item(key = "identity") {
                    Row(
                        Modifier.fillMaxWidth().padding(vertical = 8.dp),
                        horizontalArrangement = Arrangement.spacedBy(14.dp),
                        verticalAlignment = Alignment.CenterVertically,
                    ) {
                        Surface(Modifier.size(50.dp), shape = RoundedCornerShape(17.dp),
                            color = MaterialTheme.colorScheme.primaryContainer) {
                            Box(contentAlignment = Alignment.Center) {
                                Icon(if (camera) Icons.Default.Videocam else Icons.Default.Smartphone, null)
                            }
                        }
                        Column(Modifier.weight(1f), verticalArrangement = Arrangement.spacedBy(3.dp)) {
                            Text(profile.name, style = MaterialTheme.typography.titleLarge, fontWeight = FontWeight.SemiBold)
                            Text(listOfNotNull(mode, endpoint).joinToString(" · "),
                                style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.onSurfaceVariant)
                        }
                    }
                }
                item(key = "options") {
                    Text(stringResource(R.string.scrcpy_card_av_control), style = MaterialTheme.typography.labelLarge,
                        color = MaterialTheme.colorScheme.onSurfaceVariant, modifier = Modifier.padding(start = 4.dp))
                }
                item(key = "controls") {
                    Surface(
                        shape = RoundedCornerShape(22.dp),
                        color = MaterialTheme.colorScheme.surfaceContainerLow,
                        border = BorderStroke(1.dp, MaterialTheme.colorScheme.outlineVariant.copy(alpha = .6f)),
                    ) {
                        Column {
                            val source = if (camera) stringResource(R.string.scrcpy_source_camera) + " · " +
                                stringResource(facing.first { it.first == profile.cameraFacing }.second)
                            else if (display == PhoneDisplay.VIRTUAL && !profile.newDisplaySpec.isNullOrBlank())
                                stringResource(display.label) + " · " + profile.newDisplaySpec
                            else stringResource(display.label)
                            ScrcpyOptionRow(stringResource(R.string.scrcpy_phone_source), source,
                                Icons.Default.AspectRatio, open == "source", { toggle("source") }) {
                                ScrcpyChoices(listOf(ScrcpyVideoSource.DISPLAY to R.string.scrcpy_source_display,
                                    ScrcpyVideoSource.CAMERA to R.string.scrcpy_source_camera), profile.videoSource) {
                                    onUpdateProfile(profile.copy(videoSource = it))
                                }
                                HorizontalDivider()
                                if (camera) {
                                    ScrcpyChoices(facing, profile.cameraFacing) {
                                        onUpdateProfile(profile.copy(cameraFacing = it, cameraId = null))
                                    }
                                } else {
                                    DisplayOptions(display) {
                                        onUpdateProfile(profile.copy(adaptiveResolution = it == PhoneDisplay.FIT,
                                            newDisplayEnabled = it == PhoneDisplay.VIRTUAL))
                                    }
                                    if (display == PhoneDisplay.VIRTUAL) {
                                        TextButton(onClick = { editSize = true }) {
                                            Text(stringResource(R.string.scrcpy_display_spec_short))
                                        }
                                    }
                                }
                            }
                            OptionDivider()
                            val quality = if (profile.qualityPreset == ScrcpyQualityPreset.CUSTOM)
                                stringResource(R.string.scrcpy_quality_custom_summary,
                                    if (profile.maxFps == 0) stringResource(R.string.scrcpy_unlimited_fps)
                                    else profile.maxFps.toString() + " fps", formatMbps(profile.videoBitRate))
                            else stringResource(qualityOptions.first { it.first == profile.qualityPreset }.second)
                            ScrcpyOptionRow(stringResource(R.string.scrcpy_label_quality), quality, Icons.Default.Tune,
                                open == "quality", { toggle("quality") }) {
                                ScrcpyChoices(qualityOptions, profile.qualityPreset) {
                                    if (it == ScrcpyQualityPreset.CUSTOM) editQuality = true else {
                                        onUpdateProfile(VideoFields(profile).applyTo(profile, it))
                                        open = null
                                    }
                                }
                            }
                            OptionDivider()
                            ScrcpyOptionRow(stringResource(R.string.scrcpy_label_audio), stringResource(audioOptions[audio].second),
                                Icons.Default.GraphicEq, open == "audio", { toggle("audio") }) {
                                ScrcpyChoices(audioOptions, audio) {
                                    onUpdateProfile(when (it) {
                                        0 -> profile.copy(audioEnabled = true, audioSource = ScrcpyAudioSource.OUTPUT, audioDup = false)
                                        1 -> profile.copy(audioEnabled = true, audioSource = ScrcpyAudioSource.PLAYBACK, audioDup = true)
                                        2 -> profile.copy(audioEnabled = true, audioSource = ScrcpyAudioSource.MIC, audioDup = false)
                                        else -> profile.copy(audioEnabled = false, audioDup = false)
                                    })
                                    open = null
                                }
                            }
                            if (!camera) {
                                OptionDivider()
                                val keyboard = stringResource(if (profile.localImeTakeover) R.string.scrcpy_keyboard_local
                                    else R.string.scrcpy_keyboard_remote)
                                ScrcpyOptionRow(stringResource(R.string.scrcpy_input_section), keyboard, Icons.Default.Keyboard,
                                    open == "input", { toggle("input") }) {
                                    DetailSwitchRow(stringResource(R.string.scrcpy_toggle_local_ime), profile.localImeTakeover) {
                                        onUpdateProfile(profile.copy(localImeTakeover = it))
                                    }
                                    DetailSwitchRow(stringResource(R.string.scrcpy_toggle_clipboard), profile.clipboardAutosync) {
                                        onUpdateProfile(profile.copy(clipboardAutosync = it))
                                    }
                                    DetailSwitchRow(stringResource(R.string.scrcpy_toggle_uhid), profile.inputMode == ScrcpyInputMode.UHID) {
                                        onUpdateProfile(profile.copy(inputMode = if (it) ScrcpyInputMode.UHID else ScrcpyInputMode.INJECT))
                                    }
                                    DetailSwitchRow(stringResource(R.string.scrcpy_toggle_show_touches), profile.showTouches) {
                                        onUpdateProfile(profile.copy(showTouches = it))
                                    }
                                    DetailSwitchRow(stringResource(R.string.scrcpy_toggle_stay_awake), profile.stayAwake) {
                                        onUpdateProfile(profile.copy(stayAwake = it))
                                    }
                                    DetailSwitchRow(stringResource(R.string.scrcpy_toggle_turn_screen_off), profile.turnScreenOff) {
                                        onUpdateProfile(profile.copy(turnScreenOff = it))
                                    }
                                    DetailSwitchRow(stringResource(R.string.scrcpy_toggle_power_off_close), profile.powerOffOnClose) {
                                        onUpdateProfile(profile.copy(powerOffOnClose = it))
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }
    }
}

@Composable
internal fun OptionDivider() {
    HorizontalDivider(Modifier.padding(horizontal = 16.dp), color = MaterialTheme.colorScheme.outlineVariant.copy(alpha = .6f))
}

@Composable
private fun DetailSwitchRow(
    label: String,
    checked: Boolean,
    onCheckedChange: (Boolean) -> Unit,
) {
    Row(
        modifier = Modifier
            .fillMaxWidth()
            .clickable { onCheckedChange(!checked) }
            .padding(vertical = 2.dp),
        verticalAlignment = Alignment.CenterVertically,
        horizontalArrangement = Arrangement.SpaceBetween,
    ) {
        Text(
            text = label,
            style = MaterialTheme.typography.bodyMedium,
            modifier = Modifier.weight(1f),
        )
        Switch(checked = checked, onCheckedChange = onCheckedChange)
    }
}

// SPDX-License-Identifier: MIT
package com.rdp.sync.ui.scrcpy

import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.SegmentedButton
import androidx.compose.material3.SegmentedButtonDefaults
import androidx.compose.material3.SingleChoiceSegmentedButtonRow
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.ui.Modifier
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.unit.dp
import com.rdp.sync.R
import com.rdp.sync.network.scrcpy.ScrcpyProfile
import com.rdp.sync.network.scrcpy.ScrcpyProfileCodec
import com.rdp.sync.network.scrcpy.ScrcpyQualityPreset
import com.rdp.sync.network.scrcpy.ScrcpyVideoCodec
import java.math.BigDecimal

// Keep the integer wire format exact, including fractional rates saved on Windows.
internal fun formatMbps(bps: Int): String =
    BigDecimal.valueOf(bps.toLong(), 6).stripTrailingZeros().toPlainString()

private val rateInput = Regex("[0-9]{0,3}([.,][0-9]{0,6})?")

internal data class VideoFields(
    val codec: ScrcpyVideoCodec,
    val size: String,
    val fps: String,
    val mbps: String,
) {
    constructor(profile: ScrcpyProfile?) : this(
        profile?.videoCodec ?: ScrcpyVideoCodec.H264,
        (profile?.maxSize ?: 1920).toString(),
        (profile?.maxFps ?: 60).toString(),
        formatMbps(profile?.videoBitRate ?: 8_000_000),
    )

    val rate = mbps.takeIf(rateInput::matches)?.replace(',', '.')?.toBigDecimalOrNull()
        ?.movePointRight(6)?.toInt()?.takeIf { it in 100_000..100_000_000 }
    val sizeValid = (size.toIntOrNull() ?: -1) in 0..8192
    val fpsValid = (fps.toIntOrNull() ?: -1) in 0..240
    val valid get() = rate != null && fpsValid && sizeValid

    fun applyTo(profile: ScrcpyProfile, preset: ScrcpyQualityPreset): ScrcpyProfile {
        val selected = when (preset) {
            ScrcpyQualityPreset.CUSTOM -> this
            ScrcpyQualityPreset.FAST_720P -> VideoFields(codec, "1280", "60", "4")
            ScrcpyQualityPreset.ORIGINAL -> VideoFields(codec, "0", "60", "16")
            else -> VideoFields(codec, "1920", "60", "8")
        }
        require(selected.valid)
        return profile.copy(qualityPreset = preset, videoCodec = selected.codec,
            maxSize = selected.size.toInt(), maxFps = selected.fps.toInt(), videoBitRate = requireNotNull(selected.rate))
    }
}

@OptIn(ExperimentalMaterial3Api::class)
@Composable
internal fun VideoQualityFields(fields: VideoFields, custom: Boolean, change: (VideoFields) -> Unit) {
    Text(stringResource(R.string.scrcpy_field_codec),
        style = MaterialTheme.typography.labelLarge, modifier = Modifier.padding(top = 10.dp))
    SingleChoiceSegmentedButtonRow(Modifier.fillMaxWidth()) {
        val codecs = listOf(ScrcpyVideoCodec.H264 to "H.264", ScrcpyVideoCodec.H265 to "H.265",
            ScrcpyVideoCodec.AV1 to "AV1")
        codecs.forEachIndexed { index, (codec, label) ->
            SegmentedButton(
                selected = fields.codec == codec, icon = {},
                onClick = { change(fields.copy(codec = codec)) },
                shape = SegmentedButtonDefaults.itemShape(index, codecs.size),
            ) { Text(label, maxLines = 1, softWrap = false) }
        }
    }
    if (!custom) return
    NumberField(fields.size, R.string.scrcpy_field_max_size, fields.sizeValid, "0 – 8192") {
        if (it.length <= 4 && it.all(Char::isDigit)) change(fields.copy(size = it))
    }
    NumberField(fields.fps, R.string.scrcpy_field_max_fps, fields.fpsValid, "0 – 240") {
        if (it.length <= 3 && it.all(Char::isDigit)) change(fields.copy(fps = it))
    }
    NumberField(fields.mbps, R.string.scrcpy_field_bitrate_mbps, fields.rate != null, "0.1 – 100",
        KeyboardType.Decimal) {
        if (rateInput.matches(it)) change(fields.copy(mbps = it))
    }
}

@Composable
private fun NumberField(value: String, label: Int, valid: Boolean, range: String,
    type: KeyboardType = KeyboardType.Number, change: (String) -> Unit) {
    OutlinedTextField(
        value = value, onValueChange = change,
        label = { Text(stringResource(label)) },
        isError = !valid,
        supportingText = if (valid) null else ({ Text(range) }),
        keyboardOptions = KeyboardOptions(keyboardType = type),
        singleLine = true, modifier = Modifier.fillMaxWidth().padding(top = 8.dp),
    )
}

@Composable
internal fun DisplaySizeField(value: String, onValueChange: (String) -> Unit) {
    OutlinedTextField(
        value = value, onValueChange = { onValueChange(it.take(16).replace('×', 'x').replace('X', 'x')) },
        label = { Text(stringResource(R.string.scrcpy_display_spec_short)) },
        supportingText = { Text(stringResource(R.string.scrcpy_display_spec_format)) },
        isError = !ScrcpyProfileCodec.validDisplaySpec(value.trim()),
        singleLine = true, modifier = Modifier.fillMaxWidth().padding(top = 8.dp),
    )
}

@Composable
internal fun VideoSettingsDialog(
    title: Int, valid: Boolean, cancel: () -> Unit, apply: () -> Unit, content: @Composable () -> Unit,
) {
    AlertDialog(
        onDismissRequest = cancel,
        title = { Text(stringResource(title)) },
        text = { Column(Modifier.verticalScroll(rememberScrollState())) { content() } },
        dismissButton = { TextButton(onClick = cancel) { Text(stringResource(R.string.cancel)) } },
        confirmButton = { TextButton(onClick = apply, enabled = valid) { Text(stringResource(R.string.save)) } },
    )
}

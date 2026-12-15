// SPDX-License-Identifier: MIT
package com.rdp.sync.ui.scrcpy

import androidx.compose.animation.AnimatedVisibility
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.ColumnScope
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.imePadding
import androidx.compose.foundation.layout.navigationBarsPadding
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.selection.selectable
import androidx.compose.foundation.selection.selectableGroup
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.ExpandLess
import androidx.compose.material.icons.filled.ExpandMore
import androidx.compose.material3.Button
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.Icon
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.RadioButton
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.vector.ImageVector
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.unit.dp
import com.rdp.sync.R
import com.rdp.sync.network.scrcpy.ScrcpyQualityPreset
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext

/** An entry may disappear between the last list refresh and a route being opened. */
@Composable
internal fun <T : Any> rememberPhoneRecord(
    profileId: String?,
    onBack: () -> Unit,
    read: () -> T?,
): T? {
    var attempt by remember(profileId) { mutableIntStateOf(0) }
    var record by remember(profileId, attempt) { mutableStateOf<T?>(null) }
    var error by remember(profileId, attempt) { mutableStateOf<Int?>(null) }
    LaunchedEffect(profileId, attempt) {
        try {
            record = withContext(Dispatchers.IO) { read() }
            if (record == null) error = R.string.scrcpy_profile_missing
        } catch (cancel: CancellationException) {
            throw cancel
        } catch (_: Exception) {
            error = R.string.scrcpy_profile_unavailable
        }
    }
    if (record == null) {
        Surface(Modifier.fillMaxSize()) {
            Column(
                Modifier.padding(24.dp),
                verticalArrangement = Arrangement.spacedBy(12.dp, Alignment.CenterVertically),
                horizontalAlignment = Alignment.CenterHorizontally,
            ) {
                val message = error
                if (message == null) {
                    CircularProgressIndicator(Modifier.size(28.dp))
                } else {
                    Text(stringResource(message), style = MaterialTheme.typography.bodyLarge)
                    if (message == R.string.scrcpy_profile_unavailable) {
                        Button(onClick = { attempt++ }) { Text(stringResource(R.string.scrcpy_profile_reload)) }
                    }
                }
                TextButton(onClick = onBack) { Text(stringResource(R.string.back)) }
            }
        }
    }
    return record
}

@Composable
internal fun ScrcpyActionDock(label: String, onClick: () -> Unit, enabled: Boolean = true, icon: ImageVector? = null) {
    Surface(color = MaterialTheme.colorScheme.surface, tonalElevation = 1.dp, shadowElevation = 2.dp) {
        Box(
            Modifier.fillMaxWidth().navigationBarsPadding().imePadding().padding(horizontal = 16.dp, vertical = 10.dp),
            contentAlignment = Alignment.Center,
        ) {
            Button(
                onClick = onClick, enabled = enabled,
                modifier = Modifier.widthIn(max = 560.dp).fillMaxWidth().heightIn(min = 50.dp),
            ) {
                if (icon != null) Icon(icon, null, Modifier.padding(end = 8.dp).size(20.dp))
                Text(label, style = MaterialTheme.typography.titleSmall)
            }
        }
    }
}

@Composable
internal fun ScrcpyOptionRow(
    title: String,
    summary: String,
    icon: ImageVector,
    expanded: Boolean,
    onToggle: () -> Unit,
    content: @Composable ColumnScope.() -> Unit,
) {
    Column {
        Row(
            Modifier.fillMaxWidth().clickable(role = Role.Button, onClick = onToggle)
                .heightIn(min = 62.dp).padding(horizontal = 16.dp, vertical = 10.dp),
            verticalAlignment = Alignment.CenterVertically,
            horizontalArrangement = Arrangement.spacedBy(12.dp),
        ) {
            Icon(icon, null, Modifier.size(21.dp), tint = MaterialTheme.colorScheme.primary)
            Column(Modifier.weight(1f), verticalArrangement = Arrangement.spacedBy(2.dp)) {
                Text(title, style = MaterialTheme.typography.titleSmall)
                Text(summary, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
            }
            Icon(if (expanded) Icons.Default.ExpandLess else Icons.Default.ExpandMore, null,
                tint = MaterialTheme.colorScheme.onSurfaceVariant)
        }
        AnimatedVisibility(visible = expanded) {
            Column(Modifier.fillMaxWidth().padding(start = 16.dp, end = 16.dp, bottom = 12.dp), content = content)
        }
    }
}

@Composable
internal fun <T> ScrcpyChoices(options: List<Pair<T, Int>>, selected: T, choose: (T) -> Unit) {
    Column(Modifier.fillMaxWidth().selectableGroup()) {
        options.forEach { (value, label) ->
            val checked = value == selected
            Row(
                Modifier.fillMaxWidth().heightIn(min = 48.dp)
                    .selectable(checked, role = Role.RadioButton, onClick = { choose(value) }),
                verticalAlignment = Alignment.CenterVertically,
                horizontalArrangement = Arrangement.spacedBy(12.dp),
            ) {
                RadioButton(checked, onClick = null)
                Text(stringResource(label), style = MaterialTheme.typography.bodyMedium)
            }
        }
    }
}

internal val qualityOptions = listOf(
    ScrcpyQualityPreset.AUTO to R.string.scrcpy_quality_auto,
    ScrcpyQualityPreset.FAST_720P to R.string.scrcpy_quality_720p,
    ScrcpyQualityPreset.BALANCED_1080P to R.string.scrcpy_quality_1080p,
    ScrcpyQualityPreset.ORIGINAL to R.string.scrcpy_quality_original,
    ScrcpyQualityPreset.CUSTOM to R.string.scrcpy_quality_manual,
)

internal enum class PhoneDisplay(val label: Int) {
    MIRROR(R.string.scrcpy_display_mirror),
    FIT(R.string.scrcpy_display_fit),
    VIRTUAL(R.string.scrcpy_display_virtual),
}

internal fun displayMode(adaptive: Boolean, virtual: Boolean) = when {
    adaptive -> PhoneDisplay.FIT
    virtual -> PhoneDisplay.VIRTUAL
    else -> PhoneDisplay.MIRROR
}

@Composable
internal fun DisplayOptions(selected: PhoneDisplay, onChange: (PhoneDisplay) -> Unit) {
    ScrcpyChoices(PhoneDisplay.entries.map { it to it.label }, selected, onChange)
    Text(
        stringResource(when (selected) {
            PhoneDisplay.MIRROR -> R.string.scrcpy_display_mirror_hint
            PhoneDisplay.FIT -> R.string.scrcpy_toggle_adaptive_resolution_desc
            PhoneDisplay.VIRTUAL -> R.string.scrcpy_display_virtual_hint
        }),
        style = MaterialTheme.typography.bodySmall,
        color = MaterialTheme.colorScheme.onSurfaceVariant,
    )
}

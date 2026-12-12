// SPDX-License-Identifier: MIT
package com.rdp.sync.ui.screens

import android.content.Context
import android.content.ContextWrapper
import android.graphics.Paint
import android.graphics.Typeface
import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.Canvas
import androidx.compose.foundation.background
import androidx.compose.foundation.horizontalScroll
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.BoxWithConstraints
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.text.KeyboardActions
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.Send
import androidx.compose.material.icons.filled.Close
import androidx.compose.material.icons.filled.VerifiedUser
import androidx.compose.foundation.rememberScrollState
import androidx.compose.material3.FilterChip
import androidx.compose.material3.FilterChipDefaults
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.Surface
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberUpdatedState
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.geometry.Size
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.drawscope.drawIntoCanvas
import androidx.compose.ui.graphics.nativeCanvas
import androidx.compose.ui.layout.onSizeChanged
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.text.input.ImeAction
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.IntSize
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.LifecycleEventObserver
import androidx.lifecycle.LifecycleOwner
import com.rdp.sync.R
import com.rdp.sync.network.ssh.SshTerminalSession

/** An explicitly requested, one-attempt basic VT100 preview. */
@Composable
internal fun SecureSshTerminalDialog(
    session: SshTerminalSession,
    hostLabel: String = "",
    endpoint: String = "",
    onClose: () -> Unit,
) {
    val context = LocalContext.current
    val latestClose by rememberUpdatedState(onClose)
    val owner = remember(context) { context.findSshLifecycleOwner() }
    if (owner == null || !owner.lifecycle.currentState.isAtLeast(Lifecycle.State.STARTED)) {
        // A foreground lifecycle is required before the preview may start a session.
        LaunchedEffect(session) { session.close(); latestClose() }
        return
    }
    DisposableEffect(session, owner) {
        val observer = LifecycleEventObserver { _, event ->
            if (event == Lifecycle.Event.ON_STOP) {
                session.close()
                latestClose()
            }
        }
        owner.lifecycle.addObserver(observer)
        onDispose {
            owner.lifecycle.removeObserver(observer)
            session.close()
        }
    }
    SshSessionDialog(onClose) {
        BoxWithConstraints(Modifier.fillMaxSize()) {
            SshTerminalPreview(session, onClose, hostLabel, endpoint, compact = maxHeight < 260.dp)
        }
    }
}

internal fun Context.findSshLifecycleOwner(): LifecycleOwner? = when (this) {
    is LifecycleOwner -> this
    is ContextWrapper -> baseContext.findSshLifecycleOwner()
    else -> null
}

@Composable
internal fun SshTerminalPreview(
    session: SshTerminalSession,
    onBack: () -> Unit,
    hostLabel: String = "",
    endpoint: String = "",
    compact: Boolean = false,
) {
    val status by session.status.collectAsState()
    val frame by session.frame.collectAsState()
    val prompt by session.prompt.collectAsState()
    var control by remember { mutableStateOf(false) }
    var alt by remember { mutableStateOf(false) }
    var input by remember { mutableStateOf("") } // Never saved/restored or copied automatically.
    var saturated by remember { mutableStateOf(false) }
    var viewport by remember { mutableStateOf(IntSize.Zero) }
    val px = with(LocalDensity.current) { 14.sp.toPx() }
    val paint = remember(px) {
        Paint(Paint.ANTI_ALIAS_FLAG).apply { typeface = Typeface.MONOSPACE; textSize = px }
    }
    val cellWidth = paint.measureText("M").coerceAtLeast(1f)
    val height = paint.fontSpacing.coerceAtLeast(1f)
    val size = remember(viewport, cellWidth, height) {
        if (viewport.width == 0 || viewport.height == 0) null else
            SshTerminalSession.Size((viewport.width / cellWidth).toInt().coerceIn(1, 160),
                (viewport.height / height).toInt().coerceIn(1, 80))
    }

    DisposableEffect(session) { onDispose { session.close() } }
    LaunchedEffect(session, size) { size?.let { session.start(it); session.resize(it) } }

    val connected = status == SshTerminalSession.Status.CONNECTED
    fun send(value: String) { saturated = !session.send(value) }
    fun sendInput(useEnter: Boolean) {
        val prefix = if (alt) "\u001b" else ""
        val text = if (control) {
            val ch = input.singleOrNull()?.uppercaseChar()
            if (ch != null && ch in '@'..'_') (ch.code and 31).toChar().toString()
            else { saturated = true; return }
        } else input
        if (text.isNotEmpty() || useEnter) {
            if (session.send(prefix + text + if (useEnter) "\r" else "")) {
                input = ""; control = false; alt = false; saturated = false
            } else saturated = true
        }
    }

    val colors = MaterialTheme.colorScheme
    Column(
        Modifier.fillMaxSize().padding(horizontal = 12.dp, vertical = if (compact) 4.dp else 12.dp),
        verticalArrangement = Arrangement.spacedBy(if (compact) 4.dp else 8.dp),
    ) {
        if (!compact) Surface(shape = RoundedCornerShape(16.dp), color = colors.surfaceContainer) {
            Row(
                Modifier.fillMaxWidth().padding(start = 14.dp, top = 8.dp, bottom = 8.dp, end = 4.dp),
                verticalAlignment = Alignment.CenterVertically,
                horizontalArrangement = Arrangement.spacedBy(8.dp),
            ) {
                Column(Modifier.weight(1f)) {
                    Text(
                        hostLabel.ifBlank { stringResource(R.string.ssh_terminal_label) },
                        style = MaterialTheme.typography.titleMedium, maxLines = 1, overflow = TextOverflow.Ellipsis,
                    )
                    if (endpoint.isNotBlank()) {
                        Text(endpoint, style = MaterialTheme.typography.bodySmall, color = colors.onSurfaceVariant,
                            maxLines = 1, overflow = TextOverflow.Ellipsis)
                    }
                }
                if (connected) {
                    Icon(Icons.Filled.VerifiedUser, stringResource(R.string.ssh_terminal_status_connected),
                        tint = colors.primary)
                }
                IconButton(onClick = onBack) {
                    Icon(Icons.Filled.Close, stringResource(R.string.ssh_terminal_close))
                }
            }
        }
        if (!compact || !connected) Text(
            when (status) {
                SshTerminalSession.Status.READY, SshTerminalSession.Status.CONNECTING -> stringResource(R.string.ssh_terminal_status_connecting)
                SshTerminalSession.Status.CONNECTED -> stringResource(R.string.ssh_terminal_status_connected)
                SshTerminalSession.Status.CLOSED -> stringResource(R.string.ssh_terminal_status_closed)
                SshTerminalSession.Status.FAILED -> stringResource(R.string.ssh_terminal_status_failed)
                SshTerminalSession.Status.KEY_CONFIRMATION -> stringResource(R.string.ssh_terminal_need_pin)
                SshTerminalSession.Status.CREDENTIAL_REQUIRED -> stringResource(R.string.ssh_terminal_need_saved_credential)
            },
            style = MaterialTheme.typography.labelMedium,
            color = if (connected) colors.primary else colors.onSurfaceVariant,
            modifier = Modifier.padding(horizontal = 4.dp),
        )
        if (prompt != null) Text(stringResource(R.string.ssh_terminal_pin_pending), color = colors.onSurfaceVariant)
        Canvas(
            Modifier.fillMaxWidth().weight(1f).clip(RoundedCornerShape(14.dp))
                .background(Color(0xff10191d)).padding(8.dp)
                .onSizeChanged { viewport = it }.testTag("ssh_terminal_preview"),
        ) {
            drawRect(palette[0])
            drawIntoCanvas { canvas ->
                val native = canvas.nativeCanvas
                native.save()
                native.clipRect(0f, 0f, this.size.width, this.size.height)
                for ((r, line) in frame.lines.withIndex()) for ((c, cell) in line.withIndex()) {
                    val x = c * cellWidth
                    val y = r * height
                    if (cell.bg != 0) {
                        paint.color = paletteArgb[cell.bg]
                        native.drawRect(x, y, x + cellWidth, y + height, paint)
                    }
                }
                for ((r, line) in frame.lines.withIndex()) for ((c, cell) in line.withIndex()) {
                    if (!cell.wideTail && cell.text != " ") {
                        val x = c * cellWidth
                        val y = r * height
                        val span = if (line.getOrNull(c + 1)?.wideTail == true) 2 else 1
                        paint.color = paletteArgb[cell.fg]
                        native.save()
                        native.clipRect(x, y, x + cellWidth * span, y + height)
                        native.drawText(cell.text, x, y - paint.ascent(), paint)
                        native.restore()
                    }
                }
                native.restore()
            }
            if (frame.cursorVisible && connected) {
                drawRect(palette[14], Offset(frame.cursorColumn * cellWidth, (frame.cursorRow + 1) * height - 2f), Size(cellWidth, 2f))
            }
        }
        @Composable
        fun Shortcuts() {
            Surface(
                shape = RoundedCornerShape(18.dp),
                color = colors.surfaceContainerHigh,
                border = BorderStroke(1.dp, colors.outlineVariant),
            ) {
                Row(
                    Modifier.fillMaxWidth().horizontalScroll(rememberScrollState()).padding(horizontal = 8.dp),
                    horizontalArrangement = Arrangement.spacedBy(6.dp),
                    verticalAlignment = Alignment.CenterVertically,
                ) {
                    TerminalKey("CTRL", control, connected) { control = !control }
                    TerminalKey("ALT", alt, connected) { alt = !alt }
                    val keys = listOf("ESC" to "\u001b", "TAB" to "\t", "←" to "\u001b[D", "↑" to "\u001b[A",
                        "↓" to "\u001b[B", "→" to "\u001b[C", "/" to "/", "-" to "-", "|" to "|",
                        "~" to "~", "HOME" to "\u001b[H", "END" to "\u001b[F", "⌫" to "\u007f", "↵" to "\r")
                    keys.forEach { (label, code) ->
                        TerminalKey(label, selected = false, enabled = connected) { send(code) }
                    }
                }
            }
        }
        // In landscape the keyboard can leave less than 160 dp. Keep the same input
        // composed as the IME opens so it does not lose focus or discard pending text.
        if (!compact) Shortcuts()
        Row(
            Modifier.fillMaxWidth(),
            horizontalArrangement = Arrangement.spacedBy(8.dp),
            verticalAlignment = Alignment.CenterVertically,
        ) {
            if (compact) Box(Modifier.weight(0.8f)) { Shortcuts() }
            OutlinedTextField(
                input, { input = it.take(1024) },
                label = {
                    val label = stringResource(R.string.ssh_terminal_input_label)
                    Text(if (compact && hostLabel.isNotBlank()) "$label · $hostLabel" else label,
                        maxLines = 1, overflow = TextOverflow.Ellipsis)
                },
                enabled = connected, singleLine = true, modifier = Modifier.weight(1f),
                shape = RoundedCornerShape(14.dp),
                keyboardOptions = KeyboardOptions(imeAction = ImeAction.Send),
                keyboardActions = KeyboardActions(onSend = { sendInput(true) }),
                trailingIcon = {
                    IconButton(onClick = { sendInput(false) }, enabled = connected && input.isNotEmpty()) {
                        Icon(Icons.AutoMirrored.Filled.Send, stringResource(R.string.ssh_terminal_send_input))
                    }
                },
            )
            if (compact) IconButton(onClick = onBack) {
                Icon(Icons.Filled.Close, stringResource(R.string.ssh_terminal_close))
            }
        }
        if (saturated) Text(stringResource(R.string.ssh_terminal_input_unsent), color = colors.error,
            style = MaterialTheme.typography.bodySmall)
    }
}

@Composable
private fun TerminalKey(label: String, selected: Boolean, enabled: Boolean, onClick: () -> Unit) {
    val colors = MaterialTheme.colorScheme
    FilterChip(
        selected = selected, onClick = onClick, enabled = enabled,
        label = { Text(label, style = MaterialTheme.typography.labelMedium) },
        shape = RoundedCornerShape(50),
        colors = FilterChipDefaults.filterChipColors(
            containerColor = colors.surfaceContainer,
            labelColor = colors.onSurface,
            selectedContainerColor = colors.primaryContainer,
            selectedLabelColor = colors.onPrimaryContainer,
        ),
    )
}

private val paletteArgb = intArrayOf(
    0xff10191d.toInt(), 0xffdf626d.toInt(), 0xff67bf95.toInt(), 0xffd6b469.toInt(),
    0xff77a8de.toInt(), 0xffae8cce.toInt(), 0xff6fc3c0.toInt(), 0xffd7e6e9.toInt(),
    0xff6b878c.toInt(), 0xfffe8f99.toInt(), 0xff92e9b9.toInt(), 0xfff7d991.toInt(),
    0xff97c9fb.toInt(), 0xffcfacf4.toInt(), 0xff9aeee7.toInt(), 0xffeff9fb.toInt(),
)
private val palette = paletteArgb.map { Color(it) }

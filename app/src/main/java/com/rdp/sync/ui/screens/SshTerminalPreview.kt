// SPDX-License-Identifier: MIT
package com.rdp.sync.ui.screens

import android.content.Context
import android.content.ContextWrapper
import android.graphics.Paint
import android.graphics.Typeface
import androidx.compose.foundation.Canvas
import androidx.compose.foundation.horizontalScroll
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.rememberScrollState
import androidx.compose.material3.Button
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberUpdatedState
import androidx.compose.runtime.setValue
import androidx.compose.ui.Modifier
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
import androidx.compose.ui.unit.IntSize
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.compose.ui.window.Dialog
import androidx.compose.ui.window.DialogProperties
import androidx.compose.ui.window.SecureFlagPolicy
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.LifecycleEventObserver
import androidx.lifecycle.LifecycleOwner
import com.rdp.sync.R
import com.rdp.sync.network.ssh.SshTerminalSession

/** An explicitly requested, one-attempt basic VT100 preview. */
@Composable
internal fun SecureSshTerminalDialog(session: SshTerminalSession, onClose: () -> Unit) {
    val context = LocalContext.current
    val latestClose by rememberUpdatedState(onClose)
    val owner = remember(context) { context.findTerminalLifecycleOwner() }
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
    Dialog(
        onDismissRequest = onClose,
        properties = DialogProperties(
            dismissOnBackPress = true, dismissOnClickOutside = false,
            securePolicy = SecureFlagPolicy.SecureOn, usePlatformDefaultWidth = false,
        ),
    ) {
        androidx.compose.material3.Surface(Modifier.fillMaxSize()) { SshTerminalPreview(session, onClose) }
    }
}

private fun Context.findTerminalLifecycleOwner(): LifecycleOwner? = when (this) {
    is LifecycleOwner -> this
    is ContextWrapper -> baseContext.findTerminalLifecycleOwner()
    else -> null
}

@Composable
internal fun SshTerminalPreview(session: SshTerminalSession, onBack: () -> Unit) {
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

    Column(Modifier.fillMaxSize().padding(12.dp), verticalArrangement = Arrangement.spacedBy(6.dp)) {
        Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.SpaceBetween) {
            Text(stringResource(R.string.ssh_terminal_label), style = MaterialTheme.typography.titleMedium)
            TextButton(onBack) { Text(stringResource(R.string.ssh_terminal_close)) }
        }
        Text(when (status) {
            SshTerminalSession.Status.READY, SshTerminalSession.Status.CONNECTING -> "Connecting"
            SshTerminalSession.Status.CONNECTED -> "Connected"
            SshTerminalSession.Status.CLOSED -> "Disconnected"
            SshTerminalSession.Status.FAILED -> "SSH session failed"
            SshTerminalSession.Status.KEY_CONFIRMATION -> stringResource(R.string.ssh_terminal_need_pin)
            SshTerminalSession.Status.CREDENTIAL_REQUIRED -> stringResource(R.string.ssh_terminal_need_saved_credential)
        })
        if (prompt != null) Text("No approval was sent. Return to host verification.")
        Canvas(Modifier.fillMaxWidth().weight(1f).onSizeChanged { viewport = it }.testTag("ssh_terminal_preview")) {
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
        Row(Modifier.horizontalScroll(rememberScrollState())) {
            val keys = listOf("ESC" to "\u001b", "TAB" to "\t", "←" to "\u001b[D", "↑" to "\u001b[A",
                "↓" to "\u001b[B", "→" to "\u001b[C", "/" to "/", "-" to "-", "|" to "|", "⌫" to "\u007f")
            TextButton(onClick = { control = !control }, enabled = connected) { Text(if (control) "[CTRL]" else "CTRL") }
            TextButton(onClick = { alt = !alt }, enabled = connected) { Text(if (alt) "[ALT]" else "ALT") }
            keys.forEach { (label, code) -> TextButton(onClick = { send(code) }, enabled = connected) { Text(label) } }
        }
        OutlinedTextField(input, { input = it.take(1024) }, label = { Text("Input (sent only when you tap Send or Enter)") },
            enabled = connected, singleLine = true, modifier = Modifier.fillMaxWidth())
        Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
            Button(onClick = { sendInput(false) }, enabled = connected && input.isNotEmpty()) { Text("Send") }
            TextButton(onClick = { sendInput(true) }, enabled = connected) { Text("Enter") }
        }
        if (saturated) Text("Input was not sent. Check the connection or modifier input.")
    }
}

private val paletteArgb = intArrayOf(
    0xff10191d.toInt(), 0xffdf626d.toInt(), 0xff67bf95.toInt(), 0xffd6b469.toInt(),
    0xff77a8de.toInt(), 0xffae8cce.toInt(), 0xff6fc3c0.toInt(), 0xffd7e6e9.toInt(),
    0xff6b878c.toInt(), 0xfffe8f99.toInt(), 0xff92e9b9.toInt(), 0xfff7d991.toInt(),
    0xff97c9fb.toInt(), 0xffcfacf4.toInt(), 0xff9aeee7.toInt(), 0xffeff9fb.toInt(),
)
private val palette = paletteArgb.map { Color(it) }

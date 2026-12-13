// SPDX-License-Identifier: MIT
package com.rdp.sync.ui.screens

import android.app.Activity
import android.content.Context
import android.content.ContextWrapper
import android.graphics.Paint
import android.graphics.Typeface
import android.view.WindowManager
import androidx.compose.animation.AnimatedVisibility
import androidx.compose.foundation.gestures.awaitEachGesture
import androidx.compose.foundation.gestures.awaitFirstDown
import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.Canvas
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.gestures.detectDragGestures
import androidx.compose.foundation.gestures.detectTapGestures
import androidx.compose.foundation.horizontalScroll
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.text.BasicTextField
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.KeyboardArrowLeft
import androidx.compose.material.icons.filled.*
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.alpha
import androidx.compose.ui.draw.clip
import androidx.compose.ui.focus.FocusRequester
import androidx.compose.ui.focus.focusRequester
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.SolidColor
import androidx.compose.ui.graphics.drawscope.drawIntoCanvas
import androidx.compose.ui.graphics.nativeCanvas
import androidx.compose.ui.graphics.vector.ImageVector
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.layout.onSizeChanged
import androidx.compose.ui.platform.LocalClipboardManager
import androidx.compose.ui.platform.LocalConfiguration
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.ui.platform.LocalSoftwareKeyboardController
import androidx.compose.ui.platform.LocalView
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.text.AnnotatedString
import androidx.compose.ui.text.TextRange
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.input.ImeAction
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.text.input.TextFieldValue
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.IntSize
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.compose.ui.window.DialogWindowProvider
import androidx.core.view.WindowInsetsControllerCompat
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.LifecycleEventObserver
import androidx.lifecycle.LifecycleOwner
import com.rdp.sync.R
import com.rdp.sync.network.ssh.SshProfileWire
import com.rdp.sync.network.ssh.SshTerminalSession
import com.rdp.sync.network.ssh.mapTerminalKeyInput
import com.rdp.sync.storage.SessionExperiencePrefs
import kotlin.math.hypot
import kotlin.math.roundToInt
import kotlinx.coroutines.delay

private val TermBg = Color(0xFF0E1320)
private val TermSurface = Color(0xFF161B28)
private val TermKeyBg = Color(0xFF1A1F2E)
private val TermChipBg = Color(0xFF1C2233)
private val TermChipBorder = Color(0xFF283148)
private val TermActiveTabBg = Color(0xFF14352A)
private val TermActiveTabBorder = Color(0xFF1E4D3C)
private val TermEmerald = Color(0xFF34D399)
private val TermCursor = Color(0xFF22C55E)
private val TermDivider = Color(0xFF262E42)
private val TermTextPrimary = Color(0xFFE2E8F0)
private val TermTextMuted = Color(0xFF94A3B8)
private const val IME_SENTINEL = " "

@Composable
internal fun SecureSshTerminalDialog(
    session: SshTerminalSession,
    hostLabel: String = "",
    endpoint: String = "",
    activeHostId: String = "",
    savedHosts: List<SshProfileWire> = emptyList(),
    onSwitchHost: (SshProfileWire) -> Unit = {},
    onOpenSftp: (() -> Unit)? = null,
    onReconnect: (() -> Unit)? = null,
    onAddHost: (() -> Unit)? = null,
    onClose: () -> Unit,
) {
    val context = LocalContext.current
    val latestClose by rememberUpdatedState(onClose)
    val owner = remember(context) { context.findSshLifecycleOwner() }
    if (owner == null || !owner.lifecycle.currentState.isAtLeast(Lifecycle.State.STARTED)) {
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
    SshSessionDialog(onClose = onClose, forceDarkCanvas = true) {
        SshTerminalPreview(
            session = session,
            onBack = onClose,
            hostLabel = hostLabel,
            endpoint = endpoint,
            activeHostId = activeHostId,
            savedHosts = savedHosts,
            onSwitchHost = onSwitchHost,
            onOpenSftp = onOpenSftp,
            onReconnect = onReconnect,
            onAddHost = onAddHost,
        )
    }
}

internal fun Context.findSshLifecycleOwner(): LifecycleOwner? = when (this) {
    is LifecycleOwner -> this
    is ContextWrapper -> baseContext.findSshLifecycleOwner()
    else -> null
}

private tailrec fun Context.findSshActivity(): Activity? = when (this) {
    is Activity -> this
    is ContextWrapper -> baseContext.findSshActivity()
    else -> null
}

private fun formatFontSp(value: Float): String =
    if (value % 1f == 0f) "${value.toInt()}sp" else "${value}sp"

@Composable
internal fun SshTerminalPreview(
    session: SshTerminalSession,
    onBack: () -> Unit,
    hostLabel: String = "",
    endpoint: String = "",
    activeHostId: String = "",
    savedHosts: List<SshProfileWire> = emptyList(),
    onSwitchHost: (SshProfileWire) -> Unit = {},
    onOpenSftp: (() -> Unit)? = null,
    onReconnect: (() -> Unit)? = null,
    onAddHost: (() -> Unit)? = null,
    initialSelectionMode: Boolean = false,
) {
    val context = LocalContext.current
    val view = LocalView.current
    val configuration = LocalConfiguration.current
    val clipboard = LocalClipboardManager.current
    val keyboardController = LocalSoftwareKeyboardController.current
    val imeFocusRequester = remember { FocusRequester() }

    // Always render light system status/nav bar icons over the dark Termius canvas and restore on exit.
    DisposableEffect(view) {
        val hostWindow = (view.parent as? DialogWindowProvider)?.window ?: context.findSshActivity()?.window
        val controller = hostWindow?.let { WindowInsetsControllerCompat(it, it.decorView) }
        val prevLightStatus = controller?.isAppearanceLightStatusBars
        val prevLightNav = controller?.isAppearanceLightNavigationBars
        controller?.isAppearanceLightStatusBars = false
        controller?.isAppearanceLightNavigationBars = false
        onDispose {
            if (controller != null && prevLightStatus != null && prevLightNav != null) {
                controller.isAppearanceLightStatusBars = prevLightStatus
                controller.isAppearanceLightNavigationBars = prevLightNav
            }
        }
    }

    val status by session.status.collectAsState()
    val frame by session.frame.collectAsState()
    val prompt by session.prompt.collectAsState()

    val defaultFontSizeSp = if (configuration.screenWidthDp < 480) 11.5f else 12.5f
    var control by remember { mutableStateOf(false) }
    var alt by remember { mutableStateOf(false) }
    var showSymbols by remember { mutableStateOf(false) }
    var showMenu by remember { mutableStateOf(false) }
    var fontSizeSp by remember(context, defaultFontSizeSp) {
        mutableFloatStateOf(SessionExperiencePrefs.getSshFontSizeSp(context, defaultFontSizeSp))
    }
    var zoomPillSp by remember { mutableStateOf<Float?>(null) }
    fun updateFontSizeSp(next: Float, showPill: Boolean = false) {
        val stepped = ((next.coerceIn(SessionExperiencePrefs.SSH_FONT_MIN_SP, SessionExperiencePrefs.SSH_FONT_MAX_SP) * 2f).roundToInt()) / 2f
        if (stepped != fontSizeSp) {
            fontSizeSp = stepped
            SessionExperiencePrefs.setSshFontSizeSp(context, stepped)
        }
        if (showPill) zoomPillSp = stepped
    }
    var scrollOffsetLines by remember { mutableIntStateOf(0) }
    var scrollDragRemainder by remember { mutableFloatStateOf(0f) }
    var selectionMode by remember { mutableStateOf(initialSelectionMode) }
    var selStart by remember { mutableStateOf<Pair<Int, Int>?>(null) }
    var selEnd by remember { mutableStateOf<Pair<Int, Int>?>(null) }
    var toastMessage by remember { mutableStateOf<String?>(null) }
    var viewport by remember { mutableStateOf(IntSize.Zero) }
    var imeValue by remember { mutableStateOf(TextFieldValue(IME_SENTINEL, TextRange(1))) }

    LaunchedEffect(toastMessage) {
        if (toastMessage != null) { delay(2000); toastMessage = null }
    }
    LaunchedEffect(zoomPillSp) {
        if (zoomPillSp != null) { delay(1200); zoomPillSp = null }
    }

    val density = LocalDensity.current
    val px = with(density) { fontSizeSp.sp.toPx() }
    val paint = remember(px) { Paint(Paint.ANTI_ALIAS_FLAG).apply { typeface = Typeface.MONOSPACE; textSize = px } }
    val cellWidth = paint.measureText("M").coerceAtLeast(1f)
    val cellHeight = paint.fontSpacing.coerceAtLeast(1f)
    val gridSize = remember(viewport, cellWidth, cellHeight) {
        if (viewport.width == 0 || viewport.height == 0) null else
            SshTerminalSession.Size(
                (viewport.width / cellWidth).toInt().coerceIn(20, 160),
                (viewport.height / cellHeight).toInt().coerceIn(6, 80),
            )
    }

    DisposableEffect(session) { onDispose { session.close() } }
    LaunchedEffect(session, gridSize) { gridSize?.let { session.start(it); session.resize(it) } }

    if (scrollOffsetLines > frame.scrollback.size) scrollOffsetLines = frame.scrollback.size

    LaunchedEffect(initialSelectionMode, frame.totalLines) {
        if (initialSelectionMode && selStart == null && frame.lines.isNotEmpty()) {
            val baseRow = frame.scrollback.size
            val endRow = (baseRow + minOf(3, frame.lines.lastIndex)).coerceAtMost(frame.totalLines - 1)
            selStart = baseRow to 0
            selEnd = endRow to (frame.lines.first().size.coerceAtMost(32) - 1).coerceAtLeast(0)
        }
    }

    val connected = status == SshTerminalSession.Status.CONNECTED
    // Keep screen awake strictly while an SSH session is actively connected.
    DisposableEffect(connected, view) {
        val hostWindow = (view.parent as? DialogWindowProvider)?.window ?: context.findSshActivity()?.window
        if (connected) hostWindow?.addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
        else hostWindow?.clearFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
        onDispose {
            hostWindow?.clearFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
        }
    }

    fun sendRaw(value: String) {
        if (value.isNotEmpty()) { scrollOffsetLines = 0; session.send(value) }
    }
    fun sendWithModifiers(text: String) {
        mapTerminalKeyInput(text, ctrl = control, alt = alt)?.let { mapped ->
            sendRaw(mapped); control = false; alt = false
        }
    }
    fun copyTextToClipboard(text: String) {
        if (text.isBlank()) return
        clipboard.setText(AnnotatedString(text))
        toastMessage = context.getString(R.string.ssh_term_copied_chars, text.length)
    }
    fun pasteFromClipboard() {
        val clip = clipboard.getText()?.text ?: return
        if (clip.isEmpty() || !connected) return
        val normalized = clip.replace("\r\n", "\r").replace("\n", "\r")
        scrollOffsetLines = 0
        val bracketed = "\u001b[200~$normalized\u001b[201~"
        if (bracketed.toByteArray(Charsets.UTF_8).size <= 4096) {
            session.send(bracketed)
        } else {
            session.send("\u001b[200~")
            var idx = 0
            while (idx < normalized.length) {
                val end = (idx + 1024).coerceAtMost(normalized.length)
                session.send(normalized.substring(idx, end))
                idx = end
            }
            session.send("\u001b[201~")
        }
    }
    fun isSmartTokenChar(ch: Char): Boolean =
        ch.isLetterOrDigit() || ch in "_-./:~?=&%#@+"
    fun enterSelectionAt(row: Int? = null, col: Int? = null) {
        selectionMode = true
        keyboardController?.hide()
        val topGlobalRow = (frame.scrollback.size - scrollOffsetLines).coerceAtLeast(0)
        val r = row ?: topGlobalRow
        val c = col ?: 0
        val line = frame.lineAt(r)
        if (row != null && col != null && line != null && line.isNotEmpty()) {
            val clamped = c.coerceIn(0, line.lastIndex)
            val tapped = line[clamped].text.firstOrNull() ?: ' '
            if (!tapped.isWhitespace() && isSmartTokenChar(tapped)) {
                var left = clamped
                while (left > 0) {
                    val ch = line[left - 1].text.firstOrNull() ?: ' '
                    if (!ch.isWhitespace() && isSmartTokenChar(ch)) left-- else break
                }
                var right = clamped
                while (right < line.lastIndex) {
                    val ch = line[right + 1].text.firstOrNull() ?: ' '
                    if (!ch.isWhitespace() && isSmartTokenChar(ch)) right++ else break
                }
                selStart = r to left
                selEnd = r to right
                return
            }
        }
        selStart = r to c
        selEnd = r to (c + 12).coerceAtMost((frame.lines.firstOrNull()?.lastIndex ?: 0).coerceAtLeast(0))
    }

    val siblingHosts = remember(savedHosts, activeHostId) { savedHosts.filter { it.id != activeHostId } }

    Column(Modifier.fillMaxSize().background(TermBg).testTag("ssh_termius_root")) {
        // 1:1 Termius Top Tab Bar (sits cleanly below system status bar)
        Row(
            Modifier.fillMaxWidth().background(TermBg).statusBarsPadding().padding(horizontal = 10.dp, vertical = 6.dp),
            verticalAlignment = Alignment.CenterVertically,
            horizontalArrangement = Arrangement.spacedBy(8.dp),
        ) {
            Surface(
                shape = RoundedCornerShape(11.dp), color = TermChipBg, border = BorderStroke(1.dp, TermChipBorder),
                modifier = Modifier.size(38.dp).clip(RoundedCornerShape(11.dp)).clickable(onClick = onBack).testTag("ssh_term_back"),
            ) {
                Box(contentAlignment = Alignment.Center) {
                    Icon(Icons.AutoMirrored.Filled.KeyboardArrowLeft, stringResource(R.string.ssh_term_back), tint = TermTextPrimary, modifier = Modifier.size(22.dp))
                }
            }

            Row(
                Modifier.weight(1f).horizontalScroll(rememberScrollState()),
                horizontalArrangement = Arrangement.spacedBy(8.dp),
                verticalAlignment = Alignment.CenterVertically,
            ) {
                Box {
                    Surface(
                        shape = RoundedCornerShape(11.dp), color = TermActiveTabBg,
                        border = BorderStroke(1.dp, TermActiveTabBorder), modifier = Modifier.height(38.dp),
                    ) {
                        Row(
                            Modifier.padding(start = 10.dp, end = 4.dp),
                            verticalAlignment = Alignment.CenterVertically,
                            horizontalArrangement = Arrangement.spacedBy(6.dp),
                        ) {
                            Icon(Icons.Default.Terminal, null, tint = TermEmerald, modifier = Modifier.size(15.dp))
                            Text(
                                text = hostLabel.ifBlank { endpoint.ifBlank { stringResource(R.string.ssh_terminal_label) } },
                                color = TermEmerald, fontSize = 13.sp, fontWeight = FontWeight.SemiBold,
                                maxLines = 1, overflow = TextOverflow.Ellipsis, modifier = Modifier.widthIn(max = 148.dp),
                            )
                            IconButton(onClick = { showMenu = true }, modifier = Modifier.size(28.dp)) {
                                Icon(Icons.Default.MoreVert, stringResource(R.string.ssh_term_settings), tint = TermEmerald, modifier = Modifier.size(17.dp))
                            }
                        }
                    }

                    DropdownMenu(expanded = showMenu, onDismissRequest = { showMenu = false }, containerColor = TermSurface) {
                        DropdownMenuItem(
                            text = { Text(stringResource(R.string.ssh_term_copy_all), color = TermTextPrimary) },
                            leadingIcon = { Icon(Icons.Default.ContentCopy, null, tint = TermEmerald, modifier = Modifier.size(18.dp)) },
                            onClick = { showMenu = false; copyTextToClipboard(frame.allText()) },
                        )
                        DropdownMenuItem(
                            text = { Text(stringResource(R.string.ssh_term_clear), color = TermTextPrimary) },
                            leadingIcon = { Icon(Icons.Default.CleaningServices, null, tint = TermTextMuted, modifier = Modifier.size(18.dp)) },
                            onClick = { showMenu = false; session.clearScreen(); scrollOffsetLines = 0 },
                        )
                        DropdownMenuItem(
                            text = { Text(stringResource(R.string.ssh_term_font_smaller) + " (${formatFontSp((fontSizeSp - 1f).coerceAtLeast(SessionExperiencePrefs.SSH_FONT_MIN_SP))})", color = TermTextPrimary) },
                            leadingIcon = { Icon(Icons.Default.TextDecrease, null, tint = TermTextMuted, modifier = Modifier.size(18.dp)) },
                            enabled = fontSizeSp > SessionExperiencePrefs.SSH_FONT_MIN_SP,
                            onClick = { updateFontSizeSp(fontSizeSp - 1f, showPill = true) },
                        )
                        DropdownMenuItem(
                            text = { Text(stringResource(R.string.ssh_term_font_larger) + " (${formatFontSp((fontSizeSp + 1f).coerceAtMost(SessionExperiencePrefs.SSH_FONT_MAX_SP))})", color = TermTextPrimary) },
                            leadingIcon = { Icon(Icons.Default.TextIncrease, null, tint = TermTextMuted, modifier = Modifier.size(18.dp)) },
                            enabled = fontSizeSp < SessionExperiencePrefs.SSH_FONT_MAX_SP,
                            onClick = { updateFontSizeSp(fontSizeSp + 1f, showPill = true) },
                        )
                        if (onReconnect != null) {
                            DropdownMenuItem(
                                text = { Text(stringResource(R.string.ssh_term_reconnect), color = TermTextPrimary) },
                                leadingIcon = { Icon(Icons.Default.Refresh, null, tint = TermEmerald, modifier = Modifier.size(18.dp)) },
                                onClick = { showMenu = false; onReconnect() },
                            )
                        }
                        HorizontalDivider(color = TermDivider)
                        DropdownMenuItem(
                            text = { Text(stringResource(R.string.disconnect), color = Color(0xFFF87171)) },
                            leadingIcon = { Icon(Icons.Default.PowerSettingsNew, null, tint = Color(0xFFF87171), modifier = Modifier.size(18.dp)) },
                            onClick = { showMenu = false; onBack() },
                        )
                    }
                }

                siblingHosts.forEach { sibling ->
                    Surface(
                        shape = RoundedCornerShape(11.dp), color = Color(0xFF181E2E), border = BorderStroke(1.dp, Color(0xFF252D42)),
                        modifier = Modifier.height(38.dp).clip(RoundedCornerShape(11.dp)).clickable { onSwitchHost(sibling) },
                    ) {
                        Row(Modifier.padding(horizontal = 10.dp), verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(5.dp)) {
                            Icon(Icons.Default.Dns, null, tint = TermTextMuted, modifier = Modifier.size(14.dp))
                            Text(sibling.name, color = TermTextMuted, fontSize = 12.sp, maxLines = 1, overflow = TextOverflow.Ellipsis, modifier = Modifier.widthIn(max = 110.dp))
                        }
                    }
                }
            }

            if (onAddHost != null) {
                Surface(
                    shape = RoundedCornerShape(11.dp), color = TermChipBg, border = BorderStroke(1.dp, TermChipBorder),
                    modifier = Modifier.size(38.dp).clip(RoundedCornerShape(11.dp)).clickable(onClick = onAddHost),
                ) {
                    Box(contentAlignment = Alignment.Center) {
                        Icon(Icons.Default.Add, stringResource(R.string.ssh_term_add_host), tint = TermTextMuted, modifier = Modifier.size(20.dp))
                    }
                }
            }
        }

        // Compact frosted dark top banner when disconnected or connecting
        if (!connected) {
            val canQuickReconnect = onReconnect != null && (status == SshTerminalSession.Status.CLOSED || status == SshTerminalSession.Status.FAILED)
            Surface(
                color = Color(0xE6161E31),
                border = BorderStroke(1.dp, if (canQuickReconnect) Color(0xFF334155) else Color(0xFF232C42)),
                modifier = Modifier
                    .fillMaxWidth()
                    .padding(horizontal = 10.dp, vertical = 3.dp)
                    .clip(RoundedCornerShape(10.dp))
                    .let { base -> if (canQuickReconnect) base.clickable { onReconnect?.invoke() } else base },
                shape = RoundedCornerShape(10.dp),
            ) {
                Row(
                    Modifier.padding(horizontal = 12.dp, vertical = 7.dp),
                    verticalAlignment = Alignment.CenterVertically,
                    horizontalArrangement = Arrangement.spacedBy(8.dp),
                ) {
                    if (canQuickReconnect) {
                        Icon(Icons.Default.Refresh, contentDescription = null, tint = TermEmerald, modifier = Modifier.size(16.dp))
                        Text(
                            text = stringResource(R.string.ssh_disconnected_banner),
                            color = TermTextPrimary,
                            fontSize = 12.sp,
                            fontWeight = FontWeight.Medium,
                            modifier = Modifier.weight(1f),
                        )
                    } else {
                        val statusText = when (status) {
                            SshTerminalSession.Status.READY, SshTerminalSession.Status.CONNECTING -> stringResource(R.string.ssh_terminal_status_connecting)
                            SshTerminalSession.Status.CLOSED -> stringResource(R.string.ssh_terminal_status_closed)
                            SshTerminalSession.Status.FAILED -> stringResource(R.string.ssh_terminal_status_failed)
                            SshTerminalSession.Status.KEY_CONFIRMATION -> stringResource(R.string.ssh_terminal_need_pin)
                            SshTerminalSession.Status.CREDENTIAL_REQUIRED -> stringResource(R.string.ssh_terminal_need_saved_credential)
                            else -> ""
                        }
                        Text(statusText, color = Color(0xFFFBBF24), fontSize = 12.sp, modifier = Modifier.weight(1f))
                        if (prompt != null) {
                            Text(stringResource(R.string.ssh_terminal_pin_pending), color = TermTextMuted, fontSize = 11.sp)
                        }
                    }
                }
            }
        }

        // Main Terminal Canvas + Hidden Native IME Proxy + Floating Selection Bar
        Box(Modifier.fillMaxWidth().weight(1f).background(TermBg)) {
            BasicTextField(
                value = imeValue,
                onValueChange = { next ->
                    if (next.composition != null) {
                        imeValue = next
                        return@BasicTextField
                    }
                    val text = next.text
                    when {
                        text.isEmpty() -> {
                            sendRaw("\u007f")
                            imeValue = TextFieldValue(IME_SENTINEL, TextRange(1))
                        }
                        text == IME_SENTINEL -> {
                            imeValue = TextFieldValue(IME_SENTINEL, TextRange(1))
                        }
                        else -> {
                            val delta = if (text.startsWith(IME_SENTINEL)) text.removePrefix(IME_SENTINEL) else text
                            if (delta.isNotEmpty()) {
                                sendWithModifiers(delta.replace("\r\n", "\r").replace("\n", "\r"))
                            }
                            imeValue = TextFieldValue(IME_SENTINEL, TextRange(1))
                        }
                    }
                },
                enabled = connected && !selectionMode,
                cursorBrush = SolidColor(Color.Transparent),
                keyboardOptions = KeyboardOptions(
                    keyboardType = KeyboardType.Text,
                    autoCorrectEnabled = false,
                    imeAction = ImeAction.None,
                ),
                modifier = Modifier.size(1.dp).alpha(0f).focusRequester(imeFocusRequester).testTag("ssh_ime_proxy"),
            )

            val padPx = with(density) { 8.dp.toPx() }
            Canvas(
                Modifier
                    .fillMaxSize()
                    .background(TermBg)
                    .padding(horizontal = 8.dp, vertical = 4.dp)
                    .onSizeChanged { viewport = it }
                    .pointerInput(Unit) {
                        awaitEachGesture {
                            awaitFirstDown(requireUnconsumed = false)
                            var prevSpan = 0f
                            while (true) {
                                val event = awaitPointerEvent()
                                val pressed = event.changes.filter { it.pressed }
                                if (pressed.isEmpty()) break
                                if (pressed.size >= 2) {
                                    val p0 = pressed[0].position
                                    val p1 = pressed[1].position
                                    val span = hypot(p0.x - p1.x, p0.y - p1.y)
                                    if (prevSpan > 16f && span > 16f) {
                                        val ratio = span / prevSpan
                                        if (ratio < 0.97f || ratio > 1.03f) {
                                            updateFontSizeSp(fontSizeSp * ratio, showPill = true)
                                            prevSpan = span
                                        }
                                    } else {
                                        prevSpan = span
                                    }
                                    pressed.forEach { it.consume() }
                                } else {
                                    prevSpan = 0f
                                }
                            }
                        }
                    }
                    .pointerInput(selectionMode, cellWidth, cellHeight, frame.scrollback.size, scrollOffsetLines) {
                        detectTapGestures(
                            onTap = {
                                if (selectionMode) {
                                    selectionMode = false; selStart = null; selEnd = null
                                } else {
                                    runCatching { imeFocusRequester.requestFocus() }
                                    keyboardController?.show()
                                }
                            },
                            onLongPress = { pos ->
                                val topGlobal = (frame.scrollback.size - scrollOffsetLines).coerceAtLeast(0)
                                val r = (topGlobal + ((pos.y - padPx) / cellHeight).toInt()).coerceIn(0, (frame.totalLines - 1).coerceAtLeast(0))
                                val c = ((pos.x - padPx) / cellWidth).toInt().coerceAtLeast(0)
                                enterSelectionAt(r, c)
                            },
                        )
                    }
                    .pointerInput(selectionMode, cellWidth, cellHeight, frame.scrollback.size, frame.totalLines) {
                        detectDragGestures(
                            onDragStart = { pos ->
                                if (selectionMode) {
                                    val topGlobal = (frame.scrollback.size - scrollOffsetLines).coerceAtLeast(0)
                                    val r = (topGlobal + (pos.y / cellHeight).toInt()).coerceIn(0, (frame.totalLines - 1).coerceAtLeast(0))
                                    val c = (pos.x / cellWidth).toInt().coerceAtLeast(0)
                                    selStart = r to c; selEnd = r to c
                                } else {
                                    scrollDragRemainder = 0f
                                }
                            },
                            onDrag = { change, dragAmount ->
                                change.consume()
                                if (selectionMode) {
                                    val topGlobal = (frame.scrollback.size - scrollOffsetLines).coerceAtLeast(0)
                                    val r = (topGlobal + (change.position.y / cellHeight).toInt()).coerceIn(0, (frame.totalLines - 1).coerceAtLeast(0))
                                    val c = (change.position.x / cellWidth).toInt().coerceAtLeast(0)
                                    selEnd = r to c
                                } else {
                                    scrollDragRemainder += dragAmount.y
                                    val deltaLines = (scrollDragRemainder / cellHeight).toInt()
                                    if (deltaLines != 0) {
                                        scrollDragRemainder -= deltaLines * cellHeight
                                        scrollOffsetLines = (scrollOffsetLines + deltaLines).coerceIn(0, frame.scrollback.size)
                                    }
                                }
                            },
                        )
                    }
                    .testTag("ssh_terminal_preview"),
            ) {
                drawRect(TermBg)
                val visibleRows = frame.lines.size
                val topGlobal = (frame.scrollback.size - scrollOffsetLines).coerceAtLeast(0)

                val normSel = if (selectionMode && selStart != null && selEnd != null) {
                    val (aR, aC) = selStart!!
                    val (bR, bC) = selEnd!!
                    if (aR < bR || (aR == bR && aC <= bC)) intArrayOf(aR, aC, bR, bC) else intArrayOf(bR, bC, aR, aC)
                } else null

                drawIntoCanvas { canvas ->
                    val native = canvas.nativeCanvas
                    native.save()
                    native.clipRect(0f, 0f, size.width, size.height)

                    for (screenRow in 0 until visibleRows) {
                        val globalRow = topGlobal + screenRow
                        val line = frame.lineAt(globalRow) ?: continue
                        val y = screenRow * cellHeight
                        for ((c, cell) in line.withIndex()) {
                            val x = c * cellWidth
                            val isSelected = normSel != null && globalRow in normSel[0]..normSel[2] && when {
                                normSel[0] == normSel[2] -> c in normSel[1]..normSel[3]
                                globalRow == normSel[0] -> c >= normSel[1]
                                globalRow == normSel[2] -> c <= normSel[3]
                                else -> true
                            }
                            if (isSelected) {
                                paint.color = 0xFF264F78.toInt()
                                native.drawRect(x, y, x + cellWidth, y + cellHeight, paint)
                            } else if (cell.bg != 0) {
                                paint.color = termiusPaletteArgb[cell.bg.coerceIn(0, 15)]
                                native.drawRect(x, y, x + cellWidth, y + cellHeight, paint)
                            }
                        }
                    }

                    val showCursor = frame.cursorVisible && connected && scrollOffsetLines == 0 && !selectionMode
                    if (showCursor) {
                        val cx = frame.cursorColumn * cellWidth
                        val cy = frame.cursorRow * cellHeight
                        paint.color = 0xFF22C55E.toInt()
                        native.drawRect(cx, cy + 1f, cx + cellWidth, cy + cellHeight - 1f, paint)
                    }

                    for (screenRow in 0 until visibleRows) {
                        val globalRow = topGlobal + screenRow
                        val line = frame.lineAt(globalRow) ?: continue
                        val y = screenRow * cellHeight
                        for ((c, cell) in line.withIndex()) {
                            if (!cell.wideTail && cell.text != " ") {
                                val x = c * cellWidth
                                val span = if (line.getOrNull(c + 1)?.wideTail == true) 2 else 1
                                val onCursor = showCursor && screenRow == frame.cursorRow && c == frame.cursorColumn
                                paint.color = if (onCursor) 0xFF0E1320.toInt() else termiusPaletteArgb[cell.fg.coerceIn(0, 15)]
                                native.save()
                                native.clipRect(x, y, x + cellWidth * span, y + cellHeight)
                                native.drawText(cell.text, x, y - paint.ascent(), paint)
                                native.restore()
                            }
                        }
                    }
                    native.restore()
                }
            }

            // Opaque High-Contrast Floating Selection Action Bar docked at BottomCenter so it never obscures selected lines
            androidx.compose.animation.AnimatedVisibility(
                visible = selectionMode,
                modifier = Modifier.align(Alignment.BottomCenter).padding(bottom = 12.dp),
            ) {
                Surface(
                    shape = RoundedCornerShape(12.dp),
                    color = Color(0xFF1B2335),
                    border = BorderStroke(1.dp, Color(0xFF334155)),
                    shadowElevation = 10.dp,
                    modifier = Modifier.testTag("ssh_selection_bar"),
                ) {
                    Row(
                        Modifier.padding(horizontal = 6.dp, vertical = 4.dp),
                        horizontalArrangement = Arrangement.spacedBy(2.dp),
                        verticalAlignment = Alignment.CenterVertically,
                    ) {
                        TextButton(
                            onClick = {
                                val s = selStart; val e = selEnd
                                if (s != null && e != null) copyTextToClipboard(frame.extractText(s.first, s.second, e.first, e.second))
                                selectionMode = false; selStart = null; selEnd = null
                            },
                            contentPadding = PaddingValues(horizontal = 10.dp, vertical = 4.dp),
                        ) { Text(stringResource(R.string.ssh_term_copy), color = TermEmerald, fontSize = 12.sp, fontWeight = FontWeight.SemiBold) }

                        TextButton(
                            onClick = { copyTextToClipboard(frame.allText()); selectionMode = false; selStart = null; selEnd = null },
                            contentPadding = PaddingValues(horizontal = 10.dp, vertical = 4.dp),
                        ) { Text(stringResource(R.string.ssh_term_copy_all), color = TermTextPrimary, fontSize = 12.sp) }

                        TextButton(
                            onClick = { pasteFromClipboard(); selectionMode = false; selStart = null; selEnd = null },
                            contentPadding = PaddingValues(horizontal = 10.dp, vertical = 4.dp),
                        ) { Text(stringResource(R.string.ssh_term_paste), color = TermTextPrimary, fontSize = 12.sp) }

                        TextButton(
                            onClick = { selectionMode = false; selStart = null; selEnd = null },
                            contentPadding = PaddingValues(horizontal = 10.dp, vertical = 4.dp),
                        ) { Text(stringResource(R.string.ssh_term_done), color = TermTextMuted, fontSize = 12.sp) }
                    }
                }
            }

            if (scrollOffsetLines > 0) {
                Surface(
                    shape = RoundedCornerShape(20.dp), color = TermActiveTabBg, border = BorderStroke(1.dp, TermActiveTabBorder),
                    modifier = Modifier.align(Alignment.BottomEnd).padding(12.dp).clip(RoundedCornerShape(20.dp)).clickable { scrollOffsetLines = 0 },
                ) {
                    Row(Modifier.padding(horizontal = 10.dp, vertical = 6.dp), verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(4.dp)) {
                        Icon(Icons.Default.ArrowDownward, null, tint = TermEmerald, modifier = Modifier.size(14.dp))
                        Text(stringResource(R.string.ssh_term_scroll_bottom), color = TermEmerald, fontSize = 11.sp)
                    }
                }
            }

            zoomPillSp?.let { sp ->
                Surface(
                    shape = RoundedCornerShape(16.dp),
                    color = Color(0xE6161E31),
                    border = BorderStroke(1.dp, TermEmerald.copy(alpha = 0.45f)),
                    modifier = Modifier.align(Alignment.TopCenter).padding(top = 10.dp),
                ) {
                    Text(
                        text = formatFontSp(sp),
                        color = TermEmerald,
                        fontSize = 12.sp,
                        fontWeight = FontWeight.SemiBold,
                        modifier = Modifier.padding(horizontal = 12.dp, vertical = 4.dp),
                    )
                }
            }

            toastMessage?.let { msg ->
                Surface(
                    shape = RoundedCornerShape(10.dp), color = TermActiveTabBg, border = BorderStroke(1.dp, TermEmerald.copy(alpha = 0.45f)),
                    modifier = Modifier.align(Alignment.BottomCenter).padding(bottom = 12.dp),
                ) {
                    Text(msg, color = TermEmerald, fontSize = 12.sp, modifier = Modifier.padding(horizontal = 12.dp, vertical = 6.dp))
                }
            }
        }

        // Expandable Programming Symbol Drawer
        AnimatedVisibility(visible = showSymbols) {
            Surface(color = Color(0xFF131826), border = BorderStroke(0.5.dp, TermDivider), modifier = Modifier.fillMaxWidth()) {
                Row(
                    Modifier.fillMaxWidth().horizontalScroll(rememberScrollState()).padding(horizontal = 6.dp, vertical = 5.dp),
                    horizontalArrangement = Arrangement.spacedBy(5.dp),
                    verticalAlignment = Alignment.CenterVertically,
                ) {
                    val symbols = listOf(
                        "|" to "|", "/" to "/", "-" to "-", "_" to "_", "~" to "~", "." to ".",
                        ":" to ":", ";" to ";", "\"" to "\"", "'" to "'", "(" to "(", ")" to ")",
                        "[" to "[", "]" to "]", "{" to "{", "}" to "}", "<" to "<", ">" to ">",
                        "&" to "&", "$" to "$", "*" to "*", "?" to "?", "=" to "=",
                        "Home" to "\u001b[H", "End" to "\u001b[F", "PgUp" to "\u001b[5~", "PgDn" to "\u001b[6~",
                    )
                    symbols.forEach { (label, seq) ->
                        Surface(
                            shape = RoundedCornerShape(7.dp), color = TermKeyBg, border = BorderStroke(0.5.dp, TermChipBorder),
                            modifier = Modifier.height(30.dp).clip(RoundedCornerShape(7.dp)).clickable(enabled = connected) { sendRaw(seq) },
                        ) {
                            Box(contentAlignment = Alignment.Center, modifier = Modifier.padding(horizontal = 10.dp)) {
                                Text(label, color = TermTextPrimary, fontSize = 12.sp, fontFamily = FontFamily.Monospace)
                            }
                        }
                    }
                }
            }
        }

        // 2-Row Compact Termius Accessory Bar (sits cleanly above system navigation bar & native mobile IME)
        Column(
            Modifier
                .fillMaxWidth()
                .background(TermSurface)
                .navigationBarsPadding()
                .imePadding()
                .testTag("ssh_termius_toolbar"),
        ) {
            HorizontalDivider(thickness = 1.dp, color = TermDivider)

            // Row 1: Functional Tool Bar
            Row(
                Modifier.fillMaxWidth().height(41.dp).padding(horizontal = 6.dp, vertical = 4.dp),
                horizontalArrangement = Arrangement.spacedBy(5.dp),
                verticalAlignment = Alignment.CenterVertically,
            ) {
                TermiusIconKey(
                    icon = Icons.Default.SelectAll,
                    description = stringResource(R.string.ssh_term_select_text),
                    active = selectionMode,
                    modifier = Modifier.weight(1f).testTag("ssh_select_toggle"),
                    onClick = { if (selectionMode) { selectionMode = false; selStart = null; selEnd = null } else enterSelectionAt() },
                )
                TermiusIconKey(
                    icon = Icons.Default.ContentPaste,
                    description = stringResource(R.string.ssh_term_paste),
                    active = false,
                    enabled = connected,
                    modifier = Modifier.weight(1f),
                    onClick = { pasteFromClipboard() },
                )
                TermiusTextKey("{}", showSymbols, connected, Modifier.weight(1f)) { showSymbols = !showSymbols }
                TermiusIconKey(
                    icon = Icons.Default.FolderOpen,
                    description = stringResource(R.string.ssh_term_sftp),
                    active = false,
                    enabled = onOpenSftp != null,
                    modifier = Modifier.weight(1f).testTag("ssh_open_sftp"),
                    onClick = { onOpenSftp?.invoke() },
                )
                TermiusModifierKey("Ctrl", control, connected, Modifier.weight(1f).testTag("ssh_key_ctrl")) { control = !control }
                TermiusIconKey(
                    icon = Icons.Default.Tune,
                    description = stringResource(R.string.ssh_term_settings),
                    active = showMenu,
                    modifier = Modifier.weight(1f),
                    onClick = { showMenu = true },
                )
            }

            // Row 2: 8 Equal-Width Navigation & Control Keys
            Row(
                Modifier.fillMaxWidth().height(41.dp).padding(start = 6.dp, end = 6.dp, bottom = 5.dp, top = 1.dp),
                horizontalArrangement = Arrangement.spacedBy(4.dp),
                verticalAlignment = Alignment.CenterVertically,
            ) {
                TermiusTextKey("←", false, connected, Modifier.weight(1f)) { sendRaw("\u001b[D") }
                TermiusTextKey("↑", false, connected, Modifier.weight(1f)) { sendRaw("\u001b[A") }
                TermiusTextKey("↓", false, connected, Modifier.weight(1f)) { sendRaw("\u001b[B") }
                TermiusTextKey("→", false, connected, Modifier.weight(1f)) { sendRaw("\u001b[C") }
                TermiusModifierKey("Alt", alt, connected, Modifier.weight(1f).testTag("ssh_key_alt")) { alt = !alt }
                TermiusTextKey("Tab", false, connected, Modifier.weight(1f)) { sendRaw("\t") }
                TermiusTextKey("Esc", false, connected, Modifier.weight(1f)) { sendRaw("\u001b") }
                TermiusTextKey("Del", false, connected, Modifier.weight(1f)) { sendRaw("\u007f") }
            }
        }
    }
}

@Composable
private fun TermiusIconKey(
    icon: ImageVector,
    description: String,
    active: Boolean,
    enabled: Boolean = true,
    modifier: Modifier = Modifier,
    onClick: () -> Unit,
) {
    Surface(
        shape = RoundedCornerShape(8.dp),
        color = if (active) TermActiveTabBg else TermKeyBg,
        border = BorderStroke(0.5.dp, if (active) TermActiveTabBorder else TermChipBorder),
        modifier = modifier.fillMaxHeight().clip(RoundedCornerShape(8.dp)).clickable(enabled = enabled, onClick = onClick),
    ) {
        Box(contentAlignment = Alignment.Center) {
            Icon(
                icon, contentDescription = description,
                tint = when { !enabled -> TermTextMuted.copy(alpha = 0.4f); active -> TermEmerald; else -> TermTextPrimary },
                modifier = Modifier.size(18.dp),
            )
        }
    }
}

@Composable
private fun TermiusTextKey(
    label: String,
    active: Boolean,
    enabled: Boolean,
    modifier: Modifier = Modifier,
    onClick: () -> Unit,
) {
    Surface(
        shape = RoundedCornerShape(8.dp),
        color = if (active) TermActiveTabBg else TermKeyBg,
        border = BorderStroke(0.5.dp, if (active) TermActiveTabBorder else TermChipBorder),
        modifier = modifier.fillMaxHeight().clip(RoundedCornerShape(8.dp)).clickable(enabled = enabled, onClick = onClick),
    ) {
        Box(contentAlignment = Alignment.Center) {
            Text(
                text = label,
                color = when { !enabled -> TermTextMuted.copy(alpha = 0.4f); active -> TermEmerald; else -> TermTextPrimary },
                fontSize = 12.sp, fontWeight = FontWeight.Medium, maxLines = 1, softWrap = false,
            )
        }
    }
}

@Composable
private fun TermiusModifierKey(
    label: String,
    active: Boolean,
    enabled: Boolean,
    modifier: Modifier = Modifier,
    onClick: () -> Unit,
) {
    Surface(
        shape = RoundedCornerShape(8.dp),
        color = if (active) TermActiveTabBg else TermKeyBg,
        border = BorderStroke(0.5.dp, if (active) TermActiveTabBorder else TermChipBorder),
        modifier = modifier.fillMaxHeight().clip(RoundedCornerShape(8.dp)).clickable(enabled = enabled, onClick = onClick),
    ) {
        Box(Modifier.fillMaxSize()) {
            Text(
                text = label,
                color = when { !enabled -> TermTextMuted.copy(alpha = 0.4f); active -> TermEmerald; else -> TermTextPrimary },
                fontSize = 12.sp, fontWeight = if (active) FontWeight.SemiBold else FontWeight.Medium,
                maxLines = 1, softWrap = false, modifier = Modifier.align(Alignment.Center),
            )
            if (active) {
                Box(
                    Modifier.align(Alignment.BottomCenter).padding(horizontal = 8.dp, vertical = 2.dp)
                        .fillMaxWidth().height(2.5.dp).clip(RoundedCornerShape(2.dp)).background(TermCursor),
                )
            }
        }
    }
}

private val termiusPaletteArgb = intArrayOf(
    0xFF0E1320.toInt(), 0xFFF87171.toInt(), 0xFF34D399.toInt(), 0xFFF59E0B.toInt(),
    0xFF4EA1F3.toInt(), 0xFFC084FC.toInt(), 0xFF38BDF8.toInt(), 0xFFE2E8F0.toInt(),
    0xFF64748B.toInt(), 0xFFFCA5A5.toInt(), 0xFF6EE7B7.toInt(), 0xFFFCD34D.toInt(),
    0xFF93C5FD.toInt(), 0xFFD8B4FE.toInt(), 0xFF7DD3FC.toInt(), 0xFFF8FAFC.toInt(),
)

// SPDX-License-Identifier: MIT
package com.rdp.sync.ui.scrcpy

import android.net.Uri
import android.provider.OpenableColumns
import android.view.KeyEvent
import android.view.SurfaceView
import android.widget.Toast
import androidx.activity.compose.BackHandler
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.foundation.layout.widthIn
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.WindowInsets
import androidx.compose.foundation.layout.ime
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.aspectRatio
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.navigationBars
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.statusBarsPadding
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.Refresh
import androidx.compose.material.icons.filled.Smartphone
import androidx.compose.material.icons.filled.Wifi
import androidx.compose.material3.Button
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.Icon
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableLongStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.runtime.snapshotFlow
import androidx.compose.ui.platform.LocalDensity
import kotlinx.coroutines.flow.first
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import androidx.compose.ui.viewinterop.AndroidView
import com.rdp.sync.R
import com.rdp.sync.network.scrcpy.LocalScrcpyProfiles
import com.rdp.sync.network.scrcpy.ScrcpyDisplayScaleMode
import com.rdp.sync.network.scrcpy.ScrcpyProfile
import com.rdp.sync.network.scrcpy.ScrcpyVideoSource
import com.rdp.sync.scrcpy.adb.AdbDirEntry
import com.rdp.sync.scrcpy.player.ScrcpyConnectionPhase
import com.rdp.sync.scrcpy.player.ScrcpyScreenshotHelper
import com.rdp.sync.scrcpy.player.ScrcpySessionController
import com.rdp.sync.scrcpy.player.ScrcpyTelemetry
import com.rdp.sync.scrcpy.protocol.ScrcpyAppInfo
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext

private val CanvasBackdrop = Color(0xFF080C0E)

/**
 * Full-bleed edge-to-edge Scrcpy session route (zero `FLAG_SECURE`).
 */
@Composable
fun ScrcpySessionRoute(
    profileId: String,
    onExit: () -> Unit,
) {
    val context = LocalContext.current
    val scope = rememberCoroutineScope()
    val store = remember(context) { LocalScrcpyProfiles(context) }
    val loaded = rememberPhoneRecord(profileId, onExit) { store.getById(profileId) } ?: return
    val controller = remember(context, profileId) { ScrcpySessionController(context.applicationContext) }
    val state by controller.uiState.collectAsState()

    var profile by remember(loaded) { mutableStateOf(loaded) }
    var hudExpanded by remember { mutableStateOf(false) }
    var keyboardHintShown by remember(controller) { mutableStateOf(false) }
    var localKeyboardOpen by remember { mutableStateOf(false) }
    var imeComposingText by remember { mutableStateOf("") }
    var directImeViewRef by remember { mutableStateOf<ScrcpyDirectImeView?>(null) }
    var showStats by remember { mutableStateOf(false) }
    var scaleMode by remember(loaded) { mutableStateOf(loaded.displayScaleMode) }
    var lastBackPressMs by remember { mutableLongStateOf(0L) }
    var surfaceViewRef by remember { mutableStateOf<SurfaceView?>(null) }

    fun openLocalKeyboard() {
        hudExpanded = false
        if (!controller.requestLocalKeyboard()) return
        directImeViewRef?.useEditorType(null)
        localKeyboardOpen = true
    }

    fun closeLocalKeyboard() {
        localKeyboardOpen = false
        imeComposingText = ""
        directImeViewRef?.hideSoftKeyboard()
        controller.clearRemoteInputFocus()
    }

    var pendingSave by remember(profileId) { mutableStateOf<Job?>(null) }
    fun changeProfile(change: (ScrcpyProfile) -> ScrcpyProfile) {
        profile = change(profile)
        val previous = pendingSave
        pendingSave = scope.launch {
            previous?.join()
            try {
                // A sync may have changed the credentials or removed this entry mid-session.
                val saved = withContext(Dispatchers.IO) { store.updateProfile(profileId, change) }
                if (saved == null) Toast.makeText(context, R.string.scrcpy_profile_missing, Toast.LENGTH_SHORT).show()
            } catch (cancel: kotlinx.coroutines.CancellationException) {
                throw cancel
            } catch (_: Exception) {
                Toast.makeText(context, R.string.scrcpy_profile_save_failed, Toast.LENGTH_SHORT).show()
            }
        }
    }

    fun updateLocalImeTakeover(enabled: Boolean) {
        // A temporary handoff must not change the saved startup preference or sync to other hosts.
        if (!enabled) closeLocalKeyboard()
        if (enabled) openLocalKeyboard() else controller.setLocalImeTakeover(false)
        hudExpanded = false
    }

    // File manager sheet state
    var showFileSheet by remember { mutableStateOf(false) }
    var currentDir by remember { mutableStateOf("/sdcard") }
    var dirEntries by remember { mutableStateOf<List<AdbDirEntry>>(emptyList()) }
    var dirLoading by remember { mutableStateOf(false) }
    var transferProgress by remember { mutableStateOf<Float?>(null) }
    var transferLabel by remember { mutableStateOf<String?>(null) }
    var fileNotice by remember { mutableStateOf<String?>(null) }
    var fileNoticeError by remember { mutableStateOf(false) }

    // App launcher sheet state
    var showAppsSheet by remember { mutableStateOf(false) }
    var remoteApps by remember { mutableStateOf<List<ScrcpyAppInfo>>(emptyList()) }
    var appsLoading by remember { mutableStateOf(false) }

    fun loadDir(path: String) {
        currentDir = path
        scope.launch {
            dirLoading = true
            val res = controller.listRemoteDir(path)
            dirLoading = false
            res.onSuccess { dirEntries = it }
                .onFailure {
                    fileNotice = it.message ?: it.javaClass.simpleName
                    fileNoticeError = true
                }
        }
    }

    val uploadLauncher = rememberLauncherForActivityResult(ActivityResultContracts.OpenDocument()) { uri: Uri? ->
        if (uri == null) return@rememberLauncherForActivityResult
        scope.launch {
            val (displayName, size) = queryUriNameAndSize(context, uri)
            transferProgress = 0f
            transferLabel = displayName
            val res = withContext(Dispatchers.IO) {
                context.contentResolver.openInputStream(uri)?.use { input ->
                    controller.uploadFile(currentDir, displayName, input, size) { done, total ->
                        if (total > 0) transferProgress = (done.toFloat() / total.toFloat()).coerceIn(0f, 1f)
                    }
                } ?: Result.failure(IllegalStateException("Unable to read selected file"))
            }
            transferProgress = null
            transferLabel = null
            res.onSuccess {
                fileNoticeError = false
                fileNotice = context.getString(R.string.scrcpy_files_uploaded, displayName)
                loadDir(currentDir)
            }.onFailure {
                fileNoticeError = true
                fileNotice = it.message ?: it.javaClass.simpleName
            }
        }
    }

    val apkLauncher = rememberLauncherForActivityResult(ActivityResultContracts.OpenDocument()) { uri: Uri? ->
        if (uri == null) return@rememberLauncherForActivityResult
        scope.launch {
            val (displayName, size) = queryUriNameAndSize(context, uri)
            transferProgress = 0f
            transferLabel = context.getString(R.string.scrcpy_files_apk_installing, 0)
            val res = withContext(Dispatchers.IO) {
                context.contentResolver.openInputStream(uri)?.use { input ->
                    controller.installApk(input, size) { done, total ->
                        val pct = if (total > 0) ((done * 100L) / total).toInt().coerceIn(0, 100) else 0
                        transferProgress = pct / 100f
                        transferLabel = context.getString(R.string.scrcpy_files_apk_installing, pct)
                    }
                } ?: Result.failure(IllegalStateException("Unable to read APK $displayName"))
            }
            transferProgress = null
            transferLabel = null
            res.onSuccess { installRes ->
                fileNoticeError = !installRes.success
                fileNotice = if (installRes.success) {
                    context.getString(R.string.scrcpy_files_apk_success)
                } else {
                    context.getString(R.string.scrcpy_files_apk_failed, installRes.output)
                }
            }.onFailure {
                fileNoticeError = true
                fileNotice = context.getString(R.string.scrcpy_files_apk_failed, it.message ?: it.javaClass.simpleName)
            }
        }
    }

    LaunchedEffect(controller) {
        controller.connect(loaded)
    }

    DisposableEffect(controller) {
        onDispose {
            directImeViewRef?.hideSoftKeyboard()
            controller.close()
        }
    }

    // A single consumed tap may open the keyboard. Neither recomposition nor a
    // delayed shell response may steal focus after dismissal, navigation or a modal.
    LaunchedEffect(controller) {
        controller.keyboardAction.collect { action ->
            if (action == null) return@collect
            if (hudExpanded || showAppsSheet || showFileSheet || surfaceViewRef?.hasWindowFocus() != true) {
                controller.cancelInputProbe()
                return@collect
            }
            if (!controller.acceptKeyboardAction(action)) return@collect
            if (action.type == null) closeLocalKeyboard() else {
                directImeViewRef?.useEditorType(action.type)
                localKeyboardOpen = true
            }
        }
    }
    LaunchedEffect(hudExpanded, showAppsSheet, showFileSheet) {
        if (hudExpanded || showAppsSheet || showFileSheet) controller.cancelInputProbe()
    }
    LaunchedEffect(state.localImeTakeover, state.phase) {
        if (localKeyboardOpen && (!state.localImeTakeover || state.phase != ScrcpyConnectionPhase.CONNECTED)) {
            closeLocalKeyboard()
        }
    }

    // A system back gesture can close the IME without reaching BackHandler.
    val ime = WindowInsets.ime
    val nav = WindowInsets.navigationBars
    val density = LocalDensity.current
    LaunchedEffect(controller, localKeyboardOpen, state.phase) {
        if (!localKeyboardOpen) return@LaunchedEffect
        // Reclaiming a remote keyboard can suspend until an ADB worker completes.
        // Keep focus, insets and dismissal bound to the View's main thread across that wait.
        withContext(Dispatchers.Main.immediate) {
            if (state.phase == ScrcpyConnectionPhase.CONNECTED && controller.awaitLocalKeyboard()) {
                if (!localKeyboardOpen) return@withContext
                if (!keyboardHintShown && !controller.remoteKeyboardSuppressed()) {
                    keyboardHintShown = true
                    Toast.makeText(context, R.string.scrcpy_ime_fallback, Toast.LENGTH_SHORT).show()
                }
                directImeViewRef?.showSoftKeyboard()
                val shown = snapshotFlow { ime.getBottom(density) > nav.getBottom(density) }
                if (kotlinx.coroutines.withTimeoutOrNull(3_000L) { shown.first { it } } == true) {
                    shown.first { !it }
                }
            }
            if (localKeyboardOpen) closeLocalKeyboard()
        }
    }

    // Back gesture guard: first press warns, second press within 2s disconnects cleanly
    BackHandler {
        controller.cancelInputProbe()
        if (hudExpanded) {
            hudExpanded = false
            return@BackHandler
        }
        if (localKeyboardOpen) {
            closeLocalKeyboard()
            return@BackHandler
        }
        val now = android.os.SystemClock.elapsedRealtime()
        if (state.phase != ScrcpyConnectionPhase.CONNECTED || !state.hasVideo || (lastBackPressMs != 0L && now - lastBackPressMs < 2_000L)) {
            controller.disconnect()
            onExit()
        } else {
            lastBackPressMs = now
            Toast.makeText(context, context.getString(R.string.scrcpy_back_press_again), Toast.LENGTH_SHORT).show()
        }
    }

    ScrcpySessionFrame(
        typing = localKeyboardOpen,
        focusFraction = state.remoteInputAnchor,
        onViewport = controller::onClientViewportChanged,
        modifier = Modifier.background(CanvasBackdrop),
        dock = {
            if (state.phase == ScrcpyConnectionPhase.CONNECTED) {
                if (localKeyboardOpen) {
                    ScrcpyDirectImeStrip(
                        composingPreview = imeComposingText,
                        localImeTakeover = state.localImeTakeover,
                        onPasteClipboard = { controller.pasteLocalClipboardToRemote() },
                        onSendEnter = { controller.sendTapKey(KeyEvent.KEYCODE_ENTER) },
                        onSwitchToRemoteIme = { updateLocalImeTakeover(false) },
                        onHideKeyboard = { closeLocalKeyboard() },
                    )
                } else {
                    ScrcpyBottomNavBar(
                        keyboardActive = localKeyboardOpen,
                        hudExpanded = hudExpanded,
                        isRecording = state.isRecording,
                        onBackKey = { controller.sendBackOrScreenOn() },
                        onHomeKey = { controller.sendTapKey(KeyEvent.KEYCODE_HOME) },
                        onRecentsKey = { controller.sendTapKey(KeyEvent.KEYCODE_APP_SWITCH) },
                        onToggleKeyboard = { openLocalKeyboard() },
                        onToggleTools = { hudExpanded = !hudExpanded },
                    )
                }
            }
        },
    ) { panModifier ->
        // Invisible 1dp native direct-stream IME bridge (zero popup dialog, native phone typing speed)
        AndroidView(
            modifier = Modifier.size(1.dp),
            factory = { ctx ->
                ScrcpyDirectImeView(ctx).apply {
                    onCommitText = { text -> controller.sendTextOrUnicode(text) }
                    onComposingTextChanged = { preview ->
                        imeComposingText = preview
                        controller.setImeComposing(preview.isNotEmpty())
                    }
                    onDeleteBack = { count ->
                        repeat(count) { controller.sendTapKey(KeyEvent.KEYCODE_DEL) }
                    }
                    onEnterAction = { controller.sendTapKey(KeyEvent.KEYCODE_ENTER) }
                    onDismissed = { if (localKeyboardOpen) closeLocalKeyboard() }
                    directImeViewRef = this
                }
            },
        )

        // Video SurfaceView
        val videoAspect = if (state.videoWidth > 0 && state.videoHeight > 0) {
            state.videoWidth.toFloat() / state.videoHeight.toFloat()
        } else {
            9f / 19.5f
        }
        val containerAspect = if (maxHeight.value > 0f) {
            maxWidth.value / maxHeight.value
        } else {
            9f / 19.5f
        }
        val surfaceModifier = if (scaleMode == ScrcpyDisplayScaleMode.FILL) {
            Modifier.fillMaxSize()
        } else {
            Modifier
                .align(Alignment.Center)
                .aspectRatio(videoAspect, matchHeightConstraintsFirst = containerAspect > videoAspect)
        }

        AndroidView(
            modifier = surfaceModifier.then(panModifier),
            factory = { ctx ->
                createScrcpyVideoSurface(ctx, controller).also { surfaceViewRef = it }
            },
        )

        // Optional FPS / telemetry badge (default OFF)
        if (showStats && state.hasVideo && state.telemetry.width > 0 && state.phase == ScrcpyConnectionPhase.CONNECTED) {
            ScrcpyTelemetryBadge(
                telemetry = state.telemetry,
                modifier = Modifier
                    .align(Alignment.TopStart)
                    .statusBarsPadding()
                    .padding(top = 34.dp, start = 12.dp),
            )
        }

        // Connection / Error overlay
        if (state.phase != ScrcpyConnectionPhase.CONNECTED || !state.hasVideo) {
            ScrcpyConnectionOverlay(
                deviceName = profile.name,
                phase = state.phase,
                errorMessage = state.errorMessage,
                onRetry = { controller.connect(profile) },
                onBack = {
                    controller.disconnect()
                    onExit()
                },
            )
        }

        // Streamlined Tools HUD (floating above persistent bottom bar)
        if (state.phase == ScrcpyConnectionPhase.CONNECTED && !localKeyboardOpen) {
            ScrcpyMagneticHud(
                expanded = hudExpanded,
                onExpandedChange = { hudExpanded = it },
                deviceName = state.deviceName.ifBlank { profile.name },
                isCameraMode = state.isCameraMode,
                isRecording = state.isRecording,
                recordingSeconds = state.recordingSeconds,
                isMuted = state.isMuted,
                displayPowerOn = state.displayPowerOn,
                torchEnabled = state.torchEnabled,
                localImeTakeover = state.localImeTakeover,
                scaleMode = scaleMode,
                showStats = showStats,
                actions = ScrcpyHudActions(
                    onBackKey = { controller.sendBackOrScreenOn() },
                    onHomeKey = { controller.sendTapKey(KeyEvent.KEYCODE_HOME) },
                    onRecentsKey = { controller.sendTapKey(KeyEvent.KEYCODE_APP_SWITCH) },
                    onPowerKey = { controller.sendTapKey(KeyEvent.KEYCODE_POWER) },
                    onQuickSettings = { controller.expandSettings() },
                    onVolumeDown = { controller.sendTapKey(KeyEvent.KEYCODE_VOLUME_DOWN) },
                    onVolumeUp = { controller.sendTapKey(KeyEvent.KEYCODE_VOLUME_UP) },
                    onNotifications = { controller.expandNotifications() },
                    onRefreshVideo = {
                        hudExpanded = false
                        controller.refreshVideo()
                    },
                    onToggleIme = { openLocalKeyboard() },
                    onToggleLocalImeTakeover = { updateLocalImeTakeover(!state.localImeTakeover) },
                    onOpenFiles = {
                        hudExpanded = false
                        showFileSheet = true
                        loadDir(currentDir)
                    },
                    onOpenApps = {
                        hudExpanded = false
                        showAppsSheet = true
                        scope.launch {
                            appsLoading = true
                            controller.listRemoteApps().onSuccess { remoteApps = it }
                            appsLoading = false
                        }
                    },
                    onScreenshot = {
                        val sv = surfaceViewRef ?: return@ScrcpyHudActions
                        scope.launch {
                            ScrcpyScreenshotHelper.captureToGallery(context, sv)
                                .onSuccess { name ->
                                    Toast.makeText(
                                        context,
                                        context.getString(R.string.scrcpy_screenshot_saved, name),
                                        Toast.LENGTH_SHORT,
                                    ).show()
                                }
                        }
                    },
                    onToggleRecord = {
                        val wasRecording = state.isRecording
                        controller.toggleRecording().onSuccess { name ->
                            if (wasRecording && name.isNotBlank()) {
                                Toast.makeText(
                                    context,
                                    context.getString(R.string.scrcpy_recording_saved, name),
                                    Toast.LENGTH_SHORT,
                                ).show()
                            }
                        }
                    },
                    onToggleDisplayPower = { controller.toggleDisplayPower() },
                    onRotate = { controller.rotateDevice() },
                    onToggleMute = { controller.toggleMute() },
                    onToggleScaleMode = {
                        val next = if (scaleMode == ScrcpyDisplayScaleMode.FIT) {
                            ScrcpyDisplayScaleMode.FILL
                        } else {
                            ScrcpyDisplayScaleMode.FIT
                        }
                        scaleMode = next
                        changeProfile { it.copy(displayScaleMode = next) }
                    },
                    onToggleStats = { showStats = !showStats },
                    onDisconnect = {
                        closeLocalKeyboard()
                        controller.disconnect()
                        onExit()
                    },
                    onToggleTorch = { controller.toggleTorch() },
                    onZoomIn = { controller.cameraZoomIn() },
                    onZoomOut = { controller.cameraZoomOut() },
                    onSwitchToScreen = {
                        changeProfile { it.copy(videoSource = ScrcpyVideoSource.DISPLAY) }
                        controller.connect(profile)
                    },
                ),
                modifier = Modifier.fillMaxSize(),
            )
        }
    }

    if (showFileSheet) {
        ScrcpyFileManagerSheet(
            currentPath = currentDir,
            entries = dirEntries,
            loading = dirLoading,
            transferProgress = transferProgress,
            transferLabel = transferLabel,
            statusNotice = fileNotice,
            statusError = fileNoticeError,
            onDismiss = { showFileSheet = false },
            onNavigate = { loadDir(it) },
            onRefresh = { loadDir(currentDir) },
            onUploadClick = { uploadLauncher.launch(arrayOf("*/*")) },
            onInstallApkClick = { apkLauncher.launch(arrayOf("application/vnd.android.package-archive", "*/*")) },
            onCreateFolder = { name ->
                scope.launch {
                    val path = currentDir.trimEnd('/') + "/" + name
                    controller.mkdirRemote(path)
                    loadDir(currentDir)
                }
            },
            onDownloadEntry = { entry ->
                scope.launch {
                    val remotePath = currentDir.trimEnd('/') + "/" + entry.name
                    controller.downloadFile(remotePath, entry.name) {}
                        .onSuccess {
                            fileNoticeError = false
                            fileNotice = context.getString(R.string.scrcpy_files_downloaded, entry.name)
                        }
                        .onFailure {
                            fileNoticeError = true
                            fileNotice = it.message ?: it.javaClass.simpleName
                        }
                }
            },
            onRenameEntry = { entry, newName ->
                scope.launch {
                    val from = currentDir.trimEnd('/') + "/" + entry.name
                    val to = currentDir.trimEnd('/') + "/" + newName
                    controller.renameRemote(from, to)
                    loadDir(currentDir)
                }
            },
            onDeleteEntry = { entry ->
                scope.launch {
                    val path = currentDir.trimEnd('/') + "/" + entry.name
                    controller.deleteRemote(path)
                    loadDir(currentDir)
                }
            },
        )
    }

    if (showAppsSheet) {
        ScrcpyAppLauncherSheet(
            apps = remoteApps,
            loading = appsLoading,
            onDismiss = { showAppsSheet = false },
            onLaunchApp = { app ->
                controller.startApp(app.packageName)
                showAppsSheet = false
            },
        )
    }
}

@Composable
private fun ScrcpyTelemetryBadge(
    telemetry: ScrcpyTelemetry,
    modifier: Modifier = Modifier,
) {
    Surface(
        shape = RoundedCornerShape(14.dp),
        color = Color(0xBB141E22),
        border = BorderStroke(1.dp, Color(0x407DDBC9)),
        modifier = modifier,
    ) {
        val timing = when {
            telemetry.waitingForAckMs > 0 -> "\n" + stringResource(R.string.scrcpy_waiting_ack, telemetry.waitingForAckMs)
            telemetry.controlRttMs > 0 -> "\nRTT " + telemetry.controlRttMs + " ms"
            else -> ""
        }
        Text(
            text = telemetry.fps.toString() + " FPS · " + telemetry.width + "×" + telemetry.height +
                " · " + telemetry.codecName + timing +
                if (telemetry.videoBacklogMs >= 250) "\n" + stringResource(R.string.scrcpy_hud_backlog, telemetry.videoBacklogMs) else "",
            style = MaterialTheme.typography.labelSmall,
            color = Color(0xFF7DDBC9),
            modifier = Modifier.padding(horizontal = 10.dp, vertical = 4.dp),
        )
    }
}

@Composable
private fun ScrcpyConnectionOverlay(
    deviceName: String,
    phase: ScrcpyConnectionPhase,
    errorMessage: String?,
    onRetry: () -> Unit,
    onBack: () -> Unit,
) {
    Box(
        modifier = Modifier
            .fillMaxSize()
            .background(Color(0xD9080C0E)),
        contentAlignment = Alignment.Center,
    ) {
        Surface(
            shape = RoundedCornerShape(24.dp),
            color = MaterialTheme.colorScheme.surfaceContainerLow,
            border = BorderStroke(1.dp, MaterialTheme.colorScheme.outlineVariant.copy(alpha = 0.6f)),
            modifier = Modifier
                .padding(horizontal = 20.dp, vertical = 12.dp)
                .widthIn(max = 380.dp)
                .fillMaxWidth(),
        ) {
            Column(
                modifier = Modifier.verticalScroll(rememberScrollState()).padding(20.dp),
                horizontalAlignment = Alignment.CenterHorizontally,
                verticalArrangement = Arrangement.spacedBy(14.dp),
            ) {
                val isTerminal = phase == ScrcpyConnectionPhase.ERROR || phase == ScrcpyConnectionPhase.DISCONNECTED
                if (!isTerminal) {
                    CircularProgressIndicator(modifier = Modifier.size(32.dp))
                }
                Text(
                    text = deviceName.ifBlank { stringResource(R.string.scrcpy_hosts_title) },
                    style = MaterialTheme.typography.titleMedium, textAlign = TextAlign.Center,
                    maxLines = 2, overflow = TextOverflow.Ellipsis,
                )
                val message = when (phase) {
                    ScrcpyConnectionPhase.CONNECTING_TRANSPORT -> stringResource(R.string.scrcpy_phase_connecting)
                    ScrcpyConnectionPhase.AWAITING_DEVICE_AUTH -> stringResource(R.string.scrcpy_phase_auth)
                    ScrcpyConnectionPhase.DEPLOYING_SERVER -> stringResource(R.string.scrcpy_phase_deploying)
                    ScrcpyConnectionPhase.CONNECTED, ScrcpyConnectionPhase.STARTING_STREAM -> stringResource(R.string.scrcpy_phase_starting)
                    ScrcpyConnectionPhase.DISCONNECTED -> stringResource(R.string.scrcpy_phase_disconnected)
                    ScrcpyConnectionPhase.ERROR -> errorMessage ?: stringResource(R.string.scrcpy_phase_disconnected)
                    else -> stringResource(R.string.scrcpy_phase_connecting)
                }
                Text(text = message, style = MaterialTheme.typography.bodyMedium, textAlign = TextAlign.Center,
                    color = if (isTerminal) MaterialTheme.colorScheme.error else MaterialTheme.colorScheme.onSurfaceVariant)
                Row(horizontalArrangement = Arrangement.spacedBy(10.dp)) {
                    OutlinedButton(onClick = onBack, shape = CircleShape) {
                        Text(stringResource(R.string.scrcpy_cancel))
                    }
                    if (isTerminal) {
                        Button(onClick = onRetry, shape = CircleShape) {
                            Icon(Icons.Default.Refresh, contentDescription = null, modifier = Modifier.size(16.dp))
                            Spacer(Modifier.width(6.dp))
                            Text(stringResource(R.string.scrcpy_retry))
                        }
                    }
                }
            }
        }
    }
}

private fun queryUriNameAndSize(context: android.content.Context, uri: Uri): Pair<String, Long> {
    var name = "upload.bin"
    var size = -1L
    context.contentResolver.query(uri, arrayOf(OpenableColumns.DISPLAY_NAME, OpenableColumns.SIZE), null, null, null)?.use { c ->
        if (c.moveToFirst()) {
            c.getString(0)?.takeIf { it.isNotBlank() }?.let { name = it }
            if (!c.isNull(1)) size = c.getLong(1)
        }
    }
    return name to size
}

/**
 * Deterministic preview/acceptance composable for `ProductUiInstrumentedTest` rendering
 * the exact edge-to-edge `#080C0E` canvas with a simulated Android screen + expanded 3-row frosted HUD.
 */
@Composable
fun ScrcpySessionPreviewScreen(
    deviceName: String,
    hudExpanded: Boolean = true,
    showStats: Boolean = true,
    isRecording: Boolean = true,
    modifier: Modifier = Modifier,
) {
    Column(
        modifier = modifier
            .fillMaxSize()
            .background(CanvasBackdrop),
    ) {
        Box(
            modifier = Modifier
                .weight(1f)
                .fillMaxWidth(),
        ) {
            // Simulated remote Android phone display inside the #080C0E canvas
            Surface(
                shape = RoundedCornerShape(28.dp),
                color = Color(0xFF101B20),
                border = BorderStroke(1.dp, Color(0x337DDBC9)),
                modifier = Modifier
                    .align(Alignment.Center)
                    .padding(start = 24.dp, end = 24.dp, top = 74.dp, bottom = 12.dp)
                    .fillMaxWidth()
                    .aspectRatio(9f / 19f),
            ) {
                Box(
                    modifier = Modifier
                        .fillMaxSize()
                        .background(
                            Brush.verticalGradient(
                                colors = listOf(Color(0xFF13252C), Color(0xFF0C161A), Color(0xFF102026))
                            )
                        )
                        .padding(20.dp),
                ) {
                    Row(
                        modifier = Modifier.fillMaxWidth(),
                        horizontalArrangement = Arrangement.SpaceBetween,
                        verticalAlignment = Alignment.CenterVertically,
                    ) {
                        Text("12:30", style = MaterialTheme.typography.labelLarge, color = Color(0xFFEAF3F5))
                        Row(horizontalArrangement = Arrangement.spacedBy(6.dp), verticalAlignment = Alignment.CenterVertically) {
                            Icon(Icons.Default.Wifi, contentDescription = null, tint = Color(0xFF7DDBC9), modifier = Modifier.size(16.dp))
                            Text("5G · 98%", style = MaterialTheme.typography.labelSmall, color = Color(0xFFBBD0D5))
                        }
                    }
                    Column(
                        modifier = Modifier.align(Alignment.Center),
                        horizontalAlignment = Alignment.CenterHorizontally,
                        verticalArrangement = Arrangement.spacedBy(10.dp),
                    ) {
                        Surface(
                            shape = RoundedCornerShape(22.dp),
                            color = Color(0x287DDBC9),
                            modifier = Modifier.size(64.dp),
                        ) {
                            Box(contentAlignment = Alignment.Center) {
                                Icon(
                                    Icons.Default.Smartphone,
                                    contentDescription = null,
                                    tint = Color(0xFF7DDBC9),
                                    modifier = Modifier.size(34.dp),
                                )
                            }
                        }
                        Text(
                            text = deviceName,
                            style = MaterialTheme.typography.titleMedium,
                            fontWeight = FontWeight.SemiBold,
                            color = Color(0xFFEAF3F5),
                        )
                        Text(
                            text = "Android 13 · 1080 × 2400 · H.264",
                            style = MaterialTheme.typography.bodySmall,
                            color = Color(0xFF9AB4BA),
                        )
                    }
                }
            }

            if (showStats) {
                ScrcpyTelemetryBadge(
                    telemetry = ScrcpyTelemetry(fps = 60, width = 1080, height = 2400, codecName = "H264", controlRttMs = 18),
                    modifier = Modifier
                        .align(Alignment.TopStart)
                        .statusBarsPadding()
                        .padding(top = 34.dp, start = 12.dp),
                )
            }

            ScrcpyMagneticHud(
                expanded = hudExpanded,
                onExpandedChange = {},
                deviceName = deviceName,
                isCameraMode = false,
                isRecording = isRecording,
                recordingSeconds = 42L,
                isMuted = false,
                displayPowerOn = true,
                torchEnabled = false,
                localImeTakeover = true,
                scaleMode = ScrcpyDisplayScaleMode.FIT,
                showStats = showStats,
                actions = ScrcpyHudActions(),
                modifier = Modifier.fillMaxSize(),
            )
        }

        ScrcpyBottomNavBar(
            keyboardActive = false,
            hudExpanded = hudExpanded,
            isRecording = isRecording,
            onBackKey = {},
            onHomeKey = {},
            onRecentsKey = {},
            onToggleKeyboard = {},
            onToggleTools = {},
        )
    }
}

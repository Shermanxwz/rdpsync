package com.rdp.sync.ui.screens

import com.rdp.sync.R
import com.rdp.sync.ui.components.UiMessages
import android.os.Build
import androidx.activity.compose.LocalActivityResultRegistryOwner
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import com.rdp.sync.storage.PhoneStorageAccess
import com.rdp.sync.ui.sharedspace.SharedDriveStatusDialog
import com.rdp.sync.ui.sharedspace.SharedDriveConsentDialog
import com.rdp.sync.ui.sharedspace.SharedSpaceRoute
import com.rdp.sync.network.SharedDriveSource
import com.rdp.sync.network.SharedDriveAttemptGrant
import com.rdp.sync.network.SharedDriveMode
import com.rdp.sync.network.SharedDriveState
import com.rdp.sync.network.SharedDriveStatus
import com.rdp.sync.network.permitsAutomaticActivationRetry
import androidx.compose.ui.window.Dialog
import androidx.compose.ui.window.DialogProperties
import com.rdp.sync.ui.components.ProductNotice
import com.rdp.sync.ui.components.SectionHeading
import androidx.compose.material.icons.filled.VerifiedUser
import androidx.compose.material.icons.filled.WarningAmber
import android.app.Activity
import android.content.ClipData
import android.content.ClipboardManager
import android.content.Context
import android.content.ContextWrapper
import android.content.res.Configuration
import android.view.WindowManager
import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material.icons.filled.Refresh
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.LifecycleEventObserver
import androidx.lifecycle.compose.LocalLifecycleOwner
import com.rdp.sync.storage.RdpAudioMode
import com.rdp.sync.storage.SessionExperiencePrefs
import java.util.concurrent.atomic.AtomicReference
import androidx.activity.compose.BackHandler
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.selection.selectable
import androidx.compose.foundation.selection.toggleable
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.ArrowBack
import androidx.compose.material.icons.filled.ContentPaste
import androidx.compose.material.icons.filled.Keyboard
import androidx.compose.material.icons.filled.MoreVert
import androidx.compose.material.icons.filled.Fullscreen
import androidx.compose.material.icons.filled.FullscreenExit
import androidx.compose.material.icons.filled.ZoomOutMap
import androidx.compose.material.icons.filled.Mouse
import androidx.compose.material.icons.filled.Settings
import androidx.compose.material.icons.filled.Stop
import androidx.compose.material.icons.filled.TouchApp
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.LocalClipboardManager
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.LocalConfiguration
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.AnnotatedString
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.unit.IntSize
import androidx.compose.ui.unit.dp
import androidx.compose.ui.viewinterop.AndroidView
import androidx.compose.ui.window.PopupProperties
import com.rdp.sync.data.Device
import com.rdp.sync.display.HardwareVideoSupport
import com.rdp.sync.display.RdpDecodeGuard
import com.rdp.sync.display.DisplayQuality
import com.rdp.sync.display.ResolutionMode
import com.rdp.sync.display.SessionDisplaySettings
import com.rdp.sync.network.CertificateChallenge
import com.rdp.sync.network.RdpConnector
import com.rdp.sync.security.AndroidCertificatePinStorage
import com.rdp.sync.security.CertificateAttemptGuard
import com.rdp.sync.security.CertificateChallengeSnapshot
import com.rdp.sync.security.CertificateEndpoint
import com.rdp.sync.security.CertificateTrustPolicy
import com.rdp.sync.security.CertificateTrustStore
import com.rdp.sync.security.PendingCertificateTrust
import com.rdp.sync.network.RdpInputDispatcher
import com.rdp.sync.ui.rdp.RdpDesktopView
import com.rdp.sync.ui.rdp.rememberSessionOrientation
import com.rdp.sync.ui.rdp.SessionSystemBars
import com.rdp.sync.ui.rdp.SessionUiDefaults
import com.rdp.sync.ui.rdp.HudDockState
import com.rdp.sync.ui.rdp.MagneticEdgeHud
import com.rdp.sync.ui.rdp.SessionImeQuickBar
import com.rdp.sync.ui.rdp.SessionViewportLayout
import com.rdp.sync.ui.rdp.rememberHudDockState
import com.rdp.sync.transfer.TransferController
import com.rdp.sync.ui.transfer.FileTransferDirection
import com.rdp.sync.ui.transfer.SessionFileTransferUi
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.NonCancellable
import kotlinx.coroutines.delay
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import java.util.UUID
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.withContext

// Prevent a canceled screen's asynchronous teardown from disconnecting its successor.
private val sessionOwnership = Mutex()

@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun RdpConnectionScreen(device: Device, initialSharedDriveMode: SharedDriveMode = SharedDriveMode.OFF, onBack: () -> Unit) {
    val context = LocalContext.current
    // Configuration orientation is stable while the IME animates; viewport height is not.
    val configuration = LocalConfiguration.current
    val landscape = configuration.orientation == Configuration.ORIENTATION_LANDSCAPE
    val wideLandscapeToolbar = configuration.screenWidthDp >= 520
    val preferences = remember(context) { context.getSharedPreferences("session_preferences", Context.MODE_PRIVATE) }
    var fullscreen by remember(preferences) { mutableStateOf(SessionExperiencePrefs.isRdpFullscreenEnabled(context)) }
    fun setDisplayFullscreen(enabled: Boolean) {
        fullscreen = enabled
        SessionExperiencePrefs.setRdpFullscreenEnabled(context, enabled)
    }
    SessionSystemBars(fullscreen)
    val rotateScreen = rememberSessionOrientation(device.id)
    var expandedLandscapeTools by remember(device.id) { mutableStateOf(false) }
    val compactLandscape = landscape && !expandedLandscapeTools
    val hudDockState = rememberHudDockState(preferences)
    var localDesktopSize by remember(device.id) { mutableStateOf(IntSize.Zero) }
    var peerIsUnix by remember(device.id) { mutableStateOf(false) }
    LaunchedEffect(preferences) {
        if (preferences.contains("linux_ime_mode")) {
            preferences.edit().remove("linux_ime_mode").apply()
        }
    }
    var settings by remember { mutableStateOf(SessionUiDefaults.displaySettings(
        preferences.getString("display_quality", null), preferences.getString("resolution_mode", null),
        preferences.getBoolean("adaptive_quality", false),
        preferences.getBoolean("hardware_decode", false)
    )) }
    var clipboardSyncEnabled by remember(preferences) {
        mutableStateOf(SessionExperiencePrefs.isClipboardSyncEnabled(context))
    }
    var audioMode by remember(preferences) {
        mutableStateOf(SessionExperiencePrefs.getAudioMode(context))
    }
    // A temporary trackpad toggle never overrides touch-first on the next session.
    var pointerMode by remember(device.id) { mutableStateOf(SessionUiDefaults.POINTER_MODE) }
    var attempt by remember(device.id) { mutableIntStateOf(0) }
    val endpoint = remember(device.id, device.host, device.port, device.rdpServerName) {
        CertificateEndpoint.of(device.id, device.host, device.port, device.rdpServerName)
    }
    // Static CLIPRDR is opt-in for this route only. Protocol activation grants no
    // access to phone files; every picker, publication and receive is still explicit.
    var fileTransferEnabled by remember(endpoint) { mutableStateOf(false) }
    // Ephemeral consent only: never persisted in the profile or restored from a route argument.
    var sharedDriveMode by remember(endpoint) { mutableStateOf(initialSharedDriveMode) }
    var driveSource by remember(endpoint) { mutableStateOf(
        if (initialSharedDriveMode == SharedDriveMode.OFF) SharedDriveSource.APP_SPACE else SharedDriveSource.PHONE_STORAGE
    ) }
    var showSharedSpace by remember(endpoint) { mutableStateOf(false) }
    var showPhoneConsent by remember(endpoint) { mutableStateOf(false) }
    var showSpaceConsent by remember(endpoint) { mutableStateOf(false) }
    var showDriveStatus by remember(endpoint) { mutableStateOf(false) }
    var sharedDriveState by remember(endpoint, attempt) { mutableStateOf(SharedDriveState(
        mode = sharedDriveMode, status = if (sharedDriveMode == SharedDriveMode.OFF) SharedDriveStatus.OFF else SharedDriveStatus.REQUESTED)) }
    var driveActionError by remember(endpoint, attempt) { mutableStateOf("") }
    var driveActionBusy by remember(endpoint, attempt) { mutableStateOf(false) }
    var showFileEnable by remember(endpoint) { mutableStateOf(false) }
    var showFileTransfer by remember(endpoint) { mutableStateOf(false) }
    var fileDirection by remember(endpoint) { mutableStateOf(FileTransferDirection.SEND) }
    val attemptDriveGrant = remember(endpoint, attempt) { SharedDriveAttemptGrant(sharedDriveMode) }
    val credentialsUnavailable = device.credentialUnavailable
    val attemptNonce = remember(endpoint, attempt, credentialsUnavailable) { UUID.randomUUID().toString() }
    val trustGuard = remember(endpoint, attempt, credentialsUnavailable) { CertificateAttemptGuard() }
    val trustStore = remember(context.applicationContext) { CertificateTrustStore(AndroidCertificatePinStorage(context.applicationContext)) }
    var pendingTrust by remember(endpoint, attempt, credentialsUnavailable) { mutableStateOf<PendingCertificateTrust?>(null) }
    var dismissedCertificateGeneration by remember(endpoint, attempt, credentialsUnavailable) { mutableLongStateOf(-1L) }
    var savingTrust by remember(endpoint, attempt, credentialsUnavailable) { mutableStateOf(false) }
    var trustError by remember(endpoint, attempt, credentialsUnavailable) { mutableStateOf("") }
    val uiScope = rememberCoroutineScope()
    var status by remember(endpoint, attempt, credentialsUnavailable) { mutableStateOf(context.getString(R.string.measuring_screen)) }
    var isConnected by remember(endpoint, attempt, credentialsUnavailable) { mutableStateOf(false) }
    var hadConnected by remember(endpoint, attempt, credentialsUnavailable) { mutableStateOf(false) }
    var connecting by remember(endpoint, attempt, credentialsUnavailable) { mutableStateOf(true) }
    var viewportSize by remember(device.id) { mutableStateOf(IntSize.Zero) }
    var inputWarning by remember(endpoint, attempt, credentialsUnavailable) { mutableStateOf("") }
    var sessionSoftwareOnly by remember(endpoint) { mutableStateOf(false) }
    var displaySummary by remember(endpoint, attempt, credentialsUnavailable) { mutableStateOf("") }
    var adaptiveReason by remember(endpoint, attempt, credentialsUnavailable) { mutableStateOf(context.getString(R.string.waiting_measurement)) }
    var reconnectRequired by remember(endpoint, attempt, credentialsUnavailable) { mutableStateOf(false) }
    var showSettings by remember { mutableStateOf(false) }
    var showPaste by remember { mutableStateOf(false) }
    var showDiagnostics by remember { mutableStateOf(false) }
    var diagnostics by remember { mutableStateOf("") }
    var showReconnect by remember { mutableStateOf(false) }
    var desktopView by remember(endpoint, attempt, credentialsUnavailable) { mutableStateOf<RdpDesktopView?>(null) }
    var transferController by remember(endpoint, attempt, credentialsUnavailable) { mutableStateOf<TransferController?>(null) }
    var transferSetupError by remember(endpoint, attempt, credentialsUnavailable) { mutableStateOf("") }
    val clipboard = LocalClipboardManager.current
    val density = LocalDensity.current
    val imeVisible = WindowInsets.ime.getBottom(density) > 0
    val latestSettings by rememberUpdatedState(settings)
    val input = remember(endpoint, attempt, credentialsUnavailable) { RdpInputDispatcher(
        touchSender = RdpConnector::sendTouchEvent,
        wheelSender = RdpConnector::sendWheelEvent,
        hwheelSender = RdpConnector::sendHWheelEvent,
        pointerSender = RdpConnector::sendPointerEvent,
        mouseButtonSender = RdpConnector::sendMouseButton,
        keySender = RdpConnector::sendKeyEvent,
        textSender = RdpConnector::sendTextInput
    ) }

    LaunchedEffect(settings) { RdpConnector.configureDisplay(settings) }
    LaunchedEffect(endpoint, attempt, credentialsUnavailable) {
        val connectionFileTransferEnabled = fileTransferEnabled
        val connectionSharedDriveMode = sharedDriveMode
        val connectionSource = driveSource
        if (credentialsUnavailable) {
            status = if (device.passwordFormat == 2) context.getString(R.string.connect_missing_password)
                else context.getString(R.string.connect_locked_password)
            connecting = false
            return@LaunchedEffect
        }
        val connectionEndpoint = endpoint
        if (connectionEndpoint == null) {
            status = context.getString(R.string.connect_invalid_endpoint)
            connecting = false
            return@LaunchedEffect
        }
        while (viewportSize.width <= 0 || viewportSize.height <= 0) delay(50)
        sessionOwnership.withLock {
            try {
                RdpConnector.configureDisplay(latestSettings)
                val size = RdpConnector.resolveDisplay(viewportSize.width, viewportSize.height, device.width, device.height)
                status = context.getString(R.string.connecting_size, size.width, size.height)
                val expectedFingerprint = withContext(Dispatchers.IO) { trustStore.fingerprint(connectionEndpoint) }
                val connectionUsername = device.username
                val connectionPassword = device.password
                val connectionDomain = device.domain
                val requestedHardware = latestSettings.hardwareDecode
                if (requestedHardware && !sessionSoftwareOnly && !withContext(Dispatchers.IO) {
                        HardwareVideoSupport.supportsAvc(size.width, size.height)
                    }) sessionSoftwareOnly = true
                val initialHardwareDecode = requestedHardware && !sessionSoftwareOnly
                val decoderGuard = RdpDecodeGuard()
                val connectionClipboardSync = SessionExperiencePrefs.isClipboardSyncEnabled(context)
                val connectionAudioMode = SessionExperiencePrefs.getAudioMode(context)
                val connectionMicEnabled = SessionExperiencePrefs.shouldEnableMicOnConnect(context)
                val connectionCameraEnabled = SessionExperiencePrefs.shouldEnableCameraOnConnect(context)
                val connectionAdminSession = device.adminSession
                suspend fun connect(touch: Boolean, compatibility: Boolean, hwDecode: Boolean = initialHardwareDecode) = withContext(Dispatchers.IO) {
                    attemptDriveGrant.connect { grantedMode ->
                        val connected = RdpConnector.connectDevice(
                            connectionEndpoint.host, connectionEndpoint.port, connectionUsername, connectionPassword,
                            connectionDomain, connectionEndpoint.effectiveServerName, size.width, size.height,
                            touch, compatibility, expectedFingerprint.orEmpty(),
                            fileTransferEnabled = connectionFileTransferEnabled,
                            sharedDriveMode = grantedMode,
                            driveSource = connectionSource,
                            hardwareDecode = hwDecode && !compatibility,
                            clipboardSyncEnabled = connectionClipboardSync,
                            audioMode = connectionAudioMode.code,
                            micEnabled = connectionMicEnabled,
                            cameraEnabled = connectionCameraEnabled,
                            adminSession = connectionAdminSession
                        )
                        connected to RdpConnector.sessionGeneration()
                    }
                }
                if (!connect(true, false, initialHardwareDecode)) {
                    status = withContext(Dispatchers.IO) { RdpConnector.getStatus() }
                    connecting = false
                    // A rejected TLS handshake may carry a certificate challenge.
                    // Keep its generation alive until an explicit decision/retry.
                }
                var compatibilityRetried = false
                var needsSoftwareReconnect = false
                var previouslyConnected = false
                var transferSetupTried = false
                // Cancellation is terminal for this attempt. A late read must never
                // overwrite the cancellation message or resurrect the rejected session.
                while (isActive && trustGuard.isActive()) {
                    val snapshot = withContext(Dispatchers.IO) { Triple(RdpConnector.getStatus(), RdpConnector.isConnected(), RdpConnector.certificateChallenge()) }
                    if (!trustGuard.isActive()) break
                    status = snapshot.first
                    if (input.overloadCount > 0) inputWarning = context.getString(R.string.input_busy)
                    if (input.failedTextSends > 0) inputWarning = context.getString(R.string.text_interrupted)
                    isConnected = snapshot.second
                    sharedDriveState = withContext(Dispatchers.IO) { RdpConnector.sharedDriveState() }
                    if (!trustGuard.isActive()) break
                    val challenge = snapshot.third
                    if (challenge != null) {
                        connecting = false
                        val proposal = CertificateTrustPolicy.propose(connectionEndpoint, attemptNonce, challenge.snapshot(), expectedFingerprint)
                        if (proposal == null) status = context.getString(R.string.certificate_mismatch)
                        else if (pendingTrust == null && challenge.generation != dismissedCertificateGeneration && trustGuard.isActive()) pendingTrust = proposal
                    }
                    if (isConnected) {
                        previouslyConnected = true
                        hadConnected = true
                        connecting = false
                        peerIsUnix = withContext(Dispatchers.IO) { RdpConnector.isPeerUnix() }
                        val display = withContext(Dispatchers.IO) {
                            RdpConnector.updateDisplay(viewportSize.width, viewportSize.height, device.width, device.height)
                        }
                        displaySummary = if (sessionSoftwareOnly && !needsSoftwareReconnect && latestSettings.hardwareDecode)
                            display.summary + " · " + context.getString(R.string.session_software_decode) else display.summary
                        adaptiveReason = display.adaptiveReason
                        reconnectRequired = display.reconnectRequired || needsSoftwareReconnect || latestSettings.hardwareDecode != requestedHardware
                        if (connectionFileTransferEnabled && !transferSetupTried) {
                            transferSetupTried = true
                            try {
                                // Assign inside IO so cancellation on returning to the UI
                                // cannot orphan a private staging root before finally closes it.
                                withContext(Dispatchers.IO) {
                                    transferController = TransferController.create(context.applicationContext,
                                        RdpConnector.sessionGeneration(), attemptNonce)
                                }
                            } catch (cancelled: CancellationException) { throw cancelled }
                            catch (_: Exception) { transferSetupError = context.getString(R.string.transfer_init_error) }
                        }
                        try { transferController?.refreshCapability() }
                        catch (cancelled: CancellationException) { throw cancelled }
                        catch (_: Exception) {
                            transferController?.close()
                            transferController = null
                            transferSetupError = context.getString(R.string.transfer_check_error)
                        }
                    } else {
                        transferController?.close()
                        transferController = null
                        if (previouslyConnected || status.contains("失败")) connecting = false
                    }
                    if (challenge == null && initialHardwareDecode && !compatibilityRetried && !sessionSoftwareOnly &&
                        decoderGuard.needsSoftware(android.os.SystemClock.elapsedRealtime(),
                            withContext(Dispatchers.IO) { RdpConnector.decoderTelemetry() }, isConnected)) {
                        if (!isActive || !trustGuard.isActive()) break
                        // Scope fallback to this endpoint on this screen. Never change another host's settings.
                        sessionSoftwareOnly = true
                        if (permitsAutomaticActivationRetry(connectionSharedDriveMode)) {
                            connecting = true
                            isConnected = false
                            transferController?.close()
                            transferController = null
                            transferSetupTried = false
                            withContext(Dispatchers.IO) { RdpConnector.disconnect() }
                            if (!isActive || !trustGuard.isActive()) break
                            if (!connect(true, false, false)) connecting = false
                        } else {
                            connecting = false
                            status = context.getString(R.string.drive_compatibility_manual)
                            needsSoftwareReconnect = true
                            reconnectRequired = true
                        }
                        delay(1000)
                        continue
                    }
                    // Retain the existing, narrowly scoped RDPEI activation compatibility retry.
                    if (challenge == null && !isConnected && !previouslyConnected && !compatibilityRetried &&
                        (status.contains("0x0002001c", ignoreCase = true) || status.contains("Timeout waiting for activation", ignoreCase = true))) {
                        if (permitsAutomaticActivationRetry(connectionSharedDriveMode)) {
                            compatibilityRetried = true
                            status = context.getString(R.string.touch_compat_retry)
                            withContext(Dispatchers.IO) { RdpConnector.disconnect() }
                            connect(false, true, false)
                        } else {
                            // Reusing a captured grant here could resurrect drive access after a
                            // concurrent Stop sharing. No automatic new drive-enabled generation.
                            connecting = false
                            status = context.getString(R.string.drive_compatibility_manual)
                        }
                    }
                    delay(1000)
                }
            } finally {
                // Cancellation of the Compose scope must not cancel key releases/disconnect.
                attemptDriveGrant.requestRevocation()
                withContext(NonCancellable + Dispatchers.IO) {
                    attemptDriveGrant.revoke(RdpConnector::revokeSharedDrive)
                    transferController?.close()
                    transferController = null
                    input.shutdownAndJoin()
                    RdpConnector.disconnect()
                }
            }
        }
    }
    DisposableEffect(input, trustGuard, attemptDriveGrant) { onDispose { attemptDriveGrant.requestRevocation(); trustGuard.invalidate(); input.shutdown() } }

    // Keep screen awake strictly while an RDP session is actively connected.
    DisposableEffect(isConnected, context) {
        val window = context.findRdpActivity()?.window
        if (isConnected) window?.addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
        else window?.clearFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
        onDispose {
            window?.clearFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
        }
    }

    // Bidirectional Android <-> Windows text clipboard sync with loopback guard (512 KB cap).
    val lastSyncedClipboardText = remember(endpoint, attempt) { AtomicReference<String?>(null) }
    val lifecycleOwner = LocalLifecycleOwner.current
    DisposableEffect(isConnected, clipboardSyncEnabled, endpoint, attempt, lifecycleOwner) {
        if (!isConnected || !clipboardSyncEnabled) {
            onDispose {}
        } else {
            val systemClipboard = context.getSystemService(Context.CLIPBOARD_SERVICE) as? ClipboardManager
            fun pushLocalClipboard() {
                val clip = runCatching { systemClipboard?.primaryClip }.getOrNull() ?: return
                if (clip.itemCount <= 0) return
                val text = runCatching { clip.getItemAt(0).coerceToText(context)?.toString() }.getOrNull()
                if (text.isNullOrEmpty()) return
                if (text == lastSyncedClipboardText.get()) return
                lastSyncedClipboardText.set(text)
                uiScope.launch(Dispatchers.IO) { RdpConnector.offerClipboardText(text) }
            }
            val clipListener = ClipboardManager.OnPrimaryClipChangedListener { pushLocalClipboard() }
            val lifecycleObserver = LifecycleEventObserver { _, event ->
                if (event == Lifecycle.Event.ON_RESUME) pushLocalClipboard()
            }
            systemClipboard?.addPrimaryClipChangedListener(clipListener)
            lifecycleOwner.lifecycle.addObserver(lifecycleObserver)
            pushLocalClipboard()
            onDispose {
                systemClipboard?.removePrimaryClipChangedListener(clipListener)
                lifecycleOwner.lifecycle.removeObserver(lifecycleObserver)
            }
        }
    }
    LaunchedEffect(isConnected, clipboardSyncEnabled, endpoint, attempt) {
        if (!isConnected || !clipboardSyncEnabled) return@LaunchedEffect
        val systemClipboard = context.getSystemService(Context.CLIPBOARD_SERVICE) as? ClipboardManager
        while (isActive && isConnected && clipboardSyncEnabled) {
            val remoteText = withContext(Dispatchers.IO) { RdpConnector.pollRemoteClipboardText() }
            if (!remoteText.isNullOrEmpty() && remoteText != lastSyncedClipboardText.get()) {
                lastSyncedClipboardText.set(remoteText)
                runCatching {
                    systemClipboard?.setPrimaryClip(ClipData.newPlainText("RDPSync", remoteText))
                }
            }
            delay(350)
        }
    }

    fun saveSettings(value: SessionDisplaySettings) {
        val hwChanged = value.hardwareDecode != settings.hardwareDecode
        if (hwChanged) sessionSoftwareOnly = false
        settings = value
        preferences.edit().putString("display_quality", value.quality.name)
            .putString("resolution_mode", value.resolution.name)
            .putBoolean("adaptive_quality", value.adaptive)
            .putBoolean("hardware_decode", value.hardwareDecode).apply()
        if (hwChanged && isConnected) reconnectRequired = true
    }
    fun reconnect() {
        transferController?.close()
        transferController = null
        trustGuard.invalidate()
        pendingTrust = null
        desktopView?.hideKeyboard()
        input.shutdown()
        isConnected = false
        attempt++
    }
    val registryOwner = LocalActivityResultRegistryOwner.current
    val legacyDrivePermLauncher = if (registryOwner != null) {
        rememberLauncherForActivityResult(
            contract = ActivityResultContracts.RequestMultiplePermissions()
        ) { _ ->
            if (PhoneStorageAccess.hasAllFilesAccess(context)) {
                driveSource = SharedDriveSource.PHONE_STORAGE
                showDriveStatus = false
                sharedDriveMode = SharedDriveMode.READ_WRITE
                reconnect()
            } else {
                driveActionError = context.getString(R.string.phone_storage_permission_needed)
            }
        }
    } else null

    fun exitSession() {
        attemptDriveGrant.requestRevocation()
        transferController?.close()
        transferController = null
        trustGuard.invalidate()
        pendingTrust = null
        input.shutdown()
        onBack()
    }
    fun openFiles(direction: FileTransferDirection) {
        desktopView?.hideKeyboard()
        fileDirection = direction
        if (fileTransferEnabled) showFileTransfer = true else showFileEnable = true
    }

    fun openSharedSpace() {
        desktopView?.hideKeyboard()
        input.releasePressedInputs()
        showSharedSpace = true
    }
    fun openSharedDrive() {
        desktopView?.hideKeyboard()
        input.releasePressedInputs()
        driveActionError = ""
        showDriveStatus = true
    }
    fun revokeSharedDrive() {
        if (driveActionBusy) return
        driveActionBusy = true
        driveActionError = ""
        attemptDriveGrant.requestRevocation() // Nonblocking even while connect is publishing its generation.
        sharedDriveMode = SharedDriveMode.OFF
        uiScope.launch {
            val stopped = withContext(Dispatchers.IO) { attemptDriveGrant.revoke(RdpConnector::revokeSharedDrive) }
            if (trustGuard.isActive()) {
                sharedDriveState = withContext(Dispatchers.IO) { RdpConnector.sharedDriveState() }
                driveActionBusy = false
                if (!stopped) driveActionError = context.getString(R.string.drive_stop_failed)
            }
        }
    }
    fun dismissCertificate() {
        attemptDriveGrant.requestRevocation()
        sharedDriveMode = SharedDriveMode.OFF
        dismissedCertificateGeneration = pendingTrust?.challenge?.generation ?: -1L
        trustGuard.invalidate()
        pendingTrust = null
        status = context.getString(R.string.trust_cancelled)
        connecting = false
    }

    SessionViewportLayout(
        fullscreen = fullscreen,
        floatingHudAlways = true,
        hudDockState = hudDockState,
        onLocalDesktopSize = { localDesktopSize = it },
        onLogicalViewport = {
            if (it.width > 0 && it.height > 0) {
                viewportSize = it
                desktopView?.setLogicalViewport(it.width, it.height)
            }
        },
        header = {
            if (!compactLandscape) TopAppBar(
                windowInsets = WindowInsets(0, 0, 0, 0),
                title = { Column { Text(device.name, maxLines = 1); Text(if (isConnected) context.getString(R.string.connected) else UiMessages.text(context, status), style = MaterialTheme.typography.labelSmall, maxLines = 1) } },
                navigationIcon = { IconButton(onClick = ::exitSession) { Icon(Icons.AutoMirrored.Filled.ArrowBack, context.getString(R.string.back)) } },
                actions = {
                    IconButton(onClick = { fullscreen = true }) { Icon(Icons.Default.Fullscreen, context.getString(R.string.fullscreen)) }
                    if (landscape) IconButton(onClick = { expandedLandscapeTools = false }) { Icon(Icons.Default.Fullscreen, context.getString(R.string.collapse_tools)) }
                    IconButton(onClick = { showSettings = true }) { Icon(Icons.Default.Settings, context.getString(R.string.display_settings)) }
                    IconButton(onClick = ::exitSession) { Icon(Icons.Default.Stop, context.getString(R.string.disconnect)) }
                }
            )
        },
        desktop = {
            Box(Modifier.fillMaxSize().background(Color(0xFF020617)), contentAlignment = Alignment.Center) {
                if (isConnected) {
                    AndroidView(
                        factory = { RdpDesktopView(it, input).also { view ->
                            desktopView = view
                            view.setPointerMode(pointerMode)
                            view.setFullscreenGestureExclusion(fullscreen)
                            view.setLogicalViewport(viewportSize.width, viewportSize.height)
                        } },
                        update = {
                            it.setPointerMode(pointerMode)
                            it.setFullscreenGestureExclusion(fullscreen)
                            it.setLogicalViewport(viewportSize.width, viewportSize.height)
                        },
                        modifier = Modifier.fillMaxSize()
                    )
                } else {
                    Column(Modifier.padding(20.dp), horizontalAlignment = Alignment.CenterHorizontally) {
                        if (connecting) CircularProgressIndicator()
                        Spacer(Modifier.height(12.dp))
                        Text(UiMessages.text(context, status), color = Color.White, textAlign = TextAlign.Center)
                        Spacer(Modifier.height(12.dp))
                        Button(onClick = { reconnect() }) { Text(context.getString(R.string.reconnect)) }
                        TextButton(onClick = { diagnostics = RdpConnector.getDiag().ifBlank { context.getString(R.string.no_diagnostics) }; showDiagnostics = true }) { Text(context.getString(R.string.view_diagnostics)) }
                    }
                    if (!connecting && !credentialsUnavailable && (hadConnected || status.contains("失败") || status.contains("断开"))) {
                        Surface(
                            onClick = { reconnect() },
                            shape = RoundedCornerShape(14.dp),
                            color = Color(0xE60F172A),
                            border = BorderStroke(1.dp, Color(0xFF334155)),
                            modifier = Modifier
                                .align(Alignment.TopCenter)
                                .statusBarsPadding()
                                .padding(horizontal = 14.dp, vertical = 10.dp)
                        ) {
                            Row(
                                Modifier.padding(horizontal = 14.dp, vertical = 10.dp),
                                verticalAlignment = Alignment.CenterVertically,
                                horizontalArrangement = Arrangement.spacedBy(8.dp)
                            ) {
                                Icon(Icons.Default.Refresh, contentDescription = null, tint = Color(0xFF38BDF8), modifier = Modifier.size(18.dp))
                                Text(
                                    text = context.getString(R.string.rdp_disconnected_banner),
                                    color = Color(0xFFF8FAFC),
                                    style = MaterialTheme.typography.labelLarge
                                )
                            }
                        }
                    }
                }
            }
        },
        toolbar = {
            Surface(tonalElevation = 6.dp) {
                if (compactLandscape) Column(Modifier.fillMaxWidth()) {
                    // Reserve only 56dp for tools, not a header plus static hints.
                    // Telemetry text never changes this geometry.
                    Row(Modifier.fillMaxWidth().height(56.dp).padding(horizontal = 8.dp),
                        horizontalArrangement = Arrangement.SpaceEvenly, verticalAlignment = Alignment.CenterVertically) {
                        IconButton(onClick = ::exitSession) { Icon(Icons.Default.Stop, context.getString(R.string.disconnect)) }
                        if (wideLandscapeToolbar) Column(Modifier.weight(1f)) {
                            Text(device.name, style = MaterialTheme.typography.labelMedium, maxLines = 1)
                            Text(when {
                                inputWarning.isNotBlank() -> context.getString(R.string.input_warning)
                                reconnectRequired -> context.getString(R.string.display_reconnect_required)
                                isConnected -> context.getString(R.string.connected)
                                else -> UiMessages.text(context, status)
                            }, style = MaterialTheme.typography.labelSmall, maxLines = 1,
                                color = if (inputWarning.isNotBlank()) MaterialTheme.colorScheme.error else LocalContentColor.current)
                        }
                        IconButton(onClick = { pointerMode = !pointerMode }, enabled = isConnected) {
                            Icon(if (pointerMode) Icons.Default.Mouse else Icons.Default.TouchApp, if (pointerMode) context.getString(R.string.direct_touch) else context.getString(R.string.trackpad))
                        }
                        IconButton(onClick = { if (imeVisible) desktopView?.hideKeyboard() else desktopView?.showKeyboard() }, enabled = isConnected) { Icon(Icons.Default.Keyboard, context.getString(R.string.toggle_keyboard)) }
                        if (wideLandscapeToolbar) {
                            IconButton(onClick = { showPaste = true }, enabled = isConnected) { Icon(Icons.Default.ContentPaste, context.getString(R.string.send_text)) }
                            IconButton(onClick = { desktopView?.resetZoom() }, enabled = isConnected) { Icon(Icons.Default.ZoomOutMap, context.getString(R.string.reset_view)) }
                        }
                        IconButton(onClick = { showSettings = true }) { Icon(Icons.Default.Settings, context.getString(R.string.display_settings)) }
                        IconButton(onClick = { fullscreen = true }) { Icon(Icons.Default.Fullscreen, context.getString(R.string.fullscreen)) }
                        IconButton(onClick = { expandedLandscapeTools = true }) { Icon(Icons.Default.FullscreenExit, context.getString(R.string.expand_tools)) }
                    }
                } else {
                    Column(Modifier.fillMaxWidth().padding(horizontal = 8.dp, vertical = 4.dp)) {
                        Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.SpaceEvenly, verticalAlignment = Alignment.CenterVertically) {
                            IconButton(onClick = { pointerMode = !pointerMode }, enabled = isConnected) {
                                Icon(if (pointerMode) Icons.Default.Mouse else Icons.Default.TouchApp, if (pointerMode) context.getString(R.string.direct_touch) else context.getString(R.string.trackpad))
                            }
                            IconButton(onClick = { if (imeVisible) desktopView?.hideKeyboard() else desktopView?.showKeyboard() }, enabled = isConnected) { Icon(Icons.Default.Keyboard, context.getString(R.string.toggle_keyboard)) }
                            IconButton(onClick = { showPaste = true }, enabled = isConnected) { Icon(Icons.Default.ContentPaste, context.getString(R.string.send_text)) }
                            TextButton(onClick = { desktopView?.resetZoom() }, enabled = isConnected) { Text(context.getString(R.string.reset_view)) }
                            TextButton(onClick = { showSettings = true }) { Text(context.getString(R.string.quality_short)) }
                        }
                        Text(if (pointerMode) context.getString(R.string.trackpad_hint) else context.getString(R.string.touch_hint), style = MaterialTheme.typography.labelSmall, minLines = 2, maxLines = 2, modifier = Modifier.fillMaxWidth(), textAlign = TextAlign.Center)
                        // Always reserve exactly two text lines. Status wrapping must not
                        // change our viewport and trigger a resize/ack/resize feedback loop.
                        Text(
                            text = UiMessages.text(context, inputWarning).ifBlank { if (reconnectRequired) context.getString(R.string.display_reconnect_summary, UiMessages.text(context, displaySummary)) else UiMessages.text(context, displaySummary).ifBlank { context.getString(R.string.waiting_display) } },
                            style = MaterialTheme.typography.labelSmall,
                            color = if (inputWarning.isNotBlank()) MaterialTheme.colorScheme.error else MaterialTheme.colorScheme.onSurface,
                            minLines = 2, maxLines = 2,
                            modifier = Modifier.fillMaxWidth().clickable(enabled = reconnectRequired) { showReconnect = true }
                        )
                    }
                }
            }
        },
        imeQuickBar = {
            SessionImeQuickBar(
                visible = imeVisible && isConnected,
                input = input,
                onHideKeyboard = { desktopView?.hideKeyboard() }
            )
        },
        imeControls = {
            MagneticEdgeHud(
                dockState = hudDockState,
                viewportWidthPx = localDesktopSize.width.takeIf { it > 0 } ?: viewportSize.width,
                viewportHeightPx = localDesktopSize.height.takeIf { it > 0 } ?: viewportSize.height,
                input = input,
                deviceName = device.name,
                peerIsUnix = peerIsUnix,
                fullscreen = fullscreen,
                imeVisible = imeVisible,
                pointerMode = pointerMode,
                connected = isConnected,
                onKeyboard = { if (imeVisible) desktopView?.hideKeyboard() else desktopView?.showKeyboard() },
                onPointerMode = { pointerMode = !pointerMode },
                onSettings = { showSettings = true },
                onPaste = { showPaste = true },
                onResetZoom = { desktopView?.resetZoom() },
                onExit = ::exitSession,
                onSharedDrive = ::openSharedDrive,
                onRotateScreen = rotateScreen,
                onToggleFullscreen = { setDisplayFullscreen(!fullscreen) }
            )
        }
    )
    if (showSharedSpace) Dialog(onDismissRequest = { showSharedSpace = false },
        properties = DialogProperties(usePlatformDefaultWidth = false, decorFitsSystemWindows = false)) {
        Surface(Modifier.fillMaxSize(), color = MaterialTheme.colorScheme.background) {
            SharedSpaceRoute(onBack = { showSharedSpace = false })
        }
    }
    if (showPhoneConsent) AlertDialog(
        onDismissRequest = { showPhoneConsent = false },
        title = { Text(context.getString(R.string.phone_drive_consent_title)) },
        text = {
            Column(Modifier.verticalScroll(rememberScrollState()), verticalArrangement = Arrangement.spacedBy(12.dp)) {
                Text(device.name + " · " + device.host + ":" + device.port)
                Text(context.getString(R.string.phone_drive_consent_scope))
                ProductNotice(context.getString(R.string.phone_drive_write_warning), error = true)
                ProductNotice(context.getString(R.string.drive_reconnect_warning))
            }
        },
        confirmButton = { TextButton(onClick = {
            showPhoneConsent = false
            if (PhoneStorageAccess.hasAllFilesAccess(context)) {
                driveSource = SharedDriveSource.PHONE_STORAGE
                sharedDriveMode = SharedDriveMode.READ_WRITE
                reconnect()
            } else {
                showDriveStatus = true
                driveActionError = context.getString(R.string.phone_storage_permission_needed)
                if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) PhoneStorageAccess.openManageAllFilesSettings(context)
                else legacyDrivePermLauncher?.launch(PhoneStorageAccess.legacyPermissions())
            }
        }) { Text(context.getString(R.string.phone_drive_confirm)) } },
        dismissButton = { TextButton(onClick = { showPhoneConsent = false }) { Text(context.getString(R.string.cancel)) } }
    )
    if (showSpaceConsent) SharedDriveConsentDialog(
        serverLabel = device.name + " · " + device.host + ":" + device.port,
        onConfirm = { readOnly ->
            showSpaceConsent = false
            driveSource = SharedDriveSource.APP_SPACE
            sharedDriveMode = if (readOnly) SharedDriveMode.READ_ONLY else SharedDriveMode.READ_WRITE
            reconnect()
        }, onDismiss = { showSpaceConsent = false })
    if (showDriveStatus) SharedDriveStatusDialog(
        state = sharedDriveState,
        onStopSharing = ::revokeSharedDrive,
        phoneStorage = driveSource == SharedDriveSource.PHONE_STORAGE,
        onReconnect = { showDriveStatus = false; showSpaceConsent = true },
        onSharePhone = { showDriveStatus = false; showPhoneConsent = true },
        onDismiss = { showDriveStatus = false },
        actionError = driveActionError,
        busy = driveActionBusy,
        canStop = sharedDriveMode != SharedDriveMode.OFF || sharedDriveState.mayRevoke
    )
    transferController?.let { controller ->
        SessionFileTransferUi(controller, showFileTransfer, fileDirection,
            onReconnect = { showFileTransfer = false; showReconnect = true },
            onDismiss = { showFileTransfer = false })
    }
    if (showFileTransfer && isConnected && transferController == null && transferSetupError.isNotBlank()) {
        AlertDialog(onDismissRequest = { showFileTransfer = false }, title = { Text(context.getString(R.string.transfer_unavailable)) },
            text = { Text(transferSetupError) }, confirmButton = { TextButton(onClick = { showFileTransfer = false }) { Text(context.getString(R.string.close)) } })
    }
    if (showFileEnable) AlertDialog(onDismissRequest = { showFileEnable = false },
        title = { Text(context.getString(R.string.transfer_enable_title)) },
        text = { Text(context.getString(R.string.transfer_enable_body)) },
        confirmButton = { TextButton(onClick = {
            showFileEnable = false
            fileTransferEnabled = true
            showFileTransfer = true
            reconnect()
        }) { Text(context.getString(R.string.enable_reconnect)) } },
        dismissButton = { TextButton(onClick = { showFileEnable = false }) { Text(context.getString(R.string.cancel)) } })
    pendingTrust?.let { pending ->
        CertificateTrustDialog(pending, savingTrust, trustError, onCancel = ::dismissCertificate, onTrust = {
            if (!savingTrust && pendingTrust == pending && endpoint == pending.endpoint && trustGuard.isActive()) {
                savingTrust = true
                trustError = ""
                uiScope.launch {
                    val saved = withContext(Dispatchers.IO) {
                        trustGuard.approveIfActive {
                            trustStore.approve(pending, pending.endpoint, attemptNonce, RdpConnector.certificateChallenge()?.snapshot())
                        }
                    }
                    if (pendingTrust == pending && trustGuard.isActive()) {
                        savingTrust = false
                        if (saved) reconnect()
                        else trustError = context.getString(R.string.trust_save_error)
                    }
                }
            }
        })
    }
    if (showSettings) DisplaySettingsDialog(settings, device,
        sessionInfo = UiMessages.text(context, displaySummary.ifBlank { status }), adaptiveInfo = UiMessages.text(context, adaptiveReason),
        inputWarning = UiMessages.text(context, inputWarning), reconnectRequired = reconnectRequired,
        onReconnect = { showSettings = false; showReconnect = true },
        onSharedDrive = { showSettings = false; openSharedDrive() },
        onChange = ::saveSettings, onDismiss = { showSettings = false }, onDiagnostics = {
        diagnostics = RdpConnector.getDiag().ifBlank { context.getString(R.string.no_diagnostics) }; showDiagnostics = true
    },
        clipboardSyncEnabled = clipboardSyncEnabled,
        onClipboardSyncChange = { enabled ->
            clipboardSyncEnabled = enabled
            SessionExperiencePrefs.setClipboardSyncEnabled(context, enabled)
            if (isConnected) reconnectRequired = true
        },
        audioMode = audioMode,
        onAudioModeChange = { mode ->
            audioMode = mode
            SessionExperiencePrefs.setAudioMode(context, mode)
            if (isConnected) reconnectRequired = true
        },
        fullscreen = fullscreen,
        onFullscreenChange = ::setDisplayFullscreen)
    if (showReconnect) AlertDialog(onDismissRequest = { showReconnect = false }, title = { Text(context.getString(R.string.reconnect_title)) }, text = { Text(context.getString(R.string.reconnect_body)) },
        confirmButton = { TextButton(onClick = { showReconnect = false; reconnect() }) { Text(context.getString(R.string.reconnect)) } }, dismissButton = { TextButton(onClick = { showReconnect = false }) { Text(context.getString(R.string.cancel)) } })
    if (showPaste) {
        var text by remember { mutableStateOf(clipboard.getText()?.text.orEmpty()) }
        AlertDialog(
            onDismissRequest = { showPaste = false },
            title = { Text(context.getString(R.string.send_text)) },
            text = {
                Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
                    OutlinedTextField(
                        value = text,
                        onValueChange = { text = it },
                        modifier = Modifier.fillMaxWidth(),
                        label = { Text(context.getString(R.string.text_field)) }
                    )
                    Text(context.getString(R.string.text_input_help), style = MaterialTheme.typography.bodySmall)
                }
            },
            confirmButton = {
                TextButton(
                    onClick = {
                        val payload = text
                        showPaste = false
                        if (payload.isNotEmpty()) {
                            uiScope.launch {
                                val rc = withContext(Dispatchers.IO) { RdpConnector.sendBulkText(payload) }
                                if (rc != 0) {
                                    inputWarning = context.getString(R.string.text_interrupted)
                                }
                            }
                        }
                    },
                    enabled = isConnected && text.isNotEmpty()
                ) { Text(context.getString(R.string.send)) }
            },
            dismissButton = {
                TextButton(onClick = { showPaste = false }) { Text(context.getString(R.string.cancel)) }
            }
        )
    }
    if (showDiagnostics) AlertDialog(onDismissRequest = { showDiagnostics = false }, title = { Text(context.getString(R.string.diagnostics)) }, text = { Text(diagnostics, modifier = Modifier.verticalScroll(rememberScrollState()), style = MaterialTheme.typography.bodySmall) },
        confirmButton = { TextButton(onClick = { clipboard.setText(AnnotatedString(diagnostics)); showDiagnostics = false }) { Text(context.getString(R.string.copy_close)) } }, dismissButton = { TextButton(onClick = { showDiagnostics = false }) { Text(context.getString(R.string.close)) } })
}


@Composable
internal fun SessionFloatingControls(input: RdpInputDispatcher, fullscreen: Boolean, imeVisible: Boolean,
    pointerMode: Boolean, connected: Boolean, onKeyboard: () -> Unit, onPointerMode: () -> Unit,
    onSettings: () -> Unit, onPaste: () -> Unit, onResetZoom: () -> Unit,
    onExit: () -> Unit,
    onSharedDrive: () -> Unit = {}, onRotateScreen: () -> Unit = {}) {
    val context = LocalContext.current
    val dockState = remember { HudDockState() }
    MagneticEdgeHud(
        dockState = dockState,
        viewportWidthPx = 0,
        viewportHeightPx = 0,
        input = input,
        deviceName = context.getString(R.string.app_name),
        peerIsUnix = false,
        fullscreen = fullscreen,
        imeVisible = imeVisible,
        pointerMode = pointerMode,
        connected = connected,
        onKeyboard = onKeyboard,
        onPointerMode = onPointerMode,
        onSettings = onSettings,
        onPaste = onPaste,
        onResetZoom = onResetZoom,
        onExit = onExit,
        onSharedDrive = onSharedDrive,
        onRotateScreen = onRotateScreen
    )
}


@Composable
internal fun DisplaySettingsDialog(settings: SessionDisplaySettings, device: Device, sessionInfo: String, adaptiveInfo: String, inputWarning: String,
    reconnectRequired: Boolean,
    onReconnect: () -> Unit, onChange: (SessionDisplaySettings) -> Unit, onDismiss: () -> Unit, onDiagnostics: () -> Unit,
    onSharedDrive: () -> Unit = {},
    clipboardSyncEnabled: Boolean = true,
    onClipboardSyncChange: (Boolean) -> Unit = {},
    audioMode: RdpAudioMode = RdpAudioMode.LOCAL,
    onAudioModeChange: (RdpAudioMode) -> Unit = {},
    fullscreen: Boolean = SessionUiDefaults.FULLSCREEN,
    onFullscreenChange: (Boolean) -> Unit = {}) {
    val context = LocalContext.current
    AlertDialog(onDismissRequest = onDismiss, title = { Text(context.getString(R.string.display_network)) }, text = {
        Column(Modifier.verticalScroll(rememberScrollState()), verticalArrangement = Arrangement.spacedBy(12.dp)) {
            Text(context.getString(R.string.session_status), style = MaterialTheme.typography.titleSmall)
            Text(sessionInfo, style = MaterialTheme.typography.bodySmall)
            Text(if (settings.adaptive) context.getString(R.string.adaptive_status, adaptiveInfo) else context.getString(R.string.adaptive_off), style = MaterialTheme.typography.bodySmall)
            if (inputWarning.isNotBlank()) Text(inputWarning, color = MaterialTheme.colorScheme.error, style = MaterialTheme.typography.bodySmall)
            if (reconnectRequired) TextButton(onClick = onReconnect) { Text(context.getString(R.string.reconnect_settings)) }
            Spacer(Modifier.height(8.dp))
            Text(context.getString(R.string.drive_status_title), style = MaterialTheme.typography.titleSmall)
            TextButton(onClick = onSharedDrive, modifier = Modifier.heightIn(min = 48.dp)) {
                Text(context.getString(R.string.drive_status_title))
            }
            Spacer(Modifier.height(8.dp))
            Text(context.getString(R.string.display_area_title), style = MaterialTheme.typography.titleSmall)
            listOf(
                false to context.getString(R.string.display_area_normal),
                true to context.getString(R.string.display_area_fullscreen)
            ).forEach { (isFull, label) ->
                Row(Modifier.fillMaxWidth().heightIn(min = 48.dp).selectable(
                    selected = fullscreen == isFull, role = Role.RadioButton,
                    onClick = { onFullscreenChange(isFull) }
                ), verticalAlignment = Alignment.CenterVertically) {
                    RadioButton(selected = fullscreen == isFull, onClick = null)
                    Text(label, modifier = Modifier.weight(1f))
                }
            }
            Text(context.getString(R.string.display_area_help), style = MaterialTheme.typography.bodySmall)
            Spacer(Modifier.height(8.dp))
            Text(context.getString(R.string.remote_resolution), style = MaterialTheme.typography.titleSmall)
            ResolutionMode.entries.forEach { mode ->
                val label = if (mode == ResolutionMode.PROFILE) context.getString(R.string.profile_resolution, device.width, device.height) else when (mode) { ResolutionMode.FIT_WINDOW -> context.getString(R.string.resolution_fit); ResolutionMode.PROFILE -> context.getString(R.string.resolution_saved); else -> mode.title }
                Row(Modifier.fillMaxWidth().heightIn(min = 48.dp).selectable(
                    selected = settings.resolution == mode, role = Role.RadioButton,
                    onClick = { onChange(settings.copy(resolution = mode)) }
                ).semantics { contentDescription = context.getString(R.string.remote_resolution_a11y, label) }, verticalAlignment = Alignment.CenterVertically) {
                    RadioButton(selected = settings.resolution == mode, onClick = null)
                    Text(label, modifier = Modifier.weight(1f))
                }
            }
            Text(context.getString(R.string.quality_limit), style = MaterialTheme.typography.titleSmall)
            Text(context.getString(R.string.quality_help), style = MaterialTheme.typography.bodySmall)
            DisplayQuality.entries.forEach { quality ->
                val qualityLabel = context.getString(when (quality) { DisplayQuality.ECONOMY -> R.string.quality_economy; DisplayQuality.BALANCED -> R.string.quality_balanced; DisplayQuality.SHARP -> R.string.quality_sharp })
                Row(Modifier.fillMaxWidth().heightIn(min = 48.dp).selectable(
                    selected = settings.quality == quality, role = Role.RadioButton,
                    onClick = { onChange(settings.copy(quality = quality)) }
                ).semantics { contentDescription = context.getString(R.string.quality_a11y, qualityLabel) }, verticalAlignment = Alignment.CenterVertically) {
                    RadioButton(settings.quality == quality, onClick = null)
                    Text(qualityLabel, modifier = Modifier.weight(1f))
                }
            }
            Row(Modifier.fillMaxWidth().heightIn(min = 48.dp).toggleable(
                value = settings.adaptive, role = Role.Switch,
                onValueChange = { onChange(settings.copy(adaptive = it)) }
            ).semantics { contentDescription = context.getString(R.string.adaptive_quality) }, verticalAlignment = Alignment.CenterVertically) {
                Switch(settings.adaptive, onCheckedChange = null)
                Text(context.getString(R.string.adaptive_quality), modifier = Modifier.padding(start = 8.dp))
            }
            Text(context.getString(R.string.adaptive_help), style = MaterialTheme.typography.bodySmall)
            Row(Modifier.fillMaxWidth().heightIn(min = 48.dp).toggleable(
                value = settings.hardwareDecode, role = Role.Switch,
                onValueChange = { onChange(settings.copy(hardwareDecode = it)) }
            ).semantics { contentDescription = context.getString(R.string.hardware_decode) }, verticalAlignment = Alignment.CenterVertically) {
                Switch(settings.hardwareDecode, onCheckedChange = null)
                Text(context.getString(R.string.hardware_decode), modifier = Modifier.padding(start = 8.dp))
            }
            Text(context.getString(R.string.hardware_decode_help), style = MaterialTheme.typography.bodySmall)
            Row(Modifier.fillMaxWidth().heightIn(min = 48.dp).toggleable(
                value = clipboardSyncEnabled, role = Role.Switch,
                onValueChange = onClipboardSyncChange
            ).semantics { contentDescription = context.getString(R.string.clipboard_sync_title) }, verticalAlignment = Alignment.CenterVertically) {
                Switch(clipboardSyncEnabled, onCheckedChange = null)
                Text(context.getString(R.string.clipboard_sync_title), modifier = Modifier.padding(start = 8.dp))
            }
            Text(context.getString(R.string.remote_audio_title), style = MaterialTheme.typography.titleSmall)
            RdpAudioMode.entries.forEach { mode ->
                val audioLabel = context.getString(when (mode) {
                    RdpAudioMode.LOCAL -> R.string.remote_audio_local
                    RdpAudioMode.REMOTE -> R.string.remote_audio_remote
                    RdpAudioMode.MUTE -> R.string.remote_audio_mute
                })
                Row(Modifier.fillMaxWidth().heightIn(min = 48.dp).selectable(
                    selected = audioMode == mode, role = Role.RadioButton,
                    onClick = { onAudioModeChange(mode) }
                ), verticalAlignment = Alignment.CenterVertically) {
                    RadioButton(selected = audioMode == mode, onClick = null)
                    Text(audioLabel, modifier = Modifier.weight(1f))
                }
            }
            Spacer(Modifier.height(8.dp))
            Text(context.getString(R.string.gesture_help), style = MaterialTheme.typography.bodySmall)
            Spacer(Modifier.height(8.dp))
            Text(context.getString(R.string.security_help), color = MaterialTheme.colorScheme.error, style = MaterialTheme.typography.bodySmall)
            TextButton(onClick = onDiagnostics) { Text(context.getString(R.string.view_diagnostics_full)) }
        }
    }, confirmButton = { TextButton(onClick = onDismiss) { Text(context.getString(R.string.done)) } })
}


private fun CertificateChallenge.snapshot() = CertificateChallengeSnapshot(
    generation, fingerprint, subject, issuer, host, port, effectiveServerName, reason
)

@Composable
internal fun CertificateTrustDialog(pending: PendingCertificateTrust, saving: Boolean, error: String, onCancel: () -> Unit, onTrust: () -> Unit) {
    val context = LocalContext.current
    var independentlyChecked by remember(pending) { mutableStateOf(false) }
    AlertDialog(
        // A late touch outside the window, e.g. during a full-screen transition,
        // is not a decision about this certificate. Cancel and Back remain available.
        properties = androidx.compose.ui.window.DialogProperties(dismissOnClickOutside = false),
        onDismissRequest = { if (!saving) onCancel() },
        icon = { Icon(if (pending.changed) Icons.Default.WarningAmber else Icons.Default.VerifiedUser, null, tint = if (pending.changed) MaterialTheme.colorScheme.error else MaterialTheme.colorScheme.primary) },
        title = { Text(if (pending.changed) context.getString(R.string.certificate_changed) else context.getString(R.string.certificate_confirm)) },
        text = {
            Column(Modifier.verticalScroll(rememberScrollState()), verticalArrangement = Arrangement.spacedBy(12.dp)) {
                ProductNotice(if (pending.changed) context.getString(R.string.certificate_changed_warning) else context.getString(R.string.certificate_first_warning), error = pending.changed)
                Spacer(Modifier.height(8.dp))
                Text(context.getString(R.string.certificate_address, pending.endpoint.host, pending.endpoint.port))
                Text(context.getString(R.string.certificate_server, pending.endpoint.effectiveServerName))
                Text(context.getString(R.string.certificate_subject, pending.challenge.subject.take(512)), style = MaterialTheme.typography.bodySmall)
                Text(context.getString(R.string.certificate_issuer, pending.challenge.issuer.take(512)), style = MaterialTheme.typography.bodySmall)
                pending.previousFingerprint?.let { old ->
                    Spacer(Modifier.height(8.dp))
                    Text(context.getString(R.string.fingerprint_previous), style = MaterialTheme.typography.labelMedium)
                    Text(old, fontFamily = androidx.compose.ui.text.font.FontFamily.Monospace, style = MaterialTheme.typography.bodySmall)
                }
                Spacer(Modifier.height(8.dp))
                Text(context.getString(R.string.fingerprint_new), style = MaterialTheme.typography.labelMedium)
                Text(pending.challenge.fingerprint, fontFamily = androidx.compose.ui.text.font.FontFamily.Monospace, style = MaterialTheme.typography.bodySmall)
                Row(Modifier.fillMaxWidth().heightIn(min = 48.dp).toggleable(value = independentlyChecked, enabled = !saving, role = Role.Checkbox, onValueChange = { independentlyChecked = it }), verticalAlignment = Alignment.CenterVertically) {
                    Checkbox(independentlyChecked, onCheckedChange = null, enabled = !saving)
                    Text(context.getString(R.string.fingerprint_verified), style = MaterialTheme.typography.bodySmall)
                }
                Text(context.getString(R.string.fingerprint_scope), style = MaterialTheme.typography.bodySmall)
                if (error.isNotEmpty()) Text(error, color = MaterialTheme.colorScheme.error, style = MaterialTheme.typography.bodySmall)
            }
        },
        confirmButton = { TextButton(onClick = onTrust, enabled = independentlyChecked && !saving) { Text(if (saving) context.getString(R.string.saving) else if (pending.changed) context.getString(R.string.fingerprint_replace) else context.getString(R.string.fingerprint_save)) } },
        dismissButton = { TextButton(onClick = onCancel, enabled = !saving) { Text(context.getString(R.string.cancel_connection)) } }
    )
}

private tailrec fun Context.findRdpActivity(): Activity? = when (this) {
    is Activity -> this
    is ContextWrapper -> baseContext.findRdpActivity()
    else -> null
}

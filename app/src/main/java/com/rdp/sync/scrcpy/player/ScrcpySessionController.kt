// SPDX-License-Identifier: MIT
package com.rdp.sync.scrcpy.player

import android.content.ClipData
import android.content.ClipboardManager
import android.content.Context
import android.hardware.usb.UsbDevice
import android.hardware.usb.UsbManager
import android.os.Environment
import android.view.KeyEvent
import android.view.Surface
import com.rdp.sync.network.scrcpy.LocalScrcpyCredentialStore
import com.rdp.sync.network.scrcpy.ScrcpyConnectionMode
import com.rdp.sync.network.scrcpy.ScrcpyInputMode
import com.rdp.sync.network.scrcpy.ScrcpyProfile
import com.rdp.sync.network.scrcpy.ScrcpyQualityPreset
import com.rdp.sync.network.scrcpy.ScrcpyVideoSource
import com.rdp.sync.network.ssh.LocalSshCredentialStore
import com.rdp.sync.network.ssh.LocalSshHostPins
import com.rdp.sync.network.ssh.LocalSshProfiles
import com.rdp.sync.network.ssh.SshAuth
import com.rdp.sync.network.ssh.SshEndpoint
import com.rdp.sync.scrcpy.adb.AdbClient
import com.rdp.sync.scrcpy.adb.AdbDirEntry
import com.rdp.sync.scrcpy.adb.AdbKeyStore
import com.rdp.sync.scrcpy.adb.AdbSyncClient
import com.rdp.sync.scrcpy.adb.AdbTransport
import com.rdp.sync.scrcpy.adb.ApkInstallResult
import com.rdp.sync.scrcpy.adb.SshTunneledAdbTransport
import com.rdp.sync.scrcpy.adb.TcpAdbTransport
import com.rdp.sync.scrcpy.adb.UsbOtgAdbTransport
import com.rdp.sync.scrcpy.protocol.ScrcpyAdaptivePolicy
import com.rdp.sync.scrcpy.protocol.ScrcpyAppInfo
import com.rdp.sync.scrcpy.protocol.ScrcpyCameraInfo
import com.rdp.sync.scrcpy.protocol.ScrcpyCodecIds
import com.rdp.sync.scrcpy.protocol.ScrcpyControlWriter
import com.rdp.sync.scrcpy.protocol.ScrcpyDeviceMessage
import com.rdp.sync.scrcpy.protocol.ScrcpyInfoParsers
import com.rdp.sync.scrcpy.protocol.ScrcpyProtocolSession
import com.rdp.sync.scrcpy.protocol.ScrcpyServerOptions
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import java.io.Closeable
import java.io.File
import java.io.FileOutputStream
import java.io.IOException
import java.io.InputStream
import java.util.concurrent.atomic.AtomicBoolean

enum class ScrcpyConnectionPhase {
    IDLE,
    CONNECTING_TRANSPORT,
    AWAITING_DEVICE_AUTH,
    DEPLOYING_SERVER,
    STARTING_STREAM,
    CONNECTED,
    DISCONNECTED,
    ERROR,
}

data class ScrcpySessionUiState(
    val phase: ScrcpyConnectionPhase = ScrcpyConnectionPhase.IDLE,
    val deviceName: String = "",
    val videoWidth: Int = 0,
    val videoHeight: Int = 0,
    val audioDegraded: Boolean = false,
    val isMuted: Boolean = false,
    val isRecording: Boolean = false,
    val recordingSeconds: Long = 0L,
    val torchEnabled: Boolean = false,
    val displayPowerOn: Boolean = true,
    val isCameraMode: Boolean = false,
    val uhidActive: Boolean = false,
    val localImeTakeover: Boolean = true,
    val remoteInputFocused: Boolean = false,
    val adaptiveSummary: String? = null,
    val errorMessage: String? = null,
    val telemetry: ScrcpyTelemetry = ScrcpyTelemetry(),
)

/**
 * Full-lifecycle Android Scrcpy session controller orchestrating:
 * - Transport (`SSH_TUNNEL` via linked `LocalSshProfiles` or standalone SSH creds, `TCP`, or `USB OTG`)
 * - Automatic `scrcpy-server.jar` deployment from APK assets
 * - 3-channel `scrcpy-server v5.1` stream (hardware `MediaCodec` video + `AudioTrack` audio + bidirectional control/clipboard)
 * - Shared `AdbClient` for `AdbSyncClient` file management (`scanFile` after upload, `installApk`), `list_apps` + `startApp`,
 *   `list_cameras` + torch/zoom, `resizeDisplay` on virtual displays, and UHID hardware keyboard/mouse.
 */
class ScrcpySessionController(private val appContext: Context) : Closeable {
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
    private val closed = AtomicBoolean(false)
    private val clipboardLock = Any()

    private val _uiState = MutableStateFlow(ScrcpySessionUiState())
    val uiState: StateFlow<ScrcpySessionUiState> = _uiState.asStateFlow()

    @Volatile private var transport: AdbTransport? = null
    @Volatile private var adbClient: AdbClient? = null
    @Volatile private var syncClient: AdbSyncClient? = null
    @Volatile private var protocolSession: ScrcpyProtocolSession? = null
    @Volatile private var videoDecoder: ScrcpyVideoDecoder? = null
    @Volatile private var audioPlayer: ScrcpyAudioPlayer? = null
    @Volatile private var recorder: ScrcpyMp4Recorder? = null
    @Volatile private var pendingSurface: Surface? = null
    @Volatile private var activeProfile: ScrcpyProfile? = null
    @Volatile private var lastRemoteClipboard: String? = null
    @Volatile private var savedRemoteShowImeSetting: String? = null
    @Volatile private var imeUhidKeyboardRegistered: Boolean = false
    private var tapProbeJob: kotlinx.coroutines.Job? = null

    private val clipboardManager: ClipboardManager? =
        appContext.getSystemService(Context.CLIPBOARD_SERVICE) as? ClipboardManager
    private val clipboardListener = ClipboardManager.OnPrimaryClipChangedListener {
        val profile = activeProfile ?: return@OnPrimaryClipChangedListener
        if (!profile.clipboardAutosync) return@OnPrimaryClipChangedListener
        val text = clipboardManager?.primaryClip?.getItemAt(0)?.coerceToText(appContext)?.toString()
            ?.takeIf { it.isNotEmpty() } ?: return@OnPrimaryClipChangedListener
        synchronized(clipboardLock) {
            if (text == lastRemoteClipboard) return@OnPrimaryClipChangedListener
        }
        scope.launch {
            runCatching {
                protocolSession?.controlWriter?.setClipboard(
                    sequence = System.currentTimeMillis(),
                    text = text,
                    paste = false,
                )
            }
        }
    }

    fun attachSurface(surface: Surface?) {
        pendingSurface = surface
        videoDecoder?.attachSurface(surface)
    }

    fun connect(
        profile: ScrcpyProfile,
        overrideAuth: SshAuth? = null,
        usbDevice: UsbDevice? = null,
    ) {
        disconnect()
        activeProfile = profile
        _uiState.value = ScrcpySessionUiState(
            phase = ScrcpyConnectionPhase.CONNECTING_TRANSPORT,
            isCameraMode = profile.videoSource == ScrcpyVideoSource.CAMERA,
            displayPowerOn = !profile.turnScreenOff,
        )
        scope.launch {
            try {
                val createdTransport = openTransport(profile, overrideAuth, usbDevice)
                transport = createdTransport
                val keyPair = AdbKeyStore(appContext).getOrCreate()
                val client = AdbClient(
                    transport = createdTransport,
                    keyPair = keyPair,
                )
                adbClient = client
                client.connect(
                    onAwaitingDeviceAuth = {
                        _uiState.value = _uiState.value.copy(phase = ScrcpyConnectionPhase.AWAITING_DEVICE_AUTH)
                    },
                )

                val sync = AdbSyncClient(client)
                syncClient = sync

                _uiState.value = _uiState.value.copy(phase = ScrcpyConnectionPhase.DEPLOYING_SERVER)
                ScrcpyServerOptions.ensureServerDeployed(
                    adbClient = client,
                    syncClient = sync,
                    loadServerBytes = {
                        appContext.assets.open(ScrcpyServerOptions.ASSET_PATH).use { it.readBytes() }
                    },
                )

                _uiState.value = _uiState.value.copy(phase = ScrcpyConnectionPhase.STARTING_STREAM)
                val adaptiveDecision = if (profile.qualityPreset == ScrcpyQualityPreset.AUTO &&
                    profile.videoSource == ScrcpyVideoSource.DISPLAY
                ) {
                    val t0 = System.nanoTime()
                    val probeOut = runCatching { client.execShell(ScrcpyAdaptivePolicy.PROBE_COMMAND) }.getOrNull()
                    val rttMs = ((System.nanoTime() - t0) / 1_000_000L).coerceAtLeast(1L)
                    ScrcpyAdaptivePolicy.resolve(profile, probeOut, rttMs)
                } else {
                    null
                }
                val launchProfile = adaptiveDecision?.effectiveProfile ?: profile
                val session = ScrcpyProtocolSession.start(
                    adbClient = client,
                    profile = launchProfile,
                    controlEnabled = true,
                )
                protocolSession = session

                val decoder = ScrcpyVideoDecoder(
                    codecId = session.videoCodecId,
                    recorderProvider = { recorder },
                )
                videoDecoder = decoder
                pendingSurface?.let { decoder.attachSurface(it) }

                val audio = if (session.audioStream != null && session.audioCodecId != ScrcpyCodecIds.DISABLED) {
                    ScrcpyAudioPlayer(
                        codecId = session.audioCodecId,
                        recorderProvider = { recorder },
                    )
                } else {
                    null
                }
                audioPlayer = audio

                val writer = session.controlWriter
                if (writer != null && profile.videoSource == ScrcpyVideoSource.DISPLAY) {
                    if (profile.turnScreenOff) {
                        runCatching { writer.setDisplayPower(false) }
                    }
                    if (profile.inputMode == ScrcpyInputMode.UHID) {
                        runCatching { ScrcpyUhidHelper.registerDevices(writer) }
                    }
                    if (profile.localImeTakeover) {
                        applyRemoteImeSuppressionLocked(client, writer, enabled = true, isUhidMode = profile.inputMode == ScrcpyInputMode.UHID)
                    }
                }

                if (profile.clipboardAutosync && profile.videoSource == ScrcpyVideoSource.DISPLAY) {
                    withContext(Dispatchers.Main) {
                        runCatching { clipboardManager?.addPrimaryClipChangedListener(clipboardListener) }
                    }
                }

                _uiState.value = _uiState.value.copy(
                    phase = ScrcpyConnectionPhase.CONNECTED,
                    deviceName = session.deviceName.ifBlank { profile.name },
                    audioDegraded = session.audioDegraded,
                    uhidActive = profile.inputMode == ScrcpyInputMode.UHID &&
                        profile.videoSource == ScrcpyVideoSource.DISPLAY,
                    localImeTakeover = profile.localImeTakeover &&
                        profile.videoSource == ScrcpyVideoSource.DISPLAY,
                    remoteInputFocused = false,
                    adaptiveSummary = adaptiveDecision?.summaryLabel?.takeIf { it.isNotBlank() },
                    errorMessage = null,
                )

                startSessionLoops(session, decoder, audio)
            } catch (ex: Exception) {
                if (!closed.get()) {
                    _uiState.value = _uiState.value.copy(
                        phase = ScrcpyConnectionPhase.ERROR,
                        errorMessage = ex.message ?: ex.javaClass.simpleName,
                    )
                }
            }
        }
    }

    private fun startSessionLoops(
        session: ScrcpyProtocolSession,
        decoder: ScrcpyVideoDecoder,
        audio: ScrcpyAudioPlayer?,
    ) {
        // Telemetry collector
        scope.launch {
            decoder.telemetry.collect { t ->
                _uiState.value = _uiState.value.copy(
                    videoWidth = if (t.width > 0) t.width else _uiState.value.videoWidth,
                    videoHeight = if (t.height > 0) t.height else _uiState.value.videoHeight,
                    telemetry = t,
                )
            }
        }

        // Video reader loop
        scope.launch {
            try {
                while (isActive && !closed.get()) {
                    val pkt = session.videoReader.readNext() ?: break
                    decoder.onPacket(pkt)
                }
            } catch (ex: Exception) {
                if (!closed.get() && _uiState.value.phase == ScrcpyConnectionPhase.CONNECTED) {
                    _uiState.value = _uiState.value.copy(
                        phase = ScrcpyConnectionPhase.DISCONNECTED,
                        errorMessage = ex.message,
                    )
                }
            }
        }

        // Audio reader loop
        val aReader = session.audioReader
        if (aReader != null && audio != null) {
            scope.launch {
                runCatching {
                    while (isActive && !closed.get()) {
                        val pkt = aReader.readNext() ?: break
                        audio.onPacket(pkt)
                    }
                }
            }
        }

        // Device-to-client control message reader (clipboard sync)
        val dReader = session.deviceMessageReader
        if (dReader != null) {
            scope.launch {
                runCatching {
                    while (isActive && !closed.get()) {
                        val msg = dReader.readNext() ?: break
                        if (msg is ScrcpyDeviceMessage.Clipboard) {
                            synchronized(clipboardLock) { lastRemoteClipboard = msg.text }
                            withContext(Dispatchers.Main) {
                                runCatching {
                                    clipboardManager?.setPrimaryClip(ClipData.newPlainText("RdpSync", msg.text))
                                }
                            }
                        }
                    }
                }
            }
        }
    }

    private fun openTransport(
        profile: ScrcpyProfile,
        overrideAuth: SshAuth?,
        usbDevice: UsbDevice?,
    ): AdbTransport = when (profile.connectionMode) {
        ScrcpyConnectionMode.TCP -> TcpAdbTransport(profile.adbHost, profile.adbPort)
        ScrcpyConnectionMode.SSH_TUNNEL -> {
            val sshProfiles = LocalSshProfiles(appContext)
            val sshCreds = LocalSshCredentialStore(appContext)
            val scrcpyCreds = LocalScrcpyCredentialStore(appContext)
            val linked = profile.linkedSshProfileId?.let { id ->
                sshProfiles.list().firstOrNull { it.id == id }
            }
            val sshHost = linked?.host ?: profile.sshHost
                ?: throw IOException("SSH tunnel host is not configured")
            val sshPort = linked?.port ?: profile.sshPort
            val sshUser = linked?.username ?: profile.sshUsername
                ?: throw IOException("SSH tunnel username is not configured")
            val auth = overrideAuth ?: scrcpyCreds.resolveSshAuth(profile, sshCreds)
                ?: throw IOException("SSH credentials are missing; please configure credentials in profile settings")
            SshTunneledAdbTransport.connect(
                sshEndpoint = SshEndpoint.of(sshHost, sshPort),
                sshUsername = sshUser,
                sshAuth = auth,
                hostPins = LocalSshHostPins(appContext),
                remoteAdbHost = profile.adbHost,
                remoteAdbPort = profile.adbPort,
            )
        }
        ScrcpyConnectionMode.USB -> {
            val usbManager = appContext.getSystemService(Context.USB_SERVICE) as UsbManager
            val target = usbDevice ?: usbManager.deviceList.values.firstOrNull { device ->
                UsbOtgAdbTransport.findAdbInterface(device) != null &&
                    (profile.usbSerial.isNullOrBlank() || runCatching { device.serialNumber == profile.usbSerial }.getOrDefault(false))
            } ?: throw IOException("No authorized USB OTG ADB device found")
            UsbOtgAdbTransport.open(usbManager, target)
        }
    }

    // --- Control actions ---

    fun sendKeycode(action: Int, keycode: Int, repeat: Int = 0, metastate: Int = 0) {
        val writer = protocolSession?.controlWriter ?: return
        scope.launch {
            runCatching {
                if (_uiState.value.uhidActive) {
                    ScrcpyUhidHelper.sendKeyPress(writer, keycode, metastate, down = action == android.view.KeyEvent.ACTION_DOWN)
                } else {
                    writer.injectKeycode(action, keycode, repeat, metastate)
                }
            }
        }
    }

    fun sendTapKey(keycode: Int) {
        val writer = protocolSession?.controlWriter ?: return
        scope.launch {
            runCatching {
                writer.injectKeycode(android.view.KeyEvent.ACTION_DOWN, keycode)
                writer.injectKeycode(android.view.KeyEvent.ACTION_UP, keycode)
            }
        }
    }

    fun sendBackOrScreenOn() {
        val writer = protocolSession?.controlWriter ?: return
        scope.launch {
            runCatching {
                writer.backOrScreenOn(android.view.KeyEvent.ACTION_DOWN)
                writer.backOrScreenOn(android.view.KeyEvent.ACTION_UP)
            }
        }
    }

    fun sendTouch(
        action: Int,
        pointerId: Long,
        x: Int,
        y: Int,
        screenWidth: Int,
        screenHeight: Int,
        pressure: Float = 1f,
    ) {
        val writer = protocolSession?.controlWriter ?: return
        scope.launch {
            runCatching {
                writer.injectTouchEvent(action, pointerId, x, y, screenWidth, screenHeight, pressure)
            }
        }
    }

    fun sendScroll(x: Int, y: Int, screenWidth: Int, screenHeight: Int, hScroll: Float, vScroll: Float) {
        val writer = protocolSession?.controlWriter ?: return
        scope.launch {
            runCatching { writer.injectScrollEvent(x, y, screenWidth, screenHeight, hScroll, vScroll) }
        }
    }

    fun sendTextOrUnicode(text: String) {
        if (text.isEmpty()) return
        val writer = protocolSession?.controlWriter ?: return
        scope.launch { runCatching { writer.injectTextOrUnicode(text) } }
    }

    fun pasteLocalClipboardToRemote() {
        val text = runCatching {
            clipboardManager?.primaryClip?.getItemAt(0)?.coerceToText(appContext)?.toString()
        }.getOrNull()?.takeIf { it.isNotEmpty() } ?: return
        sendTextOrUnicode(text)
    }

    fun setLocalImeTakeover(enabled: Boolean) {
        _uiState.value = _uiState.value.copy(
            localImeTakeover = enabled,
            remoteInputFocused = if (enabled) _uiState.value.remoteInputFocused else false,
        )
        val client = adbClient ?: return
        val writer = protocolSession?.controlWriter ?: return
        val isUhidMode = activeProfile?.inputMode == ScrcpyInputMode.UHID
        scope.launch {
            applyRemoteImeSuppressionLocked(client, writer, enabled = enabled, isUhidMode = isUhidMode)
        }
    }

    fun clearRemoteInputFocus() {
        if (_uiState.value.remoteInputFocused) {
            _uiState.value = _uiState.value.copy(remoteInputFocused = false)
        }
    }

    /**
     * Lightweight 1-shot probe triggered ~180ms after a single tap-UP when Local IME Takeover is active.
     * Detects whether a remote editable text field gained focus so the controller phone's native soft
     * keyboard summons/dismisses automatically — zero continuous polling when idle.
     */
    fun onRemoteScreenTapped() {
        val st = _uiState.value
        if (!st.localImeTakeover || st.phase != ScrcpyConnectionPhase.CONNECTED || st.isCameraMode) return
        val client = adbClient ?: return
        tapProbeJob?.cancel()
        tapProbeJob = scope.launch {
            delay(180L)
            val out = runCatching {
                client.execShell(
                    "dumpsys input_method | grep -m 8 -E 'mInputShown=|mShowRequested=|mServedInputConnection=|mInputAttributes|inputType='"
                )
            }.getOrNull() ?: return@launch

            val remoteImeShown = out.contains("mInputShown=true")
            val showRequested = out.contains("mShowRequested=true")
            val hasNonZeroInputType = INPUT_TYPE_HEX_REGEX.findAll(out).any { m ->
                (m.groupValues[1].toLongOrNull(16) ?: 0L) != 0L
            }
            val editableFocused = remoteImeShown || showRequested || hasNonZeroInputType

            // Fallback suppression for container/restricted devices where /dev/uhid is not writable:
            // when Android reports mInputShown=true, KEYCODE_BACK dismisses ONLY the open soft IME window.
            if (remoteImeShown) {
                runCatching {
                    protocolSession?.controlWriter?.let { w ->
                        w.injectKeycode(KeyEvent.ACTION_DOWN, KeyEvent.KEYCODE_BACK)
                        w.injectKeycode(KeyEvent.ACTION_UP, KeyEvent.KEYCODE_BACK)
                    }
                }
            }

            if (_uiState.value.localImeTakeover && _uiState.value.remoteInputFocused != editableFocused) {
                _uiState.value = _uiState.value.copy(remoteInputFocused = editableFocused)
            }
        }
    }

    private fun applyRemoteImeSuppressionLocked(
        client: AdbClient,
        writer: ScrcpyControlWriter,
        enabled: Boolean,
        isUhidMode: Boolean,
    ) {
        if (enabled) {
            runCatching {
                if (savedRemoteShowImeSetting == null) {
                    savedRemoteShowImeSetting = client.execShell("settings get secure show_ime_with_hard_keyboard").trim()
                }
                client.execShell("settings put secure show_ime_with_hard_keyboard 0")
            }
            if (!isUhidMode && !imeUhidKeyboardRegistered) {
                runCatching {
                    ScrcpyUhidHelper.registerKeyboard(writer)
                    imeUhidKeyboardRegistered = true
                }
            }
        } else {
            if (imeUhidKeyboardRegistered && !isUhidMode) {
                runCatching { ScrcpyUhidHelper.unregisterKeyboard(writer) }
                imeUhidKeyboardRegistered = false
            }
            runCatching {
                val restore = savedRemoteShowImeSetting
                if (!restore.isNullOrBlank() && restore != "null" && restore != "0") {
                    client.execShell("settings put secure show_ime_with_hard_keyboard $restore")
                } else {
                    // Explicitly allow remote soft keyboard when user turns off Local IME Takeover
                    client.execShell("settings put secure show_ime_with_hard_keyboard 1")
                }
            }
        }
    }

    fun toggleMute() {
        val next = !_uiState.value.isMuted
        audioPlayer?.setMuted(next)
        _uiState.value = _uiState.value.copy(isMuted = next)
    }

    fun toggleDisplayPower() {
        val next = !_uiState.value.displayPowerOn
        val writer = protocolSession?.controlWriter ?: return
        scope.launch {
            runCatching {
                writer.setDisplayPower(next)
                _uiState.value = _uiState.value.copy(displayPowerOn = next)
            }
        }
    }

    fun rotateDevice() {
        val writer = protocolSession?.controlWriter ?: return
        scope.launch { runCatching { writer.rotateDevice() } }
    }

    fun expandNotifications() {
        val writer = protocolSession?.controlWriter ?: return
        scope.launch { runCatching { writer.expandNotificationPanel() } }
    }

    fun expandSettings() {
        val writer = protocolSession?.controlWriter ?: return
        scope.launch { runCatching { writer.expandSettingsPanel() } }
    }

    fun toggleTorch() {
        val next = !_uiState.value.torchEnabled
        val writer = protocolSession?.controlWriter ?: return
        scope.launch {
            runCatching {
                writer.cameraSetTorch(next)
                _uiState.value = _uiState.value.copy(torchEnabled = next)
            }
        }
    }

    fun cameraZoomIn() {
        val writer = protocolSession?.controlWriter ?: return
        scope.launch { runCatching { writer.cameraZoomIn() } }
    }

    fun cameraZoomOut() {
        val writer = protocolSession?.controlWriter ?: return
        scope.launch { runCatching { writer.cameraZoomOut() } }
    }

    fun resizeVirtualDisplay(width: Int, height: Int) {
        val profile = activeProfile ?: return
        if (!profile.newDisplayEnabled || width !in 1..65535 || height !in 1..65535) return
        val writer = protocolSession?.controlWriter ?: return
        scope.launch { runCatching { writer.resizeDisplay(width, height) } }
    }

    fun startApp(packageName: String) {
        val writer = protocolSession?.controlWriter ?: return
        scope.launch { runCatching { writer.startApp(packageName) } }
    }

    // --- Recording ---

    fun toggleRecording(): Result<String> {
        val existing = recorder
        if (existing != null && existing.isActive) {
            val savedName = existing.stopRecording().orEmpty()
            recorder = null
            _uiState.value = _uiState.value.copy(isRecording = false, recordingSeconds = 0L)
            return Result.success(savedName)
        }
        return runCatching {
            val rec = ScrcpyMp4Recorder(appContext)
            val name = rec.startRecording()
            recorder = rec
            protocolSession?.controlWriter?.let { w -> scope.launch { runCatching { w.resetVideo() } } }
            _uiState.value = _uiState.value.copy(isRecording = true, recordingSeconds = 0L)
            scope.launch {
                while (isActive && recorder === rec && rec.isActive) {
                    _uiState.value = _uiState.value.copy(recordingSeconds = rec.durationSeconds())
                    delay(1000L)
                }
            }
            name
        }
    }

    // --- Shared AdbClient queries & file manager ---

    suspend fun listRemoteApps(): Result<List<ScrcpyAppInfo>> = withContext(Dispatchers.IO) {
        runCatching {
            val client = adbClient ?: throw IOException("Not connected")
            val out = client.execShell(ScrcpyServerOptions.buildQueryCommand("list_apps"))
            ScrcpyInfoParsers.parseApps(out)
        }
    }

    suspend fun listRemoteCameras(): Result<List<ScrcpyCameraInfo>> = withContext(Dispatchers.IO) {
        runCatching {
            val client = adbClient ?: throw IOException("Not connected")
            val out = client.execShell(ScrcpyServerOptions.buildQueryCommand("list_cameras"))
            ScrcpyInfoParsers.parseCameras(out)
        }
    }

    suspend fun listRemoteDir(path: String): Result<List<AdbDirEntry>> = withContext(Dispatchers.IO) {
        runCatching {
            val sync = syncClient ?: throw IOException("Not connected")
            sync.list(path)
                .filterNot { it.name == "." || it.name == ".." }
                .sortedWith(compareByDescending<AdbDirEntry> { it.isDirectory }.thenBy { it.name.lowercase() })
        }
    }

    suspend fun uploadFile(
        remoteDir: String,
        fileName: String,
        input: InputStream,
        totalBytes: Long,
        onProgress: (Long, Long) -> Unit,
    ): Result<String> = withContext(Dispatchers.IO) {
        runCatching {
            val sync = syncClient ?: throw IOException("Not connected")
            val cleanDir = remoteDir.trimEnd('/')
            val remotePath = "$cleanDir/$fileName"
            sync.push(remotePath = remotePath, input = input, totalBytes = totalBytes, onProgress = onProgress)
            // Trigger remote MediaScanner so uploaded photos/media appear immediately in remote Gallery!
            runCatching { protocolSession?.controlWriter?.scanFile(remotePath) }
            remotePath
        }
    }

    suspend fun downloadFile(
        remotePath: String,
        fileName: String,
        onProgress: (Long) -> Unit,
    ): Result<File> = withContext(Dispatchers.IO) {
        runCatching {
            val sync = syncClient ?: throw IOException("Not connected")
            @Suppress("DEPRECATION")
            val dir = File(
                Environment.getExternalStoragePublicDirectory(Environment.DIRECTORY_DOWNLOADS),
                "RdpSync",
            )
            dir.mkdirs()
            val outFile = File(dir, fileName)
            FileOutputStream(outFile).use { fos ->
                sync.pull(remotePath, fos, onProgress)
            }
            outFile
        }
    }

    suspend fun mkdirRemote(path: String): Result<Unit> = withContext(Dispatchers.IO) {
        runCatching {
            val sync = syncClient ?: throw IOException("Not connected")
            sync.mkdir(path)
            Unit
        }
    }

    suspend fun renameRemote(fromPath: String, toPath: String): Result<Unit> = withContext(Dispatchers.IO) {
        runCatching {
            val sync = syncClient ?: throw IOException("Not connected")
            sync.rename(fromPath, toPath)
            Unit
        }
    }

    suspend fun deleteRemote(path: String): Result<Unit> = withContext(Dispatchers.IO) {
        runCatching {
            val sync = syncClient ?: throw IOException("Not connected")
            sync.delete(path)
            Unit
        }
    }

    suspend fun installApk(
        apkInput: InputStream,
        apkSize: Long,
        onProgress: (Long, Long) -> Unit,
    ): Result<ApkInstallResult> = withContext(Dispatchers.IO) {
        runCatching {
            val sync = syncClient ?: throw IOException("Not connected")
            sync.installApk(apkInput, apkSize, onProgress)
        }
    }

    fun disconnect() {
        tapProbeJob?.cancel()
        tapProbeJob = null
        runCatching { clipboardManager?.removePrimaryClipChangedListener(clipboardListener) }
        runCatching {
            val client = adbClient
            val restore = savedRemoteShowImeSetting
            if (client != null && restore != null) {
                if (restore == "null" || restore.isBlank()) {
                    client.execShell("settings delete secure show_ime_with_hard_keyboard")
                } else if (restore == "0" || restore == "1") {
                    client.execShell("settings put secure show_ime_with_hard_keyboard $restore")
                }
            }
        }
        savedRemoteShowImeSetting = null
        runCatching {
            val writer = protocolSession?.controlWriter
            if (writer != null) {
                if (_uiState.value.uhidActive) {
                    ScrcpyUhidHelper.unregisterDevices(writer)
                } else if (imeUhidKeyboardRegistered) {
                    ScrcpyUhidHelper.unregisterKeyboard(writer)
                }
            }
        }
        imeUhidKeyboardRegistered = false
        runCatching { recorder?.close() }
        recorder = null
        runCatching { audioPlayer?.close() }
        audioPlayer = null
        runCatching { videoDecoder?.close() }
        videoDecoder = null
        runCatching { protocolSession?.close() }
        protocolSession = null
        syncClient = null
        runCatching { adbClient?.close() }
        adbClient = null
        runCatching { transport?.close() }
        transport = null
    }

    override fun close() {
        if (closed.compareAndSet(false, true)) {
            disconnect()
            scope.cancel()
        }
    }

    companion object {
        private val INPUT_TYPE_HEX_REGEX = Regex("inputType=0x([0-9a-fA-F]+)")
    }
}

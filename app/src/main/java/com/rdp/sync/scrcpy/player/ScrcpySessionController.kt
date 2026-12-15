// SPDX-License-Identifier: MIT
package com.rdp.sync.scrcpy.player

import android.content.ClipData
import android.content.ClipboardManager
import android.content.Context
import android.hardware.usb.UsbDevice
import android.hardware.usb.UsbManager
import android.os.Environment
import android.os.Looper
import android.os.SystemClock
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
import com.rdp.sync.scrcpy.protocol.AdaptiveMonitorAction
import com.rdp.sync.scrcpy.protocol.AdaptiveTelemetrySample
import com.rdp.sync.scrcpy.protocol.DisplayMetricsProbe
import com.rdp.sync.scrcpy.protocol.PlannedResolution
import com.rdp.sync.scrcpy.protocol.ScrcpyAdaptiveDecision
import com.rdp.sync.scrcpy.protocol.ScrcpyAdaptivePolicy
import com.rdp.sync.scrcpy.protocol.ScrcpyAppInfo
import com.rdp.sync.scrcpy.protocol.ScrcpyCameraInfo
import com.rdp.sync.scrcpy.protocol.ScrcpyCodecIds
import com.rdp.sync.scrcpy.protocol.ScrcpyControlDispatcher
import com.rdp.sync.scrcpy.protocol.ScrcpyControlWriter
import com.rdp.sync.scrcpy.protocol.ScrcpyDeviceMessage
import com.rdp.sync.scrcpy.protocol.ScrcpyDeviceProbe
import com.rdp.sync.scrcpy.protocol.ScrcpyInfoParsers
import com.rdp.sync.scrcpy.protocol.ScrcpyPacket
import com.rdp.sync.scrcpy.protocol.ScrcpyPlaybackHealth
import com.rdp.sync.scrcpy.protocol.ScrcpyProtocolSession
import com.rdp.sync.scrcpy.protocol.ScrcpyResolutionPlanner
import com.rdp.sync.scrcpy.protocol.ScrcpyRuntimeAdaptiveMonitor
import com.rdp.sync.scrcpy.protocol.ScrcpyStreamPressure
import com.rdp.sync.scrcpy.protocol.ScrcpyServerOptions
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import java.io.Closeable
import java.io.File
import java.io.FileOutputStream
import java.io.IOException
import java.io.InputStream
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicInteger
import java.util.concurrent.atomic.AtomicLong
import kotlin.math.abs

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
    val uhidDegraded: Boolean = false,
    val localImeTakeover: Boolean = true,
    val remoteInputAnchor: Float? = null,
    val hasVideo: Boolean = false,
    val adaptiveSummary: String? = null,
    val errorMessage: String? = null,
    val telemetry: ScrcpyTelemetry = ScrcpyTelemetry(),
)

/**
 * Full-lifecycle Android Scrcpy session controller orchestrating:
 * - Transport (`SSH_TUNNEL` via linked `LocalSshProfiles` or standalone SSH creds, `TCP`, or `USB OTG`)
 * - Single-thread FIFO coalescing batch control dispatcher (`ScrcpyControlDispatcher`)
 * - UHID permission pre-probe & safe degradation without crashing `scrcpy-server`
 * - Two-stage adaptive engine (startup probe + live rate and format control)
 * - RDP-like adaptive client resolution via native `new_display + flex_display` without touching Display 0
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
    @Volatile private var controlDispatcher: ScrcpyControlDispatcher? = null
    @Volatile private var videoDecoder: ScrcpyVideoDecoder? = null
    @Volatile private var audioPlayer: ScrcpyAudioPlayer? = null
    @Volatile private var recorder: ScrcpyMp4Recorder? = null
    @Volatile private var pendingSurface: Surface? = null
    @Volatile private var activeProfile: ScrcpyProfile? = null
    @Volatile private var lastRemoteClipboard: String? = null
    private var remoteImeSetting: ScrcpyRemoteImeSetting? = null
    private var localImeRequested = false
    @Volatile private var imeUhidKeyboardRegistered: Boolean = false

    // UHID & Adaptive state
    @Volatile private var latestProbe: ScrcpyDeviceProbe? = null
    @Volatile private var latestDecision: ScrcpyAdaptiveDecision? = null
    @Volatile private var runtimeMonitor: ScrcpyRuntimeAdaptiveMonitor? = null
    @Volatile private var currentTargetFps: Int = 60
    private val touching = AtomicInteger(0)
    @Volatile private var composing = false
    private val lastEditingMs = AtomicLong(0L)
    private val lastUserInteractionMs = AtomicLong(0L)
    private val windowFramesRendered = AtomicInteger(0)
    private val lastFrameRenderedMs = AtomicLong(0L)
    private val windowMaxFrameIntervalMs = AtomicLong(0L)

    // Adaptive client resolution state (native new_display + flex_display)
    @Volatile private var clientViewportWidthPx: Int = 0
    @Volatile private var clientViewportHeightPx: Int = 0
    @Volatile private var lastAppliedViewportW: Int = 0
    @Volatile private var lastAppliedViewportH: Int = 0
    @Volatile private var lastPlannedResolution: PlannedResolution? = null

    private val connectionGeneration = AtomicLong()
    private var connectionJob: Job? = null
    private var tapProbeJob: Job? = null
    internal data class KeyboardAction(val tap: Long, val type: Int?, val anchor: Float)
    private val _keyboardAction = kotlinx.coroutines.flow.MutableStateFlow<KeyboardAction?>(null)
    internal val keyboardAction = _keyboardAction.asStateFlow()
    private var tapNumber = 0L
    @Volatile private var previousEditor: ScrcpyEditorFocus.Sample? = null
    private var lastShowId: String? = null
    private var lastEditorTap: Pair<Long, Float>? = null
    private var localEditorOpen = false
    @Volatile private var keyboardSyncJob: Job? = null
    @Volatile private var keyboardSuppressed = false
    private var teardownPending: kotlinx.coroutines.CompletableDeferred<Unit>? = null
    private var adaptiveMonitorJob: Job? = null
    private var viewportResizeJob: Job? = null
    private val streamLoopJobs = mutableListOf<Job>()

    private val clipboardManager: ClipboardManager? =
        appContext.getSystemService(Context.CLIPBOARD_SERVICE) as? ClipboardManager
    private val clipboardListener = ClipboardManager.OnPrimaryClipChangedListener {
        val profile = activeProfile ?: return@OnPrimaryClipChangedListener
        if (!profile.clipboardAutosync) return@OnPrimaryClipChangedListener
        val text = localText() ?: return@OnPrimaryClipChangedListener
        if (!ScrcpyControlWriter.fitsClipboard(text)) return@OnPrimaryClipChangedListener
        synchronized(clipboardLock) {
            if (text == lastRemoteClipboard) return@OnPrimaryClipChangedListener
        }
        controlDispatcher?.enqueueSetClipboard(
            sequence = System.nanoTime(),
            text = text,
            paste = false,
        )
    }

    fun attachSurface(surface: Surface?) {
        pendingSurface = surface
        videoDecoder?.attachSurface(surface)
    }

    /**
     * Reports the current client viewport size in physical pixels.
     * Used both at startup (when `adaptiveResolution` is enabled) and for debounced live resize/rotation.
     */
    fun onClientViewportChanged(widthPx: Int, heightPx: Int) {
        if (widthPx <= 0 || heightPx <= 0) return
        clientViewportWidthPx = widthPx
        clientViewportHeightPx = heightPx

        val profile = activeProfile ?: return
        if (_uiState.value.phase != ScrcpyConnectionPhase.CONNECTED) return
        if (profile.videoSource != ScrcpyVideoSource.DISPLAY) return
        if (!profile.adaptiveResolution && (!profile.newDisplayEnabled || !profile.newDisplaySpec.isNullOrBlank())) return

        // A -> B -> A during an inset animation must cancel the pending B too.
        viewportResizeJob?.cancel()
        val dw = abs(widthPx - lastAppliedViewportW)
        val dh = abs(heightPx - lastAppliedViewportH)
        if (lastAppliedViewportW > 0 && dw < VIEWPORT_RESIZE_THRESHOLD_PX && dh < VIEWPORT_RESIZE_THRESHOLD_PX) {
            return
        }

        viewportResizeJob = scope.launch {
            delay(VIEWPORT_RESIZE_DEBOUNCE_MS)
            // A resize can detach Android's input window in the middle of a drag.
            // A newer viewport, a disconnect or a cancellation supersedes this request.
            while (touching.get() != 0) delay(50L)
            if (!isActive || closed.get() || _uiState.value.phase != ScrcpyConnectionPhase.CONNECTED) return@launch
            if (activeProfile !== profile || widthPx != clientViewportWidthPx || heightPx != clientViewportHeightPx) return@launch
            handleViewportResizeDebounced(profile, widthPx, heightPx)
        }
    }

    @Synchronized fun connect(
        profile: ScrcpyProfile,
        overrideAuth: SshAuth? = null,
        usbDevice: UsbDevice? = null,
    ) {
        if (closed.get()) return
        disconnect()
        val generation = connectionGeneration.get()
        fun current() = !closed.get() && connectionGeneration.get() == generation
        fun publishPhase(phase: ScrcpyConnectionPhase) {
            _uiState.update { if (current()) it.copy(phase = phase) else it }
        }
        activeProfile = profile
        localImeRequested = profile.localImeTakeover && profile.videoSource == ScrcpyVideoSource.DISPLAY
        _uiState.value = ScrcpySessionUiState(
            phase = ScrcpyConnectionPhase.CONNECTING_TRANSPORT,
            isCameraMode = profile.videoSource == ScrcpyVideoSource.CAMERA,
            displayPowerOn = !profile.turnScreenOff,
        )
        val previousTeardown = teardownPending
        connectionJob = scope.launch {
            try {
                previousTeardown?.await()
                if (!current()) return@launch
                val createdTransport = openTransport(profile, overrideAuth, usbDevice)
                val accepted = synchronized(this@ScrcpySessionController) {
                    current().also { if (it) transport = createdTransport }
                }
                if (!accepted) {
                    createdTransport.close()
                    return@launch
                }
                val keyPair = AdbKeyStore(appContext).getOrCreate()
                val client = AdbClient(
                    transport = createdTransport,
                    keyPair = keyPair,
                )
                synchronized(this@ScrcpySessionController) {
                    if (!current()) return@launch
                    adbClient = client
                    fun script(name: String) = appContext.assets.open("phone-input/$name.sh").bufferedReader().use { it.readText() }
                    remoteImeSetting = ScrcpyRemoteImeSetting(
                        acquire = { hardware ->
                            val mode = if (hardware) 1 else 0
                            val link = client.openStream("shell:rdpsync_hardware=$mode\n" + script("lease"), timeoutMs = 4_000L)
                            ScrcpyImeLease(link, scope) {
                                if (client === adbClient) keyboardSuppressed = false
                            }
                        },
                        show = {
                            val result = client.execShell(script("show"), timeoutMs = 2_500L)
                            check(result.trim() == "OK")
                        },
                    )
                }
                client.connect(
                    onAwaitingDeviceAuth = {
                        publishPhase(ScrcpyConnectionPhase.AWAITING_DEVICE_AUTH)
                    },
                )

                val sync = AdbSyncClient(client)
                synchronized(this@ScrcpySessionController) {
                    if (!current()) return@launch
                    syncClient = sync
                }

                publishPhase(ScrcpyConnectionPhase.DEPLOYING_SERVER)
                ScrcpyServerOptions.ensureServerDeployed(
                    adbClient = client,
                    syncClient = sync,
                    loadServerBytes = {
                        appContext.assets.open(ScrcpyServerOptions.ASSET_PATH).use { it.readBytes() }
                    },
                )

                publishPhase(ScrcpyConnectionPhase.STARTING_STREAM)

                // Stage 1: Capability / UHID pre-probe in DISPLAY mode, using true A_OPEN -> A_OKAY 1-RTT
                // measured on the capability probe stream (no extra `execShell("true")` process forks).
                val probe: ScrcpyDeviceProbe? = if (profile.videoSource == ScrcpyVideoSource.DISPLAY) {
                    val probeOut = runCatching { client.execShell(ScrcpyAdaptivePolicy.PROBE_COMMAND) }.getOrNull()
                    val rttMs = client.lastOpenRttMs.takeIf { it > 0L } ?: 1L
                    ScrcpyAdaptivePolicy.parseProbeOutput(probeOut, rttMs)
                } else {
                    null
                }
                if (!current()) return@launch
                latestProbe = probe

                val adaptiveDecision = if (probe != null &&
                    profile.qualityPreset == ScrcpyQualityPreset.AUTO &&
                    profile.videoSource == ScrcpyVideoSource.DISPLAY
                ) {
                    ScrcpyAdaptivePolicy.resolve(profile, probe)
                } else {
                    null
                }
                latestDecision = adaptiveDecision

                var launchProfile = adaptiveDecision?.effectiveProfile ?: profile

                // Apply RDP-like adaptive client resolution via native `new_display + flex_display`
                // without ever mutating Display 0 via `wm size`/`wm density`.
                if (profile.adaptiveResolution && profile.videoSource == ScrcpyVideoSource.DISPLAY) {
                    val vpW = clientViewportWidthPx.takeIf { it > 0 } ?: appContext.resources.displayMetrics.widthPixels
                    val vpH = clientViewportHeightPx.takeIf { it > 0 } ?: appContext.resources.displayMetrics.heightPixels
                    if (vpW > 0 && vpH > 0) {
                        val tierMaxSize = ScrcpyServerOptions.effectiveMaxSize(launchProfile)
                        val planned = ScrcpyResolutionPlanner.plan(
                            clientWidthPx = vpW,
                            clientHeightPx = vpH,
                            isSoftwareOnly = probe?.isSoftwareOnly ?: false,
                            cpuCores = probe?.cpuCount ?: 0,
                            tierMaxSize = tierMaxSize,
                            physMetrics = probe?.displayMetrics,
                        )
                        if (planned != null) {
                            lastPlannedResolution = planned
                            lastAppliedViewportW = vpW
                            lastAppliedViewportH = vpH
                            launchProfile = launchProfile.copy(
                                newDisplayEnabled = true,
                                newDisplaySpec = planned.toNewDisplaySpec(),
                            )
                        }
                    }
                }

                currentTargetFps = launchProfile.maxFps.takeIf { it > 0 } ?: 60
                if (!current()) return@launch
                val session = startProtocolAndPipelines(
                    client = client,
                    baseProfile = profile,
                    launchProfile = launchProfile,
                    probe = probe,
                    summaryLabel = adaptiveDecision?.summaryLabel?.takeIf { it.isNotBlank() },
                )

                if (profile.clipboardAutosync && profile.videoSource == ScrcpyVideoSource.DISPLAY) {
                    withContext(Dispatchers.Main) {
                        if (current()) runCatching { clipboardManager?.addPrimaryClipChangedListener(clipboardListener) }
                    }
                }

                // The same control channel adjusts the encoder without replacing the display.
                if (!current() || protocolSession !== session) return@launch
                if (adaptiveDecision != null &&
                    adaptiveDecision.ladder.size > 1 && probe != null) {
                    val monitor = ScrcpyRuntimeAdaptiveMonitor(
                        ladder = adaptiveDecision.ladder,
                        initialTierIndex = adaptiveDecision.tierIndex,
                        initialNowMs = SystemClock.elapsedRealtime(),
                    )
                    synchronized(this@ScrcpySessionController) {
                        if (!current() || protocolSession !== session) return@launch
                        runtimeMonitor = monitor
                        startAdaptiveMonitorLoop(profile, probe, adaptiveDecision.ladder, monitor)
                    }
                }

            } catch (ex: Exception) {
                if (current()) scope.launch(Dispatchers.Main) {
                    if (current()) {
                        disconnect()
                        _uiState.update { it.copy(phase = ScrcpyConnectionPhase.ERROR,
                            errorMessage = ex.message ?: ex.javaClass.simpleName) }
                    }
                }
            }
        }
    }

    private fun startProtocolAndPipelines(
        client: AdbClient,
        baseProfile: ScrcpyProfile,
        launchProfile: ScrcpyProfile,
        probe: ScrcpyDeviceProbe?,
        summaryLabel: String?,
    ): ScrcpyProtocolSession {
        val session = ScrcpyProtocolSession.start(
            adbClient = client,
            profile = launchProfile,
            controlEnabled = true,
        )

        val writer = session.controlWriter
        val dispatcher = writer?.let {
            ScrcpyControlDispatcher(
                writer = it,
                maxBatchBytes = minOf(ScrcpyControlDispatcher.MAX_BATCH_BYTES, client.peerMaxData),
                moveMinIntervalMs = ScrcpyControlDispatcher.DEFAULT_MOVE_MIN_INTERVAL_MS,
                externalRttProvider = { session.controlStream?.ewmaWriteRttMs ?: -1L },
                onError = { failStream(session, it.message ?: "Control channel closed") },
            )
        }

        val health = ScrcpyPlaybackHealth().apply { sessionChanged() }
        val decoder = ScrcpyVideoDecoder(
            codecId = session.videoCodecId,
            recorderProvider = { recorder },
            onFrameRendered = { nowMs, width, height ->
                health.presented()
                if (protocolSession === session) {
                    recordRenderedFrame(nowMs)
                    // The session header can precede the first image of a rotation.
                    // Switch projection and input geometry together on decoder output.
                    val current = _uiState.value
                    if (!current.hasVideo || current.videoWidth != width || current.videoHeight != height) {
                        _uiState.update {
                            if (protocolSession === session) it.copy(hasVideo = true,
                                videoWidth = width, videoHeight = height) else it
                        }
                    }
                }
            },
            onReferencesLost = health::referencesLost,
        )

        val audio = if (session.audioStream != null && session.audioCodecId != ScrcpyCodecIds.DISABLED) {
            ScrcpyAudioPlayer(
                codecId = session.audioCodecId,
                recorderProvider = { recorder },
            )
        } else {
            null
        }
        // Publish every resource together. Cancellation may have won during blocking ADB startup.
        val installed = synchronized(this) {
            (client === adbClient && !closed.get()).also { valid ->
                if (valid) {
                    protocolSession = session
                    controlDispatcher = dispatcher
                    videoDecoder = decoder
                    audio?.setMuted(_uiState.value.isMuted)
                    audioPlayer = audio
                    pendingSurface?.let { decoder.attachSurface(it) }
                }
            }
        }
        if (!installed) {
            runCatching { dispatcher?.close() }
            runCatching { decoder.close() }
            runCatching { audio?.close() }
            runCatching { session.close() }
            throw IOException("Session cancelled")
        }

        val uhidAllowed = probe?.uhidAvailable == true
        var uhidActive = false
        var uhidDegraded = false

        if (dispatcher != null && baseProfile.videoSource == ScrcpyVideoSource.DISPLAY) {
            if (baseProfile.turnScreenOff) {
                dispatcher.enqueueSetDisplayPower(false)
            }
            if (baseProfile.inputMode == ScrcpyInputMode.UHID) {
                if (uhidAllowed) {
                    dispatcher.enqueueUhidCreate(
                        ScrcpyUhidHelper.MOUSE_ID,
                        ScrcpyUhidHelper.VENDOR_ID,
                        ScrcpyUhidHelper.PRODUCT_ID_MOUSE,
                        "RdpSync UHID Mouse",
                        ScrcpyUhidHelper.MOUSE_REPORT_DESC,
                    )
                    uhidActive = true
                } else {
                    uhidDegraded = true
                }
            }
        }

        synchronized(this) {
            if (protocolSession !== session || closed.get()) throw IOException("Session cancelled")
            _uiState.value = _uiState.value.copy(
                phase = ScrcpyConnectionPhase.CONNECTED,
                deviceName = session.deviceName.ifBlank { baseProfile.name },
                audioDegraded = session.audioDegraded,
                uhidActive = uhidActive,
                uhidDegraded = uhidDegraded,
                localImeTakeover = localImeRequested,
                remoteInputAnchor = if (localEditorOpen) _uiState.value.remoteInputAnchor else null,
                adaptiveSummary = summaryLabel ?: _uiState.value.adaptiveSummary,
                errorMessage = null,
            )

            startSessionLoops(session, decoder, audio, health)
            if (dispatcher != null && baseProfile.videoSource == ScrcpyVideoSource.DISPLAY) {
                updateRemoteKeyboardLocked(dispatcher, uhidAllowed)
            }
            if (baseProfile.adaptiveResolution && clientViewportWidthPx > 0 && clientViewportHeightPx > 0) {
                onClientViewportChanged(clientViewportWidthPx, clientViewportHeightPx)
            }
        }
        return session
    }

    private fun recordRenderedFrame(nowMs: Long) {
        windowFramesRendered.incrementAndGet()
        val prev = lastFrameRenderedMs.getAndSet(nowMs)
        if (prev > 0L) {
            val interval = (nowMs - prev).coerceAtLeast(0L)
            var currentMax = windowMaxFrameIntervalMs.get()
            while (interval > currentMax && !windowMaxFrameIntervalMs.compareAndSet(currentMax, interval)) {
                currentMax = windowMaxFrameIntervalMs.get()
            }
        }
    }

    private fun startAdaptiveMonitorLoop(
        baseProfile: ScrcpyProfile,
        probe: ScrcpyDeviceProbe,
        ladder: List<com.rdp.sync.scrcpy.protocol.AdaptiveTier>,
        monitor: ScrcpyRuntimeAdaptiveMonitor,
    ) {
        adaptiveMonitorJob?.cancel()
        adaptiveMonitorJob = scope.launch {
            var lastWindow = SystemClock.elapsedRealtime()
            var lastStream = protocolSession?.controlStream
            var lastAck = 0L
            while (isActive && !closed.get()) {
                delay(ScrcpyRuntimeAdaptiveMonitor.EVAL_INTERVAL_MS)
                if (_uiState.value.phase != ScrcpyConnectionPhase.CONNECTED) continue

                val nowMs = SystemClock.elapsedRealtime()
                val frames = windowFramesRendered.getAndSet(0)
                val maxInterval = windowMaxFrameIntervalMs.getAndSet(0L)
                val session = protocolSession ?: continue
                val stream = session.controlStream ?: continue
                val elapsed = (nowMs - lastWindow).coerceAtLeast(1L)
                lastWindow = nowMs
                val traffic = session.pressure.sample(elapsed)
                val renderedFps = (frames * 1000L / elapsed).toInt()
                val sinceInput = nowMs - lastUserInteractionMs.get()
                if (stream !== lastStream) {
                    lastStream = stream
                    lastAck = 0L
                    monitor.reset(monitor.currentTierIndex, nowMs)
                    continue
                }
                val ack = stream.acknowledgedWrites
                if (recorder != null) {
                    monitor.reset(monitor.currentTierIndex, nowMs)
                    lastAck = ack
                    continue
                }
                val ctrlRtt = if (ack != lastAck) stream.ewmaWriteRttMs else -1L
                lastAck = ack

                val action = monitor.evaluate(
                    AdaptiveTelemetrySample(
                        nowMs = nowMs,
                        controlRttMs = ctrlRtt,
                        renderedFps = renderedFps,
                        targetFps = currentTargetFps,
                        maxFrameIntervalMs = maxInterval,
                        isInteractiveActive = touching.get() != 0 || sinceInput < 180 || editing(nowMs),
                        recentInput = sinceInput <= INTERACTIVE_ACTIVE_WINDOW_MS,
                        pendingMs = stream.oldestPendingWriteMs,
                        traffic = traffic,
                    )
                )

                val previous = latestDecision ?: continue
                val prior = previous.effectiveProfile
                if (action is AdaptiveMonitorAction.Hold && monitor.bitRate == prior.videoBitRate) continue
                synchronized(this@ScrcpySessionController) {
                    val dispatcher = controlDispatcher ?: return@synchronized
                    if (closed.get() || session !== protocolSession || runtimeMonitor !== monitor) return@synchronized
                    val now = SystemClock.elapsedRealtime()
                    if (recorder != null || (action is AdaptiveMonitorAction.SwitchTier &&
                        (touching.get() != 0 || now - lastUserInteractionMs.get() < 180 || editing(now)))) {
                        monitor.reset(previous.tierIndex, now)
                        return@synchronized
                    }
                    // Only the viewport planner owns a virtual display's dimensions.
                    val next = ScrcpyAdaptivePolicy.resolveTier(
                        baseProfile, probe, monitor.currentTierIndex, ladder,
                        ctrlRtt.takeIf { it > 0 } ?: previous.rttMs, monitor.bitRate,
                        prior.maxSize.takeIf { baseProfile.newDisplayEnabled || baseProfile.adaptiveResolution },
                    )
                    val effective = next.effectiveProfile
                    val format = effective.maxFps != prior.maxFps || effective.maxSize != prior.maxSize
                    if (format || effective.videoBitRate != prior.videoBitRate) {
                        dispatcher.enqueueBarrier(ScrcpyControlWriter.encodeVideoTune(
                            effective.videoBitRate, if (format) effective.maxSize else 0, if (format) effective.maxFps else 0,
                        ))
                    }
                    session.videoStream.limitVideoCredit(
                        ScrcpyStreamPressure.videoCredit(effective.videoBitRate, probe.rttMs),
                    )
                    currentTargetFps = effective.maxFps
                    latestDecision = next
                    _uiState.update { it.copy(adaptiveSummary = next.summaryLabel) }
                }
            }
        }
    }

    private suspend fun handleViewportResizeDebounced(profile: ScrcpyProfile, widthPx: Int, heightPx: Int) {
        val probe = latestProbe
        val tierMaxSize = latestDecision?.effectiveProfile?.let { ScrcpyServerOptions.effectiveMaxSize(it) }
            ?: ScrcpyServerOptions.effectiveMaxSize(profile)
        val planned = ScrcpyResolutionPlanner.plan(
            clientWidthPx = widthPx,
            clientHeightPx = heightPx,
            isSoftwareOnly = probe?.isSoftwareOnly ?: false,
            cpuCores = probe?.cpuCount ?: 0,
            tierMaxSize = tierMaxSize,
            physMetrics = probe?.displayMetrics,
        ) ?: return

        lastAppliedViewportW = widthPx
        lastAppliedViewportH = heightPx

        val previous = lastPlannedResolution
        if ((profile.newDisplayEnabled || profile.adaptiveResolution) &&
            (planned.width != previous?.width || planned.height != previous?.height)) {
            lastPlannedResolution = planned
            controlDispatcher?.enqueueResizeDisplay(planned.width, planned.height)
        }
    }

    private fun failStream(session: ScrcpyProtocolSession, reason: String) {
        if (closed.get() || protocolSession !== session) return
        scope.launch(Dispatchers.Main) {
            if (closed.get() || protocolSession !== session) return@launch
            disconnect()
            _uiState.update { it.copy(phase = ScrcpyConnectionPhase.ERROR, errorMessage = reason) }
        }
    }

    private fun startSessionLoops(
        session: ScrcpyProtocolSession,
        decoder: ScrcpyVideoDecoder,
        audio: ScrcpyAudioPlayer?,
        health: ScrcpyPlaybackHealth,
    ) {
        val jobs = mutableListOf<Job>()

        jobs += scope.launch {
            var nextSample = 0L
            val stream = session.controlStream
            while (isActive && !closed.get() && protocolSession === session) {
                delay(250)
                if (!isActive || protocolSession !== session) break
                val now = SystemClock.elapsedRealtime()
                val waiting = stream?.oldestPendingWriteMs ?: 0L
                if (now >= nextSample) {
                    nextSample = now + 1_000
                    val output = decoder.telemetry.value
                    val sample = output.copy(
                        fps = if (now - lastFrameRenderedMs.get() > 1_500) 0 else output.fps,
                        controlRttMs = (stream?.ewmaWriteRttMs ?: 0L).coerceAtLeast(0L),
                        videoBacklogMs = session.pressure.backlogMs(now),
                        waitingForAckMs = waiting.takeIf { it >= 1_000 } ?: 0L,
                    )
                    // Remote capture timestamps do not measure a network round trip. Only
                    // actual ADB acknowledgements may appear as RTT in the optional HUD.
                    _uiState.update { if (protocolSession === session) it.copy(telemetry = sample) else it }
                }
                if (session.pressure.controlTimedOut(now, waiting, stream?.acknowledgedWrites ?: 0L)) {
                    failStream(session, "控制通道长时间没有响应，请重新连接。")
                    break
                }
                val enabled = pendingSurface?.isValid == true && stream != null
                when (health.evaluate(now, enabled)) {
                    ScrcpyPlaybackHealth.Action.RESET_VIDEO -> {
                        decoder.invalidateDecoder()
                        controlDispatcher?.enqueueResetVideo()
                    }
                    ScrcpyPlaybackHealth.Action.RETRY_CONNECTION -> {
                        failStream(session, "Video decoder stopped responding")
                        break
                    }
                    ScrcpyPlaybackHealth.Action.HOLD -> Unit
                }
            }
        }

        // Video reader loop
        jobs += scope.launch {
            try {
                while (isActive && !closed.get()) {
                    val pkt = session.videoReader.readNext() ?: throw IOException("Video channel closed")
                    if (!isActive || protocolSession !== session) return@launch
                    if (pkt is ScrcpyPacket.Session && pkt.width > 0 && pkt.height > 0) {
                        session.pressure.resetVideo()
                        health.sessionChanged()
                    }
                    if (pkt is ScrcpyPacket.Frame) {
                        val now = SystemClock.elapsedRealtime()
                        session.pressure.received(now, pkt.ptsUs, pkt.data.size)
                        health.received(now)
                    }
                    decoder.onPacket(pkt)
                }
            } catch (ex: Exception) {
                if (isActive) failStream(session, ex.message ?: "Video channel closed")
            }
        }

        // Audio reader loop
        val aReader = session.audioReader
        if (aReader != null && audio != null) {
            jobs += scope.launch {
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
            jobs += scope.launch {
                runCatching {
                    while (isActive && !closed.get()) {
                        val msg = dReader.readNext() ?: throw IOException("Control channel closed")
                        if (!isActive || protocolSession !== session) return@launch
                        if (msg is ScrcpyDeviceMessage.Clipboard) {
                            synchronized(clipboardLock) { lastRemoteClipboard = msg.text }
                            withContext(Dispatchers.Main) {
                                if (!isActive || protocolSession !== session) return@withContext
                                runCatching {
                                    clipboardManager?.setPrimaryClip(ClipData.newPlainText("RdpSync", msg.text))
                                }
                            }
                        }
                    }
                }.onFailure { if (isActive) failStream(session, it.message ?: "Control channel closed") }
            }
        }

        synchronized(streamLoopJobs) {
            streamLoopJobs.addAll(jobs)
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

    // --- Control actions (all routed non-blockingly through ScrcpyControlDispatcher) ---

    fun sendKeycode(action: Int, keycode: Int, repeat: Int = 0, metastate: Int = 0) {
        val dispatcher = controlDispatcher ?: return
        lastUserInteractionMs.set(SystemClock.elapsedRealtime())
        if (_uiState.value.uhidActive && imeUhidKeyboardRegistered && keyboardSuppressed &&
            remoteImeSetting?.hardwareReady == true) {
            val report = ScrcpyUhidHelper.keyReport(keycode, metastate, down = action == KeyEvent.ACTION_DOWN)
            if (report != null) dispatcher.enqueueUhidInput(ScrcpyUhidHelper.KEYBOARD_ID, report)
            else dispatcher.enqueueKeycode(action, keycode, repeat, metastate)
        } else {
            dispatcher.enqueueKeycode(action, keycode, repeat, metastate)
        }
    }

    fun sendTapKey(keycode: Int) {
        if (keycode == KeyEvent.KEYCODE_HOME || keycode == KeyEvent.KEYCODE_APP_SWITCH ||
            keycode == KeyEvent.KEYCODE_BACK || keycode == KeyEvent.KEYCODE_POWER) cancelInputProbe()
        val dispatcher = controlDispatcher ?: return
        lastUserInteractionMs.set(SystemClock.elapsedRealtime())
        dispatcher.enqueueKeycode(KeyEvent.ACTION_DOWN, keycode)
        dispatcher.enqueueKeycode(KeyEvent.ACTION_UP, keycode)
    }

    fun sendBackOrScreenOn() {
        cancelInputProbe()
        val dispatcher = controlDispatcher ?: return
        lastUserInteractionMs.set(SystemClock.elapsedRealtime())
        dispatcher.enqueueBackOrScreenOn(KeyEvent.ACTION_DOWN)
        dispatcher.enqueueBackOrScreenOn(KeyEvent.ACTION_UP)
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
        val dispatcher = controlDispatcher ?: return
        lastUserInteractionMs.set(SystemClock.elapsedRealtime())
        val mask = 1 shl pointerId.toInt()
        if (action == android.view.MotionEvent.ACTION_DOWN) touching.getAndUpdate { it or mask }
        dispatcher.enqueueTouch(action, pointerId, x, y, screenWidth, screenHeight, pressure)
        if (action == android.view.MotionEvent.ACTION_UP || action == android.view.MotionEvent.ACTION_CANCEL)
            touching.getAndUpdate { it and mask.inv() }
    }

    fun sendScroll(x: Int, y: Int, screenWidth: Int, screenHeight: Int, hScroll: Float, vScroll: Float) {
        val dispatcher = controlDispatcher ?: return
        lastUserInteractionMs.set(SystemClock.elapsedRealtime())
        dispatcher.enqueueScroll(x, y, screenWidth, screenHeight, hScroll, vScroll)
    }

    // Keep the screen geometry stable across composition and its following commit.
    // Pre-edit text stays entirely with the controller IME.
    fun setImeComposing(active: Boolean) {
        if (active || composing) lastEditingMs.set(SystemClock.elapsedRealtime())
        composing = active
    }

    private fun editing(now: Long) = composing || keyboardSyncJob?.isActive == true ||
        tapProbeJob?.isActive == true || now - lastEditingMs.get() < 1_200L

    fun sendTextOrUnicode(text: String) {
        if (text.isEmpty()) return
        lastEditingMs.set(SystemClock.elapsedRealtime())
        val dispatcher = controlDispatcher ?: return
        lastUserInteractionMs.set(SystemClock.elapsedRealtime())
        if (!ScrcpyControlWriter.fitsClipboard(text)) {
            scope.launch(Dispatchers.Main) {
                android.widget.Toast.makeText(appContext, com.rdp.sync.R.string.scrcpy_clipboard_too_large,
                    android.widget.Toast.LENGTH_SHORT).show()
            }
            return
        }
        dispatcher.enqueueTextOrUnicode(text)
    }

    // Only read actual text. Coercing a content URI on the input thread may
    // synchronously open an entire file from a clipboard provider.
    private fun localText(): String? = runCatching {
        clipboardManager?.primaryClip?.takeIf { it.itemCount > 0 }
            ?.getItemAt(0)?.text?.toString()?.takeIf { it.isNotEmpty() }
    }.getOrNull()

    fun pasteLocalClipboardToRemote() {
        localText()?.let(::sendTextOrUnicode)
    }

    @Synchronized fun setLocalImeTakeover(enabled: Boolean) {
        if (closed.get() || _uiState.value.isCameraMode || enabled == localImeRequested) return
        localImeRequested = enabled
        previousEditor = null
        if (!enabled) clearRemoteInputFocus()
        _uiState.update { it.copy(localImeTakeover = enabled) }
        updateRemoteKeyboardLocked(controlDispatcher ?: return, latestProbe?.uhidAvailable == true, reveal = !enabled)
    }

    @Synchronized fun cancelInputProbe() {
        tapNumber++
        _keyboardAction.value = null
        lastEditorTap = null
        tapProbeJob?.cancel()
        tapProbeJob = null
    }

    @Synchronized fun clearRemoteInputFocus() {
        localEditorOpen = false
        composing = false
        cancelInputProbe()
        _uiState.update { it.copy(remoteInputAnchor = null) }
    }

    @Synchronized fun requestLocalKeyboard(): Boolean {
        val state = _uiState.value
        if (closed.get() || state.isCameraMode || state.phase != ScrcpyConnectionPhase.CONNECTED) return false
        setLocalImeTakeover(true)
        localEditorOpen = true
        val anchor = lastEditorTap?.takeIf { SystemClock.elapsedRealtime() - it.first in 0..3_000L }?.second
        cancelInputProbe()
        _uiState.update { it.copy(remoteInputAnchor = anchor) }
        return true
    }

    // A virtual display policy or the mirrored IME's own dismissal can confirm
    // suppression independently of the hardware keyboard registration.
    fun remoteKeyboardSuppressed() = keyboardSuppressed || localImeRequested && previousEditor?.confirmedHidden == true

    suspend fun awaitLocalKeyboard(): Boolean {
        if (!remoteKeyboardSuppressed()) keyboardSyncJob?.join()
        return synchronized(this) {
            !closed.get() && localEditorOpen && localImeRequested &&
                _uiState.value.phase == ScrcpyConnectionPhase.CONNECTED
        }
    }

    @Synchronized fun onRemoteScreenTapped(anchor: Float) {
        val st = _uiState.value
        if (st.phase != ScrcpyConnectionPhase.CONNECTED || st.isCameraMode) return
        if (!localImeRequested) return
        val client = adbClient ?: return
        cancelInputProbe()
        val id = tapNumber
        val virtual = activeProfile?.let { it.newDisplayEnabled || it.adaptiveResolution } == true
        val query = if (virtual) ScrcpyEditorFocus.VIRTUAL_QUERY else ScrcpyEditorFocus.QUERY
        val started = SystemClock.elapsedRealtime()
        tapProbeJob = scope.launch {
            // Only a completed tap can start a probe. Start it in parallel with
            // keyboard registration. A slow reply cannot reopen an old editor.
            delay(105L)
            var settlingRequest: ScrcpyEditorFocus.Sample? = null
            for (attempt in 0..6) {
                val deadline = if (settlingRequest == null) 2_400L else 4_000L
                val remaining = deadline - (SystemClock.elapsedRealtime() - started)
                if (remaining < 1L) return@launch
                val out = runCatching {
                    client.execShell(query, timeoutMs = remaining.coerceAtMost(2_200L))
                }.getOrNull() ?: return@launch
                val age = SystemClock.elapsedRealtime() - started
                val sample = ScrcpyEditorFocus.sample(out, (age + 85L).coerceAtMost(deadline), virtual, settlingRequest)
                if (sample.inputType != null && !sample.confirmedHidden) keyboardSyncJob?.join()
                val retry = synchronized(this@ScrcpySessionController) {
                    if (!isActive || id != tapNumber || client !== adbClient || !localImeRequested ||
                        SystemClock.elapsedRealtime() - started > deadline ||
                        _uiState.value.phase != ScrcpyConnectionPhase.CONNECTED) return@launch
                    val suppressed = keyboardSuppressed || sample.confirmedHidden
                    // Do not give up before the first dismissal arrives on a
                    // device without a hardware keyboard. An actual transfer
                    // still requires independent confirmation of suppression.
                    val intent = sample.follows(settlingRequest) &&
                        sample.shouldOpen(previousEditor, lastShowId, policyHidden = true)
                    val open = intent && sample.canTakeOver(suppressed)
                    if (intent && !open && sample.recentShow) {
                        settlingRequest = sample
                    }
                    val settling = intent && !open && settlingRequest != null && age < 3_600L
                    val transition = attempt == 0 && !open && age < 850L && sample.inputType != null &&
                        !sample.focusOnNavigation && (intent || sample.recentFocus && !sample.recentShow)
                    if (attempt < 6 && (settling || transition)) {
                        true // InputReader or the IME may still be finishing the transition.
                    } else {
                        val previous = previousEditor
                        previousEditor = sample
                        lastShowId = sample.requestId ?: lastShowId
                        if (open) {
                            lastEditorTap = started to anchor
                            _keyboardAction.value = KeyboardAction(id, sample.inputType, anchor)
                        } else if (localEditorOpen && (sample.hidden || sample.inputViewVisible == true ||
                                sample.inputType == null && sample.sequence != null ||
                                previous?.windowId != null && sample.windowId != null && previous.windowId != sample.windowId)
                        ) {
                            _keyboardAction.value = KeyboardAction(id, null, anchor)
                        }
                        false
                    }
                }
                if (!retry) break
                delay(if (attempt == 0) 160L else 340L)
            }
        }
    }

    @Synchronized internal fun acceptKeyboardAction(action: KeyboardAction): Boolean {
        if (!_keyboardAction.compareAndSet(action, null) || action.tap != tapNumber ||
            !localImeRequested || closed.get() || _uiState.value.phase != ScrcpyConnectionPhase.CONNECTED) return false
        if (action.type != null && !remoteKeyboardSuppressed()) return false
        localEditorOpen = action.type != null
        _uiState.update { it.copy(remoteInputAnchor = action.anchor.takeIf { localEditorOpen }) }
        return true
    }

    // Only queue local work while holding the controller lock. Never wait for the
    // settings service before starting video, or on the UI thread during a toggle.
    private fun updateRemoteKeyboardLocked(
        dispatcher: ScrcpyControlDispatcher,
        uhidAllowed: Boolean,
        reveal: Boolean = false,
    ) {
        dispatcher.enqueueBarrier(ScrcpyControlWriter.encodeKeyboardPolicy(localImeRequested))
        if (localImeRequested && uhidAllowed && !imeUhidKeyboardRegistered) {
            dispatcher.enqueueUhidCreate(
                ScrcpyUhidHelper.KEYBOARD_ID,
                ScrcpyUhidHelper.VENDOR_ID,
                ScrcpyUhidHelper.PRODUCT_ID_KEYBOARD,
                "RdpSync UHID Keyboard",
                ScrcpyUhidHelper.KEYBOARD_REPORT_DESC,
            )
            imeUhidKeyboardRegistered = true
        } else if (!localImeRequested && imeUhidKeyboardRegistered) {
            dispatcher.enqueueUhidDestroy(ScrcpyUhidHelper.KEYBOARD_ID)
            imeUhidKeyboardRegistered = false
        }
        val setting = remoteImeSetting ?: return
        val session = protocolSession
        val requested = localImeRequested
        keyboardSuppressed = false
        setting.request(requested, useSoftware = !uhidAllowed, reveal = reveal)
        keyboardSyncJob = scope.launch {
            val applied = syncKeyboardSetting(setting)
            if (isActive && session === protocolSession && requested == localImeRequested) {
                keyboardSuppressed = requested && applied
                if (reveal && !applied) launch(Dispatchers.Main) {
                    if (session === protocolSession && !localImeRequested) android.widget.Toast.makeText(
                        appContext, com.rdp.sync.R.string.scrcpy_ime_show_failed, android.widget.Toast.LENGTH_SHORT,
                    ).show()
                }
            }
        }
    }

    private fun syncKeyboardSetting(setting: ScrcpyRemoteImeSetting): Boolean {
        return try {
            setting.reconcile()
        } catch (_: Exception) {
            // The ADB client may already be closed. Do not abort teardown or playback.
            android.util.Log.w("Scrcpy", "Remote keyboard preference unavailable")
            false
        }
    }

    fun toggleMute() {
        val next = !_uiState.value.isMuted
        audioPlayer?.setMuted(next)
        _uiState.value = _uiState.value.copy(isMuted = next)
    }

    fun toggleDisplayPower() {
        val next = !_uiState.value.displayPowerOn
        val dispatcher = controlDispatcher ?: return
        dispatcher.enqueueSetDisplayPower(next)
        _uiState.value = _uiState.value.copy(displayPowerOn = next)
    }

    fun refreshVideo() {
        controlDispatcher?.enqueueResetVideo()
    }

    fun rotateDevice() {
        controlDispatcher?.enqueueRotateDevice()
    }

    fun expandNotifications() {
        controlDispatcher?.enqueueExpandNotificationPanel()
    }

    fun expandSettings() {
        controlDispatcher?.enqueueExpandSettingsPanel()
    }

    fun toggleTorch() {
        val next = !_uiState.value.torchEnabled
        val dispatcher = controlDispatcher ?: return
        dispatcher.enqueueCameraSetTorch(next)
        _uiState.value = _uiState.value.copy(torchEnabled = next)
    }

    fun cameraZoomIn() {
        controlDispatcher?.enqueueCameraZoomIn()
    }

    fun cameraZoomOut() {
        controlDispatcher?.enqueueCameraZoomOut()
    }

    fun resizeVirtualDisplay(width: Int, height: Int) {
        val profile = activeProfile ?: return
        if ((!profile.newDisplayEnabled && !profile.adaptiveResolution) || width !in 1..65535 || height !in 1..65535) return
        controlDispatcher?.enqueueResizeDisplay(width, height)
    }

    fun startApp(packageName: String) {
        controlDispatcher?.enqueueStartApp(packageName)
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
            controlDispatcher?.enqueueResetVideo()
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
            runCatching { controlDispatcher?.enqueueScanFile(remotePath) }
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

    @Synchronized fun disconnect() {
        connectionGeneration.incrementAndGet()
        connectionJob?.cancel()
        connectionJob = null
        activeProfile = null
        cancelInputProbe()
        previousEditor = null
        lastShowId = null
        localEditorOpen = false
        composing = false
        lastEditingMs.set(0L)
        keyboardSyncJob = null
        keyboardSuppressed = false
        lastRemoteClipboard = null
        tapProbeJob?.cancel()
        tapProbeJob = null
        adaptiveMonitorJob?.cancel()
        adaptiveMonitorJob = null
        viewportResizeJob?.cancel()
        viewportResizeJob = null
        synchronized(streamLoopJobs) {
            streamLoopJobs.forEach { it.cancel() }
            streamLoopJobs.clear()
        }
        runCatching { clipboardManager?.removePrimaryClipChangedListener(clipboardListener) }

        lastPlannedResolution = null

        val detachedIme = remoteImeSetting
        detachedIme?.retire()
        remoteImeSetting = null

        val wasUhidActive = _uiState.value.uhidActive
        val wasImeUhid = imeUhidKeyboardRegistered
        imeUhidKeyboardRegistered = false

        val detachedDispatcher = controlDispatcher
        controlDispatcher = null
        val detachedRecorder = recorder
        recorder = null
        val detachedAudio = audioPlayer
        audioPlayer = null
        val detachedVideo = videoDecoder
        videoDecoder = null
        val detachedProtocol = protocolSession
        protocolSession = null
        syncClient = null
        val detachedClient = adbClient
        adbClient = null
        val detachedTransport = transport
        transport = null

        runtimeMonitor = null
        latestProbe = null
        latestDecision = null
        lastAppliedViewportW = 0
        lastAppliedViewportH = 0
        touching.set(0)
        lastUserInteractionMs.set(0L)
        lastFrameRenderedMs.set(0L)
        windowFramesRendered.set(0)
        windowMaxFrameIntervalMs.set(0L)
        if (!closed.get() && _uiState.value.phase != ScrcpyConnectionPhase.IDLE) {
            _uiState.value = _uiState.value.copy(phase = ScrcpyConnectionPhase.DISCONNECTED)
        }

        val hasWork = detachedClient != null ||
            detachedTransport != null ||
            detachedDispatcher != null ||
            detachedRecorder != null ||
            detachedAudio != null ||
            detachedVideo != null ||
            detachedProtocol != null
        if (hasWork) {
            val done = kotlinx.coroutines.CompletableDeferred<Unit>()
            teardownPending = done
            val teardown = Runnable {
                try {
                    teardownResources(
                        client = detachedClient,
                        transport = detachedTransport,
                        dispatcher = detachedDispatcher,
                        recorder = detachedRecorder,
                        audioPlayer = detachedAudio,
                        videoDecoder = detachedVideo,
                        protocolSession = detachedProtocol,
                        imeSetting = detachedIme,
                        uhidActive = wasUhidActive,
                        imeUhidRegistered = wasImeUhid,
                    )
                } finally {
                    done.complete(Unit)
                }
            }
            val isMainThread = runCatching { Looper.myLooper() == Looper.getMainLooper() }.getOrDefault(false)
            if (isMainThread) {
                Thread(teardown, "scrcpy-teardown").apply {
                    isDaemon = true
                    start()
                }
            } else {
                teardown.run()
            }
        }
    }

    private fun teardownResources(
        client: AdbClient?,
        transport: AdbTransport?,
        dispatcher: ScrcpyControlDispatcher?,
        recorder: ScrcpyMp4Recorder?,
        audioPlayer: ScrcpyAudioPlayer?,
        videoDecoder: ScrcpyVideoDecoder?,
        protocolSession: ScrcpyProtocolSession?,
        imeSetting: ScrcpyRemoteImeSetting?,
        uhidActive: Boolean,
        imeUhidRegistered: Boolean,
    ) {
        imeSetting?.let { syncKeyboardSetting(it) }
        if (dispatcher != null) {
            runCatching {
                if (uhidActive) dispatcher.enqueueUhidDestroy(ScrcpyUhidHelper.MOUSE_ID)
                if (imeUhidRegistered) dispatcher.enqueueUhidDestroy(ScrcpyUhidHelper.KEYBOARD_ID)
                dispatcher.flush(150L)
            }
            runCatching { dispatcher.close() }
        }
        runCatching { recorder?.stopRecording() }
        runCatching { audioPlayer?.close() }
        runCatching { videoDecoder?.close() }
        runCatching { protocolSession?.close() }
        runCatching { client?.close() }
        runCatching { transport?.close() }
    }

    override fun close() {
        if (closed.compareAndSet(false, true)) {
            disconnect()
            scope.cancel()
        }
    }

    private companion object {
        const val VIEWPORT_RESIZE_DEBOUNCE_MS = 500L
        const val VIEWPORT_RESIZE_THRESHOLD_PX = 32
        const val INTERACTIVE_ACTIVE_WINDOW_MS = 2_000L
    }
}

// SPDX-License-Identifier: MIT
package com.rdp.sync.scrcpy.player

import android.content.ClipData
import android.content.ClipboardManager
import android.content.Context
import android.hardware.usb.UsbDevice
import android.hardware.usb.UsbManager
import android.os.Environment
import android.os.Looper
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
import com.rdp.sync.scrcpy.protocol.ScrcpyDeviceMessage
import com.rdp.sync.scrcpy.protocol.ScrcpyDeviceProbe
import com.rdp.sync.scrcpy.protocol.ScrcpyInfoParsers
import com.rdp.sync.scrcpy.protocol.ScrcpyProtocolSession
import com.rdp.sync.scrcpy.protocol.ScrcpyResolutionPlanner
import com.rdp.sync.scrcpy.protocol.ScrcpyRuntimeAdaptiveMonitor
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
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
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
    val remoteInputFocused: Boolean = false,
    val adaptiveSummary: String? = null,
    val errorMessage: String? = null,
    val telemetry: ScrcpyTelemetry = ScrcpyTelemetry(),
)

/**
 * Full-lifecycle Android Scrcpy session controller orchestrating:
 * - Transport (`SSH_TUNNEL` via linked `LocalSshProfiles` or standalone SSH creds, `TCP`, or `USB OTG`)
 * - Single-thread FIFO coalescing batch control dispatcher (`ScrcpyControlDispatcher`)
 * - UHID permission pre-probe & safe degradation without crashing `scrcpy-server`
 * - Two-stage adaptive engine (startup probe + 2s closed-loop runtime tier monitor with hot-restart)
 * - RDP-like adaptive client resolution (`wm size`/`wm density` or `new_display`) with lossless restore
 */
class ScrcpySessionController(private val appContext: Context) : Closeable {
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
    private val closed = AtomicBoolean(false)
    private val clipboardLock = Any()
    private val streamRestartMutex = Mutex()
    private val isHotRestarting = AtomicBoolean(false)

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
    @Volatile private var savedRemoteShowImeSetting: String? = null
    @Volatile private var imeUhidKeyboardRegistered: Boolean = false

    // UHID & Adaptive state
    @Volatile private var latestProbe: ScrcpyDeviceProbe? = null
    @Volatile private var latestDecision: ScrcpyAdaptiveDecision? = null
    @Volatile private var runtimeMonitor: ScrcpyRuntimeAdaptiveMonitor? = null
    @Volatile private var currentTargetFps: Int = 60
    private val latestControlRttMs = AtomicLong(-1L)
    private val lastUserInteractionMs = AtomicLong(0L)
    private val windowFramesRendered = AtomicInteger(0)
    private val lastFrameRenderedMs = AtomicLong(0L)
    private val windowMaxFrameIntervalMs = AtomicLong(0L)

    // Adaptive client resolution state
    @Volatile private var clientViewportWidthPx: Int = 0
    @Volatile private var clientViewportHeightPx: Int = 0
    @Volatile private var lastAppliedViewportW: Int = 0
    @Volatile private var lastAppliedViewportH: Int = 0
    @Volatile private var originalDisplayMetrics: DisplayMetricsProbe? = null
    @Volatile private var appliedWmOverride: Boolean = false
    @Volatile private var lastPlannedResolution: PlannedResolution? = null

    private var tapProbeJob: Job? = null
    private var lastTapProbeAtMs: Long = 0L
    private var adaptiveMonitorJob: Job? = null
    private var viewportResizeJob: Job? = null
    private val streamLoopJobs = mutableListOf<Job>()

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
        controlDispatcher?.enqueueSetClipboard(
            sequence = System.currentTimeMillis(),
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
        if (!profile.adaptiveResolution && !profile.newDisplayEnabled) return

        val dw = abs(widthPx - lastAppliedViewportW)
        val dh = abs(heightPx - lastAppliedViewportH)
        if (lastAppliedViewportW > 0 && dw < VIEWPORT_RESIZE_THRESHOLD_PX && dh < VIEWPORT_RESIZE_THRESHOLD_PX) {
            return
        }

        viewportResizeJob?.cancel()
        viewportResizeJob = scope.launch {
            delay(VIEWPORT_RESIZE_DEBOUNCE_MS)
            if (!isActive || closed.get() || _uiState.value.phase != ScrcpyConnectionPhase.CONNECTED) return@launch
            handleViewportResizeDebounced(profile, widthPx, heightPx)
        }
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

                // Stage 1: Accurate RTT probe via 2 lightweight `true` shell commands (take min)
                // followed by capability / UHID / wm size+density pre-probe in DISPLAY mode.
                val probe: ScrcpyDeviceProbe? = if (profile.videoSource == ScrcpyVideoSource.DISPLAY) {
                    val rttMs = measureAccurateRttMs(client)
                    val probeOut = runCatching { client.execShell(ScrcpyAdaptivePolicy.PROBE_COMMAND) }.getOrNull()
                    ScrcpyAdaptivePolicy.parseProbeOutput(probeOut, rttMs)
                } else {
                    null
                }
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

                // Apply RDP-like adaptive client resolution before starting scrcpy-server.
                if (profile.adaptiveResolution &&
                    profile.videoSource == ScrcpyVideoSource.DISPLAY &&
                    clientViewportWidthPx > 0 &&
                    clientViewportHeightPx > 0
                ) {
                    val tierMaxSize = ScrcpyServerOptions.effectiveMaxSize(launchProfile)
                    val planned = ScrcpyResolutionPlanner.plan(
                        clientWidthPx = clientViewportWidthPx,
                        clientHeightPx = clientViewportHeightPx,
                        isSoftwareOnly = probe?.isSoftwareOnly ?: false,
                        cpuCores = probe?.cpuCount ?: 0,
                        tierMaxSize = tierMaxSize,
                        physMetrics = probe?.displayMetrics,
                    )
                    if (planned != null) {
                        lastPlannedResolution = planned
                        lastAppliedViewportW = clientViewportWidthPx
                        lastAppliedViewportH = clientViewportHeightPx
                        if (profile.newDisplayEnabled) {
                            launchProfile = launchProfile.copy(newDisplaySpec = planned.toNewDisplaySpec())
                        } else {
                            originalDisplayMetrics = probe?.displayMetrics
                            runCatching {
                                client.execShell("wm size ${planned.toWmSizeSpec()} && wm density ${planned.densityDpi}")
                                appliedWmOverride = true
                            }
                        }
                    }
                }

                currentTargetFps = launchProfile.maxFps.takeIf { it > 0 } ?: 60
                val session = startProtocolAndPipelines(
                    client = client,
                    baseProfile = profile,
                    launchProfile = launchProfile,
                    probe = probe,
                    summaryLabel = adaptiveDecision?.summaryLabel?.takeIf { it.isNotBlank() },
                )

                if (profile.clipboardAutosync && profile.videoSource == ScrcpyVideoSource.DISPLAY) {
                    withContext(Dispatchers.Main) {
                        runCatching { clipboardManager?.addPrimaryClipChangedListener(clipboardListener) }
                    }
                }

                // Stage 2: Start closed-loop runtime adaptive monitor if AUTO + DISPLAY + multi-tier ladder.
                if (adaptiveDecision != null && adaptiveDecision.ladder.size > 1 && probe != null) {
                    val monitor = ScrcpyRuntimeAdaptiveMonitor(
                        ladder = adaptiveDecision.ladder,
                        initialTierIndex = adaptiveDecision.tierIndex,
                        initialNowMs = System.currentTimeMillis(),
                    )
                    runtimeMonitor = monitor
                    startAdaptiveMonitorLoop(profile, probe, adaptiveDecision.ladder, monitor)
                }

                // Keep device name updated
                _uiState.value = _uiState.value.copy(
                    deviceName = session.deviceName.ifBlank { profile.name },
                )
            } catch (ex: Exception) {
                restoreWmOverrideLocked()
                if (!closed.get()) {
                    _uiState.value = _uiState.value.copy(
                        phase = ScrcpyConnectionPhase.ERROR,
                        errorMessage = ex.message ?: ex.javaClass.simpleName,
                    )
                }
            }
        }
    }

    private fun measureAccurateRttMs(client: AdbClient): Long {
        var best = Long.MAX_VALUE
        repeat(2) {
            val t0 = System.nanoTime()
            runCatching { client.execShell("true") }
            val ms = ((System.nanoTime() - t0) / 1_000_000L).coerceAtLeast(1L)
            if (ms < best) best = ms
        }
        return if (best == Long.MAX_VALUE) 1L else best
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
        protocolSession = session

        val writer = session.controlWriter
        val dispatcher = writer?.let {
            ScrcpyControlDispatcher(
                writer = it,
                maxBatchBytes = minOf(ScrcpyControlDispatcher.MAX_BATCH_BYTES, client.peerMaxData),
                onRttSample = { rttMs -> latestControlRttMs.set(rttMs) },
            )
        }
        controlDispatcher = dispatcher

        val decoder = ScrcpyVideoDecoder(
            codecId = session.videoCodecId,
            recorderProvider = { recorder },
            onFrameRendered = { nowMs -> recordRenderedFrame(nowMs) },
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
                        ScrcpyUhidHelper.KEYBOARD_ID,
                        ScrcpyUhidHelper.VENDOR_ID,
                        ScrcpyUhidHelper.PRODUCT_ID_KEYBOARD,
                        "RdpSync UHID Keyboard",
                        ScrcpyUhidHelper.KEYBOARD_REPORT_DESC,
                    )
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
            if (baseProfile.localImeTakeover) {
                applyRemoteImeSuppressionLocked(
                    client = client,
                    dispatcher = dispatcher,
                    enabled = true,
                    isUhidMode = uhidActive,
                    uhidAllowed = uhidAllowed,
                )
            }
        }

        _uiState.value = _uiState.value.copy(
            phase = ScrcpyConnectionPhase.CONNECTED,
            deviceName = session.deviceName.ifBlank { baseProfile.name },
            audioDegraded = session.audioDegraded,
            uhidActive = uhidActive,
            uhidDegraded = uhidDegraded,
            localImeTakeover = baseProfile.localImeTakeover && baseProfile.videoSource == ScrcpyVideoSource.DISPLAY,
            remoteInputFocused = false,
            adaptiveSummary = summaryLabel ?: _uiState.value.adaptiveSummary,
            errorMessage = null,
        )

        startSessionLoops(session, decoder, audio)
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
            while (isActive && !closed.get()) {
                delay(ScrcpyRuntimeAdaptiveMonitor.EVAL_INTERVAL_MS)
                if (_uiState.value.phase != ScrcpyConnectionPhase.CONNECTED) continue
                if (isHotRestarting.get()) continue

                val nowMs = System.currentTimeMillis()
                val frames = windowFramesRendered.getAndSet(0)
                val maxInterval = windowMaxFrameIntervalMs.getAndSet(0L)
                val renderedFps = (frames * 1000L / ScrcpyRuntimeAdaptiveMonitor.EVAL_INTERVAL_MS).toInt()
                val isInteractive = (nowMs - lastUserInteractionMs.get()) <= INTERACTIVE_ACTIVE_WINDOW_MS
                val ctrlRtt = latestControlRttMs.get()

                val action = monitor.evaluate(
                    AdaptiveTelemetrySample(
                        nowMs = nowMs,
                        controlRttMs = ctrlRtt,
                        renderedFps = renderedFps,
                        targetFps = currentTargetFps,
                        maxFrameIntervalMs = maxInterval,
                        isInteractiveActive = isInteractive,
                    )
                )

                if (action is AdaptiveMonitorAction.SwitchTier) {
                    val newDecision = ScrcpyAdaptivePolicy.resolveTier(
                        baseProfile = baseProfile,
                        probe = probe,
                        tierIndex = action.newTierIndex,
                        ladder = ladder,
                        rttOverrideMs = ctrlRtt.takeIf { it > 0L },
                    )
                    latestDecision = newDecision
                    var nextLaunch = newDecision.effectiveProfile

                    // Keep adaptiveResolution aligned with the new tier's maxSize if enabled
                    if (baseProfile.adaptiveResolution &&
                        clientViewportWidthPx > 0 &&
                        clientViewportHeightPx > 0
                    ) {
                        val planned = ScrcpyResolutionPlanner.plan(
                            clientWidthPx = clientViewportWidthPx,
                            clientHeightPx = clientViewportHeightPx,
                            isSoftwareOnly = probe.isSoftwareOnly,
                            cpuCores = probe.cpuCount,
                            tierMaxSize = ScrcpyServerOptions.effectiveMaxSize(nextLaunch),
                            physMetrics = probe.displayMetrics,
                        )
                        if (planned != null) {
                            lastPlannedResolution = planned
                            if (baseProfile.newDisplayEnabled) {
                                nextLaunch = nextLaunch.copy(newDisplaySpec = planned.toNewDisplaySpec())
                            } else {
                                runCatching {
                                    adbClient?.execShell("wm size ${planned.toWmSizeSpec()} && wm density ${planned.densityDpi}")
                                    appliedWmOverride = true
                                }
                            }
                        }
                    }

                    hotRestartStream(baseProfile, nextLaunch, probe, newDecision.summaryLabel)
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

        if (profile.newDisplayEnabled) {
            if (planned != lastPlannedResolution) {
                lastPlannedResolution = planned
                controlDispatcher?.enqueueResizeDisplay(planned.width, planned.height)
            }
            return
        }

        if (profile.adaptiveResolution && planned != lastPlannedResolution) {
            lastPlannedResolution = planned
            val client = adbClient ?: return
            if (originalDisplayMetrics == null) {
                originalDisplayMetrics = probe?.displayMetrics
            }
            runCatching {
                client.execShell("wm size ${planned.toWmSizeSpec()} && wm density ${planned.densityDpi}")
                appliedWmOverride = true
            }
            val launchProfile = latestDecision?.effectiveProfile ?: profile
            hotRestartStream(profile, launchProfile, probe, latestDecision?.summaryLabel)
        }
    }

    /**
     * Seamlessly restarts `ScrcpyProtocolSession` (~350ms) reusing the existing SSH tunnel and `AdbClient`,
     * without showing a full-screen reconnect overlay or dropping the active Surface.
     */
    private suspend fun hotRestartStream(
        baseProfile: ScrcpyProfile,
        launchProfile: ScrcpyProfile,
        probe: ScrcpyDeviceProbe?,
        summaryLabel: String?,
    ) {
        streamRestartMutex.withLock {
            val client = adbClient ?: return@withLock
            if (closed.get()) return@withLock
            isHotRestarting.set(true)
            try {
                // Cancel old stream reader jobs and close old protocol/dispatcher/audio without touching ADB/SSH
                synchronized(streamLoopJobs) {
                    streamLoopJobs.forEach { it.cancel() }
                    streamLoopJobs.clear()
                }
                runCatching { controlDispatcher?.close() }
                controlDispatcher = null
                runCatching { audioPlayer?.close() }
                audioPlayer = null
                runCatching { videoDecoder?.close() }
                videoDecoder = null
                runCatching { protocolSession?.close() }
                protocolSession = null
                imeUhidKeyboardRegistered = false

                currentTargetFps = launchProfile.maxFps.takeIf { it > 0 } ?: 60
                windowFramesRendered.set(0)
                windowMaxFrameIntervalMs.set(0L)
                lastFrameRenderedMs.set(0L)

                startProtocolAndPipelines(
                    client = client,
                    baseProfile = baseProfile,
                    launchProfile = launchProfile,
                    probe = probe,
                    summaryLabel = summaryLabel,
                )
            } catch (ex: Exception) {
                if (!closed.get()) {
                    _uiState.value = _uiState.value.copy(
                        phase = ScrcpyConnectionPhase.DISCONNECTED,
                        errorMessage = ex.message,
                    )
                }
            } finally {
                isHotRestarting.set(false)
            }
        }
    }

    private fun startSessionLoops(
        session: ScrcpyProtocolSession,
        decoder: ScrcpyVideoDecoder,
        audio: ScrcpyAudioPlayer?,
    ) {
        val jobs = mutableListOf<Job>()

        // Telemetry collector
        jobs += scope.launch {
            decoder.telemetry.collect { t ->
                val ctrlRtt = latestControlRttMs.get()
                val effectiveLatency = if (ctrlRtt > 0L) ctrlRtt.toInt() else t.latencyMs
                _uiState.value = _uiState.value.copy(
                    videoWidth = if (t.width > 0) t.width else _uiState.value.videoWidth,
                    videoHeight = if (t.height > 0) t.height else _uiState.value.videoHeight,
                    telemetry = t.copy(latencyMs = effectiveLatency),
                )
            }
        }

        // Video reader loop
        jobs += scope.launch {
            try {
                while (isActive && !closed.get()) {
                    val pkt = session.videoReader.readNext() ?: break
                    decoder.onPacket(pkt)
                }
            } catch (ex: Exception) {
                if (!closed.get() && !isHotRestarting.get() && _uiState.value.phase == ScrcpyConnectionPhase.CONNECTED) {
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
        lastUserInteractionMs.set(System.currentTimeMillis())
        if (_uiState.value.uhidActive) {
            val writer = protocolSession?.controlWriter ?: return
            scope.launch {
                runCatching {
                    ScrcpyUhidHelper.sendKeyPress(writer, keycode, metastate, down = action == KeyEvent.ACTION_DOWN)
                }
            }
        } else {
            dispatcher.enqueueKeycode(action, keycode, repeat, metastate)
        }
    }

    fun sendTapKey(keycode: Int) {
        val dispatcher = controlDispatcher ?: return
        lastUserInteractionMs.set(System.currentTimeMillis())
        dispatcher.enqueueKeycode(KeyEvent.ACTION_DOWN, keycode)
        dispatcher.enqueueKeycode(KeyEvent.ACTION_UP, keycode)
    }

    fun sendBackOrScreenOn() {
        val dispatcher = controlDispatcher ?: return
        lastUserInteractionMs.set(System.currentTimeMillis())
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
        lastUserInteractionMs.set(System.currentTimeMillis())
        dispatcher.enqueueTouch(action, pointerId, x, y, screenWidth, screenHeight, pressure)
    }

    fun sendScroll(x: Int, y: Int, screenWidth: Int, screenHeight: Int, hScroll: Float, vScroll: Float) {
        val dispatcher = controlDispatcher ?: return
        lastUserInteractionMs.set(System.currentTimeMillis())
        dispatcher.enqueueScroll(x, y, screenWidth, screenHeight, hScroll, vScroll)
    }

    fun sendTextOrUnicode(text: String) {
        if (text.isEmpty()) return
        val dispatcher = controlDispatcher ?: return
        lastUserInteractionMs.set(System.currentTimeMillis())
        dispatcher.enqueueTextOrUnicode(text)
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
        val dispatcher = controlDispatcher ?: return
        val isUhidMode = _uiState.value.uhidActive
        val uhidAllowed = latestProbe?.uhidAvailable == true
        scope.launch {
            applyRemoteImeSuppressionLocked(
                client = client,
                dispatcher = dispatcher,
                enabled = enabled,
                isUhidMode = isUhidMode,
                uhidAllowed = uhidAllowed,
            )
        }
    }

    fun clearRemoteInputFocus() {
        if (_uiState.value.remoteInputFocused) {
            _uiState.value = _uiState.value.copy(remoteInputFocused = false)
        }
    }

    /**
     * Lightweight 1-shot probe triggered ~180ms after a single tap-UP when Local IME Takeover is active,
     * with a 350ms cooldown throttle so rapid taps never flood `dumpsys input_method`.
     */
    fun onRemoteScreenTapped() {
        val st = _uiState.value
        if (!st.localImeTakeover || st.phase != ScrcpyConnectionPhase.CONNECTED || st.isCameraMode) return
        val now = System.currentTimeMillis()
        if (now - lastTapProbeAtMs < TAP_PROBE_COOLDOWN_MS) return
        lastTapProbeAtMs = now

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

            // Fallback suppression when /dev/uhid is unavailable: KEYCODE_BACK dismisses only the soft IME window.
            if (remoteImeShown) {
                controlDispatcher?.let { d ->
                    d.enqueueKeycode(KeyEvent.ACTION_DOWN, KeyEvent.KEYCODE_BACK)
                    d.enqueueKeycode(KeyEvent.ACTION_UP, KeyEvent.KEYCODE_BACK)
                }
            }

            if (_uiState.value.localImeTakeover && _uiState.value.remoteInputFocused != editableFocused) {
                _uiState.value = _uiState.value.copy(remoteInputFocused = editableFocused)
            }
        }
    }

    private fun applyRemoteImeSuppressionLocked(
        client: AdbClient,
        dispatcher: ScrcpyControlDispatcher,
        enabled: Boolean,
        isUhidMode: Boolean,
        uhidAllowed: Boolean,
    ) {
        if (enabled) {
            runCatching {
                if (savedRemoteShowImeSetting == null) {
                    savedRemoteShowImeSetting = client.execShell("settings get secure show_ime_with_hard_keyboard").trim()
                }
                client.execShell("settings put secure show_ime_with_hard_keyboard 0")
            }
            if (uhidAllowed && !isUhidMode && !imeUhidKeyboardRegistered) {
                runCatching {
                    dispatcher.enqueueUhidCreate(
                        ScrcpyUhidHelper.KEYBOARD_ID,
                        ScrcpyUhidHelper.VENDOR_ID,
                        ScrcpyUhidHelper.PRODUCT_ID_KEYBOARD,
                        "RdpSync UHID Keyboard",
                        ScrcpyUhidHelper.KEYBOARD_REPORT_DESC,
                    )
                    imeUhidKeyboardRegistered = true
                }
            }
        } else {
            if (imeUhidKeyboardRegistered && !isUhidMode) {
                runCatching { dispatcher.enqueueUhidDestroy(ScrcpyUhidHelper.KEYBOARD_ID) }
                imeUhidKeyboardRegistered = false
            }
            runCatching {
                val restore = savedRemoteShowImeSetting
                if (!restore.isNullOrBlank() && restore != "null" && restore != "0") {
                    client.execShell("settings put secure show_ime_with_hard_keyboard $restore")
                } else {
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
        val dispatcher = controlDispatcher ?: return
        dispatcher.enqueueSetDisplayPower(next)
        _uiState.value = _uiState.value.copy(displayPowerOn = next)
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
        if (!profile.newDisplayEnabled || width !in 1..65535 || height !in 1..65535) return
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

    private fun restoreWmOverrideLocked() {
        if (!appliedWmOverride) return
        val client = adbClient
        val orig = originalDisplayMetrics
        appliedWmOverride = false
        originalDisplayMetrics = null
        lastPlannedResolution = null
        if (client != null) {
            runCatching {
                client.execShell(ScrcpyResolutionPlanner.buildRestoreCommand(orig))
            }
        }
    }

    fun disconnect() {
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

        val wasAppliedWm = appliedWmOverride
        val origMetrics = originalDisplayMetrics
        appliedWmOverride = false
        originalDisplayMetrics = null
        lastPlannedResolution = null

        val restoreShowIme = savedRemoteShowImeSetting
        savedRemoteShowImeSetting = null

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
        latestControlRttMs.set(-1L)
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
            val teardown = Runnable {
                teardownResources(
                    client = detachedClient,
                    transport = detachedTransport,
                    dispatcher = detachedDispatcher,
                    recorder = detachedRecorder,
                    audioPlayer = detachedAudio,
                    videoDecoder = detachedVideo,
                    protocolSession = detachedProtocol,
                    appliedWm = wasAppliedWm,
                    origMetrics = origMetrics,
                    restoreShowIme = restoreShowIme,
                    uhidActive = wasUhidActive,
                    imeUhidRegistered = wasImeUhid,
                )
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
        appliedWm: Boolean,
        origMetrics: DisplayMetricsProbe?,
        restoreShowIme: String?,
        uhidActive: Boolean,
        imeUhidRegistered: Boolean,
    ) {
        if (appliedWm && client != null) {
            runCatching {
                client.execShell(ScrcpyResolutionPlanner.buildRestoreCommand(origMetrics))
            }
        }
        if (client != null && restoreShowIme != null) {
            runCatching {
                if (restoreShowIme == "null" || restoreShowIme.isBlank()) {
                    client.execShell("settings delete secure show_ime_with_hard_keyboard")
                } else if (restoreShowIme == "0" || restoreShowIme == "1") {
                    client.execShell("settings put secure show_ime_with_hard_keyboard $restoreShowIme")
                }
            }
        }
        if (dispatcher != null) {
            runCatching {
                if (uhidActive) {
                    dispatcher.enqueueUhidDestroy(ScrcpyUhidHelper.KEYBOARD_ID)
                    dispatcher.enqueueUhidDestroy(ScrcpyUhidHelper.MOUSE_ID)
                } else if (imeUhidRegistered) {
                    dispatcher.enqueueUhidDestroy(ScrcpyUhidHelper.KEYBOARD_ID)
                }
                dispatcher.drainForTest(150L)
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
        val INPUT_TYPE_HEX_REGEX = Regex("""inputType=0x([0-9a-fA-F]+)""")
        const val TAP_PROBE_COOLDOWN_MS = 350L
        const val VIEWPORT_RESIZE_DEBOUNCE_MS = 500L
        const val VIEWPORT_RESIZE_THRESHOLD_PX = 32
        const val INTERACTIVE_ACTIVE_WINDOW_MS = 3_000L
    }
}

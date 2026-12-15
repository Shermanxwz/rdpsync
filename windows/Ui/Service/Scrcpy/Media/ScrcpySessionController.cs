// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using _1RM.Service.Scrcpy.Adb;
using _1RM.Service.Scrcpy.Protocol;

namespace _1RM.Service.Scrcpy.Media;

public enum ScrcpySessionState
{
    Disconnected,
    Connecting,
    AwaitingDeviceAuth,
    DeployingServer,
    Connected,
    Error,
}

/// <summary>
/// Full-lifecycle Windows Scrcpy session orchestrator:
/// manages transport (TCP / SSH.NET tunnel / USB host-bridge), ADB authentication, <c>scrcpy-server v5.1</c>
/// deployment, single-thread FIFO coalescing control dispatch, UHID pre-probe gating, two-stage adaptive quality
/// with seamless hot-restart, RDP-like adaptive client resolution via native <c>flex_display</c> virtual display, Video/Audio/Control
/// stream loops, clipboard sync, MP4 recording, remote file manager, APK install, and app launcher.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class ScrcpySessionController : IDisposable
{
    private const int ActionMove = 2;
    private const long InteractiveActiveWindowMs = 2_000L;

    private readonly AdbKeyStore _keyStore;
    private readonly Func<byte[]> _loadServerBytes;
    private readonly object _gate = new();

    private IAdbTransport? _transport;
    private AdbKeyPair? _keyPair;
    private ScrcpyRemoteKeyboard? _keyboard;
    private Task _restored = Task.CompletedTask;
    public bool LocalImeTakeover { get; private set; } = true;
    private AdbClient? _adbClient;
    private AdbSyncClient? _syncClient;
    private AdbHostBridgeClient? _usbBridge;
    private string? _usbSerial;
    private ScrcpyProtocolSession? _protocol;
    private volatile ScrcpyControlDispatcher? _controlDispatcher;
    private int _touching;
    private MediaFoundationVideoDecoder? _videoDecoder;
    private ScrcpyAudioPlayer? _audioPlayer;
    private ScrcpyMp4Recorder? _recorder;
    private CancellationTokenSource? _sessionCts;
    private CancellationTokenSource? _streamCts;
    private Task? _videoLoop;
    private Task? _audioLoop;
    private Task? _controlLoop;
    private Task? _adaptiveLoop;

    private ScrcpyProfile? _baseProfile;
    private ScrcpyProfile? _activeEffectiveProfile;
    private ScrcpyDeviceProbe? _deviceProbe;
    private ScrcpyRuntimeAdaptiveMonitor? _adaptiveMonitor;
    private bool _enableVideoDecoder = true;
    private bool _enableAudioPlayer = true;
    private int _clientViewportWidthPx;
    private int _clientViewportHeightPx;
    private int _lastAppliedResW;
    private int _lastAppliedResH;
    private readonly HashSet<long> _activePointers = new();
    private long _videoFramesInWindow;
    private volatile bool _composing;
    private long _lastEditingTicks;
    private long _lastUserInteractionTicks;
    private int _hotRestartInProgress;

    public ScrcpySessionState State { get; private set; } = ScrcpySessionState.Disconnected;
    public string DeviceName => _protocol?.DeviceName ?? string.Empty;
    public bool AudioDegraded => _protocol?.AudioDegraded ?? false;
    public bool UhidAvailable => _deviceProbe?.UhidAvailable ?? false;
    public bool UhidDegraded { get; private set; }
    public ScrcpyDeviceProbe? DeviceProbe => _deviceProbe;
    public ScrcpyAdaptiveDecision? AdaptiveDecision { get; private set; }
    public bool IsRecording => _recorder?.IsRecording ?? false;
    public bool IsMuted
    {
        get => _audioPlayer?.IsMuted ?? false;
        set { if (_audioPlayer is not null) _audioPlayer.IsMuted = value; }
    }
    public ScrcpyMediaTelemetry? Telemetry => _videoDecoder?.Telemetry;
    public long ControlRttMs => _protocol?.ControlAdbStream?.EwmaWriteRttMs ?? -1L;
    public long VideoBacklogMs => _protocol?.Pressure.BacklogMs(Environment.TickCount64) ?? 0L;
    public long WaitingForAckMs => _protocol?.ControlAdbStream?.OldestPendingWriteMs ?? 0L;

    public event Action<ScrcpySessionState, string?>? StateChanged;
    public event Action<DecodedVideoFrame>? VideoFrameReady;
    public event Action<ScrcpyMediaTelemetry>? TelemetryUpdated;
    public event Action<string>? RemoteClipboardReceived;
    public event Action<string>? NoticeRaised;

    public ScrcpySessionController(AdbKeyStore? keyStore = null, Func<byte[]>? loadServerBytes = null)
    {
        _keyStore = keyStore ?? new AdbKeyStore();
        _loadServerBytes = loadServerBytes ?? (() => File.ReadAllBytes(AdbHostBridgeClient.ResolveBundledServerJarPath()));
    }

    /// <summary>
    /// Supplies initial client viewport dimensions (physical pixels) before connecting so RDP-like
    /// adaptive resolution can be applied prior to launching <c>scrcpy-server</c>.
    /// </summary>
    public void SetClientViewportHint(int widthPx, int heightPx)
    {
        if (widthPx > 0 && heightPx > 0)
        {
            _clientViewportWidthPx = widthPx;
            _clientViewportHeightPx = heightPx;
        }
    }

    public async Task ConnectAsync(
        ScrcpyProfile profile,
        Func<CancellationToken, Task<IAdbTransport>> openTransport,
        bool enableVideoDecoder = true,
        bool enableAudioPlayer = true,
        CancellationToken ct = default)
    {
        if (profile is null) throw new ArgumentNullException(nameof(profile));
        if (openTransport is null) throw new ArgumentNullException(nameof(openTransport));
        profile.Validate();

        Disconnect();
        await _restored.WaitAsync(ct).ConfigureAwait(false);
        LocalImeTakeover = profile.LocalImeTakeover && profile.VideoSource == ScrcpyVideoSource.Display;
        _baseProfile = profile;
        _enableVideoDecoder = enableVideoDecoder;
        _enableAudioPlayer = enableAudioPlayer;
        UhidDegraded = false;
        SetState(ScrcpySessionState.Connecting, $"正在连接 {profile.Name}...");

        try
        {
            _transport = await openTransport(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            _keyPair = _keyStore.GetOrCreate();
            _adbClient = new AdbClient(_transport, _keyPair);
            await Task.Run(() => _adbClient.Connect(onAwaitingDeviceAuth: () =>
                SetState(ScrcpySessionState.AwaitingDeviceAuth, "请在 Android 设备上点击允许 USB 调试授权。")), ct)
                .ConfigureAwait(false);

            _syncClient = new AdbSyncClient(_adbClient);
            SetState(ScrcpySessionState.DeployingServer, "正在校验 scrcpy-server v5.1...");
            await Task.Run(() => ScrcpyServerOptions.EnsureServerDeployed(_adbClient, _syncClient, _loadServerBytes), ct)
                .ConfigureAwait(false);

            var adaptiveDecision = await ProbeAndResolveAdaptiveAsync(profile, ct).ConfigureAwait(false);
            AdaptiveDecision = adaptiveDecision;
            var effectiveProfile = await ApplyInitialAdaptiveResolutionAsync(adaptiveDecision.EffectiveProfile, ct).ConfigureAwait(false);
            _activeEffectiveProfile = effectiveProfile;

            var launchProfile = BuildLaunchProfile(effectiveProfile, enableAudioPlayer);
            _protocol = await Task.Run(() => ScrcpyProtocolSession.Start(_adbClient, launchProfile, controlEnabled: true), ct)
                .ConfigureAwait(false);

            ct.ThrowIfCancellationRequested();
            StartMediaAndLoops(effectiveProfile, enableVideoDecoder, enableAudioPlayer, isHotRestart: false);
            ct.ThrowIfCancellationRequested();
        }
        catch (Exception ex)
        {
            Disconnect();
            ct.ThrowIfCancellationRequested();
            SetState(ScrcpySessionState.Error, ex.Message);
            throw;
        }
    }

    /// <summary>
    /// Connects a USB-attached Android device through the bundled <c>scrcpy/adb.exe</c> host daemon
    /// (<c>127.0.0.1:5037</c> smart-socket), deploying <c>scrcpy-server.jar</c> and starting the v5.1 streams.
    /// </summary>
    public async Task ConnectUsbAsync(
        ScrcpyProfile profile,
        AdbHostBridgeClient? bridge = null,
        bool enableVideoDecoder = true,
        bool enableAudioPlayer = true,
        CancellationToken ct = default)
    {
        if (profile is null) throw new ArgumentNullException(nameof(profile));
        profile.Validate();

        Disconnect();
        await _restored.WaitAsync(ct).ConfigureAwait(false);
        LocalImeTakeover = profile.LocalImeTakeover && profile.VideoSource == ScrcpyVideoSource.Display;
        _baseProfile = profile;
        _enableVideoDecoder = enableVideoDecoder;
        _enableAudioPlayer = enableAudioPlayer;
        UhidDegraded = false;
        SetState(ScrcpySessionState.Connecting, $"正在连接 USB 设备 {profile.Name}...");

        try
        {
            var hostBridge = bridge ?? new AdbHostBridgeClient();
            await hostBridge.EnsureServerStartedAsync(ct).ConfigureAwait(false);

            var serial = profile.UsbSerial;
            if (string.IsNullOrWhiteSpace(serial))
            {
                var devices = await hostBridge.ListDevicesAsync(ct).ConfigureAwait(false);
                var online = devices.FirstOrDefault(d => string.Equals(d.State, "device", StringComparison.OrdinalIgnoreCase));
                if (online is null)
                {
                    if (devices.Any(d => string.Equals(d.State, "unauthorized", StringComparison.OrdinalIgnoreCase)))
                    {
                        SetState(ScrcpySessionState.AwaitingDeviceAuth, "请在 Android 设备上点击允许 USB 调试授权。");
                        throw new IOException("USB 设备未授权调试，请在手机上确认 USB 调试弹窗后重试。");
                    }
                    throw new IOException("未检测到已授权的 USB Android 设备。");
                }
                serial = online.Serial;
            }

            _usbBridge = hostBridge;
            _usbSerial = serial;

            SetState(ScrcpySessionState.DeployingServer, "正在通过 USB 部署 scrcpy-server v5.1...");
            await EnsureUsbServerDeployedAsync(hostBridge, serial, ct).ConfigureAwait(false);

            var adaptiveDecision = await ProbeAndResolveAdaptiveAsync(profile, ct).ConfigureAwait(false);
            AdaptiveDecision = adaptiveDecision;
            var effectiveProfile = await ApplyInitialAdaptiveResolutionAsync(adaptiveDecision.EffectiveProfile, ct).ConfigureAwait(false);
            _activeEffectiveProfile = effectiveProfile;

            var launchProfile = BuildLaunchProfile(effectiveProfile, enableAudioPlayer);
            _protocol = await Task.Run(
                () => ScrcpyProtocolSession.StartUsb(hostBridge, serial, launchProfile, controlEnabled: true, ct: ct),
                ct).ConfigureAwait(false);

            ct.ThrowIfCancellationRequested();
            StartMediaAndLoops(effectiveProfile, enableVideoDecoder, enableAudioPlayer, isHotRestart: false);
            ct.ThrowIfCancellationRequested();
        }
        catch (Exception ex)
        {
            Disconnect();
            ct.ThrowIfCancellationRequested();
            SetState(ScrcpySessionState.Error, ex.Message);
            throw;
        }
    }

    private static ScrcpyProfile BuildLaunchProfile(ScrcpyProfile effectiveProfile, bool enableAudioPlayer) =>
        (enableAudioPlayer && effectiveProfile.AudioEnabled && effectiveProfile.AudioCodec is not (ScrcpyAudioCodec.Raw or ScrcpyAudioCodec.Opus))
            ? effectiveProfile with { AudioCodec = ScrcpyAudioCodec.Raw }
            : effectiveProfile;

    private void StartMediaAndLoops(ScrcpyProfile profile, bool enableVideoDecoder, bool enableAudioPlayer, bool isHotRestart)
    {
        if (_protocol is not { } session) return;
        var health = new ScrcpyPlaybackHealth();
        health.SessionChanged();

        if (!isHotRestart)
        {
            if (AdaptiveDecision is { IsAdaptiveApplied: true } decision && !string.IsNullOrWhiteSpace(decision.NoticeText))
                NoticeRaised?.Invoke(decision.NoticeText);

            if (profile.InputMode == ScrcpyInputMode.Uhid && !UhidAvailable)
            {
                UhidDegraded = true;
                NoticeRaised?.Invoke("远端设备无 /dev/uhid 权限，已自动降级为 Inject 输入模式。");
            }

            if (_protocol.AudioDegraded)
                NoticeRaised?.Invoke("远端设备不支持音频采集，已自动降级为纯画面模式。");
        }

        var peerMaxData = _adbClient?.PeerMaxData ?? ScrcpyControlDispatcher.DefaultMaxBatchBytes;
        if (_protocol.ControlWriter is not null)
        {
            _controlDispatcher?.Dispose();
            var controlAdbStream = _protocol.ControlAdbStream;
            Func<long>? rttProvider = controlAdbStream is null ? null : () => controlAdbStream.EwmaWriteRttMs;
            _controlDispatcher = new ScrcpyControlDispatcher(
                _protocol.ControlWriter,
                peerMaxData,
                ScrcpyControlDispatcher.DefaultMoveMinIntervalMs,
                rttProvider);
            _controlDispatcher.DispatchError += ex => StreamFailed(session, ex.Message);
            lock (_gate)
            {
                if (_protocol == session && profile.VideoSource == ScrcpyVideoSource.Display)
                {
                    // Capture this link, never a replacement established by a rapid reconnect.
                    var adb = _adbClient;
                    var usb = _usbBridge;
                    var serial = _usbSerial;
                    _keyboard ??= new ScrcpyRemoteKeyboard(
                        command => KeyboardShellAsync(adb, usb, serial, command),
                        () => NoticeRaised?.Invoke(LocalImeTakeover ? "本机输入已开启，设备未允许隐藏远端键盘。" : "请轻点被控端输入框以显示键盘。"),
                        hardware => ScrcpyImeLease.OpenAsync(adb, usb, serial, hardware,
                            () => NoticeRaised?.Invoke("与被控端的键盘控制连接已中断。")));
                    _ = _keyboard.Update(LocalImeTakeover, UhidAvailable ? _controlDispatcher.EnqueueControl : null);
                }
            }
        }

        if (enableVideoDecoder)
        {
            _videoDecoder?.Dispose();
            var decoder = new MediaFoundationVideoDecoder();
            _videoDecoder = decoder;
            decoder.FrameDecoded += frame =>
            {
                if (!ReferenceEquals(_protocol, session)) return;
                health.Presented();
                Interlocked.Increment(ref _videoFramesInWindow);
                VideoFrameReady?.Invoke(frame);
                TelemetryUpdated?.Invoke(decoder.Telemetry);
            };
            decoder.Initialize(session.VideoCodecId, awaitSession: true);
        }

        var muted = isHotRestart && IsMuted;
        _audioPlayer?.Dispose();
        _audioPlayer = null;
        if (enableAudioPlayer && _protocol.HasAudio)
        {
            _audioPlayer = new ScrcpyAudioPlayer { IsMuted = muted };
            _audioPlayer.Start(_protocol.AudioCodecId);
        }

        _streamCts?.Cancel();
        _streamCts?.Dispose();
        _streamCts = new CancellationTokenSource();
        var streamToken = _streamCts.Token;

        if (!isHotRestart)
        {
            _sessionCts = new CancellationTokenSource();
            // Recreating a virtual display drops its tasks. Only resize it in place.
            if (!profile.NewDisplayEnabled && !profile.AdaptiveResolution && _baseProfile is { QualityPreset: ScrcpyQualityPreset.Auto, VideoSource: ScrcpyVideoSource.Display }
                && AdaptiveDecision is { IsAdaptiveApplied: true, TierCount: > 1 } ad)
            {
                _adaptiveMonitor = new ScrcpyRuntimeAdaptiveMonitor(ad.TierIndex, ad.TierCount, ScrcpyAdaptivePolicy.GetLadder(_deviceProbe!));
                var sessionToken = _sessionCts.Token;
                _adaptiveLoop = Task.Run(() => RunAdaptiveMonitorLoop(sessionToken), sessionToken);
            }

            SetState(ScrcpySessionState.Connected, _protocol.DeviceName);

            if (profile.TurnScreenOff && profile.VideoSource == ScrcpyVideoSource.Display)
            {
                try { SetDisplayPower(false); } catch { }
            }
        }

        var videoDecoder = _videoDecoder;
        _videoLoop = Task.Run(() => RunVideoLoop(session, videoDecoder, health, streamToken), streamToken);
        if (session.AudioReader is not null)
            _audioLoop = Task.Run(() => RunAudioLoop(session, streamToken), streamToken);
        if (session.DeviceMessageReader is not null)
            _controlLoop = Task.Run(() => RunControlLoop(session, streamToken), streamToken);
        _ = MonitorPlaybackAsync(session, videoDecoder, health, streamToken);
    }

    private async Task<ScrcpyAdaptiveDecision> ProbeAndResolveAdaptiveAsync(ScrcpyProfile profile, CancellationToken ct)
    {
        if (profile.VideoSource != ScrcpyVideoSource.Display)
        {
            _deviceProbe = new ScrcpyDeviceProbe(string.Empty, false, 0, Array.Empty<string>(), 0);
            return new ScrcpyAdaptiveDecision(profile, false, false, 0, string.Empty, 0, 1, _deviceProbe);
        }

        var probeSw = Stopwatch.StartNew();
        var probeOutput = string.Empty;
        try
        {
            probeOutput = await ExecShellViaActiveLinkAsync(ScrcpyAdaptivePolicy.ProbeCommand, ct).ConfigureAwait(false);
        }
        catch
        {
            // Fall back safely if shell probe fails
        }
        probeSw.Stop();

        // Use true ADB A_OPEN->A_OKAY transport RTT (zero remote shell fork/exec jitter)
        var openRtt = _adbClient?.LastOpenRttMs ?? 0L;
        var measuredRtt = openRtt > 0 ? openRtt : Math.Max(1L, probeSw.ElapsedMilliseconds);

        var probe = ScrcpyAdaptivePolicy.ParseProbeOutput(probeOutput, measuredRtt);
        _deviceProbe = probe;
        return ScrcpyAdaptivePolicy.Resolve(profile, probe);
    }

    private Task<ScrcpyProfile> ApplyInitialAdaptiveResolutionAsync(ScrcpyProfile effectiveProfile, CancellationToken ct)
    {
        if (!effectiveProfile.AdaptiveResolution || effectiveProfile.VideoSource != ScrcpyVideoSource.Display)
            return Task.FromResult(effectiveProfile);
        if (_clientViewportWidthPx <= 0 || _clientViewportHeightPx <= 0 || _deviceProbe is null)
            return Task.FromResult(effectiveProfile);

        var tierMax = ScrcpyServerOptions.EffectiveMaxSize(effectiveProfile);
        var plan = ScrcpyResolutionPlanner.Plan(
            _clientViewportWidthPx,
            _clientViewportHeightPx,
            _deviceProbe,
            tierMax,
            _deviceProbe.DisplayMetrics,
            useVirtualDisplay: true);

        if (plan is null) return Task.FromResult(effectiveProfile);

        _lastAppliedResW = plan.Width;
        _lastAppliedResH = plan.Height;
        NoticeRaised?.Invoke($"自适配虚拟屏：{plan.Width}×{plan.Height} @ {plan.Dpi}dpi");
        return Task.FromResult(effectiveProfile with
        {
            NewDisplayEnabled = true,
            NewDisplaySpec = plan.Spec,
        });
    }

    /// <summary>
    /// Handles debounced client viewport resize events from <see cref="View.Host.ProtocolHosts.ScrcpyTabHost"/>.
    /// Uses native <c>flex_display</c> <c>TYPE_RESIZE_DISPLAY</c> with zero <c>wm size/density</c> overrides.
    /// </summary>
    public Task OnClientViewportChangedAsync(int widthPx, int heightPx)
    {
        if (widthPx <= 0 || heightPx <= 0 || State != ScrcpySessionState.Connected) return Task.CompletedTask;
        _clientViewportWidthPx = widthPx;
        _clientViewportHeightPx = heightPx;

        var profile = _activeEffectiveProfile ?? _baseProfile;
        if (profile is null || profile.VideoSource != ScrcpyVideoSource.Display) return Task.CompletedTask;
        if (!profile.AdaptiveResolution && (!profile.NewDisplayEnabled || !string.IsNullOrWhiteSpace(profile.NewDisplaySpec)))
            return Task.CompletedTask;

        var probe = _deviceProbe ?? new ScrcpyDeviceProbe(string.Empty, false, 0, Array.Empty<string>(), 0);
        var tierMax = ScrcpyServerOptions.EffectiveMaxSize(profile);
        var plan = ScrcpyResolutionPlanner.Plan(
            widthPx,
            heightPx,
            probe,
            tierMax,
            probe.DisplayMetrics,
            useVirtualDisplay: true);
        if (plan is null) return Task.CompletedTask;

        if (Math.Abs(plan.Width - _lastAppliedResW) < 16 && Math.Abs(plan.Height - _lastAppliedResH) < 16)
            return Task.CompletedTask;

        _lastAppliedResW = plan.Width;
        _lastAppliedResH = plan.Height;
        ResizeDisplay(plan.Width, plan.Height);
        return Task.CompletedTask;
    }

    private async Task RunAdaptiveMonitorLoop(CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        AdbStream? lastStream = null;
        long lastAck = 0, lastWindow = 0;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay((int)ScrcpyRuntimeAdaptiveMonitor.EvalIntervalMs, ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested || State != ScrcpySessionState.Connected) break;

                var monitor = _adaptiveMonitor;
                var probe = _deviceProbe;
                var baseProfile = _baseProfile;
                var activeProfile = _activeEffectiveProfile;
                if (monitor is null || probe is null || baseProfile is null || activeProfile is null)
                    continue;

                var frames = Interlocked.Exchange(ref _videoFramesInWindow, 0);
                var session = _protocol;
                if (session == null) continue;
                var now = sw.ElapsedMilliseconds;
                var elapsed = Math.Max(1, now - lastWindow);
                lastWindow = now;
                var fps = frames * 1000.0 / elapsed;
                var traffic = session.Pressure.Sample(elapsed);
                var stream = session.ControlAdbStream;
                if (lastStream != stream)
                {
                    lastStream = stream;
                    lastAck = 0;
                }
                var ack = stream?.AcknowledgedWrites ?? 0;
                var controlRtt = ack != lastAck ? stream!.EwmaWriteRttMs : 0;
                lastAck = ack;
                if (IsRecording)
                {
                    monitor.Reset(monitor.CurrentTierIndex, now);
                    continue;
                }
                var decodeLatencyMs = _videoDecoder?.Telemetry.LastDecodeLatencyMs ?? 0.0;

                var lastInteraction = Interlocked.Read(ref _lastUserInteractionTicks);
                var sinceInput = lastInteraction > 0
                    ? (Stopwatch.GetTimestamp() - lastInteraction) * 1000.0 / Stopwatch.Frequency
                    : double.MaxValue;
                var ladder = ScrcpyAdaptivePolicy.GetLadder(probe);
                var currentTierMaxRtt = ladder[Math.Clamp(monitor.CurrentTierIndex, 0, ladder.Count - 1)].MaxControlRttMs;

                var sample = new AdaptiveSample(
                    TimestampMs: now,
                    VideoFps: fps,
                    TargetFps: activeProfile.MaxFps,
                    ControlRttMs: controlRtt,
                    DecodeLatencyMs: decodeLatencyMs,
                    BytesPerSec: traffic.ReceivedBps / 8,
                    IsStaticScreen: traffic.Frames == 0,
                    IsInteractiveActive: Volatile.Read(ref _touching) != 0 || sinceInput < 180 || Editing,
                    RecentInput: sinceInput < InteractiveActiveWindowMs,
                    PendingMs: stream?.OldestPendingWriteMs ?? 0,
                    Traffic: traffic,
                    CurrentTierMaxRttMs: currentTierMaxRtt);

                var decision = monitor.Evaluate(sample);
                if (decision.Action == AdaptiveActionKind.Hold)
                    continue;

                var nextAdaptive = ScrcpyAdaptivePolicy.ResolveTier(baseProfile, probe with { RttMs = controlRtt }, decision.TargetTierIndex);
                await HotRestartStreamAsync(nextAdaptive, decision.Action, ct).ConfigureAwait(false);
                lastWindow = sw.ElapsedMilliseconds;
                Interlocked.Exchange(ref _videoFramesInWindow, 0);
                monitor.Reset(AdaptiveDecision?.TierIndex ?? monitor.CurrentTierIndex, lastWindow);
            }
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    private async Task HotRestartStreamAsync(ScrcpyAdaptiveDecision nextAdaptive, AdaptiveActionKind action, CancellationToken ct)
    {
        if (Interlocked.CompareExchange(ref _hotRestartInProgress, 1, 0) != 0)
            return;

        // Only a mirror can be retuned by replacing the server. Capture the
        // current link under the gate, then do all blocking work off that gate.
        try
        {
            var effectiveProfile = nextAdaptive.EffectiveProfile;
            ScrcpyProtocolSession previous;
            ScrcpyControlDispatcher? controls;
            AdbClient? adb;
            AdbHostBridgeClient? bridge;
            string? serial;
            lock (_gate)
            {
                if (_sessionCts?.Token != ct || ct.IsCancellationRequested || _protocol is null ||
                    IsRecording || Volatile.Read(ref _touching) != 0 || Editing || effectiveProfile.NewDisplayEnabled ||
                    effectiveProfile.AdaptiveResolution) return;
                adb = _adbClient;
                bridge = _usbBridge;
                serial = _usbSerial;
                _streamCts?.Cancel();
                previous = _protocol;
                _protocol = null;
                controls = _controlDispatcher;
                _controlDispatcher = null;
            }
            controls?.Dispose();
            previous.Dispose();
            ct.ThrowIfCancellationRequested();
            var launch = BuildLaunchProfile(effectiveProfile, _enableAudioPlayer);
            ScrcpyProtocolSession next;
            if (adb is not null)
            {
                next = await Task.Run(() => ScrcpyProtocolSession.Start(adb, launch, controlEnabled: true), ct)
                    .ConfigureAwait(false);
            }
            else if (bridge is not null && !string.IsNullOrWhiteSpace(serial))
            {
                next = await Task.Run(() => ScrcpyProtocolSession.StartUsb(bridge, serial, launch, controlEnabled: true, ct: ct), ct)
                    .ConfigureAwait(false);
            }
            else throw new IOException("ADB 连接已关闭。");

            lock (_gate)
            {
                if (_sessionCts?.Token == ct && !ct.IsCancellationRequested)
                {
                    _protocol = next;
                    AdaptiveDecision = nextAdaptive;
                    _activeEffectiveProfile = effectiveProfile;
                    StartMediaAndLoops(effectiveProfile, _enableVideoDecoder, _enableAudioPlayer, isHotRestart: true);
                    var arrow = action == AdaptiveActionKind.Downgrade ? "↓ 降档保流畅" : "↑ 升档提画质";
                    NoticeRaised?.Invoke($"{arrow} · {nextAdaptive.NoticeText}");
                    return;
                }
            }
            // A user close or reconnect superseded this start while it was awaiting ADB.
            next.Dispose();
        }
        catch (Exception ex)
        {
            lock (_gate)
            {
                if (_sessionCts?.Token != ct || ct.IsCancellationRequested) return;
                Disconnect();
                SetState(ScrcpySessionState.Error, $"画质切换失败，点击重新连接。{ex.Message}");
            }
        }
        finally
        {
            Interlocked.Exchange(ref _hotRestartInProgress, 0);
        }
    }

    private async Task EnsureUsbServerDeployedAsync(AdbHostBridgeClient bridge, string serial, CancellationToken ct)
    {
        var hashOut = string.Empty;
        try
        {
            hashOut = await ExecShellViaActiveLinkAsync(
                $"sha256sum {ScrcpyServerOptions.RemoteServerPath} 2>/dev/null || toybox sha256sum {ScrcpyServerOptions.RemoteServerPath} 2>/dev/null",
                ct).ConfigureAwait(false);
        }
        catch { }

        if (hashOut.Trim().StartsWith(ScrcpyServerOptions.ServerSha256, StringComparison.OrdinalIgnoreCase))
            return;

        var jarPath = AdbHostBridgeClient.ResolveBundledServerJarPath();
        if (!File.Exists(jarPath))
        {
            var tmpPath = Path.Combine(Path.GetTempPath(), $"rdpsync-scrcpy-server-{Guid.NewGuid():N}.jar");
            try
            {
                await File.WriteAllBytesAsync(tmpPath, _loadServerBytes(), ct).ConfigureAwait(false);
                await RunUsbAdbPushAsync(bridge, serial, tmpPath, ScrcpyServerOptions.RemoteServerPath, ct).ConfigureAwait(false);
            }
            finally
            {
                try { File.Delete(tmpPath); } catch { }
            }
        }
        else
        {
            await RunUsbAdbPushAsync(bridge, serial, jarPath, ScrcpyServerOptions.RemoteServerPath, ct).ConfigureAwait(false);
        }
    }

    private static async Task RunUsbAdbPushAsync(AdbHostBridgeClient bridge, string serial, string localPath, string remotePath, CancellationToken ct)
    {
        var psi = new System.Diagnostics.ProcessStartInfo
        {
            FileName = bridge.AdbExecutablePath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("-s");
        psi.ArgumentList.Add(serial);
        psi.ArgumentList.Add("push");
        psi.ArgumentList.Add(localPath);
        psi.ArgumentList.Add(remotePath);
        using var proc = System.Diagnostics.Process.Start(psi) ?? throw new IOException("Failed to start adb push.");
        var stderr = await proc.StandardError.ReadToEndAsync(ct).ConfigureAwait(false);
        await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        if (proc.ExitCode != 0)
            throw new IOException($"USB adb push failed (exit {proc.ExitCode}): {stderr.Trim()}");
    }

    public void SetLocalImeTakeover(bool enabled)
    {
        lock (_gate)
        {
            if (_baseProfile?.VideoSource != ScrcpyVideoSource.Display || State != ScrcpySessionState.Connected) return;
            if (LocalImeTakeover == enabled) return;
            LocalImeTakeover = enabled;
            if (_keyboard != null && _controlDispatcher is { } dispatcher)
                _ = _keyboard.Update(enabled, UhidAvailable ? dispatcher.EnqueueControl : null, reveal: !enabled);
        }
    }

    private static async Task<string> KeyboardShellAsync(AdbClient? adb, AdbHostBridgeClient? bridge,
        string? serial, string command)
    {
        if (adb != null) return adb.ExecShell(command, 2500);
        if (bridge == null || string.IsNullOrWhiteSpace(serial)) throw new IOException("Keyboard link closed.");
        using var timeout = new CancellationTokenSource(2500);
        using var socket = await bridge.OpenServerServiceAsync(serial, $"shell:{command}", timeout.Token).ConfigureAwait(false);
        using var reader = new StreamReader(socket.GetStream());
        return await reader.ReadToEndAsync(timeout.Token).ConfigureAwait(false);
    }

    private async Task<string> ExecShellViaActiveLinkAsync(string command, CancellationToken ct)
    {
        if (_adbClient is not null)
            return await Task.Run(() => _adbClient.ExecShell(command), ct).ConfigureAwait(false);

        if (_usbBridge is not null && !string.IsNullOrWhiteSpace(_usbSerial))
        {
            using var tcp = await _usbBridge.OpenServerServiceAsync(_usbSerial, $"shell:{command}", ct).ConfigureAwait(false);
            using var sr = new StreamReader(tcp.GetStream(), System.Text.Encoding.UTF8, leaveOpen: true);
            return await sr.ReadToEndAsync(ct).ConfigureAwait(false);
        }

        throw new InvalidOperationException("ADB client is not connected.");
    }

    // Never replace the control socket in the middle of a candidate selection.
    internal void SetImeComposing(bool active)
    {
        if (active || _composing) Interlocked.Exchange(ref _lastEditingTicks, Stopwatch.GetTimestamp());
        _composing = active;
    }

    private bool Editing => _composing || _keyboard?.Transitioning == true ||
        Stopwatch.GetElapsedTime(Interlocked.Read(ref _lastEditingTicks)).TotalMilliseconds < 1200;

    private void MarkUserInteraction() =>
        Interlocked.Exchange(ref _lastUserInteractionTicks, Stopwatch.GetTimestamp());

    public static string QuotePosixArg(string value)
    {
        if (value is null) throw new ArgumentNullException(nameof(value));
        return "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
    }

    // --- Non-blocking single-thread FIFO coalescing control methods ---

    // A missing dispatcher means the session has been retired or is still
    // starting. Never synchronously write to the tunnel on the WPF thread.
    private void DispatchControl(byte[] payload) => _controlDispatcher?.EnqueueControl(payload);

    public void SendTouch(int action, long pointerId, int x, int y, int width, int height, float pressure = 1f, int actionButton = 0, int buttons = 0)
    {
        var dispatcher = _controlDispatcher;
        if (dispatcher is null) return;
        MarkUserInteraction();
        if (action != ActionMove)
        {
            lock (_activePointers)
            {
                if (action == 0) _activePointers.Add(pointerId);
                else _activePointers.Remove(pointerId);
                Volatile.Write(ref _touching, _activePointers.Count);
            }
        }
        var payload = ScrcpyControlWriter.EncodeInjectTouchEvent(action, pointerId, x, y, width, height, pressure, actionButton, buttons);
        if (action == ActionMove)
            dispatcher.EnqueueTouchMove(pointerId, payload);
        else
            dispatcher.EnqueueControl(payload);
    }

    public void SendScroll(int x, int y, int width, int height, float hScroll, float vScroll, int buttons = 0)
    {
        MarkUserInteraction();
        DispatchControl(ScrcpyControlWriter.EncodeInjectScrollEvent(x, y, width, height, hScroll, vScroll, buttons));
    }

    public void SendKeycode(int action, int keycode, int repeat = 0, int metastate = 0)
    {
        MarkUserInteraction();
        DispatchControl(ScrcpyControlWriter.EncodeInjectKeycode(action, keycode, repeat, metastate));
    }

    public bool SendTextOrUnicode(string text)
    {
        Interlocked.Exchange(ref _lastEditingTicks, Stopwatch.GetTimestamp());
        MarkUserInteraction();
        if (ScrcpyControlWriter.CanInjectText(text))
        {
            DispatchControl(ScrcpyControlWriter.EncodeInjectText(text));
            return false;
        }
        var seq = _protocol?.ControlWriter?.NextClipboardSequence() ?? DateTime.UtcNow.Ticks;
        SetClipboard(seq, text, paste: true);
        return true;
    }

    public void SetClipboard(long sequence, string text, bool paste = false)
    {
        if (!ScrcpyControlWriter.FitsClipboard(text))
        {
            if (paste) NoticeRaised?.Invoke("内容超出 256 KB 剪贴板上限，请分段粘贴。");
            return;
        }
        if (paste) MarkUserInteraction();
        DispatchControl(ScrcpyControlWriter.EncodeSetClipboard(sequence, text, paste));
    }

    public void ResizeDisplay(int width, int height) =>
        DispatchControl(ScrcpyControlWriter.EncodeResizeDisplay(width, height));

    public void BackOrScreenOn(int action) => DispatchControl(ScrcpyControlWriter.EncodeBackOrScreenOn(action));
    public void ExpandSettingsPanel() => DispatchControl(ScrcpyControlWriter.EncodeExpandSettingsPanel());
    public void ExpandNotificationPanel() => DispatchControl(ScrcpyControlWriter.EncodeExpandNotificationPanel());
    public void CollapsePanels() => DispatchControl(ScrcpyControlWriter.EncodeCollapsePanels());
    public void SetDisplayPower(bool on) => DispatchControl(ScrcpyControlWriter.EncodeSetDisplayPower(on));
    public void RotateDevice() => DispatchControl(ScrcpyControlWriter.EncodeRotateDevice());
    public void ResetVideo() => DispatchControl(ScrcpyControlWriter.EncodeResetVideo());
    public void CameraSetTorch(bool enabled) => DispatchControl(ScrcpyControlWriter.EncodeCameraSetTorch(enabled));
    public void CameraZoomIn() => DispatchControl(ScrcpyControlWriter.EncodeCameraZoomIn());
    public void CameraZoomOut() => DispatchControl(ScrcpyControlWriter.EncodeCameraZoomOut());
    public void StartApp(string name) => DispatchControl(ScrcpyControlWriter.EncodeStartApp(name));
    public void ScanFile(string path) => DispatchControl(ScrcpyControlWriter.EncodeScanFile(path));

    public void UhidCreate(int id, int vendorId, int productId, string name, byte[] reportDesc)
    {
        // Strict pre-probe gate: never send TYPE_UHID_CREATE when /dev/uhid is inaccessible
        if (_deviceProbe is { UhidAvailable: false })
        {
            UhidDegraded = true;
            return;
        }
        DispatchControl(ScrcpyControlWriter.EncodeUhidCreate(id, vendorId, productId, name, reportDesc));
    }

    public void UhidInput(int id, byte[] data)
    {
        if (UhidDegraded) return;
        DispatchControl(ScrcpyControlWriter.EncodeUhidInput(id, data));
    }

    public void UhidDestroy(int id)
    {
        if (UhidDegraded) return;
        DispatchControl(ScrcpyControlWriter.EncodeUhidDestroy(id));
    }

    public string StartRecording(string? outputPath = null)
    {
        lock (_gate)
        {
            if (_protocol is null) throw new InvalidOperationException("Not connected.");
            if (_recorder is { IsRecording: true }) return _recorder.OutputPath;
            var target = outputPath ?? ScrcpyMp4Recorder.BuildDefaultRecordingPath(_protocol.DeviceName);
            var w = _videoDecoder?.Width ?? 1080;
            var h = _videoDecoder?.Height ?? 1920;
            _recorder = new ScrcpyMp4Recorder(target, w, h, _protocol.VideoCodecId);
            _recorder.Start();
            return target;
        }
    }

    public string? StopRecording()
    {
        lock (_gate)
        {
            if (_recorder is null) return null;
            var path = _recorder.OutputPath;
            _recorder.Finish();
            _recorder = null;
            return path;
        }
    }

    public Task<IReadOnlyList<AdbDirEntry>> ListFilesAsync(string remotePath, CancellationToken ct = default) =>
        Task.Run(() => EnsureSyncClient().List(remotePath), ct);

    public Task<long> PushFileAsync(string remotePath, Stream input, long totalBytes = -1L, Action<long, long>? onProgress = null, CancellationToken ct = default) =>
        Task.Run(() => EnsureSyncClient().Push(remotePath, input, totalBytes: totalBytes, onProgress: onProgress), ct);

    public Task<long> PullFileAsync(string remotePath, Stream output, Action<long>? onProgress = null, CancellationToken ct = default) =>
        Task.Run(() => EnsureSyncClient().Pull(remotePath, output, onProgress), ct);

    public Task<ApkInstallResult> InstallApkAsync(Stream apkStream, long size = -1L, Action<long, long>? onProgress = null, CancellationToken ct = default) =>
        Task.Run(() => EnsureSyncClient().InstallApk(apkStream, size, onProgress), ct);

    public async Task MkdirAsync(string remotePath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(remotePath)) throw new ArgumentException("Remote path is required.", nameof(remotePath));
        var output = await ExecShellViaActiveLinkAsync($"mkdir -p -- {QuotePosixArg(remotePath)}", ct).ConfigureAwait(false);
        if (output.Contains("Permission denied", StringComparison.OrdinalIgnoreCase) ||
            output.Contains("Read-only file system", StringComparison.OrdinalIgnoreCase))
            throw new IOException(output.Trim());
    }

    public async Task RenameAsync(string oldPath, string newPath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(oldPath)) throw new ArgumentException("Old path is required.", nameof(oldPath));
        if (string.IsNullOrWhiteSpace(newPath)) throw new ArgumentException("New path is required.", nameof(newPath));
        var output = await ExecShellViaActiveLinkAsync($"mv -- {QuotePosixArg(oldPath)} {QuotePosixArg(newPath)}", ct).ConfigureAwait(false);
        if (output.Contains("No such file", StringComparison.OrdinalIgnoreCase) ||
            output.Contains("Permission denied", StringComparison.OrdinalIgnoreCase))
            throw new IOException(output.Trim());
    }

    public async Task DeleteAsync(string remotePath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(remotePath) || remotePath.Trim() == "/")
            throw new ArgumentException("Refusing to delete empty or root path.", nameof(remotePath));
        var output = await ExecShellViaActiveLinkAsync($"rm -rf -- {QuotePosixArg(remotePath)}", ct).ConfigureAwait(false);
        if (output.Contains("Permission denied", StringComparison.OrdinalIgnoreCase) ||
            output.Contains("Read-only file system", StringComparison.OrdinalIgnoreCase))
            throw new IOException(output.Trim());
    }

    public async Task<IReadOnlyList<ScrcpyAppInfo>> QueryAppsAsync(CancellationToken ct = default)
    {
        var output = await ExecShellViaActiveLinkAsync(ScrcpyServerOptions.BuildQueryCommand("list_apps"), ct).ConfigureAwait(false);
        return ScrcpyInfoParsers.ParseApps(output);
    }

    public async Task<IReadOnlyList<ScrcpyCameraInfo>> QueryCamerasAsync(CancellationToken ct = default)
    {
        var output = await ExecShellViaActiveLinkAsync(ScrcpyServerOptions.BuildQueryCommand("list_cameras"), ct).ConfigureAwait(false);
        return ScrcpyInfoParsers.ParseCameras(output);
    }

    public async Task<IReadOnlyList<ScrcpyDisplayInfo>> QueryDisplaysAsync(CancellationToken ct = default)
    {
        var output = await ExecShellViaActiveLinkAsync(ScrcpyServerOptions.BuildQueryCommand("list_displays"), ct).ConfigureAwait(false);
        return ScrcpyInfoParsers.ParseDisplays(output);
    }

    public void Disconnect()
    {
        CancellationTokenSource? sessionCts;
        CancellationTokenSource? streamCts;
        ScrcpyControlDispatcher? controlDispatcher;
        ScrcpyMp4Recorder? recorder;
        ScrcpyProtocolSession? protocol;
        ScrcpyAudioPlayer? audioPlayer;
        MediaFoundationVideoDecoder? videoDecoder;
        AdbClient? adbClient;
        AdbHostBridgeClient? usbBridge;
        string? usbSerial;
        IAdbTransport? transport;
        AdbKeyPair? keyPair;
        Task restored;

        lock (_gate)
        {
            if (_keyboard != null)
            {
                _restored = _keyboard.Retire();
                _keyboard = null;
            }
            restored = _restored;
            sessionCts = _sessionCts;
            _sessionCts = null;
            streamCts = _streamCts;
            _streamCts = null;
            controlDispatcher = _controlDispatcher;
            _controlDispatcher = null;
            recorder = _recorder;
            _recorder = null;
            protocol = _protocol;
            _protocol = null;
            audioPlayer = _audioPlayer;
            _audioPlayer = null;
            videoDecoder = _videoDecoder;
            _videoDecoder = null;

            // Native flex_display virtual display cleans up automatically when scrcpy-server exits

            adbClient = _adbClient;
            _adbClient = null;
            _syncClient = null;
            usbBridge = _usbBridge;
            _usbBridge = null;
            usbSerial = _usbSerial;
            _usbSerial = null;
            transport = _transport;
            _transport = null;
            keyPair = _keyPair;
            _keyPair = null;
            _adaptiveMonitor = null;
            lock (_activePointers) _activePointers.Clear();
            Volatile.Write(ref _touching, 0);
            Interlocked.Exchange(ref _lastUserInteractionTicks, 0L);
            _composing = false;
            Interlocked.Exchange(ref _lastEditingTicks, 0L);
            _lastAppliedResW = 0;
            _lastAppliedResH = 0;
        }

        try { sessionCts?.Cancel(); } catch { }
        try { streamCts?.Cancel(); } catch { }
        SetState(ScrcpySessionState.Disconnected, null);

        var hasResources = controlDispatcher is not null ||
            recorder is not null ||
            protocol is not null ||
            audioPlayer is not null ||
            videoDecoder is not null ||
            adbClient is not null ||
            usbBridge is not null ||
            transport is not null ||
            keyPair is not null ||
            streamCts is not null ||
            sessionCts is not null;

        if (!hasResources) return;

        // Offload blocking transport and decoder teardown so WPF UI never stalls
        _ = Task.Run(async () =>
        {
            try { await restored.ConfigureAwait(false); } catch { }
            try { controlDispatcher?.Dispose(); } catch { }
            try { recorder?.Finish(); } catch { }
            try { protocol?.Dispose(); } catch { }
            try { audioPlayer?.Dispose(); } catch { }
            try { videoDecoder?.Dispose(); } catch { }

            try { adbClient?.Dispose(); } catch { }
            try { transport?.Dispose(); } catch { }
            try { keyPair?.Dispose(); } catch { }
            try { streamCts?.Dispose(); } catch { }
            try { sessionCts?.Dispose(); } catch { }
        });
    }

    private void StreamFailed(ScrcpyProtocolSession session, string error)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_protocol, session) || _streamCts?.IsCancellationRequested == true) return;
            Disconnect();
            SetState(ScrcpySessionState.Error, error);
        }
    }

    private async Task MonitorPlaybackAsync(ScrcpyProtocolSession session, MediaFoundationVideoDecoder? decoder,
        ScrcpyPlaybackHealth health, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && ReferenceEquals(_protocol, session))
            {
                await Task.Delay(250, ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested || !ReferenceEquals(_protocol, session)) return;
                if (session.ControlAdbStream is { } control && session.Pressure.ControlTimedOut(
                        Environment.TickCount64, control.OldestPendingWriteMs, control.AcknowledgedWrites))
                {
                    StreamFailed(session, "控制通道长时间没有响应，请重新连接。");
                    return;
                }
                var action = health.Evaluate(Environment.TickCount64, decoder != null && session.ControlWriter != null);
                if (action == ScrcpyPlaybackHealth.Action.ResetVideo)
                {
                    decoder?.InvalidateDecoder();
                    ResetVideo();
                }
                else if (action == ScrcpyPlaybackHealth.Action.RetryConnection)
                {
                    StreamFailed(session, "视频解码无响应，请重新连接。");
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { StreamFailed(session, ex.Message); }
    }

    private void RunVideoLoop(ScrcpyProtocolSession session, MediaFoundationVideoDecoder? decoder,
        ScrcpyPlaybackHealth health, CancellationToken ct)
    {
        try
        {
            var reader = session.VideoReader;
            var awaitSession = false;
            while (!ct.IsCancellationRequested)
            {
                var packet = reader.ReadNext() ?? throw new EndOfStreamException("视频通道已关闭。");
                if (ct.IsCancellationRequested || !ReferenceEquals(session, _protocol)) return;
                switch (packet)
                {
                    case ScrcpyPacket.Session s:
                        session.Pressure.ResetVideo();
                        health.SessionChanged();
                        awaitSession = false;
                        decoder?.HandleSessionChange(s.Width, s.Height);
                        lock (_gate) { _recorder?.UpdateDimensions(s.Width, s.Height); }
                        break;
                    case ScrcpyPacket.Config c:
                        decoder?.HandleConfig(c.Data);
                        lock (_gate) { _recorder?.WriteConfig(c.Data); }
                        break;
                    case ScrcpyPacket.Frame f:
                        session.Pressure.Received(Environment.TickCount64, f.PtsUs, f.Data.Length);
                        lock (_gate) { _recorder?.WriteFrame(f); }
                        if (decoder is null || awaitSession) break;
                        health.Received(Environment.TickCount64);
                        try { decoder.DecodeFrame(f); }
                        catch (System.Runtime.InteropServices.COMException)
                        {
                            // Discard dependent frames until a fresh Session + CSD + IDR.
                            awaitSession = true;
                            health.ReferencesLost();
                        }
                        break;
                }
            }
        }
        catch (Exception ex) { if (!ct.IsCancellationRequested) StreamFailed(session, ex.Message); }
    }

    private void RunAudioLoop(ScrcpyProtocolSession session, CancellationToken ct)
    {
        try
        {
            var reader = session.AudioReader;
            if (reader is null) return;
            while (!ct.IsCancellationRequested)
            {
                var packet = reader.ReadNext();
                if (packet is null || ct.IsCancellationRequested || !ReferenceEquals(session, _protocol)) break;
                if (packet is ScrcpyPacket.Frame f)
                    _audioPlayer?.WriteAudioPacket(f);
            }
        }
        catch (Exception) when (ct.IsCancellationRequested || !ReferenceEquals(session, _protocol)) { }
        catch (Exception)
        {
            NoticeRaised?.Invoke("音频播放已中断，画面和操作不受影响。");
        }
    }

    private void RunControlLoop(ScrcpyProtocolSession session, CancellationToken ct)
    {
        try
        {
            var reader = session.DeviceMessageReader;
            if (reader is null) return;
            while (!ct.IsCancellationRequested)
            {
                var msg = reader.ReadNext();
                if (msg is null) throw new EndOfStreamException("控制通道已关闭。");
                if (ct.IsCancellationRequested || !ReferenceEquals(session, _protocol)) return;
                if (msg is ScrcpyDeviceMessage.Clipboard clip)
                    RemoteClipboardReceived?.Invoke(clip.Text);
            }
        }
        catch (Exception ex) { if (!ct.IsCancellationRequested) StreamFailed(session, ex.Message); }
    }

    private AdbSyncClient EnsureSyncClient() =>
        _syncClient ?? throw new InvalidOperationException("ADB sync client is not connected.");

    private void SetState(ScrcpySessionState state, string? detail)
    {
        State = state;
        StateChanged?.Invoke(state, detail);
    }

    public void Dispose() => Disconnect();
}

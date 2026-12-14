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
/// with seamless hot-restart, RDP-like adaptive client resolution with lossless <c>wm</c> restore, Video/Audio/Control
/// stream loops, clipboard sync, MP4 recording, remote file manager, APK install, and app launcher.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class ScrcpySessionController : IDisposable
{
    private const int ActionMove = 2;

    private readonly AdbKeyStore _keyStore;
    private readonly Func<byte[]> _loadServerBytes;
    private readonly object _gate = new();

    private IAdbTransport? _transport;
    private AdbKeyPair? _keyPair;
    private AdbClient? _adbClient;
    private AdbSyncClient? _syncClient;
    private AdbHostBridgeClient? _usbBridge;
    private string? _usbSerial;
    private ScrcpyProtocolSession? _protocol;
    private ScrcpyControlDispatcher? _controlDispatcher;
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
    private bool _appliedWmOverride;
    private int _lastAppliedResW;
    private int _lastAppliedResH;
    private long _videoBytesInWindow;
    private long _videoFramesInWindow;
    private int _hotRestartInProgress;

    public ScrcpySessionState State { get; private set; } = ScrcpySessionState.Disconnected;
    public string DeviceName => _protocol?.DeviceName ?? string.Empty;
    public bool AudioDegraded => _protocol?.AudioDegraded ?? false;
    public bool UhidAvailable => _deviceProbe?.UhidAvailable ?? false;
    public bool UhidDegraded { get; private set; }
    public ScrcpyDeviceProbe? DeviceProbe => _deviceProbe;
    public ScrcpyAdaptiveDecision? AdaptiveDecision { get; private set; }
    public long ControlRttMs => _controlDispatcher?.ControlRttMs ?? 0;
    public bool IsRecording => _recorder?.IsRecording ?? false;
    public bool IsMuted
    {
        get => _audioPlayer?.IsMuted ?? false;
        set { if (_audioPlayer is not null) _audioPlayer.IsMuted = value; }
    }
    public ScrcpyMediaTelemetry? Telemetry => _videoDecoder?.Telemetry;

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
        _baseProfile = profile;
        _enableVideoDecoder = enableVideoDecoder;
        _enableAudioPlayer = enableAudioPlayer;
        UhidDegraded = false;
        SetState(ScrcpySessionState.Connecting, $"正在连接 {profile.Name}...");

        try
        {
            _transport = await openTransport(ct).ConfigureAwait(false);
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

            StartMediaAndLoops(effectiveProfile, enableVideoDecoder, enableAudioPlayer, isHotRestart: false);
        }
        catch (Exception ex)
        {
            Disconnect();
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

            StartMediaAndLoops(effectiveProfile, enableVideoDecoder, enableAudioPlayer, isHotRestart: false);
        }
        catch (Exception ex)
        {
            Disconnect();
            SetState(ScrcpySessionState.Error, ex.Message);
            throw;
        }
    }

    private static ScrcpyProfile BuildLaunchProfile(ScrcpyProfile effectiveProfile, bool enableAudioPlayer) =>
        (enableAudioPlayer && effectiveProfile.AudioEnabled && effectiveProfile.AudioCodec != ScrcpyAudioCodec.Raw)
            ? effectiveProfile with { AudioCodec = ScrcpyAudioCodec.Raw }
            : effectiveProfile;

    private void StartMediaAndLoops(ScrcpyProfile profile, bool enableVideoDecoder, bool enableAudioPlayer, bool isHotRestart)
    {
        if (_protocol is null) return;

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
            _controlDispatcher = new ScrcpyControlDispatcher(_protocol.ControlWriter, peerMaxData);
        }

        if (enableVideoDecoder)
        {
            if (_videoDecoder is null)
            {
                _videoDecoder = new MediaFoundationVideoDecoder();
                _videoDecoder.FrameDecoded += frame =>
                {
                    Interlocked.Increment(ref _videoFramesInWindow);
                    VideoFrameReady?.Invoke(frame);
                    if (_videoDecoder is not null)
                        TelemetryUpdated?.Invoke(_videoDecoder.Telemetry);
                };
            }
            _videoDecoder.Initialize(_protocol.VideoCodecId);
        }

        if (enableAudioPlayer && _protocol.HasAudio)
        {
            _audioPlayer?.Dispose();
            _audioPlayer = new ScrcpyAudioPlayer();
            _audioPlayer.Start(_protocol.AudioCodecId);
        }

        _streamCts?.Cancel();
        _streamCts?.Dispose();
        _streamCts = new CancellationTokenSource();
        var streamToken = _streamCts.Token;

        _videoLoop = Task.Run(() => RunVideoLoop(streamToken), streamToken);
        if (_protocol.AudioReader is not null)
            _audioLoop = Task.Run(() => RunAudioLoop(streamToken), streamToken);
        if (_protocol.DeviceMessageReader is not null)
            _controlLoop = Task.Run(() => RunControlLoop(streamToken), streamToken);

        if (!isHotRestart)
        {
            _sessionCts = new CancellationTokenSource();
            if (_baseProfile is { QualityPreset: ScrcpyQualityPreset.Auto, VideoSource: ScrcpyVideoSource.Display }
                && AdaptiveDecision is { IsAdaptiveApplied: true, TierCount: > 1 } ad)
            {
                _adaptiveMonitor = new ScrcpyRuntimeAdaptiveMonitor(ad.TierIndex, ad.TierCount);
                _adaptiveLoop = Task.Run(() => RunAdaptiveMonitorLoop(_sessionCts.Token), _sessionCts.Token);
            }

            SetState(ScrcpySessionState.Connected, _protocol.DeviceName);

            if (profile.TurnScreenOff && profile.VideoSource == ScrcpyVideoSource.Display)
            {
                try { SetDisplayPower(false); } catch { }
            }
        }
    }

    private async Task<ScrcpyAdaptiveDecision> ProbeAndResolveAdaptiveAsync(ScrcpyProfile profile, CancellationToken ct)
    {
        if (profile.VideoSource != ScrcpyVideoSource.Display)
        {
            _deviceProbe = new ScrcpyDeviceProbe(string.Empty, false, 0, Array.Empty<string>(), 0);
            return new ScrcpyAdaptiveDecision(profile, false, false, 0, string.Empty, 0, 1, _deviceProbe);
        }

        // Measure accurate link RTT via min of 2 lightweight `true` shell calls (zero media_codecs I/O jitter)
        long? rtt1 = null;
        long? rtt2 = null;
        try
        {
            var sw1 = Stopwatch.StartNew();
            await ExecShellViaActiveLinkAsync("true", ct).ConfigureAwait(false);
            sw1.Stop();
            rtt1 = sw1.ElapsedMilliseconds;

            var sw2 = Stopwatch.StartNew();
            await ExecShellViaActiveLinkAsync("true", ct).ConfigureAwait(false);
            sw2.Stop();
            rtt2 = sw2.ElapsedMilliseconds;
        }
        catch { }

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

        var measuredRtt = (rtt1.HasValue && rtt2.HasValue)
            ? Math.Min(rtt1.Value, rtt2.Value)
            : (rtt1 ?? probeSw.ElapsedMilliseconds);

        var probe = ScrcpyAdaptivePolicy.ParseProbeOutput(probeOutput, measuredRtt);
        _deviceProbe = probe;
        return ScrcpyAdaptivePolicy.Resolve(profile, probe);
    }

    private async Task<ScrcpyProfile> ApplyInitialAdaptiveResolutionAsync(ScrcpyProfile effectiveProfile, CancellationToken ct)
    {
        if (!effectiveProfile.AdaptiveResolution || effectiveProfile.VideoSource != ScrcpyVideoSource.Display)
            return effectiveProfile;
        if (_clientViewportWidthPx <= 0 || _clientViewportHeightPx <= 0 || _deviceProbe is null)
            return effectiveProfile;

        var tierMax = ScrcpyServerOptions.EffectiveMaxSize(effectiveProfile);
        var plan = ScrcpyResolutionPlanner.Plan(
            _clientViewportWidthPx,
            _clientViewportHeightPx,
            _deviceProbe,
            tierMax,
            _deviceProbe.DisplayMetrics,
            effectiveProfile.NewDisplayEnabled);

        if (plan is null) return effectiveProfile;

        _lastAppliedResW = plan.Width;
        _lastAppliedResH = plan.Height;

        if (effectiveProfile.NewDisplayEnabled)
        {
            return effectiveProfile with { NewDisplaySpec = plan.Spec };
        }

        try
        {
            await ExecShellViaActiveLinkAsync(
                ScrcpyResolutionPlanner.BuildApplyWmCommand(plan.Width, plan.Height, plan.Dpi),
                ct).ConfigureAwait(false);
            _appliedWmOverride = true;
            NoticeRaised?.Invoke($"自适配分辨率：{plan.Width}×{plan.Height} @ {plan.Dpi}dpi");
        }
        catch
        {
            // Continue with native device resolution if wm override fails
        }

        return effectiveProfile;
    }

    /// <summary>
    /// Handles debounced client viewport resize events from <see cref="View.Host.ProtocolHosts.ScrcpyTabHost"/>.
    /// Routes virtual displays via <c>TYPE_RESIZE_DISPLAY</c> and physical displays via <c>wm size/density</c>.
    /// </summary>
    public async Task OnClientViewportChangedAsync(int widthPx, int heightPx)
    {
        if (widthPx <= 0 || heightPx <= 0 || State != ScrcpySessionState.Connected) return;
        _clientViewportWidthPx = widthPx;
        _clientViewportHeightPx = heightPx;

        var profile = _activeEffectiveProfile ?? _baseProfile;
        if (profile is null || profile.VideoSource != ScrcpyVideoSource.Display) return;
        if (!profile.AdaptiveResolution && !profile.NewDisplayEnabled) return;

        var probe = _deviceProbe ?? new ScrcpyDeviceProbe(string.Empty, false, 0, Array.Empty<string>(), 0);
        var tierMax = ScrcpyServerOptions.EffectiveMaxSize(profile);
        var plan = ScrcpyResolutionPlanner.Plan(
            widthPx,
            heightPx,
            probe,
            tierMax,
            probe.DisplayMetrics,
            profile.NewDisplayEnabled);
        if (plan is null) return;

        if (Math.Abs(plan.Width - _lastAppliedResW) < 16 && Math.Abs(plan.Height - _lastAppliedResH) < 16)
            return;

        _lastAppliedResW = plan.Width;
        _lastAppliedResH = plan.Height;

        if (profile.NewDisplayEnabled)
        {
            ResizeDisplay(plan.Width, plan.Height);
            return;
        }

        if (!profile.AdaptiveResolution) return;

        try
        {
            var token = _sessionCts?.Token ?? CancellationToken.None;
            await ExecShellViaActiveLinkAsync(
                ScrcpyResolutionPlanner.BuildApplyWmCommand(plan.Width, plan.Height, plan.Dpi),
                token).ConfigureAwait(false);
            _appliedWmOverride = true;
            ResetVideo();
        }
        catch { }
    }

    private async Task RunAdaptiveMonitorLoop(CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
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
                var bytes = Interlocked.Exchange(ref _videoBytesInWindow, 0);
                var windowSec = ScrcpyRuntimeAdaptiveMonitor.EvalIntervalMs / 1000.0;
                var fps = frames / windowSec;
                var bytesPerSec = (long)(bytes / windowSec);
                var controlRtt = _controlDispatcher?.ControlRttMs ?? 0;
                var decodeLatencyMs = _videoDecoder?.Telemetry.LastDecodeLatencyMs ?? 0.0;

                var sample = new AdaptiveSample(
                    TimestampMs: sw.ElapsedMilliseconds,
                    VideoFps: fps,
                    TargetFps: activeProfile.MaxFps,
                    ControlRttMs: controlRtt,
                    DecodeLatencyMs: decodeLatencyMs,
                    BytesPerSec: bytesPerSec);

                var decision = monitor.Evaluate(sample);
                if (decision.Action == AdaptiveActionKind.Hold)
                    continue;

                var nextAdaptive = ScrcpyAdaptivePolicy.ResolveTier(baseProfile, probe, decision.TargetTierIndex);
                await HotRestartStreamAsync(nextAdaptive, decision.Action, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    private async Task HotRestartStreamAsync(ScrcpyAdaptiveDecision nextAdaptive, AdaptiveActionKind action, CancellationToken ct)
    {
        if (Interlocked.CompareExchange(ref _hotRestartInProgress, 1, 0) != 0)
            return;

        try
        {
            var effectiveProfile = nextAdaptive.EffectiveProfile;
            if (effectiveProfile.NewDisplayEnabled && _lastAppliedResW > 0 && _lastAppliedResH > 0)
            {
                var dpi = _deviceProbe?.DisplayMetrics?.EffectiveDpi ?? 320;
                effectiveProfile = effectiveProfile with { NewDisplaySpec = $"{_lastAppliedResW}x{_lastAppliedResH}/{dpi}" };
            }

            var launchProfile = BuildLaunchProfile(effectiveProfile, _enableAudioPlayer);

            // Stop only the active scrcpy-server stream; keep SSH/ADB transport alive (zero reconnect overlay)
            _streamCts?.Cancel();
            _controlDispatcher?.Dispose();
            _controlDispatcher = null;
            try { _protocol?.Dispose(); } catch { }
            _protocol = null;

            if (_adbClient is not null)
            {
                _protocol = await Task.Run(() => ScrcpyProtocolSession.Start(_adbClient, launchProfile, controlEnabled: true), ct)
                    .ConfigureAwait(false);
            }
            else if (_usbBridge is not null && !string.IsNullOrWhiteSpace(_usbSerial))
            {
                _protocol = await Task.Run(
                    () => ScrcpyProtocolSession.StartUsb(_usbBridge, _usbSerial, launchProfile, controlEnabled: true, ct: ct),
                    ct).ConfigureAwait(false);
            }
            else
            {
                return;
            }

            AdaptiveDecision = nextAdaptive;
            _activeEffectiveProfile = effectiveProfile;
            StartMediaAndLoops(effectiveProfile, _enableVideoDecoder, _enableAudioPlayer, isHotRestart: true);

            var arrow = action == AdaptiveActionKind.Downgrade ? "↓ 降档保流畅" : "↑ 升档提画质";
            NoticeRaised?.Invoke($"{arrow} · {nextAdaptive.NoticeText}");
        }
        catch (OperationCanceledException) { }
        catch
        {
            // If hot-restart fails, leave error handling to session state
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

    private static void TryRestoreWmOnDetachedLink(
        bool appliedWmOverride,
        ScrcpyDisplayMetrics? origMetrics,
        AdbClient? adbClient,
        AdbHostBridgeClient? usbBridge,
        string? usbSerial)
    {
        if (!appliedWmOverride) return;
        var restoreCmd = ScrcpyResolutionPlanner.BuildRestoreWmCommand(origMetrics);
        try
        {
            if (adbClient is not null)
            {
                var task = Task.Run(() => adbClient.ExecShell(restoreCmd));
                task.Wait(1500);
            }
            else if (usbBridge is not null && !string.IsNullOrWhiteSpace(usbSerial))
            {
                using var cts = new CancellationTokenSource(1500);
                using var tcp = usbBridge.OpenServerServiceAsync(usbSerial, $"shell:{restoreCmd}", cts.Token)
                    .GetAwaiter().GetResult();
                using var sr = new StreamReader(tcp.GetStream(), System.Text.Encoding.UTF8, leaveOpen: true);
                sr.ReadToEndAsync(cts.Token).GetAwaiter().GetResult();
            }
        }
        catch { }
    }

    public static string QuotePosixArg(string value)
    {
        if (value is null) throw new ArgumentNullException(nameof(value));
        return "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
    }

    // --- Non-blocking single-thread FIFO coalescing control methods ---

    private void DispatchControl(byte[] payload)
    {
        var dispatcher = _controlDispatcher;
        if (dispatcher is not null)
        {
            dispatcher.EnqueueControl(payload);
            return;
        }
        _protocol?.ControlWriter?.WriteRawBatch(payload, 0, payload.Length);
    }

    public void SendTouch(int action, long pointerId, int x, int y, int width, int height, float pressure = 1f, int actionButton = 0, int buttons = 0)
    {
        var payload = ScrcpyControlWriter.EncodeInjectTouchEvent(action, pointerId, x, y, width, height, pressure, actionButton, buttons);
        var dispatcher = _controlDispatcher;
        if (dispatcher is not null)
        {
            if (action == ActionMove)
                dispatcher.EnqueueTouchMove(pointerId, payload);
            else
                dispatcher.EnqueueControl(payload);
            return;
        }
        _protocol?.ControlWriter?.WriteRawBatch(payload, 0, payload.Length);
    }

    public void SendScroll(int x, int y, int width, int height, float hScroll, float vScroll, int buttons = 0) =>
        DispatchControl(ScrcpyControlWriter.EncodeInjectScrollEvent(x, y, width, height, hScroll, vScroll, buttons));

    public void SendKeycode(int action, int keycode, int repeat = 0, int metastate = 0) =>
        DispatchControl(ScrcpyControlWriter.EncodeInjectKeycode(action, keycode, repeat, metastate));

    public bool SendTextOrUnicode(string text)
    {
        if (ScrcpyControlWriter.IsPurePrintableAscii(text))
        {
            DispatchControl(ScrcpyControlWriter.EncodeInjectText(text));
            return false;
        }
        var seq = _protocol?.ControlWriter?.NextClipboardSequence() ?? DateTime.UtcNow.Ticks;
        DispatchControl(ScrcpyControlWriter.EncodeSetClipboard(seq, text, paste: true));
        return true;
    }

    public void SetClipboard(long sequence, string text, bool paste = false) =>
        DispatchControl(ScrcpyControlWriter.EncodeSetClipboard(sequence, text, paste));

    public void ResizeDisplay(int width, int height) =>
        DispatchControl(ScrcpyControlWriter.EncodeResizeDisplay(width, height));

    public void BackOrScreenOn(int action) => DispatchControl(ScrcpyControlWriter.EncodeBackOrScreenOn(action));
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
        bool appliedWmOverride;
        ScrcpyDisplayMetrics? origMetrics;

        lock (_gate)
        {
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

            appliedWmOverride = _appliedWmOverride;
            _appliedWmOverride = false;
            origMetrics = _deviceProbe?.DisplayMetrics;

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

        // Offload blocking network wm restore (1.5s bounded) and transport teardown so WPF UI never stalls
        _ = Task.Run(() =>
        {
            try { controlDispatcher?.Dispose(); } catch { }
            try { recorder?.Finish(); } catch { }
            try { protocol?.Dispose(); } catch { }
            try { audioPlayer?.Dispose(); } catch { }
            try { videoDecoder?.Dispose(); } catch { }

            TryRestoreWmOnDetachedLink(appliedWmOverride, origMetrics, adbClient, usbBridge, usbSerial);

            try { adbClient?.Dispose(); } catch { }
            try { transport?.Dispose(); } catch { }
            try { keyPair?.Dispose(); } catch { }
            try { streamCts?.Dispose(); } catch { }
            try { sessionCts?.Dispose(); } catch { }
        });
    }

    private void RunVideoLoop(CancellationToken ct)
    {
        try
        {
            var reader = _protocol?.VideoReader;
            if (reader is null) return;
            while (!ct.IsCancellationRequested)
            {
                var packet = reader.ReadNext();
                if (packet is null) break;
                switch (packet)
                {
                    case ScrcpyPacket.Session s:
                        _videoDecoder?.HandleSessionChange(s.Width, s.Height);
                        lock (_gate) { _recorder?.UpdateDimensions(s.Width, s.Height); }
                        break;
                    case ScrcpyPacket.Config c:
                        _videoDecoder?.HandleConfig(c.Data);
                        lock (_gate) { _recorder?.WriteConfig(c.Data); }
                        break;
                    case ScrcpyPacket.Frame f:
                        Interlocked.Add(ref _videoBytesInWindow, f.Data.Length);
                        _videoDecoder?.DecodeFrame(f);
                        lock (_gate) { _recorder?.WriteFrame(f); }
                        break;
                }
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            if (Volatile.Read(ref _hotRestartInProgress) == 0)
                SetState(ScrcpySessionState.Error, ex.Message);
        }
    }

    private void RunAudioLoop(CancellationToken ct)
    {
        try
        {
            var reader = _protocol?.AudioReader;
            if (reader is null) return;
            while (!ct.IsCancellationRequested)
            {
                var packet = reader.ReadNext();
                if (packet is null) break;
                if (packet is ScrcpyPacket.Frame f)
                    _audioPlayer?.WriteAudioPacket(f);
            }
        }
        catch { }
    }

    private void RunControlLoop(CancellationToken ct)
    {
        try
        {
            var reader = _protocol?.DeviceMessageReader;
            if (reader is null) return;
            while (!ct.IsCancellationRequested)
            {
                var msg = reader.ReadNext();
                if (msg is null) break;
                if (msg is ScrcpyDeviceMessage.Clipboard clip)
                    RemoteClipboardReceived?.Invoke(clip.Text);
            }
        }
        catch { }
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

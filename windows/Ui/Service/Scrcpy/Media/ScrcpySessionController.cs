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
/// deployment, Video/Audio/Control stream loops, clipboard sync, MP4 recording, remote file manager
/// (list/push/pull/mkdir/rename/delete), APK install, app launcher, UHID, and dynamic virtual display resizing.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class ScrcpySessionController : IDisposable
{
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
    private MediaFoundationVideoDecoder? _videoDecoder;
    private ScrcpyAudioPlayer? _audioPlayer;
    private ScrcpyMp4Recorder? _recorder;
    private CancellationTokenSource? _sessionCts;
    private Task? _videoLoop;
    private Task? _audioLoop;
    private Task? _controlLoop;

    public ScrcpySessionState State { get; private set; } = ScrcpySessionState.Disconnected;
    public string DeviceName => _protocol?.DeviceName ?? string.Empty;
    public bool AudioDegraded => _protocol?.AudioDegraded ?? false;
    public ScrcpyAdaptiveDecision? AdaptiveDecision { get; private set; }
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

            var adaptiveDecision = await ResolveAdaptiveAsync(profile, ct).ConfigureAwait(false);
            AdaptiveDecision = adaptiveDecision;
            var effectiveProfile = adaptiveDecision.EffectiveProfile;

            var launchProfile = (enableAudioPlayer && effectiveProfile.AudioEnabled && effectiveProfile.AudioCodec != ScrcpyAudioCodec.Raw)
                ? effectiveProfile with { AudioCodec = ScrcpyAudioCodec.Raw }
                : effectiveProfile;

            _protocol = await Task.Run(() => ScrcpyProtocolSession.Start(_adbClient, launchProfile, controlEnabled: true), ct)
                .ConfigureAwait(false);

            StartMediaAndLoops(effectiveProfile, enableVideoDecoder, enableAudioPlayer);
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

            var adaptiveDecision = await ResolveAdaptiveAsync(profile, ct).ConfigureAwait(false);
            AdaptiveDecision = adaptiveDecision;
            var effectiveProfile = adaptiveDecision.EffectiveProfile;

            var launchProfile = (enableAudioPlayer && effectiveProfile.AudioEnabled && effectiveProfile.AudioCodec != ScrcpyAudioCodec.Raw)
                ? effectiveProfile with { AudioCodec = ScrcpyAudioCodec.Raw }
                : effectiveProfile;

            _protocol = await Task.Run(
                () => ScrcpyProtocolSession.StartUsb(hostBridge, serial, launchProfile, controlEnabled: true, ct: ct),
                ct).ConfigureAwait(false);

            StartMediaAndLoops(effectiveProfile, enableVideoDecoder, enableAudioPlayer);
        }
        catch (Exception ex)
        {
            Disconnect();
            SetState(ScrcpySessionState.Error, ex.Message);
            throw;
        }
    }

    private void StartMediaAndLoops(ScrcpyProfile profile, bool enableVideoDecoder, bool enableAudioPlayer)
    {
        if (_protocol is null) return;

        if (AdaptiveDecision is { IsAdaptiveApplied: true } decision && !string.IsNullOrWhiteSpace(decision.NoticeText))
            NoticeRaised?.Invoke(decision.NoticeText);

        if (_protocol.AudioDegraded)
            NoticeRaised?.Invoke("远端设备不支持音频采集，已自动降级为纯画面模式。");

        if (enableVideoDecoder)
        {
            _videoDecoder = new MediaFoundationVideoDecoder();
            _videoDecoder.Initialize(_protocol.VideoCodecId);
            _videoDecoder.FrameDecoded += frame =>
            {
                VideoFrameReady?.Invoke(frame);
                if (_videoDecoder is not null)
                    TelemetryUpdated?.Invoke(_videoDecoder.Telemetry);
            };
        }

        if (enableAudioPlayer && _protocol.HasAudio)
        {
            _audioPlayer = new ScrcpyAudioPlayer();
            _audioPlayer.Start(_protocol.AudioCodecId);
        }

        _sessionCts = new CancellationTokenSource();
        var token = _sessionCts.Token;
        _videoLoop = Task.Run(() => RunVideoLoop(token), token);
        if (_protocol.AudioReader is not null)
            _audioLoop = Task.Run(() => RunAudioLoop(token), token);
        if (_protocol.DeviceMessageReader is not null)
            _controlLoop = Task.Run(() => RunControlLoop(token), token);

        SetState(ScrcpySessionState.Connected, _protocol.DeviceName);

        if (profile.TurnScreenOff && profile.VideoSource == ScrcpyVideoSource.Display)
        {
            try { SetDisplayPower(false); } catch { }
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

    private async Task<ScrcpyAdaptiveDecision> ResolveAdaptiveAsync(ScrcpyProfile profile, CancellationToken ct)
    {
        if (profile.QualityPreset != ScrcpyQualityPreset.Auto || profile.VideoSource != ScrcpyVideoSource.Display)
            return new ScrcpyAdaptiveDecision(profile, false, false, 0, string.Empty);

        var sw = Stopwatch.StartNew();
        string probeOutput = string.Empty;
        try
        {
            probeOutput = await ExecShellViaActiveLinkAsync(ScrcpyAdaptivePolicy.ProbeCommand, ct).ConfigureAwait(false);
        }
        catch
        {
            // Fall back safely to balanced defaults if shell probe fails
        }
        sw.Stop();
        return ScrcpyAdaptivePolicy.Resolve(profile, probeOutput, sw.ElapsedMilliseconds);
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

    public static string QuotePosixArg(string value)
    {
        if (value is null) throw new ArgumentNullException(nameof(value));
        return "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
    }

    public void SendTouch(int action, long pointerId, int x, int y, int width, int height, float pressure = 1f, int actionButton = 0, int buttons = 0) =>
        _protocol?.ControlWriter?.InjectTouchEvent(action, pointerId, x, y, width, height, pressure, actionButton, buttons);

    public void SendScroll(int x, int y, int width, int height, float hScroll, float vScroll, int buttons = 0) =>
        _protocol?.ControlWriter?.InjectScrollEvent(x, y, width, height, hScroll, vScroll, buttons);

    public void SendKeycode(int action, int keycode, int repeat = 0, int metastate = 0) =>
        _protocol?.ControlWriter?.InjectKeycode(action, keycode, repeat, metastate);

    public bool SendTextOrUnicode(string text) =>
        _protocol?.ControlWriter?.InjectTextOrUnicode(text) ?? false;

    public void SetClipboard(long sequence, string text, bool paste = false) =>
        _protocol?.ControlWriter?.SetClipboard(sequence, text, paste);

    public void ResizeDisplay(int width, int height) =>
        _protocol?.ControlWriter?.ResizeDisplay(width, height);

    public void BackOrScreenOn(int action) => _protocol?.ControlWriter?.BackOrScreenOn(action);
    public void ExpandNotificationPanel() => _protocol?.ControlWriter?.ExpandNotificationPanel();
    public void CollapsePanels() => _protocol?.ControlWriter?.CollapsePanels();
    public void SetDisplayPower(bool on) => _protocol?.ControlWriter?.SetDisplayPower(on);
    public void RotateDevice() => _protocol?.ControlWriter?.RotateDevice();
    public void ResetVideo() => _protocol?.ControlWriter?.ResetVideo();
    public void CameraSetTorch(bool enabled) => _protocol?.ControlWriter?.CameraSetTorch(enabled);
    public void CameraZoomIn() => _protocol?.ControlWriter?.CameraZoomIn();
    public void CameraZoomOut() => _protocol?.ControlWriter?.CameraZoomOut();
    public void StartApp(string name) => _protocol?.ControlWriter?.StartApp(name);
    public void ScanFile(string path) => _protocol?.ControlWriter?.ScanFile(path);

    public void UhidCreate(int id, int vendorId, int productId, string name, byte[] reportDesc) =>
        _protocol?.ControlWriter?.UhidCreate(id, vendorId, productId, name, reportDesc);

    public void UhidInput(int id, byte[] data) =>
        _protocol?.ControlWriter?.UhidInput(id, data);

    public void UhidDestroy(int id) =>
        _protocol?.ControlWriter?.UhidDestroy(id);

    public string StartRecording(string? outputPath = null)
    {
        lock (_gate)
        {
            if (_protocol is null) throw new InvalidOperationException("Session is not connected.");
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
        lock (_gate)
        {
            try { _sessionCts?.Cancel(); } catch { }
            try { _recorder?.Finish(); } catch { }
            _recorder = null;
            try { _protocol?.Dispose(); } catch { }
            _protocol = null;
            try { _audioPlayer?.Dispose(); } catch { }
            _audioPlayer = null;
            try { _videoDecoder?.Dispose(); } catch { }
            _videoDecoder = null;
            try { _adbClient?.Dispose(); } catch { }
            _adbClient = null;
            _syncClient = null;
            _usbBridge = null;
            _usbSerial = null;
            try { _transport?.Dispose(); } catch { }
            _transport = null;
            try { _keyPair?.Dispose(); } catch { }
            _keyPair = null;
            try { _sessionCts?.Dispose(); } catch { }
            _sessionCts = null;
        }
        SetState(ScrcpySessionState.Disconnected, null);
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
                        _videoDecoder?.DecodeFrame(f);
                        lock (_gate) { _recorder?.WriteFrame(f); }
                        break;
                }
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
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

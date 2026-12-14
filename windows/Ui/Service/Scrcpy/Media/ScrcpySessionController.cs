// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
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
/// manages transport (TCP / SSH.NET tunnel / USB bridge), ADB authentication, <c>scrcpy-server v5.1</c>
/// deployment, Video/Audio/Control stream loops, clipboard sync, MP4 recording, file manager,
/// APK install, app launcher, and dynamic virtual display resizing.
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
        SetState(ScrcpySessionState.Connecting, $"Connecting to {profile.Name}...");

        try
        {
            _transport = await openTransport(ct).ConfigureAwait(false);
            _keyPair = _keyStore.GetOrCreate();
            _adbClient = new AdbClient(_transport, _keyPair);
            await Task.Run(() => _adbClient.Connect(onAwaitingDeviceAuth: () =>
                SetState(ScrcpySessionState.AwaitingDeviceAuth, "Please accept the USB debugging prompt on the Android device.")), ct)
                .ConfigureAwait(false);

            _syncClient = new AdbSyncClient(_adbClient);
            SetState(ScrcpySessionState.DeployingServer, "Verifying scrcpy-server v5.1...");
            await Task.Run(() => ScrcpyServerOptions.EnsureServerDeployed(_adbClient, _syncClient, _loadServerBytes), ct)
                .ConfigureAwait(false);

            _protocol = await Task.Run(() => ScrcpyProtocolSession.Start(_adbClient, profile, controlEnabled: true), ct)
                .ConfigureAwait(false);

            if (_protocol.AudioDegraded)
                NoticeRaised?.Invoke("Remote device disabled audio capture; continuing in video-only mode.");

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

            if (enableAudioPlayer && _protocol.AudioStream is not null)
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
        }
        catch (Exception ex)
        {
            Disconnect();
            SetState(ScrcpySessionState.Error, ex.Message);
            throw;
        }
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

    public void SetDisplayPower(bool on) => _protocol?.ControlWriter?.SetDisplayPower(on);
    public void RotateDevice() => _protocol?.ControlWriter?.RotateDevice();
    public void ResetVideo() => _protocol?.ControlWriter?.ResetVideo();
    public void CameraSetTorch(bool enabled) => _protocol?.ControlWriter?.CameraSetTorch(enabled);
    public void CameraZoomIn() => _protocol?.ControlWriter?.CameraZoomIn();
    public void CameraZoomOut() => _protocol?.ControlWriter?.CameraZoomOut();
    public void StartApp(string name) => _protocol?.ControlWriter?.StartApp(name);
    public void ScanFile(string path) => _protocol?.ControlWriter?.ScanFile(path);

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

    public Task<IReadOnlyList<ScrcpyAppInfo>> QueryAppsAsync(CancellationToken ct = default) =>
        Task.Run(() => ScrcpyInfoParsers.ParseApps(EnsureAdbClient().ExecShell(ScrcpyServerOptions.BuildQueryCommand("list_apps"))), ct);

    public Task<IReadOnlyList<ScrcpyCameraInfo>> QueryCamerasAsync(CancellationToken ct = default) =>
        Task.Run(() => ScrcpyInfoParsers.ParseCameras(EnsureAdbClient().ExecShell(ScrcpyServerOptions.BuildQueryCommand("list_cameras"))), ct);

    public Task<IReadOnlyList<ScrcpyDisplayInfo>> QueryDisplaysAsync(CancellationToken ct = default) =>
        Task.Run(() => ScrcpyInfoParsers.ParseDisplays(EnsureAdbClient().ExecShell(ScrcpyServerOptions.BuildQueryCommand("list_displays"))), ct);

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

    private AdbClient EnsureAdbClient() =>
        _adbClient ?? throw new InvalidOperationException("ADB client is not connected.");

    private AdbSyncClient EnsureSyncClient() =>
        _syncClient ?? throw new InvalidOperationException("ADB sync client is not connected.");

    private void SetState(ScrcpySessionState state, string? detail)
    {
        State = state;
        StateChanged?.Invoke(state, detail);
    }

    public void Dispose() => Disconnect();
}

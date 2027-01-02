// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using RdpSync.Linux.Core.Scrcpy;
using RdpSync.Linux.Core.Ssh;
using RdpSync.Linux.Core.Sync;
using RdpSync.Linux.Views.Scrcpy;

namespace RdpSync.Linux.Views.Hosts;

/// <summary>
/// Native Avalonia Scrcpy 5.1 session tab host rendering FFmpeg BGRA32 decoded frames into
/// WriteableBitmap(Bgra8888) with touch/drag/scroll/keyboard/clipboard control, Smart Auto telemetry,
/// lossless PNG screenshot, MP4 recording, remote file explorer, app launcher, and Fullscreen Floating Orb actions.
/// </summary>
public sealed class ScrcpyTabHost : SessionHostBase
{
    public const int ActionDown = 0;
    public const int ActionUp = 1;
    public const int ActionMove = 2;
    public const long MousePointerId = -1L;
    private const long PinchPointer1 = 1001L;
    private const long PinchPointer2 = 1002L;

    public const int KeyHome = 3;
    public const int KeyBack = 4;
    public const int KeyVolumeUp = 24;
    public const int KeyVolumeDown = 25;
    public const int KeyPower = 26;
    public const int KeyAppSwitch = 187;

    private readonly RdpSyncWorkspace _workspace;
    private ScrcpyProfile _profile;
    private readonly Func<CancellationToken, Task<IAdbTransport>>? _customTransportFactory;
    private readonly ScrcpySessionController _controller;

    private readonly TextBlock _telemetryText;
    private readonly Button _muteBtn;
    private readonly Button _recordBtn;
    private readonly Button _scaleBtn;
    private readonly Grid _stageGrid;
    private readonly Image _videoImage;
    private readonly Border _statusOverlay;
    private readonly TextBlock _statusTitle;
    private readonly TextBlock _statusDetail;
    private readonly Button _retryButton;
    private readonly Border _recordingPill;
    private readonly TextBlock _recordingLabel;
    private readonly Border _toastPill;
    private readonly TextBlock _toastLabel;

    private readonly DispatcherTimer _toastTimer;
    private readonly DispatcherTimer _recordingTimer;

    private WriteableBitmap? _bitmap;
    private DecodedVideoFrame? _pendingFrame;
    private int _renderScheduled;
    private int _videoWidth;
    private int _videoHeight;
    private long _renderedFrames;
    private readonly object _sizeHistoryLock = new();
    private readonly List<(int Width, int Height)> _observedSizes = new();

    private bool _pointerDown;
    private bool _backDown;
    private readonly HashSet<int> _heldKeys = new();
    private int _lastMoveX = -1;
    private int _lastMoveY = -1;
    private bool _screenPowerOn = true;
    private DateTime _recordingStartedUtc;
    private string _lastRemoteClipboard = string.Empty;
    private CancellationTokenSource? _connectCts;
    private bool _disposed;

    public override string ProtocolBadge => "SCRCPY";
    public ScrcpyProfile Profile => _profile;
    public ScrcpySessionController Controller => _controller;
    public WriteableBitmap? CurrentBitmap => _bitmap;
    public int VideoWidth => _videoWidth;
    public int VideoHeight => _videoHeight;
    public long RenderedFrameCount => Interlocked.Read(ref _renderedFrames);
    public string? LastSavedScreenshotPath { get; private set; }
    public ScrcpyFileExplorerWindow? LastFileExplorerWindow { get; private set; }
    public ScrcpyAppLauncherWindow? LastAppLauncherWindow { get; private set; }

    public IReadOnlyList<(int Width, int Height)> ObservedFrameSizes
    {
        get
        {
            lock (_sizeHistoryLock)
                return _observedSizes.ToList();
        }
    }

    public ScrcpyTabHost(
        RdpSyncWorkspace workspace,
        ScrcpyProfile profile,
        Func<CancellationToken, Task<IAdbTransport>>? customTransportFactory = null,
        ScrcpySessionController? controller = null)
    {
        _workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
        _profile = profile ?? throw new ArgumentNullException(nameof(profile));
        _customTransportFactory = customTransportFactory;
        _controller = controller ?? new ScrcpySessionController(workspace.Paths, workspace.Protector);

        TabTitle = profile.Name;
        StatusText = "待连接";
        Focusable = true;

        // 1. Top Scrcpy Telemetry & Action Bar
        _telemetryText = new TextBlock
        {
            Text = $"{profile.Name} · 准备投屏 ({profile.EndpointSummary()})",
            FontSize = 12,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        _telemetryText[!TextBlock.ForegroundProperty] = this.GetResourceObservable("AppPrimaryBrush").ToBinding();

        _muteBtn = MakeBarBtn("静音", ToggleMute);
        _recordBtn = MakeBarBtn("● 录屏", ToggleRecording);
        _scaleBtn = MakeBarBtn(_profile.DisplayScaleMode == ScrcpyDisplayScaleMode.Fill ? "铺满" : "适应", ToggleScaleMode);

        var controlsWrap = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                MakeBarBtn("◀ 返回", () => { _controller.BackOrScreenOn(ActionDown); _controller.BackOrScreenOn(ActionUp); }),
                MakeBarBtn("● 主页", () => SendAndroidKeyTap(KeyHome)),
                MakeBarBtn("▣ 任务", () => SendAndroidKeyTap(KeyAppSwitch)),
                MakeBarBtn("⏻ 息屏", ToggleDisplayPower),
                MakeBarBtn("音+", () => SendAndroidKeyTap(KeyVolumeUp)),
                MakeBarBtn("音-", () => SendAndroidKeyTap(KeyVolumeDown)),
                _muteBtn,
                MakeBarBtn("截图", () => CaptureLosslessScreenshot()),
                _recordBtn,
                MakeBarBtn("⇄ 文件", () => OpenFileExplorer()),
                MakeBarBtn("⊞ 应用", () => OpenAppLauncher()),
                _scaleBtn,
                MakeBarBtn("↻ 重连", ReconnectSession),
                MakeBarBtn("⛶ 全屏", () => RequestToggleFullscreen?.Invoke()),
            },
        };

        var topToolbar = new Border
        {
            Padding = new Thickness(12, 6),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = new DockPanel
            {
                Children =
                {
                    WithDock(controlsWrap, Dock.Right),
                    _telemetryText,
                },
            },
        };
        topToolbar[!Border.BackgroundProperty] = this.GetResourceObservable("AppSurfaceBrush").ToBinding();
        topToolbar[!Border.BorderBrushProperty] = this.GetResourceObservable("AppBorderBrush").ToBinding();

        // 2. Obsidian Video Stage (#FF090D12)
        _videoImage = new Image
        {
            Stretch = profile.DisplayScaleMode == ScrcpyDisplayScaleMode.Fill ? Stretch.UniformToFill : Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };

        _statusTitle = new TextBlock
        {
            Text = profile.Name,
            FontSize = 17,
            FontWeight = FontWeight.SemiBold,
            Foreground = new SolidColorBrush(Color.Parse("#FFF1F5F9")),
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        _statusDetail = new TextBlock
        {
            Text = "正在建立 ADB 与 Scrcpy 5.1 通道…",
            FontSize = 12.5,
            Foreground = new SolidColorBrush(Color.Parse("#FF94A3B8")),
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
            MaxWidth = 460,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        _retryButton = new Button
        {
            Content = "重新连接",
            IsVisible = false,
            Margin = new Thickness(0, 10, 0, 0),
            Padding = new Thickness(16, 6),
            CornerRadius = new CornerRadius(6),
            Background = new SolidColorBrush(Color.Parse("#FF10B981")),
            Foreground = new SolidColorBrush(Color.Parse("#FF062E22")),
            FontWeight = FontWeight.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        _retryButton.Click += (_, _) => ReconnectSession();

        _statusOverlay = new Border
        {
            Background = new SolidColorBrush(Color.Parse("#D8090D12")),
            Child = new StackPanel
            {
                Spacing = 6,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Children = { _statusTitle, _statusDetail, _retryButton },
            },
        };

        _recordingLabel = new TextBlock
        {
            Text = "● 00:00",
            FontSize = 12,
            FontWeight = FontWeight.SemiBold,
            Foreground = new SolidColorBrush(Color.Parse("#FFFCA5A5")),
        };
        _recordingPill = new Border
        {
            IsVisible = false,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(14, 14, 0, 0),
            Padding = new Thickness(10, 5),
            CornerRadius = new CornerRadius(12),
            Background = new SolidColorBrush(Color.Parse("#E61A0E12")),
            BorderBrush = new SolidColorBrush(Color.Parse("#FFEF4444")),
            BorderThickness = new Thickness(1),
            IsHitTestVisible = false,
            Child = _recordingLabel,
        };

        _toastLabel = new TextBlock
        {
            FontSize = 12.5,
            Foreground = new SolidColorBrush(Color.Parse("#FFF1F5F9")),
        };
        _toastPill = new Border
        {
            IsVisible = false,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 18),
            Padding = new Thickness(14, 7),
            CornerRadius = new CornerRadius(12),
            Background = new SolidColorBrush(Color.Parse("#E6101822")),
            BorderBrush = new SolidColorBrush(Color.Parse("#FF334155")),
            BorderThickness = new Thickness(1),
            IsHitTestVisible = false,
            Child = _toastLabel,
        };

        _stageGrid = new Grid
        {
            Background = new SolidColorBrush(Color.Parse("#FF090D12")),
            ClipToBounds = true,
            Focusable = true,
            Children =
            {
                _videoImage,
                _statusOverlay,
                _recordingPill,
                _toastPill,
            },
        };

        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
        root.Children.Add(topToolbar);
        Grid.SetRow(_stageGrid, 1);
        root.Children.Add(_stageGrid);
        Content = root;

        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.6) };
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            _toastPill.IsVisible = false;
        };

        _recordingTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _recordingTimer.Tick += (_, _) =>
        {
            var elapsed = DateTime.UtcNow - _recordingStartedUtc;
            _recordingLabel.Text = $"● {(int)elapsed.TotalMinutes:D2}:{elapsed.Seconds:D2}";
        };

        _controller.StateChanged += OnControllerStateChanged;
        _controller.VideoFrameReady += OnVideoFrameReady;
        _controller.TelemetryUpdated += OnTelemetryUpdated;
        _controller.RemoteClipboardReceived += OnRemoteClipboardReceived;
        _controller.NoticeRaised += msg => Dispatcher.UIThread.Post(() => ShowToast(msg));

        _stageGrid.PointerPressed += OnStagePointerPressed;
        _stageGrid.PointerMoved += OnStagePointerMoved;
        _stageGrid.PointerReleased += OnStagePointerReleased;
        _stageGrid.PointerWheelChanged += OnStagePointerWheel;
        TextInput += OnHostTextInput;
    }

    private static T WithDock<T>(T c, Dock d) where T : Control { DockPanel.SetDock(c, d); return c; }

    private static Button MakeBarBtn(string label, Action onClick)
    {
        var b = new Button
        {
            Content = label,
            FontSize = 11.5,
            Padding = new Thickness(8, 4),
            CornerRadius = new CornerRadius(5),
            Cursor = new Cursor(StandardCursorType.Hand),
        };
        b.Click += (_, _) => onClick();
        return b;
    }

    public override void FocusSessionSurface() => _stageGrid.Focus();

    public override IReadOnlyList<(string Label, Action Action)> GetExtraOrbActions() =>
    [
        ("电源 / 息屏", ToggleDisplayPower),
        ("无损 PNG 截图", () => CaptureLosslessScreenshot()),
        ("远程文件管理", () => OpenFileExplorer()),
        ("应用启动器", () => OpenAppLauncher()),
    ];

    public override void StartSession()
    {
        if (_disposed) return;
        CancelActiveConnect();
        var cts = new CancellationTokenSource();
        _connectCts = cts;

        ConnectionState = SessionConnectionState.Connecting;
        StatusText = "连接中…";
        _statusOverlay.IsVisible = true;
        _retryButton.IsVisible = false;
        _statusTitle.Text = _profile.Name;
        _statusDetail.Text = $"正在连接远程手机 ({_profile.EndpointSummary()})…";

        _ = RunConnectAsync(cts.Token, retryAvc: false);
    }

    public override void ReconnectSession() => StartSession();

    public override void CloseSession()
    {
        _disposed = true;
        CancelActiveConnect();
        _toastTimer.Stop();
        _recordingTimer.Stop();
        ReleaseInput();
        try { _controller.Dispose(); } catch { }
        ConnectionState = SessionConnectionState.Closed;
        StatusText = "已断开";
    }

    private void CancelActiveConnect()
    {
        var old = Interlocked.Exchange(ref _connectCts, null);
        if (old != null)
        {
            try { old.Cancel(); } catch { }
            old.Dispose();
        }
    }

    private async Task RunConnectAsync(CancellationToken ct, bool retryAvc)
    {
        try
        {
            int pxW = _stageGrid.Bounds.Width > 120 ? (int)Math.Round(_stageGrid.Bounds.Width) : 1080;
            int pxH = _stageGrid.Bounds.Height > 120 ? (int)Math.Round(_stageGrid.Bounds.Height) : 720;
            _controller.SetClientViewportHint(pxW, pxH);

            if (_profile.ConnectionMode == ScrcpyConnectionMode.Usb && _customTransportFactory == null)
            {
                await _controller.ConnectUsbAsync(_profile, ct: ct, allowAutomaticHevc: !retryAvc).ConfigureAwait(false);
            }
            else
            {
                var factory = _customTransportFactory ?? BuildDefaultTransportFactory();
                await _controller.ConnectAsync(_profile, factory, ct: ct, allowAutomaticHevc: !retryAvc).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _workspace.Logger.Warn("Scrcpy", ex.Message);
            Dispatcher.UIThread.Post(() =>
            {
                if (_disposed || ct.IsCancellationRequested) return;
                ConnectionState = SessionConnectionState.Faulted;
                StatusText = "连接失败";
                _statusOverlay.IsVisible = true;
                _statusTitle.Text = "连接失败";
                _statusDetail.Text = ex.Message;
                _retryButton.IsVisible = true;
            });
        }
    }

    private Func<CancellationToken, Task<IAdbTransport>> BuildDefaultTransportFactory()
    {
        if (_profile.ConnectionMode == ScrcpyConnectionMode.Tcp)
        {
            return async ct => await TcpAdbTransport.ConnectAsync(_profile.AdbHost, _profile.AdbPort, ct: ct).ConfigureAwait(false);
        }

        if (_profile.ConnectionMode == ScrcpyConnectionMode.SshTunnel)
        {
            return async ct =>
            {
                var sshCoord = _workspace.CreateLocalSshCoordinator();
                var sshProfiles = sshCoord.ReadLocalMetadata();
                var hostPins = new SshLocalHostPins(_workspace.Paths.SshPinsDir, _workspace.Protector);
                var trust = new SshTrustCoordinator(hostPins);
                var reviewer = HostKeyReviewer ?? ((_, _) => Task.FromResult<string?>(null));

                if (!string.IsNullOrWhiteSpace(_profile.LinkedSshProfileId))
                {
                    var jump = sshProfiles.FirstOrDefault(s => string.Equals(s.Id, _profile.LinkedSshProfileId, StringComparison.OrdinalIgnoreCase))
                        ?? throw new InvalidDataException("未找到该远程手机关联的 SSH 跳板主机。");
                    var ep = SshEndpoint.Parse(jump.Host, jump.Port);
                    return await trust.ConnectAfterTrustAsync(
                        ep,
                        reviewer,
                        async (verifiedPin, innerCt) =>
                        {
                            var credStore = new SshDeviceCredentials(_workspace.Paths.SshDir, sshCoord.Scope, jump, _workspace.Protector);
                            if (!credStore.Exists)
                                throw new InvalidOperationException($"跳板机“{jump.Name}”尚未保存 SSH 密码或私钥。");
                            using var login = credStore.Load(verifiedPin);
                            return await SshTunneledAdbTransport.ConnectAsync(
                                ep.Host, ep.Port, jump.Username,
                                login.Key == null ? login.Password : null,
                                login.Key, login.Passphrase, verifiedPin,
                                _profile.RemoteAdbHost, _profile.RemoteAdbPort, ct: innerCt);
                        },
                        ct).ConfigureAwait(false);
                }

                // Inline SSH credentials stored on ScrcpyStore
                var inlineEp = SshEndpoint.Parse(_profile.SshHost, _profile.SshPort);
                return await trust.ConnectAfterTrustAsync(
                    inlineEp,
                    reviewer,
                    async (verifiedPin, innerCt) =>
                    {
                        var pw = _workspace.ScrcpyCredentials.ReadSshPassword(_profile.Id);
                        var (keyBytes, keyPass) = _workspace.ScrcpyCredentials.ReadSshPrivateKey(_profile.Id);
                        return await SshTunneledAdbTransport.ConnectAsync(
                            inlineEp.Host, inlineEp.Port, _profile.SshUsername,
                            keyBytes == null ? pw : null,
                            keyBytes, keyPass, verifiedPin,
                            _profile.RemoteAdbHost, _profile.RemoteAdbPort, ct: innerCt);
                    },
                    ct).ConfigureAwait(false);
            };
        }

        return _ => throw new InvalidOperationException("USB mode uses ConnectUsbAsync.");
    }

    private void OnControllerStateChanged(ScrcpySessionState state, string? detail)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed) return;
            switch (state)
            {
                case ScrcpySessionState.Connecting:
                case ScrcpySessionState.DeployingServer:
                    ConnectionState = SessionConnectionState.Connecting;
                    StatusText = state == ScrcpySessionState.DeployingServer ? "部署服务…" : "连接中…";
                    _statusOverlay.IsVisible = true;
                    _retryButton.IsVisible = false;
                    _statusDetail.Text = detail ?? "正在建立连接…";
                    break;
                case ScrcpySessionState.AwaitingDeviceAuth:
                    ConnectionState = SessionConnectionState.Connecting;
                    StatusText = "等待手机授权…";
                    _statusOverlay.IsVisible = true;
                    _retryButton.IsVisible = false;
                    _statusDetail.Text = detail ?? "请在 Android 屏幕上点击允许调试授权。";
                    break;
                case ScrcpySessionState.Connected:
                    ConnectionState = SessionConnectionState.Connected;
                    StatusText = _videoWidth > 0 ? $"{_videoWidth}×{_videoHeight}" : "投屏在线";
                    if (_bitmap != null)
                        _statusOverlay.IsVisible = false;
                    UpdateTelemetryBar(_controller.Telemetry);
                    break;
                case ScrcpySessionState.RetryingAvc:
                    if (_connectCts is { IsCancellationRequested: false } cts)
                        _ = RunConnectAsync(cts.Token, retryAvc: true);
                    break;
                case ScrcpySessionState.Error:
                    ReleaseInput();
                    ConnectionState = SessionConnectionState.Faulted;
                    StatusText = "已中断";
                    _statusOverlay.IsVisible = true;
                    _statusTitle.Text = "会话已中断";
                    _statusDetail.Text = detail ?? "请检查网络或手机 ADB 调试状态。";
                    _retryButton.IsVisible = true;
                    break;
                case ScrcpySessionState.Disconnected:
                    ReleaseInput();
                    if (!_disposed)
                    {
                        ConnectionState = SessionConnectionState.Closed;
                        StatusText = "已断开";
                    }
                    break;
            }
        });
    }

    private void OnTelemetryUpdated(ScrcpyMediaTelemetry telemetry) =>
        Dispatcher.UIThread.Post(() => UpdateTelemetryBar(telemetry));

    private void UpdateTelemetryBar(ScrcpyMediaTelemetry? t)
    {
        var dev = string.IsNullOrWhiteSpace(_controller.DeviceName) ? _profile.Name : _controller.DeviceName;
        if (t == null || t.Width <= 0 || t.Height <= 0)
        {
            _telemetryText.Text = $"{dev} · 在线";
            return;
        }
        var rtt = _controller.ControlRttMs;
        var autoLabel = _controller.AdaptiveDecision is { IsAdaptiveApplied: true } ad && !string.IsNullOrWhiteSpace(ad.NoticeText)
            ? $" · {ad.NoticeText}"
            : string.Empty;
        var rttPart = rtt > 0 ? $" · RTT {rtt}ms" : string.Empty;
        _telemetryText.Text = $"{dev} · {t.Width}×{t.Height} · {t.CodecName.ToUpperInvariant()} · {t.Fps:0} FPS{rttPart}{autoLabel}";
    }

    private void OnVideoFrameReady(DecodedVideoFrame frame)
    {
        if (_disposed) return;
        Interlocked.Exchange(ref _pendingFrame, frame);
        if (Interlocked.CompareExchange(ref _renderScheduled, 1, 0) == 0)
            Dispatcher.UIThread.Post(RenderLatestPendingFrame, DispatcherPriority.Render);
    }

    private void RenderLatestPendingFrame()
    {
        Interlocked.Exchange(ref _renderScheduled, 0);
        if (_disposed) return;
        var frame = Interlocked.Exchange(ref _pendingFrame, null);
        if (frame == null || frame.Width <= 0 || frame.Height <= 0) return;

        EnsureBitmap(frame.Width, frame.Height);
        if (_bitmap == null) return;

        if (!Monitor.TryEnter(frame.Bgra32Buffer))
        {
            Interlocked.CompareExchange(ref _pendingFrame, frame, null);
            if (Interlocked.CompareExchange(ref _renderScheduled, 1, 0) == 0)
                Dispatcher.UIThread.Post(RenderLatestPendingFrame, DispatcherPriority.Background);
            return;
        }

        try
        {
            var rowBytes = checked(frame.Width * 4);
            if (frame.Bgra32Buffer.Length < checked(rowBytes * frame.Height))
                return;

            using (var fb = _bitmap.Lock())
            {
                if (fb.RowBytes == rowBytes && frame.Stride == rowBytes)
                {
                    Marshal.Copy(frame.Bgra32Buffer, 0, fb.Address, checked(rowBytes * frame.Height));
                }
                else
                {
                    var copyWidth = Math.Min(rowBytes, Math.Min(frame.Stride, fb.RowBytes));
                    for (int y = 0; y < frame.Height; y++)
                    {
                        Marshal.Copy(
                            frame.Bgra32Buffer,
                            y * frame.Stride,
                            IntPtr.Add(fb.Address, y * fb.RowBytes),
                            copyWidth);
                    }
                }
            }
        }
        finally
        {
            Monitor.Exit(frame.Bgra32Buffer);
        }

        Interlocked.Increment(ref _renderedFrames);
        StatusText = $"{frame.Width}×{frame.Height}";
        if (_statusOverlay.IsVisible && ConnectionState == SessionConnectionState.Connected)
            _statusOverlay.IsVisible = false;
        _videoImage.InvalidateVisual();

        if (Volatile.Read(ref _pendingFrame) != null && Interlocked.CompareExchange(ref _renderScheduled, 1, 0) == 0)
            Dispatcher.UIThread.Post(RenderLatestPendingFrame, DispatcherPriority.Render);
    }

    private void EnsureBitmap(int width, int height)
    {
        if (_bitmap != null && _videoWidth == width && _videoHeight == height)
            return;

        FinishDrag();
        _videoWidth = width;
        _videoHeight = height;

        lock (_sizeHistoryLock)
        {
            if (_observedSizes.Count == 0 || _observedSizes[^1] != (width, height))
                _observedSizes.Add((width, height));
        }

        _bitmap = new WriteableBitmap(
            new PixelSize(width, height),
            new Vector(96, 96),
            PixelFormat.Bgra8888,
            AlphaFormat.Opaque);
        _videoImage.Source = _bitmap;
    }

    public int CountDistinctSampledFrameColors(int step = 8)
    {
        if (_bitmap == null) return 0;
        var seen = new HashSet<uint>();
        using var fb = _bitmap.Lock();
        int w = fb.Size.Width;
        int h = fb.Size.Height;
        unsafe
        {
            byte* basePtr = (byte*)fb.Address.ToPointer();
            for (int y = 0; y < h; y += Math.Max(1, step))
            {
                uint* row = (uint*)(basePtr + y * fb.RowBytes);
                for (int x = 0; x < w; x += Math.Max(1, step))
                    seen.Add(row[x] | 0xFF000000u);
            }
        }
        return seen.Count;
    }

    // ==================== CURATED SCRCPY ACTIONS ====================

    public void ToggleDisplayPower()
    {
        _screenPowerOn = !_screenPowerOn;
        _controller.SetDisplayPower(_screenPowerOn);
        ShowToast(_screenPowerOn ? "已点亮手机屏幕" : "已熄灭手机屏幕（后台继续投屏）");
    }

    public void ToggleMute()
    {
        _controller.IsMuted = !_controller.IsMuted;
        _muteBtn.Content = _controller.IsMuted ? "取消静音" : "静音";
        ShowToast(_controller.IsMuted ? "已静音" : "已恢复声音");
    }

    public void ToggleScaleMode()
    {
        if (_videoImage.Stretch == Stretch.Uniform)
        {
            _videoImage.Stretch = Stretch.UniformToFill;
            _scaleBtn.Content = "铺满";
            ShowToast("画面缩放：铺满视口");
        }
        else
        {
            _videoImage.Stretch = Stretch.Uniform;
            _scaleBtn.Content = "适应";
            ShowToast("画面缩放：等比适应");
        }
    }

    public string? CaptureLosslessScreenshot(string? explicitOutputPath = null)
    {
        if (_bitmap == null)
        {
            ShowToast("暂无视频画面可截图");
            return null;
        }
        try
        {
            string path;
            if (!string.IsNullOrWhiteSpace(explicitOutputPath))
            {
                var dir = Path.GetDirectoryName(explicitOutputPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                path = explicitOutputPath;
            }
            else
            {
                var dir = Path.Combine(_workspace.Paths.DataDir, "screenshots");
                Directory.CreateDirectory(dir);
                var safeName = string.Join("_", (_profile.Name.Length > 0 ? _profile.Name : "phone").Split(Path.GetInvalidFileNameChars()));
                path = Path.Combine(dir, $"{safeName}_{DateTime.Now:yyyyMMdd_HHmmss}.png");
            }

            _bitmap.Save(path);
            LastSavedScreenshotPath = path;
            ShowToast($"无损 PNG 截图已保存：{Path.GetFileName(path)}");
            return path;
        }
        catch (Exception ex)
        {
            ShowToast($"保存截图失败：{ex.Message}");
            return null;
        }
    }

    public void ToggleRecording()
    {
        try
        {
            if (_controller.IsRecording)
            {
                var path = _controller.StopRecording();
                _recordingTimer.Stop();
                _recordingPill.IsVisible = false;
                _recordBtn.Content = "● 录屏";
                if (!string.IsNullOrEmpty(path))
                    ShowToast($"MP4 录屏已保存：{Path.GetFileName(path)}");
            }
            else
            {
                _controller.StartRecording();
                _recordingStartedUtc = DateTime.UtcNow;
                _recordingLabel.Text = "● 00:00";
                _recordingPill.IsVisible = true;
                _recordingTimer.Start();
                _recordBtn.Content = "■ 停止";
                ShowToast("已开始零转码 MP4 录屏");
            }
        }
        catch (Exception ex)
        {
            ShowToast($"录屏失败：{ex.Message}");
        }
    }

    public ScrcpyFileExplorerWindow OpenFileExplorer(string initialPath = "/sdcard/Download")
    {
        var win = new ScrcpyFileExplorerWindow(_controller, _profile.Name, initialPath);
        LastFileExplorerWindow = win;
        if (TopLevel.GetTopLevel(this) is Window owner && owner.IsVisible)
            win.Show(owner);
        else
            win.Show();
        return win;
    }

    public ScrcpyAppLauncherWindow OpenAppLauncher()
    {
        var win = new ScrcpyAppLauncherWindow(_controller, _profile.Name);
        LastAppLauncherWindow = win;
        if (TopLevel.GetTopLevel(this) is Window owner && owner.IsVisible)
            win.Show(owner);
        else
            win.Show();
        return win;
    }

    // ==================== INPUT & PROGRAMMATIC GESTURES ====================

    public void SendAndroidKeyTap(int androidKeyCode)
    {
        _controller.SendKeycode(ActionDown, androidKeyCode);
        _controller.SendKeycode(ActionUp, androidKeyCode);
    }

    public void SendRightClickBack()
    {
        _controller.BackOrScreenOn(ActionDown);
        _controller.BackOrScreenOn(ActionUp);
    }

    public void SimulateTap(double normX = 0.5, double normY = 0.5)
    {
        if (_videoWidth <= 0 || _videoHeight <= 0) return;
        int x = Math.Clamp((int)Math.Round(normX * _videoWidth), 0, _videoWidth - 1);
        int y = Math.Clamp((int)Math.Round(normY * _videoHeight), 0, _videoHeight - 1);
        _controller.SendTouch(ActionDown, MousePointerId, x, y, _videoWidth, _videoHeight, pressure: 1.0f, actionButton: 1, buttons: 1);
        _controller.SendTouch(ActionUp, MousePointerId, x, y, _videoWidth, _videoHeight, pressure: 0.0f, actionButton: 1, buttons: 0);
    }

    public async Task SimulateTouchDragAsync(
        double startNormX = 0.5,
        double startNormY = 0.72,
        double endNormX = 0.5,
        double endNormY = 0.32,
        int steps = 8,
        int stepDelayMs = 16)
    {
        if (_videoWidth <= 0 || _videoHeight <= 0) return;
        int w = _videoWidth;
        int h = _videoHeight;
        int x0 = Math.Clamp((int)Math.Round(startNormX * w), 0, w - 1);
        int y0 = Math.Clamp((int)Math.Round(startNormY * h), 0, h - 1);

        _controller.SendTouch(ActionDown, MousePointerId, x0, y0, w, h, pressure: 1.0f, actionButton: 1, buttons: 1);
        for (int i = 1; i <= steps; i++)
        {
            await Task.Delay(stepDelayMs);
            double t = (double)i / steps;
            int xi = Math.Clamp((int)Math.Round((startNormX + (endNormX - startNormX) * t) * w), 0, w - 1);
            int yi = Math.Clamp((int)Math.Round((startNormY + (endNormY - startNormY) * t) * h), 0, h - 1);
            _controller.SendTouch(ActionMove, MousePointerId, xi, yi, w, h, pressure: 1.0f, actionButton: 0, buttons: 1);
        }
        await Task.Delay(stepDelayMs);
        int xEnd = Math.Clamp((int)Math.Round(endNormX * w), 0, w - 1);
        int yEnd = Math.Clamp((int)Math.Round(endNormY * h), 0, h - 1);
        _controller.SendTouch(ActionUp, MousePointerId, xEnd, yEnd, w, h, pressure: 0.0f, actionButton: 1, buttons: 0);
    }

    private bool CanControl => !_disposed && _controller.State == ScrcpySessionState.Connected && !_statusOverlay.IsVisible;

    private bool TryMapPointerToVideo(PointerEventArgs e, out int vx, out int vy)
    {
        vx = 0;
        vy = 0;
        if (_videoWidth <= 0 || _videoHeight <= 0) return false;
        var bounds = _videoImage.Bounds;
        if (bounds.Width <= 1 || bounds.Height <= 1) return false;
        var pos = e.GetPosition(_videoImage);
        if (pos.X < 0 || pos.Y < 0 || pos.X > bounds.Width || pos.Y > bounds.Height) return false;
        vx = Math.Clamp((int)Math.Round(pos.X * _videoWidth / bounds.Width), 0, _videoWidth - 1);
        vy = Math.Clamp((int)Math.Round(pos.Y * _videoHeight / bounds.Height), 0, _videoHeight - 1);
        return true;
    }

    private void OnStagePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!CanControl) return;
        _stageGrid.Focus();
        var props = e.GetCurrentPoint(_stageGrid).Properties;
        if (props.IsLeftButtonPressed && !_pointerDown)
        {
            if (!TryMapPointerToVideo(e, out var x, out var y)) return;
            _pointerDown = true;
            _lastMoveX = x;
            _lastMoveY = y;
            e.Pointer.Capture(_stageGrid);
            _controller.SendTouch(ActionDown, MousePointerId, x, y, _videoWidth, _videoHeight, pressure: 1.0f, actionButton: 1, buttons: 1);
            e.Handled = true;
        }
        else if (props.IsRightButtonPressed && !_backDown)
        {
            _backDown = true;
            e.Pointer.Capture(_stageGrid);
            _controller.BackOrScreenOn(ActionDown);
            e.Handled = true;
        }
        else if (props.IsMiddleButtonPressed)
        {
            SendAndroidKeyTap(KeyHome);
            e.Handled = true;
        }
    }

    private void OnStagePointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_pointerDown) return;
        if (!e.GetCurrentPoint(_stageGrid).Properties.IsLeftButtonPressed)
        {
            FinishDrag();
            return;
        }
        if (!TryMapPointerToVideo(e, out var x, out var y)) return;
        if (x == _lastMoveX && y == _lastMoveY) return;
        _lastMoveX = x;
        _lastMoveY = y;
        _controller.SendTouch(ActionMove, MousePointerId, x, y, _videoWidth, _videoHeight, pressure: 1.0f, actionButton: 0, buttons: 1);
    }

    private void OnStagePointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (e.InitialPressMouseButton == MouseButton.Left && _pointerDown)
        {
            if (TryMapPointerToVideo(e, out var x, out var y))
            {
                _lastMoveX = x;
                _lastMoveY = y;
            }
            FinishDrag();
            e.Pointer.Capture(null);
            e.Handled = true;
        }
        else if (e.InitialPressMouseButton == MouseButton.Right && _backDown)
        {
            FinishBack();
            e.Pointer.Capture(null);
            e.Handled = true;
        }
    }

    private void FinishDrag()
    {
        if (!_pointerDown) return;
        _pointerDown = false;
        if (_lastMoveX >= 0 && _lastMoveY >= 0 && _controller.State == ScrcpySessionState.Connected)
            _controller.SendTouch(ActionUp, MousePointerId, _lastMoveX, _lastMoveY, _videoWidth, _videoHeight, pressure: 0f, actionButton: 1, buttons: 0);
        _lastMoveX = _lastMoveY = -1;
    }

    private void FinishBack()
    {
        if (!_backDown) return;
        _backDown = false;
        if (_controller.State == ScrcpySessionState.Connected)
            _controller.BackOrScreenOn(ActionUp);
    }

    private void ReleaseInput()
    {
        FinishDrag();
        FinishBack();
        if (_controller.State == ScrcpySessionState.Connected)
        {
            foreach (var k in _heldKeys)
                _controller.SendKeycode(ActionUp, k);
        }
        _heldKeys.Clear();
    }

    private void OnStagePointerWheel(object? sender, PointerWheelEventArgs e)
    {
        if (!CanControl || !TryMapPointerToVideo(e, out var x, out var y)) return;
        if ((e.KeyModifiers & KeyModifiers.Control) != 0)
        {
            bool zoomIn = e.Delta.Y > 0;
            int rStart = zoomIn ? 60 : 140;
            int rEnd = zoomIn ? 140 : 60;
            int x1s = Math.Clamp(x - rStart, 0, _videoWidth - 1);
            int y1s = Math.Clamp(y - rStart, 0, _videoHeight - 1);
            int x2s = Math.Clamp(x + rStart, 0, _videoWidth - 1);
            int y2s = Math.Clamp(y + rStart, 0, _videoHeight - 1);
            int x1e = Math.Clamp(x - rEnd, 0, _videoWidth - 1);
            int y1e = Math.Clamp(y - rEnd, 0, _videoHeight - 1);
            int x2e = Math.Clamp(x + rEnd, 0, _videoWidth - 1);
            int y2e = Math.Clamp(y + rEnd, 0, _videoHeight - 1);

            _controller.SendTouch(ActionDown, PinchPointer1, x1s, y1s, _videoWidth, _videoHeight);
            _controller.SendTouch(ActionDown, PinchPointer2, x2s, y2s, _videoWidth, _videoHeight);
            _controller.SendTouch(ActionMove, PinchPointer1, x1e, y1e, _videoWidth, _videoHeight);
            _controller.SendTouch(ActionMove, PinchPointer2, x2e, y2e, _videoWidth, _videoHeight);
            _controller.SendTouch(ActionUp, PinchPointer1, x1e, y1e, _videoWidth, _videoHeight, pressure: 0f);
            _controller.SendTouch(ActionUp, PinchPointer2, x2e, y2e, _videoWidth, _videoHeight, pressure: 0f);
        }
        else
        {
            float vScroll = e.Delta.Y > 0 ? 2.0f : -2.0f;
            float hScroll = (float)Math.Clamp(e.Delta.X * 2.0, -4.0, 4.0);
            _controller.SendScroll(x, y, _videoWidth, _videoHeight, hScroll, vScroll);
        }
        e.Handled = true;
    }

    protected override async void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (!CanControl) return;

        if (e.KeyModifiers == KeyModifiers.Control && e.Key == Key.V)
        {
            e.Handled = true;
            try
            {
                var clip = TopLevel.GetTopLevel(this)?.Clipboard;
                if (clip != null)
                {
                    var text = await clip.GetTextAsync();
                    if (!string.IsNullOrEmpty(text))
                        _controller.SendTextOrUnicode(text);
                }
            }
            catch { }
            return;
        }

        if (TryMapSpecialKey(e.Key, out int androidKey))
        {
            bool first = _heldKeys.Add(androidKey);
            _controller.SendKeycode(ActionDown, androidKey, first ? 0 : 1, GetAndroidMetaState(e.KeyModifiers));
            e.Handled = true;
        }
    }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        base.OnKeyUp(e);
        if (TryMapSpecialKey(e.Key, out int androidKey) && _heldKeys.Remove(androidKey))
        {
            _controller.SendKeycode(ActionUp, androidKey, 0, GetAndroidMetaState(e.KeyModifiers));
            e.Handled = true;
        }
    }

    private void OnHostTextInput(object? sender, TextInputEventArgs e)
    {
        if (!CanControl || string.IsNullOrEmpty(e.Text)) return;
        if (e.Text.Length == 1 && char.IsControl(e.Text[0])) return;
        _controller.SendTextOrUnicode(e.Text);
        e.Handled = true;
    }

    private void OnRemoteClipboardReceived(string text)
    {
        if (!_profile.ClipboardAutosync || string.IsNullOrEmpty(text)) return;
        if (string.Equals(text, _lastRemoteClipboard, StringComparison.Ordinal)) return;
        _lastRemoteClipboard = text;
        Dispatcher.UIThread.Post(async () =>
        {
            try
            {
                var clip = TopLevel.GetTopLevel(this)?.Clipboard;
                if (clip != null)
                    await clip.SetTextAsync(text);
            }
            catch { }
        });
    }

    private void ShowToast(string message)
    {
        _toastLabel.Text = message;
        _toastPill.IsVisible = true;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    private static int GetAndroidMetaState(KeyModifiers mods)
    {
        int meta = 0;
        if ((mods & KeyModifiers.Shift) != 0) meta |= 1;
        if ((mods & KeyModifiers.Alt) != 0) meta |= 2;
        if ((mods & KeyModifiers.Control) != 0) meta |= 4096;
        return meta;
    }

    public static bool TryMapSpecialKey(Key key, out int androidKey)
    {
        androidKey = key switch
        {
            Key.Enter or Key.Return => 66,
            Key.Back => 67,
            Key.Delete => 112,
            Key.Tab => 61,
            Key.Escape => 111,
            Key.Left => 21,
            Key.Right => 22,
            Key.Up => 19,
            Key.Down => 20,
            Key.Home => 122,
            Key.End => 123,
            Key.PageUp => 92,
            Key.PageDown => 93,
            _ => 0,
        };
        return androidKey != 0;
    }
}

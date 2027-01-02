// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Diagnostics;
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
using RdpSync.Linux.Core.Rdp;
using RdpSync.Linux.Core.Sync;
using RdpSync.Linux.Services;

namespace RdpSync.Linux.Views.Hosts;

public sealed class AvaloniaRdpSurface(Action<WriteableBitmap, double> onPublishUi)
{
    private readonly object _lock = new();
    private int[] _pixels = new int[800 * 600];
    private int _width;
    private int _height;
    private long _publishedFrames;
    private int _fpsWindowFrames;
    private long _fpsWindowStartTicks = Stopwatch.GetTimestamp();
    private double _currentFps;
    private WriteableBitmap? _uiBitmap;

    public int Width => Volatile.Read(ref _width);
    public int Height => Volatile.Read(ref _height);
    public long PublishedFrameCount => Interlocked.Read(ref _publishedFrames);
    public double CurrentFps => Volatile.Read(ref _currentFps);

    public unsafe void PushFrame(IntPtr bgraPtr, int width, int height, int stride, int dx, int dy, int dw, int dh)
    {
        if (bgraPtr == IntPtr.Zero || width <= 0 || height <= 0) return;

        int[] snapshot;
        double fps;
        lock (_lock)
        {
            if (_width != width || _height != height || _pixels.Length < width * height)
            {
                _width = width;
                _height = height;
                _pixels = new int[width * height];
                dx = 0; dy = 0; dw = width; dh = height;
            }

            dx = Math.Clamp(dx, 0, width);
            dy = Math.Clamp(dy, 0, height);
            dw = Math.Clamp(dw, 0, width - dx);
            dh = Math.Clamp(dh, 0, height - dy);
            if (dw <= 0 || dh <= 0) return;

            byte* srcBase = (byte*)bgraPtr;
            fixed (int* dstBase = _pixels)
            {
                for (int r = 0; r < dh; r++)
                {
                    int* srcRow = (int*)(srcBase + (long)(dy + r) * stride + (long)dx * 4);
                    int* dstRow = dstBase + (dy + r) * width + dx;
                    Buffer.MemoryCopy(srcRow, dstRow, (long)dw * 4, (long)dw * 4);
                }
            }

            snapshot = new int[width * height];
            Array.Copy(_pixels, snapshot, snapshot.Length);

            _fpsWindowFrames++;
            long now = Stopwatch.GetTimestamp();
            double elapsed = (now - _fpsWindowStartTicks) / (double)Stopwatch.Frequency;
            if (elapsed >= 0.75)
            {
                _currentFps = _fpsWindowFrames / elapsed;
                _fpsWindowFrames = 0;
                _fpsWindowStartTicks = now;
            }
            fps = _currentFps;
        }

        Interlocked.Increment(ref _publishedFrames);
        Dispatcher.UIThread.Post(() =>
        {
            if (_uiBitmap == null || _uiBitmap.PixelSize.Width != width || _uiBitmap.PixelSize.Height != height)
            {
                _uiBitmap?.Dispose();
                _uiBitmap = new WriteableBitmap(
                    new PixelSize(width, height),
                    new Vector(96, 96),
                    PixelFormat.Bgra8888,
                    AlphaFormat.Opaque);
            }

            using (var fb = _uiBitmap.Lock())
            {
                int rowBytes = width * 4;
                if (fb.RowBytes == rowBytes)
                {
                    Marshal.Copy(snapshot, 0, fb.Address, snapshot.Length);
                }
                else
                {
                    for (int r = 0; r < height; r++)
                        Marshal.Copy(snapshot, r * width, fb.Address + r * fb.RowBytes, width);
                }
            }
            onPublishUi(_uiBitmap, fps);
        });
    }

    public (int Width, int Height, uint SampleArgb) ReadPixelSafe(int x, int y)
    {
        lock (_lock)
        {
            if (_width <= 0 || _height <= 0) return (0, 0, 0);
            int cx = Math.Clamp(x, 0, _width - 1);
            int cy = Math.Clamp(y, 0, _height - 1);
            return (_width, _height, unchecked((uint)_pixels[cy * _width + cx]));
        }
    }

    public int CountDistinctColorsSampled(int step = 8)
    {
        lock (_lock)
        {
            if (_width <= 0 || _height <= 0) return 0;
            var set = new HashSet<int>();
            for (int y = 0; y < _height; y += Math.Max(1, step))
            {
                int row = y * _width;
                for (int x = 0; x < _width; x += Math.Max(1, step))
                    set.Add(_pixels[row + x]);
            }
            return set.Count;
        }
    }
}

public sealed class RdpCertificateDialogWindow : Window
{
    private readonly TaskCompletionSource<bool> _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _decided;

    public RdpCertificateChallenge Challenge { get; }
    public Border CaptureSurface { get; }
    public Task<bool> DecisionTask => _tcs.Task;

    public RdpCertificateDialogWindow(RdpCertificateChallenge challenge)
    {
        Challenge = challenge;
        Title = challenge.IsChanged ? "RDP TLS 证书变更安全阻断" : "RDP TLS 证书首次信任核验 (TOFU)";
        Width = 620;
        Height = challenge.IsChanged ? 440 : 390;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = new SolidColorBrush(Color.Parse("#FF0F172A"));

        var accentHex = challenge.IsChanged ? "#FFEF4444" : "#FF10B981";
        var badgeBgHex = challenge.IsChanged ? "#33EF4444" : "#2610B981";

        var stack = new StackPanel { Spacing = 12 };

        var headerBadge = new Border
        {
            Background = new SolidColorBrush(Color.Parse(badgeBgHex)),
            BorderBrush = new SolidColorBrush(Color.Parse(accentHex)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 8),
            Child = new TextBlock
            {
                Text = challenge.IsChanged
                    ? "安全警告：远端 RDP 服务器 TLS 证书指纹与本机已固定记录不一致！可能存在中间人劫持，默认已阻断连接。"
                    : "首次连接该 RDP 终端，请核对服务端 X.509 证书 SHA-256 指纹。确认信任后将在本机 0600 权限目录固定该指纹。",
                Foreground = new SolidColorBrush(Color.Parse(challenge.IsChanged ? "#FFFCA5A5" : "#FFA7F3D0")),
                FontSize = 12.5,
                TextWrapping = TextWrapping.Wrap,
            }
        };
        stack.Children.Add(headerBadge);

        stack.Children.Add(BuildFieldRow("目标主机", $"{challenge.Host}:{challenge.Port}"));
        stack.Children.Add(BuildFieldRow("证书主体 (Subject)", string.IsNullOrWhiteSpace(challenge.Subject) ? "(未提供)" : challenge.Subject));
        stack.Children.Add(BuildFieldRow("签发机构 (Issuer)", string.IsNullOrWhiteSpace(challenge.Issuer) ? "(自签名 / 未提供)" : challenge.Issuer));

        if (challenge.IsChanged && !string.IsNullOrWhiteSpace(challenge.ExistingPinnedSha256))
        {
            stack.Children.Add(BuildFieldRow(
                "历史已固定 SHA-256",
                RdpCertificateChallenge.FormatColonFingerprint(challenge.ExistingPinnedSha256),
                "#FF94A3B8",
                monospace: true));
        }

        stack.Children.Add(BuildFieldRow(
            challenge.IsChanged ? "当前收到新 SHA-256" : "服务器证书 SHA-256 指纹",
            RdpCertificateChallenge.FormatColonFingerprint(challenge.PresentedSha256),
            accentHex,
            monospace: true));

        var btnRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 10,
            Margin = new Thickness(0, 8, 0, 0),
        };

        var rejectBtn = new Button
        {
            Content = challenge.IsChanged ? "立即阻断并断开 (推荐)" : "拒绝连接",
            Padding = new Thickness(16, 8),
            Background = new SolidColorBrush(Color.Parse(challenge.IsChanged ? "#FFDC2626" : "#FF334155")),
            Foreground = Brushes.White,
            CornerRadius = new CornerRadius(6),
        };
        rejectBtn.Click += (_, _) => Complete(false);

        btnRow.Children.Add(rejectBtn);

        if (!challenge.IsChanged)
        {
            var trustBtn = new Button
            {
                Content = "信任指纹并继续连接",
                Padding = new Thickness(16, 8),
                Background = new SolidColorBrush(Color.Parse("#FF10B981")),
                Foreground = new SolidColorBrush(Color.Parse("#FF042F2E")),
                FontWeight = FontWeight.SemiBold,
                CornerRadius = new CornerRadius(6),
            };
            trustBtn.Click += (_, _) => Complete(true);
            btnRow.Children.Add(trustBtn);
        }

        stack.Children.Add(btnRow);

        CaptureSurface = new Border
        {
            Background = new SolidColorBrush(Color.Parse("#FF0F172A")),
            BorderBrush = new SolidColorBrush(Color.Parse(accentHex)),
            BorderThickness = new Thickness(1.5),
            Padding = new Thickness(20),
            Child = stack,
        };
        Content = CaptureSurface;

        Closed += (_, _) =>
        {
            if (!_decided)
            {
                _decided = true;
                _tcs.TrySetResult(false);
            }
        };
    }

    public void ApproveProgrammatically()
    {
        if (Challenge.IsChanged)
        {
            Complete(false);
            return;
        }
        Complete(true);
    }

    public void RejectProgrammatically() => Complete(false);

    private void Complete(bool trust)
    {
        if (_decided) return;
        _decided = true;
        _tcs.TrySetResult(trust);
        try { Close(); } catch { }
    }

    private static Control BuildFieldRow(string label, string value, string valueHex = "#FFF1F5F9", bool monospace = false)
    {
        var col = new StackPanel { Spacing = 3 };
        col.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 11.5,
            Foreground = new SolidColorBrush(Color.Parse("#FF94A3B8")),
        });
        col.Children.Add(new Border
        {
            Background = new SolidColorBrush(Color.Parse("#FF1E293B")),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 6),
            Child = new TextBlock
            {
                Text = value,
                FontSize = monospace ? 11.5 : 12.5,
                FontFamily = monospace ? new FontFamily("monospace") : FontFamily.Default,
                Foreground = new SolidColorBrush(Color.Parse(valueHex)),
                TextWrapping = TextWrapping.Wrap,
            }
        });
        return col;
    }
}

/// <summary>
/// Milestone 4 native embedded FreeRDP 3.33.1 session tab host (strictly in-process via librdpsync_freerdp.so).
/// </summary>
public sealed class RdpTabHost : SessionHostBase
{
    private readonly RdpSyncWorkspace _workspace;
    private readonly RdpDeviceProfile _profile;
    private readonly string? _overridePlainPassword;
    private readonly RdpCertificatePins _pins;
    private readonly AvaloniaRdpSurface _surface;

    private readonly Border _toolbarBorder;
    private readonly TextBlock _telemetryText;
    private readonly ComboBox _scaleCombo;
    private readonly CheckBox _clipboardCheck;
    private readonly Border _viewportHost;
    private readonly Image _displayImage;
    private readonly TextBlock _overlayMessage;

    private readonly HashSet<Key> _heldKeys = new();
    private FreeRdpManagedSession? _activeSession;
    private DispatcherTimer? _clipboardPollTimer;
    private DispatcherTimer? _resizeDebounceTimer;
    private string _lastSyncedLocalClip = string.Empty;
    private string _lastAppliedRemoteClip = string.Empty;
    private string _securityMode = "TLS";
    private string _scaleMode;
    private bool _autoResizeEnabled;
    private bool _clipboardEnabled;
    private int _pendingViewportW;
    private int _pendingViewportH;

    public RdpCertificateDialogWindow? ActiveCertificateDialog { get; private set; }
    public Func<RdpCertificateChallenge, Task<bool>>? CustomCertificateDialogHandler { get; set; }
    public AvaloniaRdpSurface FramebufferSurface => _surface;
    public FreeRdpManagedSession? ActiveManagedSession => _activeSession;
    public override string ProtocolBadge => "RDP";

    public RdpTabHost(RdpSyncWorkspace workspace, RdpDeviceProfile profile, string? overridePlainPassword = null)
    {
        _workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
        _profile = profile ?? throw new ArgumentNullException(nameof(profile));
        _overridePlainPassword = overridePlainPassword;
        _pins = new RdpCertificatePins(workspace.Paths.RdpPinsDir);

        TabTitle = profile.EffectiveDisplayName;
        _autoResizeEnabled = profile.ResizeMode is RdpResizeMode.AutoResize or RdpResizeMode.AutoResizeFullScreen;
        _scaleMode = profile.ResizeMode switch
        {
            RdpResizeMode.Stretch => "fill",
            RdpResizeMode.Fixed => "original",
            _ => "fit",
        };
        _clipboardEnabled = profile.EnableClipboard;

        _displayImage = new Image
        {
            Stretch = MapStretch(_scaleMode),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };

        _overlayMessage = new TextBlock
        {
            Text = $"正在启动原生 FreeRDP {FreeRdpManagedSession.GetFreeRdpVersion()} 会话…",
            FontSize = 13.5,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            Margin = new Thickness(24),
        };
        _overlayMessage[!TextBlock.ForegroundProperty] = this.GetResourceObservable("AppSecondaryTextBrush").ToBinding();

        _telemetryText = new TextBlock
        {
            Text = $"{profile.Host}:{profile.Port} · 准备连接",
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        _telemetryText[!TextBlock.ForegroundProperty] = this.GetResourceObservable("AppSecondaryTextBrush").ToBinding();

        _surface = new AvaloniaRdpSurface((bmp, fps) =>
        {
            if (!ReferenceEquals(_displayImage.Source, bmp))
                _displayImage.Source = bmp;
            _overlayMessage.IsVisible = false;
            _displayImage.InvalidateVisual();
            UpdateTelemetryText(bmp.PixelSize.Width, bmp.PixelSize.Height, fps);
        });

        _scaleCombo = new ComboBox
        {
            ItemsSource = new[] { "自适应缩放", "铺满画面", "原始 1:1" },
            SelectedIndex = _scaleMode == "fill" ? 1 : (_scaleMode == "original" ? 2 : 0),
            Width = 116,
            FontSize = 12,
        };
        _scaleCombo.SelectionChanged += (_, _) =>
        {
            _scaleMode = _scaleCombo.SelectedIndex switch { 1 => "fill", 2 => "original", _ => "fit" };
            _displayImage.Stretch = MapStretch(_scaleMode);
            UpdateTelemetryText(_surface.Width, _surface.Height, _surface.CurrentFps);
        };

        _clipboardCheck = new CheckBox
        {
            Content = "剪贴板同步",
            IsChecked = _clipboardEnabled,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _clipboardCheck.IsCheckedChanged += (_, _) =>
        {
            _clipboardEnabled = _clipboardCheck.IsChecked == true;
        };

        var cadBtn = BuildToolbarButton("发送 Ctrl+Alt+Del", SendCtrlAltDel);
        var reconnectBtn = BuildToolbarButton("重连", ReconnectSession);
        var fullscreenBtn = BuildToolbarButton("全屏", () => RequestToggleFullscreen?.Invoke());

        var rightControls = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
        };
        rightControls.Children.Add(_scaleCombo);
        rightControls.Children.Add(_clipboardCheck);
        rightControls.Children.Add(cadBtn);
        rightControls.Children.Add(reconnectBtn);
        rightControls.Children.Add(fullscreenBtn);

        rightControls.Margin = new Thickness(12, 0, 0, 0);
        var barGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
        };
        barGrid.Children.Add(_telemetryText);
        Grid.SetColumn(rightControls, 1);
        barGrid.Children.Add(rightControls);

        _toolbarBorder = new Border
        {
            Padding = new Thickness(12, 7),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = barGrid,
            Focusable = true,
        };
        _toolbarBorder[!Border.BackgroundProperty] = this.GetResourceObservable("AppSurfaceBrush").ToBinding();
        _toolbarBorder[!Border.BorderBrushProperty] = this.GetResourceObservable("AppBorderBrush").ToBinding();

        var viewportGrid = new Grid();
        viewportGrid.Children.Add(_displayImage);
        viewportGrid.Children.Add(_overlayMessage);

        _viewportHost = new Border
        {
            Background = new SolidColorBrush(Color.Parse("#FF0B1114")),
            ClipToBounds = true,
            Focusable = true,
            Child = viewportGrid,
        };

        _viewportHost.PointerPressed += OnViewportPointerPressed;
        _viewportHost.PointerReleased += OnViewportPointerReleased;
        _viewportHost.PointerMoved += OnViewportPointerMoved;
        _viewportHost.PointerWheelChanged += OnViewportPointerWheel;
        _viewportHost.PointerExited += OnViewportPointerExited;
        _viewportHost.KeyDown += OnViewportKeyDown;
        _viewportHost.KeyUp += OnViewportKeyUp;
        _viewportHost.TextInput += OnViewportTextInput;
        _viewportHost.SizeChanged += OnViewportSizeChanged;

        var root = new DockPanel();
        DockPanel.SetDock(_toolbarBorder, Dock.Top);
        root.Children.Add(_toolbarBorder);
        root.Children.Add(_viewportHost);
        Content = root;

        _resizeDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(280) };
        _resizeDebounceTimer.Tick += (_, _) =>
        {
            _resizeDebounceTimer.Stop();
            if (_autoResizeEnabled && ConnectionState == SessionConnectionState.Connected
                && _pendingViewportW >= 320 && _pendingViewportH >= 240)
            {
                _activeSession?.RequestResize(_pendingViewportW, _pendingViewportH);
            }
        };

        _clipboardPollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(900) };
        _clipboardPollTimer.Tick += async (_, _) => await PollLocalClipboardAsync();
    }

    public override Action? GetSendCtrlAltDelAction() => SendCtrlAltDel;

    public override void FocusSessionSurface() => _viewportHost.Focus();

    public void SendCtrlAltDel()
    {
        if (_activeSession?.SendCtrlAltDel() == true)
        {
            StatusText = "已发送 Ctrl+Alt+Del";
        }
    }

    public void InjectScancodeTap(ushort scancode, int extendedBank = 0)
    {
        _activeSession?.SendKeyScancode(scancode, pressed: true, extendedBank);
        _activeSession?.SendKeyScancode(scancode, pressed: false, extendedBank);
    }

    public override void StartSession()
    {
        CloseSession();
        ConnectionState = SessionConnectionState.Connecting;
        StatusText = "正在连接…";
        _overlayMessage.Text = $"正在连接 RDP 远程桌面 {_profile.Host}:{_profile.Port}…";
        _overlayMessage.IsVisible = true;

        string plainPassword = _overridePlainPassword ?? string.Empty;
        if (_overridePlainPassword == null && !string.IsNullOrEmpty(_profile.EncryptedPassword))
        {
            plainPassword = _workspace.RdpStore.UnprotectRdpPassword(_profile, out _);
        }

        int initW = _profile.Width >= 320 ? _profile.Width : 1280;
        int initH = _profile.Height >= 240 ? _profile.Height : 720;

        var opts = new FreeRdpSessionOptions
        {
            ProfileId = _profile.Id,
            Host = _profile.Host.Trim(),
            Port = Math.Clamp(_profile.Port, 1, 65535),
            Username = (_profile.Username ?? string.Empty).Trim(),
            Password = plainPassword,
            Domain = (_profile.Domain ?? string.Empty).Trim(),
            ServerName = (_profile.RdpServerName ?? string.Empty).Trim(),
            Width = initW,
            Height = initH,
            ColorDepth = 32,
            AutoResize = _autoResizeEnabled,
            EnableClipboard = _profile.EnableClipboard,
            AudioMode = _profile.AudioMode,
            EnableAudioCapture = _profile.EnableAudioCapture,
            EnableSharedDirectory = _profile.EnableDiskDrives && !string.IsNullOrWhiteSpace(_profile.SharedDirectory),
            SharedDirectoryPath = _profile.EnableDiskDrives ? (_profile.SharedDirectory ?? string.Empty).Trim() : string.Empty,
            FreeRdpConfigDir = _workspace.Paths.FreeRdpRuntimeDir,
        };

        var session = new FreeRdpManagedSession(opts, _pins)
        {
            CertificateChallengeHandler = OnVerifyCertificateChallengeSync,
        };
        session.FrameArrived += _surface.PushFrame;
        session.DesktopResized += (w, h) =>
        {
            Dispatcher.UIThread.Post(() => UpdateTelemetryText(w, h, _surface.CurrentFps));
        };
        session.RemoteClipboardTextReceived += OnRemoteClipboardText;
        session.StateChanged += OnNativeSessionStateChanged;

        _activeSession = session;
        try
        {
            session.Start();
            _clipboardPollTimer?.Start();
        }
        catch (Exception ex)
        {
            ConnectionState = SessionConnectionState.Faulted;
            StatusText = "连接失败";
            _overlayMessage.Text = $"FreeRDP 启动失败：{ex.Message}";
            _overlayMessage.IsVisible = true;
        }
    }

    public override void ReconnectSession()
    {
        ConnectionState = SessionConnectionState.Reconnecting;
        StartSession();
    }

    public override void CloseSession()
    {
        _clipboardPollTimer?.Stop();
        _resizeDebounceTimer?.Stop();
        _heldKeys.Clear();

        if (ActiveCertificateDialog is { } dlg)
        {
            ActiveCertificateDialog = null;
            Dispatcher.UIThread.Post(() => dlg.RejectProgrammatically());
        }

        var prev = Interlocked.Exchange(ref _activeSession, null);
        if (prev != null)
        {
            try { prev.Dispose(); } catch { }
        }
        ConnectionState = SessionConnectionState.Closed;
        StatusText = "已断开";
    }

    private bool OnVerifyCertificateChallengeSync(RdpCertificateChallenge challenge)
    {
        // Invoked on FreeRDP's native connect pthread — marshal TOFU/MITM modal onto Avalonia UI thread and await user/E2E decision.
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Dispatcher.UIThread.Post(async () =>
        {
            try
            {
                if (CustomCertificateDialogHandler != null)
                {
                    bool res = await CustomCertificateDialogHandler(challenge);
                    tcs.TrySetResult(res);
                    return;
                }

                var dlg = new RdpCertificateDialogWindow(challenge);
                ActiveCertificateDialog = dlg;
                try
                {
                    if (TopLevel.GetTopLevel(this) is Window owner && owner.IsVisible)
                        dlg.Show(owner);
                    else
                        dlg.Show();

                    bool decision = await dlg.DecisionTask;
                    tcs.TrySetResult(decision);
                }
                finally
                {
                    if (ReferenceEquals(ActiveCertificateDialog, dlg))
                        ActiveCertificateDialog = null;
                }
            }
            catch
            {
                tcs.TrySetResult(false);
            }
        });

        return tcs.Task.GetAwaiter().GetResult();
    }

    private void OnNativeSessionStateChanged(FreeRdpNativeState state, string secMode, string message)
    {
        Dispatcher.UIThread.Post(() =>
        {
            _securityMode = string.IsNullOrWhiteSpace(secMode) ? "TLS" : secMode;
            switch (state)
            {
                case FreeRdpNativeState.Connecting:
                    ConnectionState = SessionConnectionState.Connecting;
                    StatusText = "连接中";
                    _overlayMessage.Text = message;
                    _overlayMessage.IsVisible = true;
                    break;
                case FreeRdpNativeState.Connected:
                    ConnectionState = SessionConnectionState.Connected;
                    StatusText = $"已连接 ({_securityMode})";
                    UpdateTelemetryText(_surface.Width, _surface.Height, _surface.CurrentFps);
                    break;
                case FreeRdpNativeState.Disconnected:
                    ConnectionState = SessionConnectionState.Closed;
                    StatusText = "已断开";
                    _overlayMessage.Text = string.IsNullOrWhiteSpace(message) ? "远程桌面会话已结束" : message;
                    _overlayMessage.IsVisible = true;
                    break;
                case FreeRdpNativeState.Error:
                    ConnectionState = SessionConnectionState.Faulted;
                    StatusText = "已阻断 / 故障";
                    _overlayMessage.Text = message;
                    _overlayMessage.IsVisible = true;
                    _telemetryText.Text = $"{_profile.Host}:{_profile.Port} · {message}";
                    break;
            }
        });
    }

    private void UpdateTelemetryText(int w, int h, double fps)
    {
        string scaleLabel = _scaleMode switch
        {
            "fill" => "铺满画面",
            "original" => "原始 1:1",
            _ => "自适应缩放",
        };
        string dim = (w > 0 && h > 0) ? $"{w}×{h}" : $"{_profile.Width}×{_profile.Height}";
        _telemetryText.Text = $"{_securityMode} · {dim} · {fps:0.0} FPS · {scaleLabel}";
    }

    private async Task PollLocalClipboardAsync()
    {
        if (!_clipboardEnabled || ConnectionState != SessionConnectionState.Connected || _activeSession == null)
            return;
        try
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard == null) return;
            var text = await clipboard.GetTextAsync();
            if (!string.IsNullOrEmpty(text)
                && !string.Equals(text, _lastSyncedLocalClip, StringComparison.Ordinal)
                && !string.Equals(text, _lastAppliedRemoteClip, StringComparison.Ordinal))
            {
                _lastSyncedLocalClip = text;
                _activeSession.SetLocalClipboardText(text);
            }
        }
        catch
        {
        }
    }

    private void OnRemoteClipboardText(string text)
    {
        if (!_clipboardEnabled || string.IsNullOrEmpty(text)) return;
        Dispatcher.UIThread.Post(async () =>
        {
            try
            {
                _lastAppliedRemoteClip = text;
                var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
                if (clipboard != null)
                    await clipboard.SetTextAsync(text);
            }
            catch
            {
            }
        });
    }

    private bool TryMapPointerToRemote(PointerEventArgs e, out int rx, out int ry)
    {
        rx = 0;
        ry = 0;
        int fbW = _surface.Width;
        int fbH = _surface.Height;
        if (fbW <= 0 || fbH <= 0) return false;

        var bounds = _displayImage.Bounds;
        if (bounds.Width <= 1 || bounds.Height <= 1) return false;

        var pos = e.GetPosition(_displayImage);
        double nx = pos.X / bounds.Width;
        double ny = pos.Y / bounds.Height;
        rx = Math.Clamp((int)Math.Round(nx * fbW), 0, fbW - 1);
        ry = Math.Clamp((int)Math.Round(ny * fbH), 0, fbH - 1);
        return true;
    }

    private void OnViewportPointerMoved(object? sender, PointerEventArgs e)
    {
        if (TryMapPointerToRemote(e, out int rx, out int ry))
            _activeSession?.SendMouse(FreeRdpMouseFlags.Move, rx, ry);
    }

    private void OnViewportPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        _viewportHost.Focus();
        if (!TryMapPointerToRemote(e, out int rx, out int ry)) return;
        var kind = e.GetCurrentPoint(_viewportHost).Properties.PointerUpdateKind;
        switch (kind)
        {
            case PointerUpdateKind.LeftButtonPressed:
                _activeSession?.SendMouse(FreeRdpMouseFlags.Button1 | FreeRdpMouseFlags.Down, rx, ry);
                e.Handled = true;
                break;
            case PointerUpdateKind.RightButtonPressed:
                _activeSession?.SendMouse(FreeRdpMouseFlags.Button2 | FreeRdpMouseFlags.Down, rx, ry);
                e.Handled = true;
                break;
            case PointerUpdateKind.MiddleButtonPressed:
                _activeSession?.SendMouse(FreeRdpMouseFlags.Button3 | FreeRdpMouseFlags.Down, rx, ry);
                e.Handled = true;
                break;
            case PointerUpdateKind.XButton1Pressed:
                _activeSession?.SendMouse(FreeRdpMouseFlags.XButton1 | FreeRdpMouseFlags.XButtonDown, rx, ry, extended: true);
                e.Handled = true;
                break;
            case PointerUpdateKind.XButton2Pressed:
                _activeSession?.SendMouse(FreeRdpMouseFlags.XButton2 | FreeRdpMouseFlags.XButtonDown, rx, ry, extended: true);
                e.Handled = true;
                break;
        }
    }

    private void OnViewportPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!TryMapPointerToRemote(e, out int rx, out int ry)) return;
        var kind = e.GetCurrentPoint(_viewportHost).Properties.PointerUpdateKind;
        switch (kind)
        {
            case PointerUpdateKind.LeftButtonReleased:
                _activeSession?.SendMouse(FreeRdpMouseFlags.Button1, rx, ry);
                e.Handled = true;
                break;
            case PointerUpdateKind.RightButtonReleased:
                _activeSession?.SendMouse(FreeRdpMouseFlags.Button2, rx, ry);
                e.Handled = true;
                break;
            case PointerUpdateKind.MiddleButtonReleased:
                _activeSession?.SendMouse(FreeRdpMouseFlags.Button3, rx, ry);
                e.Handled = true;
                break;
            case PointerUpdateKind.XButton1Released:
                _activeSession?.SendMouse(FreeRdpMouseFlags.XButton1, rx, ry, extended: true);
                e.Handled = true;
                break;
            case PointerUpdateKind.XButton2Released:
                _activeSession?.SendMouse(FreeRdpMouseFlags.XButton2, rx, ry, extended: true);
                e.Handled = true;
                break;
        }
    }

    private void OnViewportPointerWheel(object? sender, PointerWheelEventArgs e)
    {
        if (!TryMapPointerToRemote(e, out int rx, out int ry)) return;
        if (Math.Abs(e.Delta.Y) > 0.01)
        {
            int steps = Math.Clamp((int)Math.Round(e.Delta.Y * 120.0), -255, 255);
            if (steps != 0)
            {
                ushort flags = FreeRdpMouseFlags.Wheel;
                if (steps < 0)
                    flags |= (ushort)(FreeRdpMouseFlags.WheelNegative | ((0x100 + steps) & 0xFF));
                else
                    flags |= (ushort)(steps & 0xFF);
                _activeSession?.SendMouse(flags, rx, ry);
            }
        }
        if (Math.Abs(e.Delta.X) > 0.01)
        {
            int steps = Math.Clamp((int)Math.Round(e.Delta.X * 120.0), -255, 255);
            if (steps != 0)
            {
                ushort flags = FreeRdpMouseFlags.HWheel;
                if (steps < 0)
                    flags |= (ushort)(FreeRdpMouseFlags.WheelNegative | ((0x100 + steps) & 0xFF));
                else
                    flags |= (ushort)(steps & 0xFF);
                _activeSession?.SendMouse(flags, rx, ry);
            }
        }
        e.Handled = true;
    }

    private void OnViewportPointerExited(object? sender, PointerEventArgs e)
    {
        if (_workspace.ConfigService.Current.ReleaseFocusOnMouseLeaveRdp && _viewportHost.IsFocused)
        {
            _toolbarBorder.Focus();
        }
    }

    private void OnViewportKeyDown(object? sender, KeyEventArgs e)
    {
        if (AvaloniaRdpKeyMapper.TryMapKey(e.Key, out ushort sc, out int ext))
        {
            _heldKeys.Add(e.Key);
            _activeSession?.SendKeyScancode(sc, pressed: true, ext);
            e.Handled = true;
        }
    }

    private void OnViewportKeyUp(object? sender, KeyEventArgs e)
    {
        if (AvaloniaRdpKeyMapper.TryMapKey(e.Key, out ushort sc, out int ext))
        {
            _heldKeys.Remove(e.Key);
            _activeSession?.SendKeyScancode(sc, pressed: false, ext);
            e.Handled = true;
        }
    }

    private void OnViewportTextInput(object? sender, TextInputEventArgs e)
    {
        if (string.IsNullOrEmpty(e.Text)) return;
        foreach (char ch in e.Text)
        {
            // Non-ASCII characters (such as CJK or accented text) go via RDP Unicode input PDU
            if (ch > 0x7E)
            {
                _activeSession?.SendUnicode(ch, pressed: true);
                _activeSession?.SendUnicode(ch, pressed: false);
                e.Handled = true;
            }
        }
    }

    private void OnViewportSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (!_autoResizeEnabled) return;
        _pendingViewportW = (int)Math.Round(e.NewSize.Width) & ~1;
        _pendingViewportH = (int)Math.Round(e.NewSize.Height) & ~1;
        _resizeDebounceTimer?.Stop();
        _resizeDebounceTimer?.Start();
    }

    private static Stretch MapStretch(string mode) =>
        mode == "original" ? Stretch.None : (mode == "fill" ? Stretch.Fill : Stretch.Uniform);

    private static Button BuildToolbarButton(string text, Action onClick)
    {
        var btn = new Button
        {
            Content = text,
            FontSize = 12,
            Padding = new Thickness(10, 5),
            CornerRadius = new CornerRadius(6),
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }
}

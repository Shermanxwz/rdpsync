// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using _1RM.Model.Protocol.Base;
using _1RM.Service;
using _1RM.Service.Scrcpy;
using _1RM.Service.Scrcpy.Adb;
using _1RM.Service.Scrcpy.Media;
using _1RM.View.Scrcpy;

namespace _1RM.View.Host.ProtocolHosts;

/// <summary>
/// Lightweight <see cref="ProtocolBase"/> adapter so <see cref="ScrcpyTabHost"/> mounts natively
/// inside <see cref="TabWindowView"/> and <see cref="FullScreenWindowView"/> without polluting
/// legacy RDP protocol enumeration (<see cref="ProtocolBase.GetAllSubInstance"/> skips empty Protocol).
/// </summary>
public sealed class ScrcpyProtocolAdapter : ProtocolBase
{
    private string _subTitle;

    public ScrcpyProtocolAdapter() : base(string.Empty, "1", "SCRCPY")
    {
        _subTitle = string.Empty;
    }

    public ScrcpyProtocolAdapter(ScrcpyProfile profile) : base("SCRCPY", "1", "远程手机")
    {
        Id = profile.Id;
        _subTitle = profile.EndpointSummary();
        DisplayName = profile.Name;
    }

    internal void Refresh(ScrcpyProfile profile)
    {
        _subTitle = profile.EndpointSummary();
        DisplayName = profile.Name;
    }

    public override bool IsOnlyOneInstance() => false;
    public override ProtocolBase? CreateFromJsonString(string jsonString) => null;
    protected override string GetSubTitle() => _subTitle;
    public override double GetListOrder() => 999;
}

/// <summary>
/// Native WPF Scrcpy session host with Obsidian #090D12 canvas, zero-copy WriteableBitmap(Bgra32),
/// 0% video occlusion, auto-hide frosted right-side toolbar (#E6101822), single-line recording pill,
/// mouse/wheel/Ctrl+wheel pinch/keyboard/WPF IME/bidirectional clipboard/drag-and-drop APK &amp; files.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class ScrcpyTabHost : HostBase
{
    private const int ActionDown = 0;
    private const int ActionUp = 1;
    private const int ActionMove = 2;
    private const long MousePointerId = -1L;
    private const long PinchPointer1 = 1001L;
    private const long PinchPointer2 = 1002L;

    private const int KeyHome = 3;
    private const int KeyBack = 4;
    private const int KeyVolumeUp = 24;
    private const int KeyVolumeDown = 25;
    private const int KeyPower = 26;
    private const int KeyAppSwitch = 187;

    private readonly LocalScrcpyProfiles? _profiles;
    private ScrcpyProfile _profile;
    private Func<CancellationToken, Task<IAdbTransport>>? _openTransport;
    private readonly ScrcpySessionController _controller;

    private readonly TextBox _imeEditor;
    private bool _composing;
    private bool _acceptText;
    private readonly Grid _rootGrid;
    private readonly Image _videoImage;
    private readonly Border _statusOverlay;
    private readonly TextBlock _statusTitle;
    private readonly TextBlock _statusDetail;
    private readonly Button _retryButton;
    private readonly Border _recordingPill;
    private readonly TextBlock _recordingLabel;
    private readonly Border _toastPill;
    private readonly TextBlock _toastLabel;
    private readonly Border _toolbarBorder;
    private readonly Button _btnMute;
    private readonly Button _btnRecord;

    private readonly DispatcherTimer _toolbarHideTimer;
    private readonly DispatcherTimer _toastTimer;
    private readonly DispatcherTimer _recordingTimer;
    private readonly DispatcherTimer _virtualResizeTimer;

    private WriteableBitmap? _bitmap;
    private DecodedVideoFrame? _pendingFrame;
    private int _renderScheduled;
    private int _videoWidth;
    private int _videoHeight;
    private int _lastViewportPxW;
    private int _lastViewportPxH;
    private bool _pointerDown;
    private bool _backDown;
    private readonly HashSet<int> _heldKeys = new();
    private int _lastMoveX = -1;
    private int _lastMoveY = -1;
    private bool _screenPowerOn = true;
    private bool _toolbarPinned;
    private bool _previewMode;
    private bool _torchOn;
    private DateTime _recordingStartedUtc;
    private string _lastRemoteClipboard = string.Empty;
    private readonly SemaphoreSlim _connectGate = new(1, 1);
    private readonly object _connectCtsLock = new();
    private CancellationTokenSource? _connectCts;
    private bool _disposed;

    public ScrcpyProfile Profile => _profile;
    public ScrcpySessionController Controller => _controller;

    public ScrcpyTabHost(
        ScrcpyProfile profile,
        Func<CancellationToken, Task<IAdbTransport>>? openTransport = null,
        ScrcpySessionController? controller = null,
        bool previewMode = false,
        LocalScrcpyProfiles? profiles = null)
        : base(new ScrcpyProtocolAdapter(profile), canFullScreen: true)
    {
        _profile = profile ?? throw new ArgumentNullException(nameof(profile));
        _profiles = profiles;
        _openTransport = openTransport;
        _controller = controller ?? new ScrcpySessionController();
        _previewMode = previewMode;

        Focusable = true;
        FocusVisualStyle = null;
        AllowDrop = true;
        Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#090D12"));

        _rootGrid = new Grid
        {
            Background = Background,
            ClipToBounds = true,
        };

        // 1. Video Surface (0% permanent occlusion)
        _videoImage = new Image
        {
            Stretch = profile.DisplayScaleMode == ScrcpyDisplayScaleMode.Fill ? Stretch.UniformToFill : Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            SnapsToDevicePixels = true,
        };
        RenderOptions.SetBitmapScalingMode(_videoImage, BitmapScalingMode.Linear);
        _rootGrid.Children.Add(_videoImage);

        // A real TSF editor gives the desktop IME a caret and a candidate window.
        // Keep only the local pre-edit, never a history of committed text.
        _imeEditor = new TextBox
        {
            Width = 10, Height = 24, Opacity = 0, BorderThickness = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
            IsTabStop = false, IsHitTestVisible = false, IsUndoEnabled = false,
            ContextMenu = null, FocusVisualStyle = null, AllowDrop = false,
        };
        InputMethod.SetIsInputMethodEnabled(_imeEditor, true);
        InputMethod.SetIsInputMethodEnabled(this, false);
        _rootGrid.Children.Add(_imeEditor);

        // 2. Status Overlay (only visible while connecting / awaiting auth / error)
        _statusTitle = new TextBlock
        {
            Text = profile.Name,
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
            MaxWidth = 440,
            FontSize = 17,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#F1F5F9")),
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        _statusDetail = new TextBlock
        {
            Text = "正在建立连接…",
            FontSize = 12.5,
            Margin = new Thickness(0, 6, 0, 0),
            Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#94A3B8")),
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
            MaxWidth = 440,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        _retryButton = new Button
        {
            Content = "重新连接",
            Visibility = Visibility.Collapsed,
            Margin = new Thickness(0, 14, 0, 0),
            Padding = new Thickness(18, 7, 18, 7),
            Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#10B981")),
            Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#07130E")),
            FontWeight = FontWeights.SemiBold,
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        _retryButton.Click += (_, _) => ReConn();

        var statusStack = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        statusStack.Children.Add(_statusTitle);
        statusStack.Children.Add(_statusDetail);
        statusStack.Children.Add(_retryButton);

        _statusOverlay = new Border
        {
            Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#CC090D12")),
            Child = statusStack,
            Visibility = previewMode ? Visibility.Collapsed : Visibility.Visible,
        };
        _rootGrid.Children.Add(_statusOverlay);

        // 3. Single-line recording badge (top-left, visible only while recording)
        _recordingLabel = new TextBlock
        {
            Text = "● 00:00",
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            FontFamily = new FontFamily("Consolas"),
            Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#FCA5A5")),
        };
        _recordingPill = new Border
        {
            Visibility = Visibility.Collapsed,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(14, 14, 0, 0),
            Padding = new Thickness(10, 5, 10, 5),
            CornerRadius = new CornerRadius(12),
            Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#E61A0E12")),
            BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#EF4444")),
            BorderThickness = new Thickness(1),
            Child = _recordingLabel,
            IsHitTestVisible = false,
        };
        _rootGrid.Children.Add(_recordingPill);

        // 4. Ephemeral toast pill (bottom-center)
        _toastLabel = new TextBlock
        {
            FontSize = 12.5,
            Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#F1F5F9")),
        };
        _toastPill = new Border
        {
            Visibility = Visibility.Collapsed,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 18),
            Padding = new Thickness(14, 7, 14, 7),
            CornerRadius = new CornerRadius(12),
            Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#E6101822")),
            BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#334155")),
            BorderThickness = new Thickness(1),
            Child = _toastLabel,
            IsHitTestVisible = false,
        };
        _rootGrid.Children.Add(_toastPill);

        // 5. Auto-hide frosted right-side toolbar (#E6101822, 44px wide)
        var toolStack = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        toolStack.Children.Add(MakeToolBtn("\uE72B", "返回 / 唤醒", () =>
        {
            _controller.BackOrScreenOn(ActionDown);
            _controller.BackOrScreenOn(ActionUp);
        }));
        toolStack.Children.Add(MakeToolBtn("\uE80F", "主屏幕", () => SendAndroidKey(KeyHome)));
        toolStack.Children.Add(MakeToolBtn("\uE7C4", "最近任务", () => SendAndroidKey(KeyAppSwitch)));
        toolStack.Children.Add(MakeToolDivider());
        _btnMute = MakeToolBtn("\uE74F", "静音 / 取消静音", ToggleMute);
        toolStack.Children.Add(_btnMute);
        _btnRecord = MakeToolBtn("\uE7C8", "开始 / 停止录屏", ToggleRecording);
        toolStack.Children.Add(_btnRecord);
        toolStack.Children.Add(MakeToolBtn("\uE8B7", "远程文件", OpenFileExplorer));

        var tools = new ContextMenu { Placement = System.Windows.Controls.Primitives.PlacementMode.Left };
        void AddCommand(string label, Action invoke)
        {
            var item = new MenuItem { Header = label, MinWidth = 152, Padding = new Thickness(8, 6, 12, 6) };
            item.Click += (_, _) => invoke();
            tools.Items.Add(item);
        }
        AddCommand("保存截图", CaptureLosslessScreenshot);
        AddCommand("刷新画面", () => _controller.ResetVideo());
        AddCommand("适应窗口 / 填满窗口", () =>
        {
            _videoImage.Stretch = _videoImage.Stretch == Stretch.Uniform ? Stretch.UniformToFill : Stretch.Uniform;
            ShowToast(_videoImage.Stretch == Stretch.Uniform ? "适应窗口" : "填满窗口");
        });
        AddCommand("连接信息", () =>
        {
            if (_controller.Telemetry is not { } video) return;
            var waiting = _controller.WaitingForAckMs;
            var rtt = _controller.ControlRttMs;
            var timing = waiting >= 1000 ? $" · 等待回执 {waiting} ms" : rtt > 0 ? $" · RTT {rtt} ms" : "";
            var backlog = _controller.VideoBacklogMs;
            if (backlog >= 250) timing += $" · 画面积压 +{backlog} ms";
            ShowToast($"{video.Width}×{video.Height} · {video.CodecName.ToUpperInvariant()} · {video.Fps:F0} FPS{timing}");
        });
        var cameraStart = tools.Items.Count;
        AddCommand("闪光灯开关", () =>
        {
            _torchOn = !_torchOn;
            _controller.CameraSetTorch(_torchOn);
            ShowToast(_torchOn ? "已开启闪光灯" : "已关闭闪光灯");
        });
        AddCommand("镜头放大", () => _controller.CameraZoomIn());
        AddCommand("镜头缩小", () => _controller.CameraZoomOut());
        var cameraEnd = tools.Items.Count;
        tools.Opened += (_, _) =>
        {
            for (var i = cameraStart; i < cameraEnd; i++)
                ((MenuItem)tools.Items[i]).Visibility = _profile.VideoSource == ScrcpyVideoSource.Camera
                    ? Visibility.Visible : Visibility.Collapsed;
        };
        AddCommand("旋转屏幕", () => _controller.RotateDevice());
        AddCommand("打开应用", OpenAppLauncher);
        AddCommand("展开快捷设置", () => _controller.ExpandSettingsPanel());
        AddCommand("展开通知栏", () => _controller.ExpandNotificationPanel());
        tools.Items.Add(new Separator());
        AddCommand("提高音量", () => SendAndroidKey(KeyVolumeUp));
        AddCommand("降低音量", () => SendAndroidKey(KeyVolumeDown));
        AddCommand("锁屏 / 唤醒", () => SendAndroidKey(KeyPower));
        AddCommand("关闭 / 亮起实体屏", ToggleDisplayPower);
        var more = MakeToolBtn("\uE712", "更多操作", () => tools.IsOpen = true);
        tools.PlacementTarget = more;
        tools.Closed += (_, _) => ScheduleHideToolbar();
        toolStack.Children.Add(more);
        toolStack.Children.Add(MakeToolDivider());
        toolStack.Children.Add(MakeToolBtn("\uE740", "进入 / 退出全屏", () =>
        {
            if (ParentWindow is FullScreenWindowView)
                IoC.TryGet<SessionControlService>()?.MoveSessionToTabWindow(ConnectionId);
            else
                IoC.TryGet<SessionControlService>()?.MoveSessionToFullScreen(ConnectionId);
        }));

        _toolbarBorder = new Border
        {
            Width = 44,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 10, 10, 10),
            Padding = new Thickness(0, 6, 0, 6),
            CornerRadius = new CornerRadius(12),
            Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#E6101822")),
            BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#2B384A")),
            BorderThickness = new Thickness(1),
            Opacity = 0.0,
            IsHitTestVisible = false,
            Child = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = toolStack,
            },
            Effect = new DropShadowEffect
            {
                Color = Colors.Black,
                BlurRadius = 16,
                ShadowDepth = 2,
                Opacity = 0.45,
            },
        };
        _toolbarBorder.MouseEnter += (_, _) => ShowToolbar(keepOpen: true);
        _toolbarBorder.MouseLeave += (_, _) => ScheduleHideToolbar();
        _rootGrid.Children.Add(_toolbarBorder);

        Content = _rootGrid;

        // Timers
        _toolbarHideTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.8) };
        _toolbarHideTimer.Tick += (_, _) =>
        {
            _toolbarHideTimer.Stop();
            if (!_toolbarPinned && !_toolbarBorder.IsMouseOver && !tools.IsOpen)
            {
                _toolbarBorder.Opacity = 0.0;
                _toolbarBorder.IsHitTestVisible = false;
            }
        };

        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.6) };
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            _toastPill.Visibility = Visibility.Collapsed;
        };

        _recordingTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _recordingTimer.Tick += (_, _) =>
        {
            var elapsed = DateTime.UtcNow - _recordingStartedUtc;
            _recordingLabel.Text = $"● {(int)elapsed.TotalMinutes:D2}:{elapsed.Seconds:D2}";
        };

        _virtualResizeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _virtualResizeTimer.Tick += (_, _) =>
        {
            _virtualResizeTimer.Stop();
            TrySendAdaptiveViewportResize();
        };
        _rootGrid.SizeChanged += (_, _) =>
        {
            if (_rootGrid.IsVisible && _rootGrid.ActualWidth >= 120 && _rootGrid.ActualHeight >= 120)
            {
                var dpi = VisualTreeHelper.GetDpi(this);
                var pxW = (int)Math.Round(_rootGrid.ActualWidth * dpi.DpiScaleX);
                var pxH = (int)Math.Round(_rootGrid.ActualHeight * dpi.DpiScaleY);
                _controller.SetClientViewportHint(pxW, pxH);
            }

            if ((_profile.NewDisplayEnabled || _profile.AdaptiveResolution) && !_previewMode && Status == ProtocolHostStatus.Connected)
            {
                _virtualResizeTimer.Stop();
                _virtualResizeTimer.Start();
            }
        };

        // Controller events
        _controller.StateChanged += OnControllerStateChanged;
        _controller.VideoFrameReady += OnVideoFrameReady;
        _controller.RemoteClipboardReceived += OnRemoteClipboardReceived;
        _controller.NoticeRaised += msg => Dispatcher.BeginInvoke(() => ShowToast(msg));

        // Input events
        _videoImage.MouseLeftButtonDown += OnVideoMouseDown;
        _videoImage.MouseMove += OnVideoMouseMove;
        _videoImage.LostMouseCapture += (_, _) =>
        {
            FinishDrag();
            FinishBack();
        };
        IsKeyboardFocusWithinChanged += (_, _) =>
        {
            if (!IsKeyboardFocusWithin) ReleaseInput();
        };
        _rootGrid.IsVisibleChanged += (_, _) =>
        {
            if (!_rootGrid.IsVisible)
            {
                _virtualResizeTimer.Stop();
                ReleaseInput();
            }
            else if (!_disposed && !_previewMode) _virtualResizeTimer.Start();
        };
        _videoImage.MouseLeftButtonUp += OnVideoMouseUp;
        _videoImage.MouseRightButtonDown += OnVideoRightButtonDown;
        _videoImage.MouseRightButtonUp += OnVideoRightButtonUp;
        _videoImage.MouseDown += OnVideoMiddleButtonDown;
        _videoImage.MouseWheel += OnVideoMouseWheel;
        _rootGrid.MouseMove += OnRootMouseMove;
        PreviewKeyDown += OnHostPreviewKeyDown;
        PreviewKeyUp += OnHostPreviewKeyUp;
        TextCompositionManager.AddPreviewTextInputStartHandler(_imeEditor, (_, _) => SetComposing(true));
        TextCompositionManager.AddPreviewTextInputUpdateHandler(_imeEditor, (_, _) => SetComposing(true));
        TextCompositionManager.AddPreviewTextInputHandler(_imeEditor, OnHostTextInput);
        _imeEditor.LostKeyboardFocus += (_, _) => ResetComposition();
        _imeEditor.GotKeyboardFocus += (_, _) => _acceptText = true;
        DragOver += OnHostDragOver;
        Drop += OnHostDrop;
    }

    public override ProtocolHostType GetProtocolHostType() => ProtocolHostType.Native;
    public override IntPtr GetHostHwnd() => IntPtr.Zero;

    public override void FocusOnMe()
    {
        if (_profile.VideoSource == ScrcpyVideoSource.Display)
        {
            Keyboard.Focus(_imeEditor);
            _acceptText = _imeEditor.IsKeyboardFocused;
        }
        else Keyboard.Focus(this);
    }

    private void SetComposing(bool value)
    {
        _controller.SetImeComposing(value);
        _composing = value;
    }

    private void ResetComposition()
    {
        _acceptText = false;
        SetComposing(false);
        if (_imeEditor.Text.Length != 0) _imeEditor.Clear();
    }

    public override void Conn()
    {
        if (_previewMode || _disposed) return;
        _ = ConnectInternalAsync();
    }

    public override void ReConn()
    {
        if (_previewMode || _disposed) return;
        _ = ConnectInternalAsync();
    }

    public override void Close()
    {
        if (!_disposed)
        {
            _disposed = true;
            CancellationTokenSource? oldCts;
            lock (_connectCtsLock)
            {
                oldCts = _connectCts;
                _connectCts = null;
            }
            try { oldCts?.Cancel(); } catch { }
            try { oldCts?.Dispose(); } catch { }
            _toolbarHideTimer.Stop();
            _toastTimer.Stop();
            _recordingTimer.Stop();
            _virtualResizeTimer.Stop();
            try { _controller.Dispose(); } catch { }
        }
        base.Close();
    }

    private async Task ConnectInternalAsync(bool retryAvc = false)
    {
        CancellationTokenSource? oldCts;
        var nextCts = new CancellationTokenSource();
        CancellationToken ct;
        lock (_connectCtsLock)
        {
            if (_disposed)
            {
                nextCts.Dispose();
                return;
            }
            oldCts = _connectCts;
            _connectCts = nextCts;
            ct = nextCts.Token;
        }
        try { oldCts?.Cancel(); } catch { }
        try { oldCts?.Dispose(); } catch { }
        await _connectGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!ct.IsCancellationRequested && !_disposed)
                await OpenSessionAsync(ct, retryAvc).ConfigureAwait(false);
        }
        finally
        {
            _connectGate.Release();
        }
    }

    // Only an explicit connection/retry reloads the endpoint. A running
    // session and its in-place quality changes retain their original transport.
    internal void ReloadSavedProfile()
    {
        if (_profiles == null) return;
        var current = _profiles.Find(_profile.Id) ??
            throw new InvalidOperationException("未找到此远程手机，请刷新设备列表后重试。");
        current.Validate();
        _openTransport = ScrcpySessionLauncher.BuildTransportFactory(current);
        _profile = current;
        ((ScrcpyProtocolAdapter)ProtocolServer).Refresh(current);
        _statusTitle.Text = current.Name;
        _videoImage.Stretch = current.DisplayScaleMode == ScrcpyDisplayScaleMode.Fill
            ? Stretch.UniformToFill : Stretch.Uniform;
    }

    private async Task OpenSessionAsync(CancellationToken ct, bool retryAvc)
    {
        await Dispatcher.InvokeAsync(() =>
        {
            if (_disposed || ct.IsCancellationRequested) return;
            ReleaseInput();
            Status = ProtocolHostStatus.Connecting;
            _statusOverlay.Visibility = Visibility.Visible;
            _retryButton.Visibility = Visibility.Collapsed;
            _statusTitle.Text = _profile.Name;
            _statusDetail.Text = "正在建立连接…";
            Interlocked.Exchange(ref _pendingFrame, null);
            _videoImage.Source = _bitmap = null;
            _videoWidth = _videoHeight = 0;
            var dpi = VisualTreeHelper.GetDpi(this);
            int pxW, pxH;
            if (_rootGrid.ActualWidth > 0 && _rootGrid.ActualHeight > 0)
            {
                pxW = (int)Math.Round(_rootGrid.ActualWidth * dpi.DpiScaleX);
                pxH = (int)Math.Round(_rootGrid.ActualHeight * dpi.DpiScaleY);
            }
            else if (ParentWindow is { ActualWidth: > 0, ActualHeight: > 0 } pw)
            {
                pxW = (int)Math.Round(pw.ActualWidth * dpi.DpiScaleX);
                pxH = (int)Math.Round(pw.ActualHeight * dpi.DpiScaleY);
            }
            else
            {
                pxW = 1280;
                pxH = 800;
            }
            _lastViewportPxW = pxW;
            _lastViewportPxH = pxH;
            _controller.SetClientViewportHint(pxW, pxH);
        });

        try
        {
            ct.ThrowIfCancellationRequested();
            if (!retryAvc) await Dispatcher.InvokeAsync(ReloadSavedProfile);
            // Offload Disconnect from ct.Cancel() so closing on the UI thread never blocks on controller _gate.
            using var abort = ct.Register(() => _ = Task.Run(_controller.Disconnect));
            ct.ThrowIfCancellationRequested();
            if (_profile.ConnectionMode == ScrcpyConnectionMode.Usb)
            {
                await _controller.ConnectUsbAsync(_profile, ct: ct, allowAutomaticHevc: !retryAvc).ConfigureAwait(false);
            }
            else if (_openTransport is not null)
            {
                await _controller.ConnectAsync(_profile, _openTransport, ct: ct, allowAutomaticHevc: !retryAvc).ConfigureAwait(false);
            }
            else
            {
                await _controller.ConnectAsync(
                    _profile,
                    token => TcpAdbTransport.ConnectAsync(_profile.EffectiveAdbHost, _profile.EffectiveAdbPort, ct: token)
                        .ContinueWith<IAdbTransport>(t => t.Result, token, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default),
                    ct: ct, allowAutomaticHevc: !retryAvc).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on close/reconnect
        }
        catch (Exception ex)
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (ct.IsCancellationRequested || _disposed) return;
                Status = ProtocolHostStatus.Disconnected;
                _statusOverlay.Visibility = Visibility.Visible;
                _statusTitle.Text = "连接失败";
                _statusDetail.Text = ex.Message;
                _retryButton.Visibility = Visibility.Visible;
            });
        }
    }

    private void OnControllerStateChanged(ScrcpySessionState state, string? detail)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (_disposed || _controller.State != state) return;
            switch (state)
            {
                case ScrcpySessionState.Connecting:
                case ScrcpySessionState.DeployingServer:
                    Status = ProtocolHostStatus.Connecting;
                    _statusOverlay.Visibility = Visibility.Visible;
                    _retryButton.Visibility = Visibility.Collapsed;
                    _statusTitle.Text = _profile.Name;
                    _statusDetail.Text = state == ScrcpySessionState.Connecting ? "正在建立连接…" : "正在准备远端服务…";
                    break;
                case ScrcpySessionState.AwaitingDeviceAuth:
                    Status = ProtocolHostStatus.Connecting;
                    _statusOverlay.Visibility = Visibility.Visible;
                    _retryButton.Visibility = Visibility.Collapsed;
                    _statusTitle.Text = _profile.Name;
                    _statusDetail.Text = detail ?? "请在 Android 屏幕上点击允许调试。";
                    break;
                case ScrcpySessionState.Connected:
                    Status = ProtocolHostStatus.Connected;
                    _statusTitle.Text = _profile.Name;
                    _statusDetail.Text = "正在接收画面…";
                    _statusOverlay.Visibility = _bitmap == null ? Visibility.Visible : Visibility.Collapsed;
                    FocusOnMe();
                    if ((_profile.NewDisplayEnabled || _profile.AdaptiveResolution) && !_previewMode && _rootGrid.ActualWidth > 0 && _rootGrid.ActualHeight > 0)
                    {
                        var dpi = VisualTreeHelper.GetDpi(this);
                        var pxW = (int)Math.Round(_rootGrid.ActualWidth * dpi.DpiScaleX);
                        var pxH = (int)Math.Round(_rootGrid.ActualHeight * dpi.DpiScaleY);
                        if (pxW != _lastViewportPxW || pxH != _lastViewportPxH)
                        {
                            _virtualResizeTimer.Stop();
                            _virtualResizeTimer.Start();
                        }
                    }
                    break;
                case ScrcpySessionState.RetryingAvc:
                    bool canRetry;
                    lock (_connectCtsLock) { canRetry = !_disposed && _connectCts is { IsCancellationRequested: false }; }
                    if (canRetry)
                        _ = ConnectInternalAsync(retryAvc: true);
                    break;
                case ScrcpySessionState.Error:
                    Interlocked.Exchange(ref _pendingFrame, null);
                    ReleaseInput();
                    Status = ProtocolHostStatus.Disconnected;
                    _statusOverlay.Visibility = Visibility.Visible;
                    _statusTitle.Text = "会话已中断";
                    _statusDetail.Text = detail ?? "请检查网络或手机 ADB 状态。";
                    _retryButton.Visibility = Visibility.Visible;
                    break;
                case ScrcpySessionState.Disconnected:
                    Interlocked.Exchange(ref _pendingFrame, null);
                    ReleaseInput();
                    Status = ProtocolHostStatus.Disconnected;
                    break;
            }
        });
    }

    private void OnVideoFrameReady(DecodedVideoFrame frame)
    {
        if (_disposed) return;
        Interlocked.Exchange(ref _pendingFrame, frame);
        if (Interlocked.CompareExchange(ref _renderScheduled, 1, 0) == 0)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Input, RenderLatestPendingFrame);
        }
    }

    private void RenderLatestPendingFrame()
    {
        Interlocked.Exchange(ref _renderScheduled, 0);
        if (_disposed) return;
        var frame = Interlocked.Exchange(ref _pendingFrame, null);
        if (frame is null) return;

        EnsureBitmap(frame.Width, frame.Height);
        if (_bitmap is null) return;

        // Do not block input on the compositor or a decoder reusing its BGRA
        // buffers. Keep the newest pending frame, even on a static screen.
        if (!Monitor.TryEnter(frame.Bgra32Buffer))
        {
            RetryPresentation(frame);
            return;
        }
        var locked = false;
        try
        {
            var rowBytes = checked(frame.Width * 4);
            var requiredBytes = frame.Height <= 0 ? 0 : checked((frame.Height - 1) * frame.Stride + rowBytes);
            if (frame.Width <= 0 || frame.Height <= 0 || frame.Stride < rowBytes || frame.Bgra32Buffer.Length < requiredBytes)
                return;

            locked = _bitmap.TryLock(new Duration(TimeSpan.Zero));
            if (!locked)
            {
                RetryPresentation(frame);
                return;
            }
            if (frame.Stride == rowBytes && frame.Stride == _bitmap.BackBufferStride)
            {
                Marshal.Copy(frame.Bgra32Buffer, 0, _bitmap.BackBuffer, checked(rowBytes * frame.Height));
            }
            else
            {
                var copyWidth = Math.Min(rowBytes, Math.Min(frame.Stride, _bitmap.BackBufferStride));
                for (var y = 0; y < frame.Height; y++)
                {
                    var srcOffset = y * frame.Stride;
                    var dstPtr = IntPtr.Add(_bitmap.BackBuffer, y * _bitmap.BackBufferStride);
                    Marshal.Copy(frame.Bgra32Buffer, srcOffset, dstPtr, copyWidth);
                }
            }
            _bitmap.AddDirtyRect(new Int32Rect(0, 0, frame.Width, frame.Height));
        }
        catch (Exception ex)
        {
            LocalDiagnostics.Record(LocalDiagnostics.Level.Warning, ex);
        }
        finally
        {
            if (locked) _bitmap.Unlock();
            Monitor.Exit(frame.Bgra32Buffer);
        }

        if (_statusOverlay.Visibility == Visibility.Visible && Status == ProtocolHostStatus.Connected)
            _statusOverlay.Visibility = Visibility.Collapsed;

        // If another frame arrived while blitting, schedule one follow-up pass immediately
        if (Volatile.Read(ref _pendingFrame) is not null && Interlocked.CompareExchange(ref _renderScheduled, 1, 0) == 0)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Input, RenderLatestPendingFrame);
        }
    }

    private async void RetryPresentation(DecodedVideoFrame frame)
    {
        try
        {
            Interlocked.CompareExchange(ref _pendingFrame, frame, null);
            if (Interlocked.CompareExchange(ref _renderScheduled, 1, 0) != 0) return;
            await Task.Delay(12);
            if (!_disposed) RenderLatestPendingFrame();
        }
        catch (Exception ex)
        {
            Interlocked.Exchange(ref _renderScheduled, 0);
            LocalDiagnostics.Record(LocalDiagnostics.Level.Warning, ex);
        }
    }

    private void EnsureBitmap(int width, int height)
    {
        if (width <= 0 || height <= 0) return;
        if (_bitmap is not null && _videoWidth == width && _videoHeight == height)
            return;
        FinishDrag();
        _videoWidth = width;
        _videoHeight = height;
        _bitmap = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgra32, null);
        _videoImage.Source = _bitmap;
    }

    // --- Curated actions (also invoked from FullscreenFloatingOrbWindow) ---

    public void ToggleDisplayPower()
    {
        _screenPowerOn = !_screenPowerOn;
        _controller.SetDisplayPower(_screenPowerOn);
        ShowToast(_screenPowerOn ? "已点亮手机屏幕" : "已熄灭手机屏幕（后台继续投屏）");
    }

    public void ToggleMute()
    {
        _controller.IsMuted = !_controller.IsMuted;
        _btnMute.Foreground = _controller.IsMuted
            ? new SolidColorBrush((Color)ColorConverter.ConvertFromString("#F87171"))
            : new SolidColorBrush((Color)ColorConverter.ConvertFromString("#E2E8F0"));
        ShowToast(_controller.IsMuted ? "已静音" : "已取消静音");
    }

    public void CaptureLosslessScreenshot()
    {
        if (_bitmap is null)
        {
            ShowToast("暂无画面可截图");
            return;
        }
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "RdpSync", "Scrcpy");
            Directory.CreateDirectory(dir);
            var safeName = string.Join("_", (_profile.Name.Length > 0 ? _profile.Name : "phone").Split(Path.GetInvalidFileNameChars()));
            var path = Path.Combine(dir, $"{safeName}_{DateTime.Now:yyyyMMdd_HHmmss}.png");
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(_bitmap));
            using (var fs = File.Create(path))
                encoder.Save(fs);
            ShowToast($"无损截图已保存：{Path.GetFileName(path)}");
        }
        catch (Exception ex)
        {
            ShowToast($"截图失败：{ex.Message}");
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
                _recordingPill.Visibility = Visibility.Collapsed;
                _btnRecord.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#E2E8F0"));
                if (!string.IsNullOrEmpty(path))
                    ShowToast($"录屏已保存：{Path.GetFileName(path)}");
            }
            else
            {
                _controller.StartRecording();
                _recordingStartedUtc = DateTime.UtcNow;
                _recordingLabel.Text = "● 00:00";
                _recordingPill.Visibility = Visibility.Visible;
                _recordingTimer.Start();
                _btnRecord.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#F87171"));
                ShowToast("已开始 MP4 硬件直录");
            }
        }
        catch (Exception ex)
        {
            ShowToast($"录屏操作失败：{ex.Message}");
        }
    }

    public void OpenFileExplorer()
    {
        var win = new ScrcpyFileExplorerWindow(_controller, _profile.Name)
        {
            Owner = Window.GetWindow(this),
        };
        win.Show();
    }

    public void OpenAppLauncher()
    {
        var win = new ScrcpyAppLauncherWindow(_controller, _profile.Name)
        {
            Owner = Window.GetWindow(this),
        };
        win.Show();
    }

    // --- Input handling ---

    private bool TryMapToVideoCoords(Point imagePos, out int vx, out int vy)
    {
        vx = 0;
        vy = 0;
        if (_videoWidth <= 0 || _videoHeight <= 0 || _videoImage.ActualWidth <= 0 || _videoImage.ActualHeight <= 0)
            return false;
        vx = Math.Clamp((int)Math.Round(imagePos.X * _videoWidth / _videoImage.ActualWidth), 0, _videoWidth - 1);
        vy = Math.Clamp((int)Math.Round(imagePos.Y * _videoHeight / _videoImage.ActualHeight), 0, _videoHeight - 1);
        return true;
    }

    private bool CanControl => !_disposed && _controller.State == ScrcpySessionState.Connected &&
                               _statusOverlay.Visibility != Visibility.Visible;

    private void OnVideoMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!CanControl || _pointerDown) return;
        if (!TryMapToVideoCoords(e.GetPosition(_videoImage), out var x, out var y)) return;
        var point = e.GetPosition(_rootGrid);
        _imeEditor.RenderTransform = new TranslateTransform(
            Math.Clamp(point.X, 0, Math.Max(0, _rootGrid.ActualWidth - 10)),
            Math.Clamp(point.Y, 0, Math.Max(0, _rootGrid.ActualHeight - 24)));
        FocusOnMe();
        if (!_videoImage.CaptureMouse()) return;
        _pointerDown = true;
        _lastMoveX = x;
        _lastMoveY = y;
        _controller.SendTouch(ActionDown, MousePointerId, x, y, _videoWidth, _videoHeight, pressure: 1.0f, actionButton: 1, buttons: 1);
        e.Handled = true;
    }

    private void OnVideoMouseMove(object sender, MouseEventArgs e)
    {
        if (!_pointerDown) return;
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            FinishDrag();
            return;
        }
        if (!TryMapToVideoCoords(e.GetPosition(_videoImage), out var x, out var y)) return;
        if (x == _lastMoveX && y == _lastMoveY) return;
        _lastMoveX = x;
        _lastMoveY = y;
        _controller.SendTouch(ActionMove, MousePointerId, x, y, _videoWidth, _videoHeight, pressure: 1.0f, actionButton: 0, buttons: 1);
    }

    private void OnVideoMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_pointerDown) return;
        if (TryMapToVideoCoords(e.GetPosition(_videoImage), out var x, out var y))
        {
            _lastMoveX = x;
            _lastMoveY = y;
        }
        FinishDrag();
        e.Handled = true;
    }

    private void FinishDrag()
    {
        if (!_pointerDown) return;
        _pointerDown = false;
        if (!_backDown && _videoImage.IsMouseCaptured) _videoImage.ReleaseMouseCapture();
        if (_lastMoveX >= 0 && _lastMoveY >= 0 && _controller.State == ScrcpySessionState.Connected)
            _controller.SendTouch(ActionUp, MousePointerId, _lastMoveX, _lastMoveY,
                _videoWidth, _videoHeight, pressure: 0f, actionButton: 1, buttons: 0);
        _lastMoveX = _lastMoveY = -1;
    }

    private void TrySendAdaptiveViewportResize()
    {
        if ((!_profile.NewDisplayEnabled && !_profile.AdaptiveResolution) || _previewMode || Status != ProtocolHostStatus.Connected)
            return;
        if (!_rootGrid.IsVisible || _rootGrid.ActualWidth < 120 || _rootGrid.ActualHeight < 120 ||
            Window.GetWindow(this)?.WindowState == WindowState.Minimized) return;
        if (_pointerDown || _composing)
        {
            _virtualResizeTimer.Start();
            return;
        }
        var dpi = VisualTreeHelper.GetDpi(this);
        var pxW = (int)Math.Round(_rootGrid.ActualWidth * dpi.DpiScaleX);
        var pxH = (int)Math.Round(_rootGrid.ActualHeight * dpi.DpiScaleY);
        if (Math.Abs(pxW - _lastViewportPxW) < 32 && Math.Abs(pxH - _lastViewportPxH) < 32)
            return;
        _lastViewportPxW = pxW;
        _lastViewportPxH = pxH;
        _ = _controller.OnClientViewportChangedAsync(pxW, pxH);
    }

    private void OnVideoRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!CanControl || _backDown) return;
        FocusOnMe();
        if (!_videoImage.CaptureMouse()) return;
        _backDown = true;
        _controller.BackOrScreenOn(ActionDown);
        e.Handled = true;
    }

    private void OnVideoRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_backDown) return;
        FinishBack();
        e.Handled = true;
    }

    private void FinishBack()
    {
        if (!_backDown) return;
        _backDown = false;
        if (!_pointerDown && _videoImage.IsMouseCaptured) _videoImage.ReleaseMouseCapture();
        if (_controller.State == ScrcpySessionState.Connected) _controller.BackOrScreenOn(ActionUp);
    }

    private void ReleaseInput()
    {
        ResetComposition();
        FinishDrag();
        FinishBack();
        if (_controller.State == ScrcpySessionState.Connected)
        {
            foreach (var key in _heldKeys) _controller.SendKeycode(ActionUp, key);
        }
        _heldKeys.Clear();
    }

    private void OnVideoMiddleButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Middle)
        {
            SendAndroidKey(KeyHome);
            e.Handled = true;
        }
    }

    private void OnVideoMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (!TryMapToVideoCoords(e.GetPosition(_videoImage), out var x, out var y)) return;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            // Dual-finger pinch zoom simulation around cursor
            var zoomIn = e.Delta > 0;
            var rStart = zoomIn ? 60 : 140;
            var rEnd = zoomIn ? 140 : 60;
            var x1s = Math.Clamp(x - rStart, 0, _videoWidth - 1);
            var y1s = Math.Clamp(y - rStart, 0, _videoHeight - 1);
            var x2s = Math.Clamp(x + rStart, 0, _videoWidth - 1);
            var y2s = Math.Clamp(y + rStart, 0, _videoHeight - 1);
            var x1e = Math.Clamp(x - rEnd, 0, _videoWidth - 1);
            var y1e = Math.Clamp(y - rEnd, 0, _videoHeight - 1);
            var x2e = Math.Clamp(x + rEnd, 0, _videoWidth - 1);
            var y2e = Math.Clamp(y + rEnd, 0, _videoHeight - 1);

            _controller.SendTouch(ActionDown, PinchPointer1, x1s, y1s, _videoWidth, _videoHeight);
            _controller.SendTouch(ActionDown, PinchPointer2, x2s, y2s, _videoWidth, _videoHeight);
            _controller.SendTouch(ActionMove, PinchPointer1, x1e, y1e, _videoWidth, _videoHeight);
            _controller.SendTouch(ActionMove, PinchPointer2, x2e, y2e, _videoWidth, _videoHeight);
            _controller.SendTouch(ActionUp, PinchPointer1, x1e, y1e, _videoWidth, _videoHeight, pressure: 0f);
            _controller.SendTouch(ActionUp, PinchPointer2, x2e, y2e, _videoWidth, _videoHeight, pressure: 0f);
        }
        else
        {
            var vScroll = e.Delta > 0 ? 2.0f : -2.0f;
            _controller.SendScroll(x, y, _videoWidth, _videoHeight, 0f, vScroll);
        }
        e.Handled = true;
    }

    private void OnHostPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (!CanControl || !_imeEditor.IsKeyboardFocused ||
            _composing || e.Key is Key.ImeProcessed or Key.DeadCharProcessed) return;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;

        // An explicit paste is independent of automatic clipboard synchronization.
        if (Keyboard.Modifiers == ModifierKeys.Control && key == Key.V)
        {
            e.Handled = true;
            try
            {
                if (Clipboard.ContainsText())
                {
                    var text = Clipboard.GetText();
                    if (!string.IsNullOrEmpty(text))
                    {
                        _controller.SendTextOrUnicode(text);
                        e.Handled = true;
                        return;
                    }
                }
            }
            catch { }
        }

        if (TryMapSpecialKey(key, out var androidKey))
        {
            var first = _heldKeys.Add(androidKey);
            if (first || e.IsRepeat)
                _controller.SendKeycode(ActionDown, androidKey, first ? 0 : 1, GetAndroidMetaState());
            e.Handled = true;
        }
    }

    private void OnHostPreviewKeyUp(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (TryMapSpecialKey(key, out var androidKey) && _heldKeys.Remove(androidKey))
        {
            _controller.SendKeycode(ActionUp, androidKey, 0, GetAndroidMetaState());
            e.Handled = true;
        }
    }

    private void OnHostTextInput(object sender, TextCompositionEventArgs e)
    {
        SetComposing(false);
        if (!_acceptText || !CanControl || !_imeEditor.IsKeyboardFocused) return;
        if (string.IsNullOrEmpty(e.Text)) return;
        if (e.Text.Length == 1 && char.IsControl(e.Text[0])) return;
        try
        {
            e.Handled = true;
            _controller.SendTextOrUnicode(e.Text);
            // Let the native IME complete its composition before clearing pre-edit state.
            Dispatcher.BeginInvoke(() =>
            {
                if (!_composing && _imeEditor.Text.Length != 0) _imeEditor.Clear();
            });
        }
        catch { }
    }

    private void OnRemoteClipboardReceived(string text)
    {
        if (!_profile.ClipboardAutosync || string.IsNullOrEmpty(text)) return;
        if (string.Equals(text, _lastRemoteClipboard, StringComparison.Ordinal)) return;
        _lastRemoteClipboard = text;
        Dispatcher.BeginInvoke(() =>
        {
            try { Clipboard.SetText(text); } catch { }
        });
    }

    private void OnHostDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void OnHostDrop(object sender, DragEventArgs e)
    {
        try
        {
            if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
            if (e.Data.GetData(DataFormats.FileDrop) is not string[] files || files.Length == 0) return;

            foreach (var file in files)
            {
                if (!File.Exists(file)) continue;
                var name = Path.GetFileName(file);
                try
                {
                    if (name.EndsWith(".apk", StringComparison.OrdinalIgnoreCase))
                    {
                        ShowToast($"正在安装 APK：{name}…");
                        await using var fs = File.OpenRead(file);
                        var res = await _controller.InstallApkAsync(fs, fs.Length);
                        ShowToast(res.Success ? $"APK 安装成功：{name}" : $"APK 安装失败：{res.Output}");
                    }
                    else
                    {
                        ShowToast($"正在推送文件：{name}…");
                        var remotePath = $"/sdcard/Download/{name}";
                        await using var fs = File.OpenRead(file);
                        await _controller.PushFileAsync(remotePath, fs, fs.Length);
                        try { _controller.ScanFile(remotePath); } catch { }
                        ShowToast($"已推送至 {remotePath}");
                    }
                }
                catch (Exception ex)
                {
                    ShowToast($"传输失败：{ex.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            LocalDiagnostics.Record(LocalDiagnostics.Level.Warning, ex);
        }
    }

    private void OnRootMouseMove(object sender, MouseEventArgs e)
    {
        if (_toolbarPinned) return;
        var pos = e.GetPosition(_rootGrid);
        if (_rootGrid.ActualWidth > 0 && _rootGrid.ActualWidth - pos.X <= 76)
            ShowToolbar(keepOpen: false);
    }

    private void ShowToolbar(bool keepOpen)
    {
        _toolbarHideTimer.Stop();
        _toolbarBorder.Opacity = 1.0;
        _toolbarBorder.IsHitTestVisible = true;
        if (!keepOpen && !_toolbarPinned)
            _toolbarHideTimer.Start();
    }

    private void ScheduleHideToolbar()
    {
        if (!_toolbarPinned)
        {
            _toolbarHideTimer.Stop();
            _toolbarHideTimer.Start();
        }
    }

    private void SendAndroidKey(int keycode)
    {
        _controller.SendKeycode(ActionDown, keycode);
        _controller.SendKeycode(ActionUp, keycode);
    }

    private void ShowToast(string message)
    {
        _toastLabel.Text = message;
        _toastPill.Visibility = Visibility.Visible;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    private static Button MakeToolBtn(string glyph, string tooltip, Action onClick)
    {
        var btn = new Button
        {
            Content = glyph,
            ToolTip = tooltip,
            FontFamily = new FontFamily("Segoe MDL2 Assets"),
            Width = 34,
            Height = 32,
            Margin = new Thickness(0, 2, 0, 2),
            FontSize = 14,
            Background = Brushes.Transparent,
            Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#E2E8F0")),
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand,
        };
        var tpl = new ControlTemplate(typeof(Button));
        var bdFactory = new FrameworkElementFactory(typeof(Border));
        bdFactory.Name = "Bd";
        bdFactory.SetValue(Border.CornerRadiusProperty, new CornerRadius(8));
        bdFactory.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(BackgroundProperty));
        var cpFactory = new FrameworkElementFactory(typeof(ContentPresenter));
        cpFactory.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Center);
        cpFactory.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        bdFactory.AppendChild(cpFactory);
        tpl.VisualTree = bdFactory;
        var hover = new Trigger { Property = IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(Border.BackgroundProperty, new SolidColorBrush((Color)ColorConverter.ConvertFromString("#263447")), "Bd"));
        tpl.Triggers.Add(hover);
        btn.Template = tpl;
        System.Windows.Automation.AutomationProperties.SetName(btn, tooltip);
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private static Border MakeToolDivider() => new()
    {
        Height = 1,
        Width = 22,
        Margin = new Thickness(0, 4, 0, 4),
        Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#2B384A")),
    };

    private static int GetAndroidMetaState()
    {
        var meta = 0;
        var mods = Keyboard.Modifiers;
        if (mods.HasFlag(ModifierKeys.Shift)) meta |= 1;
        if (mods.HasFlag(ModifierKeys.Alt)) meta |= 2;
        if (mods.HasFlag(ModifierKeys.Control)) meta |= 4096;
        return meta;
    }

    private static bool TryMapSpecialKey(Key key, out int androidKey)
    {
        androidKey = key switch
        {
            Key.Enter => 66,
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

    // --- Deterministic visual preview hooks for GUI self-test ---

    public void SetToolbarVisibleForPreview(bool visible)
    {
        _toolbarPinned = visible;
        _toolbarHideTimer.Stop();
        _toolbarBorder.Opacity = visible ? 1.0 : 0.0;
        _toolbarBorder.IsHitTestVisible = visible;
    }

    public void SetRecordingPreview(string elapsedText)
    {
        _recordingLabel.Text = $"● {elapsedText}";
        _recordingPill.Visibility = Visibility.Visible;
        _btnRecord.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#F87171"));
    }

    public void RenderSyntheticPhoneFrameForPreview(int width = 540, int height = 1170)
    {
        EnsureBitmap(width, height);
        if (_bitmap is null) return;
        _statusOverlay.Visibility = Visibility.Collapsed;

        var pixels = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        {
            var ny = (double)y / height;
            for (var x = 0; x < width; x++)
            {
                var nx = (double)x / width;
                // Deep obsidian-emerald wallpaper gradient
                var r = (byte)Math.Clamp((int)(12 + 16 * (1 - ny) + 10 * Math.Sin(nx * Math.PI)), 0, 255);
                var g = (byte)Math.Clamp((int)(24 + 54 * (1 - ny) + 28 * Math.Sin(nx * Math.PI * 1.2)), 0, 255);
                var b = (byte)Math.Clamp((int)(38 + 44 * (1 - ny) + 22 * Math.Cos(ny * Math.PI)), 0, 255);

                // Subtle rounded phone frame bezel
                if (x < 6 || x >= width - 6 || y < 6 || y >= height - 6)
                {
                    r = 24; g = 34; b = 48;
                }
                // Top status bar tint
                else if (y < 46)
                {
                    r = 10; g = 16; b = 26;
                }
                // Weather/Clock hero card
                else if (x >= 36 && x <= width - 36 && y >= 96 && y <= 290)
                {
                    r = 20; g = 34; b = 48;
                }
                // App icon tiles (4x3 grid)
                else if (y >= 340 && y <= 820)
                {
                    var col = (x - 36) / 118;
                    var cx = (x - 36) % 118;
                    var row = (y - 340) / 155;
                    var cy = (y - 340) % 155;
                    if (col is >= 0 and < 4 && row is >= 0 and < 3 && cx is >= 14 and <= 96 && cy is >= 14 and <= 96)
                    {
                        var accent = (col + row * 4) % 4;
                        if (accent == 0) { r = 16; g = 185; b = 129; }
                        else if (accent == 1) { r = 56; g = 189; b = 248; }
                        else if (accent == 2) { r = 99; g = 102; b = 241; }
                        else { r = 245; g = 158; b = 11; }
                    }
                }
                // Bottom dock pill
                else if (x >= 36 && x <= width - 36 && y >= height - 126 && y <= height - 34)
                {
                    r = 18; g = 28; b = 42;
                }
                // Gesture navigation pill
                if (y >= height - 18 && y <= height - 12 && x >= width / 2 - 72 && x <= width / 2 + 72)
                {
                    r = 226; g = 232; b = 240;
                }

                var idx = (y * width + x) * 4;
                pixels[idx + 0] = b;
                pixels[idx + 1] = g;
                pixels[idx + 2] = r;
                pixels[idx + 3] = 255;
            }
        }

        _bitmap.WritePixels(new Int32Rect(0, 0, width, height), pixels, width * 4, 0);
    }
}

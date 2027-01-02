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
using RdpSync.Linux.Core.Ssh;
using RdpSync.Linux.Core.Sync;
using RdpSync.Linux.Core.Vnc;
using RdpSync.Linux.Services;

namespace RdpSync.Linux.Views.Hosts;

public sealed class AvaloniaRfbSurface(Action<WriteableBitmap> onPublishUi) : IRfbSurface
{
    private readonly object _lock = new();
    private int[] _pixels = new int[640 * 480];
    private int _width = 640;
    private int _height = 480;
    private long _publishedFrames;
    private WriteableBitmap? _uiBitmap;

    public int Width => _width;
    public int Height => _height;
    public long PublishedFrameCount => Interlocked.Read(ref _publishedFrames);

    public Span<int> Pixels => _pixels.AsSpan(0, _width * _height);

    public void Resize(int width, int height)
    {
        lock (_lock)
        {
            _width = width;
            _height = height;
            if (_pixels.Length < width * height)
                _pixels = new int[width * height];
            Array.Fill(_pixels, unchecked((int)0xFF0B1114), 0, width * height);
        }
    }

    public void Begin() => Monitor.Enter(_lock);

    public void Changed(int x, int y, int w, int h) { }

    public void End(bool publish)
    {
        int w = _width, h = _height;
        int[]? snapshot = null;
        if (publish && w > 0 && h > 0)
        {
            snapshot = new int[w * h];
            Array.Copy(_pixels, snapshot, w * h);
        }
        Monitor.Exit(_lock);

        if (snapshot != null)
        {
            Interlocked.Increment(ref _publishedFrames);
            Dispatcher.UIThread.Post(() =>
            {
                if (_uiBitmap == null || _uiBitmap.PixelSize.Width != w || _uiBitmap.PixelSize.Height != h)
                {
                    _uiBitmap?.Dispose();
                    _uiBitmap = new WriteableBitmap(new PixelSize(w, h), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
                }
                using (var fb = _uiBitmap.Lock())
                {
                    int rowBytes = w * 4;
                    if (fb.RowBytes == rowBytes)
                    {
                        Marshal.Copy(snapshot, 0, fb.Address, snapshot.Length);
                    }
                    else
                    {
                        for (int r = 0; r < h; r++)
                            Marshal.Copy(snapshot, r * w, fb.Address + r * fb.RowBytes, w);
                    }
                }
                onPublishUi(_uiBitmap);
            });
        }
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

public sealed class VncTabHost : SessionHostBase
{
    private readonly RdpSyncWorkspace _workspace;
    private readonly VncProfile _profile;
    private readonly AvaloniaRfbSurface _surface;

    private readonly TextBlock _telemetryText;
    private readonly ComboBox _scaleCombo;
    private readonly ComboBox _qualityCombo;
    private readonly CheckBox _remoteResizeCheck;
    private readonly CheckBox _clipboardCheck;
    private readonly Border _viewportHost;
    private readonly Image _displayImage;
    private readonly TextBlock _overlayMessage;

    private readonly Dictionary<Key, int> _heldKeys = new();
    private CancellationTokenSource? _sessionCts;
    private VncClient? _activeClient;
    private int _pointerButtons;
    private string _scaleMode;
    private string _qualityPreset;
    private bool _remoteResizeEnabled;
    private bool _clipboardEnabled;

    public Func<VncPinRequired, CancellationToken, Task<bool>>? TlsPinReviewer { get; set; }
    public AvaloniaRfbSurface FramebufferSurface => _surface;
    public override string ProtocolBadge => "VNC";

    public VncTabHost(RdpSyncWorkspace workspace, VncProfile profile)
    {
        _workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
        _profile = profile ?? throw new ArgumentNullException(nameof(profile));

        TabTitle = profile.Name;
        _scaleMode = profile.ScaleMode;
        _qualityPreset = profile.QualityPreset;
        _remoteResizeEnabled = VncDisplay.DefaultEnabled(profile.TargetOs) && !profile.ViewOnly;
        _clipboardEnabled = profile.ClipboardSync;

        _displayImage = new Image
        {
            Stretch = _scaleMode == "original" ? Stretch.None : (_scaleMode == "fill" ? Stretch.Fill : Stretch.Uniform),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };

        _overlayMessage = new TextBlock
        {
            Text = "正在连接 VNC 远程桌面…",
            FontSize = 13.5,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            Margin = new Thickness(24),
        };
        _overlayMessage[!TextBlock.ForegroundProperty] = this.GetResourceObservable("AppSecondaryTextBrush").ToBinding();

        _surface = new AvaloniaRfbSurface(bmp =>
        {
            if (!ReferenceEquals(_displayImage.Source, bmp))
                _displayImage.Source = bmp;
            _overlayMessage.IsVisible = false;
            _displayImage.InvalidateVisual();
        });

        _telemetryText = new TextBlock
        {
            Text = $"{profile.Address} · 准备连接",
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        _telemetryText[!TextBlock.ForegroundProperty] = this.GetResourceObservable("AppSecondaryTextBrush").ToBinding();

        _scaleCombo = new ComboBox
        {
            ItemsSource = new[] { "适应窗口", "铺满画面", "1:1 原尺寸" },
            SelectedIndex = _scaleMode == "fill" ? 1 : (_scaleMode == "original" ? 2 : 0),
            Width = 112,
            FontSize = 12,
        };
        _scaleCombo.SelectionChanged += (_, _) =>
        {
            _scaleMode = _scaleCombo.SelectedIndex switch { 1 => "fill", 2 => "original", _ => "fit" };
            _displayImage.Stretch = _scaleMode == "original" ? Stretch.None : (_scaleMode == "fill" ? Stretch.Fill : Stretch.Uniform);
        };

        _qualityCombo = new ComboBox
        {
            ItemsSource = new[] { "画质：自动", "画质：高清", "画质：均衡", "画质：省流" },
            SelectedIndex = _qualityPreset switch { "high" => 1, "balanced" => 2, "low" => 3, _ => 0 },
            Width = 116,
            FontSize = 12,
        };
        _qualityCombo.SelectionChanged += (_, _) =>
        {
            _qualityPreset = _qualityCombo.SelectedIndex switch { 1 => "high", 2 => "balanced", 3 => "low", _ => "auto" };
            var client = _activeClient;
            if (client != null)
                Task.Run(() => { try { client.SetQualityPreset(_qualityPreset); } catch { } });
        };

        _remoteResizeCheck = new CheckBox
        {
            Content = "动态分辨率",
            IsChecked = _remoteResizeEnabled,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _remoteResizeCheck.IsCheckedChanged += (_, _) =>
        {
            _remoteResizeEnabled = _remoteResizeCheck.IsChecked == true;
            PushViewportSizeToServer();
        };

        _clipboardCheck = new CheckBox
        {
            Content = "剪贴板",
            IsChecked = _clipboardEnabled,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _clipboardCheck.IsCheckedChanged += (_, _) =>
        {
            _clipboardEnabled = _clipboardCheck.IsChecked == true;
            if (_activeClient != null)
                _activeClient.ClipboardSync = _clipboardEnabled;
        };

        var toolbarRight = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
        };
        toolbarRight.Children.Add(_scaleCombo);
        toolbarRight.Children.Add(_qualityCombo);
        toolbarRight.Children.Add(_remoteResizeCheck);
        toolbarRight.Children.Add(_clipboardCheck);
        toolbarRight.Children.Add(MakeToolbarButton("发送剪贴板", async () => await PushLocalClipboardAsync()));
        toolbarRight.Children.Add(MakeToolbarButton("Ctrl+Alt+Del", SendCtrlAltDel));

        if (_profile.Tunneled)
            toolbarRight.Children.Add(MakeToolbarButton("⇄ SFTP", OpenLinkedSftpTab));

        toolbarRight.Children.Add(MakeToolbarButton("重连", ReconnectSession));
        toolbarRight.Children.Add(MakeToolbarButton("全屏", () => RequestToggleFullscreen?.Invoke()));

        var toolbarGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        toolbarGrid.Children.Add(_telemetryText);
        Grid.SetColumn(toolbarRight, 1);
        toolbarGrid.Children.Add(toolbarRight);

        var toolbarBorder = new Border
        {
            Padding = new Thickness(12, 6),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = toolbarGrid,
        };
        toolbarBorder[!Border.BackgroundProperty] = this.GetResourceObservable("AppTopBarBrush").ToBinding();
        toolbarBorder[!Border.BorderBrushProperty] = this.GetResourceObservable("AppBorderBrush").ToBinding();

        _viewportHost = new Border
        {
            Background = new SolidColorBrush(Color.Parse("#FF090E11")),
            Focusable = true,
            ClipToBounds = true,
            Child = new Grid
            {
                Children =
                {
                    _displayImage,
                    _overlayMessage,
                },
            },
        };

        _viewportHost.PointerPressed += OnViewportPointerPressed;
        _viewportHost.PointerReleased += OnViewportPointerReleased;
        _viewportHost.PointerMoved += OnViewportPointerMoved;
        _viewportHost.PointerWheelChanged += OnViewportPointerWheel;
        _viewportHost.KeyDown += OnViewportKeyDown;
        _viewportHost.KeyUp += OnViewportKeyUp;
        _viewportHost.SizeChanged += (_, _) => PushViewportSizeToServer();

        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
        root.Children.Add(toolbarBorder);
        Grid.SetRow(_viewportHost, 1);
        root.Children.Add(_viewportHost);

        Content = root;
    }

    private Button MakeToolbarButton(string text, Action onClick)
    {
        var b = new Button
        {
            Content = text,
            Padding = new Thickness(9, 4),
            FontSize = 12,
            CornerRadius = new CornerRadius(6),
            Focusable = false,
        };
        b.Classes.Add("cardBtn");
        b.Click += (_, _) =>
        {
            onClick();
            _viewportHost.Focus();
        };
        return b;
    }

    public override void FocusSessionSurface() => _viewportHost.Focus();

    public override Action? GetSendCtrlAltDelAction() => _profile.ViewOnly ? null : SendCtrlAltDel;

    public override IReadOnlyList<(string Label, Action Action)> GetExtraOrbActions()
    {
        var actions = new List<(string Label, Action Action)>
        {
            ("画质：自动适配", () => SetQualityFromOrb(0)),
            ("画质：高清模式", () => SetQualityFromOrb(1)),
            ("画质：省流模式", () => SetQualityFromOrb(3)),
        };
        if (_profile.Tunneled)
            actions.Add(("打开跳板机 SFTP", OpenLinkedSftpTab));
        return actions;
    }

    private void SetQualityFromOrb(int index) =>
        Dispatcher.UIThread.Post(() => _qualityCombo.SelectedIndex = index);

    private void OpenLinkedSftpTab()
    {
        if (!_profile.Tunneled || string.IsNullOrEmpty(_profile.SshProfileId)) return;
        var jump = _workspace.CreateLocalSshCoordinator().ReadLocalMetadata()
            .FirstOrDefault(x => x.Id == _profile.SshProfileId);
        if (jump != null)
            RequestOpenSftpTab?.Invoke(jump);
    }

    public void SendCtrlAltDel()
    {
        var client = _activeClient;
        if (client != null && !_profile.ViewOnly)
            Task.Run(() => { try { client.SendCtrlAltDel(); } catch { } });
    }

    public void SendKeySymTap(int keySym)
    {
        var client = _activeClient;
        if (client == null || _profile.ViewOnly) return;
        Task.Run(() =>
        {
            try
            {
                client.Key(keySym, true);
                client.Key(keySym, false);
            }
            catch { }
        });
    }

    public override void StartSession()
    {
        CloseSession();
        var cts = new CancellationTokenSource();
        _sessionCts = cts;
        ConnectionState = SessionConnectionState.Connecting;
        StatusText = "正在连接…";
        _overlayMessage.Text = $"正在连接 VNC 远程桌面 ({_profile.Address})…";
        _overlayMessage.IsVisible = true;

        _ = Task.Run(() => RunWorkerLoopAsync(cts.Token));
    }

    public override void ReconnectSession() => StartSession();

    public override void CloseSession()
    {
        var cts = Interlocked.Exchange(ref _sessionCts, null);
        if (cts != null)
        {
            try { cts.Cancel(); } catch { }
            cts.Dispose();
        }
        var client = Interlocked.Exchange(ref _activeClient, null);
        client?.Dispose();
        _heldKeys.Clear();
        _pointerButtons = 0;
        ConnectionState = SessionConnectionState.Closed;
        StatusText = "已断开";
    }

    private async Task RunWorkerLoopAsync(CancellationToken ct)
    {
        var recovery = new VncRecovery();
        var pins = new VncCertificatePins(_workspace.Paths.VncDir, _profile);

        while (!ct.IsCancellationRequested)
        {
            NativeSshSession? tunnelSession = null;
            VncClient? client = null;
            try
            {
                var vncState = _workspace.VncStore.Read();
                vncState.Passwords.TryGetValue(_profile.Id, out var savedPw);
                var login = new VncLogin(_profile.Username, savedPw);

                client = new VncClient(
                    _profile,
                    login,
                    pins,
                    _surface,
                    onFrame: stats =>
                    {
                        if (stats.HasFrame)
                            recovery.Delivered();
                        Dispatcher.UIThread.Post(() =>
                        {
                            ConnectionState = SessionConnectionState.Connected;
                            StatusText = $"{stats.Width}×{stats.Height}";
                            _telemetryText.Text = stats.ToString();
                        });
                    },
                    onClipboard: remoteText =>
                    {
                        Dispatcher.UIThread.Post(async () =>
                        {
                            try
                            {
                                var top = TopLevel.GetTopLevel(this);
                                if (top?.Clipboard != null)
                                    await top.Clipboard.SetTextAsync(remoteText);
                            }
                            catch { }
                        });
                    },
                    imageDecoder: DecodeCompressedSubrect);

                _activeClient = client;

                if (_profile.Tunneled)
                {
                    var sshCoord = _workspace.CreateLocalSshCoordinator();
                    var jump = sshCoord.ReadLocalMetadata().FirstOrDefault(x => x.Id == _profile.SshProfileId)
                        ?? throw new InvalidDataException("未找到该 VNC 卡片关联的 SSH 跳板主机。");
                    var endpoint = SshEndpoint.Parse(jump.Host, jump.Port);
                    var hostPins = new SshLocalHostPins(_workspace.Paths.SshPinsDir, _workspace.Protector);
                    var trust = new SshTrustCoordinator(hostPins);
                    var reviewer = HostKeyReviewer ?? ((_, _) => Task.FromResult<string?>(null));

                    tunnelSession = await trust.ConnectAfterTrustAsync(
                        endpoint,
                        reviewer,
                        async (pin, token) =>
                        {
                            var credStore = new SshDeviceCredentials(_workspace.Paths.SshDir, sshCoord.Scope, jump, _workspace.Protector);
                            if (!credStore.Exists)
                                throw new InvalidOperationException($"SSH 跳板主机“{jump.Name}”尚未保存密码或私钥。");
                            using var sshLogin = credStore.Load(pin);
                            if (sshLogin.Key != null)
                            {
                                using var ms = new MemoryStream(sshLogin.Key, writable: false);
                                return await NativeSshSession.ConnectKeyAsync(endpoint.Host, endpoint.Port, jump.Username, ms, sshLogin.Passphrase, pin, token);
                            }
                            return await NativeSshSession.ConnectPasswordAsync(endpoint.Host, endpoint.Port, jump.Username, sshLogin.Password, pin, token);
                        },
                        ct).ConfigureAwait(false);

                    using var forward = tunnelSession.OpenLocalPortForward(_profile.Host, _profile.Port);
                    PushViewportSizeToServer();
                    client.Run("127.0.0.1", checked((int)forward.BoundPort), ct);
                }
                else
                {
                    PushViewportSizeToServer();
                    client.Run(_profile.Host, _profile.Port, ct);
                }
                break;
            }
            catch (VncPinRequired pinPrompt) when (!ct.IsCancellationRequested && TlsPinReviewer != null)
            {
                var approved = await TlsPinReviewer(pinPrompt, ct).ConfigureAwait(false);
                if (approved)
                {
                    pins.Approve(pinPrompt);
                    continue;
                }
                ReportFault("用户拒绝了 VNC TLS 证书指纹，连接已终止。");
                break;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                if (client?.DeliveredFrame == true)
                    recovery.Delivered();

                var retry = recovery.Next(ex, ct.IsCancellationRequested);
                if (retry != null)
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        ConnectionState = SessionConnectionState.Reconnecting;
                        StatusText = $"重连中 ({retry.Attempt})";
                        _overlayMessage.Text = $"连接中断，{retry.Seconds} 秒后尝试第 {retry.Attempt} 次自动重连…";
                        _overlayMessage.IsVisible = true;
                    });
                    try { await Task.Delay(TimeSpan.FromSeconds(retry.Seconds), ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                    continue;
                }

                ReportFault($"VNC 会话已断开：{ex.Message}");
                break;
            }
            finally
            {
                Interlocked.CompareExchange(ref _activeClient, null, client);
                client?.Dispose();
                tunnelSession?.Dispose();
            }
        }
    }

    private void ReportFault(string message)
    {
        _workspace.Logger.Warn("VNC", message);
        Dispatcher.UIThread.Post(() =>
        {
            ConnectionState = SessionConnectionState.Faulted;
            StatusText = "连接失败";
            _telemetryText.Text = message;
            _overlayMessage.Text = message;
            _overlayMessage.IsVisible = true;
        });
    }

    private unsafe void DecodeCompressedSubrect(byte[] encodedBytes, bool isPng, int width, int height, Span<int> destBgra, int destStride)
    {
        using var ms = new MemoryStream(encodedBytes, writable: false);
        using var bmp = new Bitmap(ms);
        RfbWire.Require(bmp.PixelSize.Width == width && bmp.PixelSize.Height == height);
        var temp = new int[width * height];
        fixed (int* ptr = temp)
        {
            bmp.CopyPixels(new PixelRect(0, 0, width, height), (IntPtr)ptr, temp.Length * 4, width * 4);
        }
        for (int r = 0; r < height; r++)
        {
            temp.AsSpan(r * width, width).CopyTo(destBgra.Slice(r * destStride, width));
        }
    }

    private void PushViewportSizeToServer()
    {
        var client = _activeClient;
        if (client == null) return;
        int vw = (int)Math.Round(_viewportHost.Bounds.Width);
        int vh = (int)Math.Round(_viewportHost.Bounds.Height);
        if (vw > 160 && vh > 120)
        {
            Task.Run(() => { try { client.SetViewport(vw, vh, _remoteResizeEnabled); } catch { } });
        }
    }

    private async Task PushLocalClipboardAsync()
    {
        var client = _activeClient;
        if (client == null || _profile.ViewOnly) return;
        var top = TopLevel.GetTopLevel(this);
        if (top?.Clipboard == null) return;
        var text = await top.Clipboard.GetTextAsync();
        if (!string.IsNullOrEmpty(text))
            _ = Task.Run(() => { try { client.SendClipboard(text); } catch { } });
    }

    private bool TryMapPointerToRemote(PointerEventArgs e, out int rx, out int ry)
    {
        rx = 0;
        ry = 0;
        int fw = _surface.Width, fh = _surface.Height;
        if (fw <= 0 || fh <= 0) return false;

        var imgBounds = _displayImage.Bounds;
        if (imgBounds.Width <= 1 || imgBounds.Height <= 1) return false;

        var pt = e.GetPosition(_displayImage);
        double u = pt.X / imgBounds.Width;
        double v = pt.Y / imgBounds.Height;
        if (_pointerButtons == 0 && (u < 0 || v < 0 || u > 1 || v > 1))
            return false;

        rx = Math.Clamp((int)(u * fw), 0, fw - 1);
        ry = Math.Clamp((int)(v * fh), 0, fh - 1);
        return true;
    }

    private void OnViewportPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        _viewportHost.Focus();
        if (_profile.ViewOnly || _activeClient == null) return;
        if (!TryMapPointerToRemote(e, out int rx, out int ry)) return;

        var props = e.GetCurrentPoint(_viewportHost).Properties;
        int mask = 0;
        if (props.IsLeftButtonPressed) mask |= 1;
        if (props.IsMiddleButtonPressed) mask |= 2;
        if (props.IsRightButtonPressed) mask |= 4;
        _pointerButtons = mask;
        e.Pointer.Capture(_viewportHost);

        var client = _activeClient;
        Task.Run(() => { try { client?.Pointer(rx, ry, mask); } catch { } });
        e.Handled = true;
    }

    private void OnViewportPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_profile.ViewOnly || _activeClient == null) return;
        var props = e.GetCurrentPoint(_viewportHost).Properties;
        int mask = 0;
        if (props.IsLeftButtonPressed) mask |= 1;
        if (props.IsMiddleButtonPressed) mask |= 2;
        if (props.IsRightButtonPressed) mask |= 4;
        _pointerButtons = mask;
        if (mask == 0)
            e.Pointer.Capture(null);

        if (TryMapPointerToRemote(e, out int rx, out int ry))
        {
            var client = _activeClient;
            Task.Run(() => { try { client?.Pointer(rx, ry, mask); } catch { } });
        }
        e.Handled = true;
    }

    private void OnViewportPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_profile.ViewOnly || _activeClient == null) return;
        if (!TryMapPointerToRemote(e, out int rx, out int ry)) return;
        int mask = _pointerButtons;
        var client = _activeClient;
        Task.Run(() => { try { client?.Pointer(rx, ry, mask); } catch { } });
    }

    private void OnViewportPointerWheel(object? sender, PointerWheelEventArgs e)
    {
        if (_profile.ViewOnly || _activeClient == null) return;
        if (!TryMapPointerToRemote(e, out int rx, out int ry)) return;
        int held = _pointerButtons;
        int wheelBit = e.Delta.Y > 0 ? 8 : (e.Delta.Y < 0 ? 16 : (e.Delta.X > 0 ? 32 : 64));
        var client = _activeClient;
        Task.Run(() =>
        {
            try
            {
                client?.Pointer(rx, ry, held | wheelBit);
                client?.Pointer(rx, ry, held);
            }
            catch { }
        });
        e.Handled = true;
    }

    private void OnViewportKeyDown(object? sender, KeyEventArgs e)
    {
        if (_profile.ViewOnly || _activeClient == null) return;
        int sym = AvaloniaVncKeyMapper.ToKeySym(e.Key, e.KeyModifiers, _profile.TargetOs == "macos");
        if (sym == 0) return;

        _heldKeys[e.Key] = sym;
        var client = _activeClient;
        Task.Run(() => { try { client?.Key(sym, true); } catch { } });
        e.Handled = true;
    }

    private void OnViewportKeyUp(object? sender, KeyEventArgs e)
    {
        if (!_heldKeys.Remove(e.Key, out var sym)) return;
        var client = _activeClient;
        Task.Run(() => { try { client?.Key(sym, false); } catch { } });
        e.Handled = true;
    }
}

// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Authentication;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using _1RM.Model.Protocol;
using _1RM.Model.Protocol.Base;
using _1RM.Service;
using _1RM.Service.Vnc;
using _1RM.View.Vnc;

namespace _1RM.View.Host.ProtocolHosts;

public sealed class VncProtocolAdapter : ProtocolBase
{
    private readonly string _address = "";
    internal VNC? Legacy { get; }

    // Reflection-based protocol discovery skips adapters without a protocol name.
    public VncProtocolAdapter() : base("", "1", "VNC") { }

    internal VncProtocolAdapter(VncProfile row, VNC? legacy = null) : base("VNC", "1", "VNC")
    {
        Id = row.Id;
        DisplayName = row.Name;
        _address = row.Address;
        Legacy = legacy;
    }

    public override bool IsOnlyOneInstance() => false;
    public override ProtocolBase? CreateFromJsonString(string jsonString) => null;
    protected override string GetSubTitle() => _address;
    public override double GetListOrder() => 999;
}

public sealed partial class VncTabHost : HostBase, IDisposable
{
    private sealed class Attempt : IDisposable
    {
        internal readonly CancellationTokenSource Stop = new();
        internal readonly Channel<Action<VncClient>> Input = Channel.CreateBounded<Action<VncClient>>(
            new BoundedChannelOptions(512) { SingleReader = true, SingleWriter = true });
        public void Dispose()
        {
            Input.Writer.TryComplete();
            Stop.Dispose();
        }
    }

    private readonly VncCertificatePins _pins;
    private Attempt? _current;
    private string _username;
    private string? _password;
    private bool _alternateIds, _disposed;
    private bool _viewOnly, _sync;
    private string _scale;
    private VncStats? _stats;
    private readonly Canvas _canvas = new() { ClipToBounds = true, Background = Brushes.Transparent };
    private readonly Image _screen = new() { Stretch = Stretch.Fill, SnapsToDevicePixels = true };
    private readonly StackPanel _notice = new() { MaxWidth = 450, Margin = new Thickness(22) };
    private readonly Border _overlay = new();
    private readonly Border _toolbar = new();
    private readonly DispatcherTimer _hide = new() { Interval = TimeSpan.FromSeconds(2.5) };
    private readonly DispatcherTimer _clipboard = new() { Interval = TimeSpan.FromMilliseconds(450) };
    public VncProfile Profile { get; }
    internal WriteableBitmap? Frame => _screen.Source as WriteableBitmap;
    internal VncStats? Diagnostics => _stats;

    internal VncTabHost(VncProfile profile, string? password = null, VNC? legacy = null)
        : base(new VncProtocolAdapter(profile, legacy), canFullScreen: true)
    {
        profile.Validate();
        Profile = profile;
        _username = profile.Username;
        _password = password;
        _pins = new VncCertificatePins(VncSessionLauncher.Root, profile);
        _viewOnly = profile.ViewOnly;
        _sync = profile.ClipboardSync;
        _scale = profile.ScaleMode;
        Focusable = true;
        FocusVisualStyle = null;
        Background = new SolidColorBrush(Color.FromRgb(9, 13, 18));
        var root = new Grid { ClipToBounds = true, Background = Background };
        Content = root;
        RenderOptions.SetBitmapScalingMode(_screen, BitmapScalingMode.Linear);
        _canvas.Children.Add(_screen);
        root.Children.Add(_canvas);
        ConnectInput(root);
        _overlay.Child = new ScrollViewer { Content = _notice, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        _overlay.Background = new SolidColorBrush(Color.FromArgb(246, 17, 25, 37));
        _overlay.CornerRadius = new CornerRadius(16);
        _overlay.HorizontalAlignment = HorizontalAlignment.Center;
        _overlay.VerticalAlignment = VerticalAlignment.Center;
        root.Children.Add(_overlay);
        root.Children.Add(_toolbar);
        BuildToolbar();
        _hide.Tick += (_, _) =>
        {
            if (_toolbar.IsMouseOver) return;
            _hide.Stop();
            _toolbar.Visibility = Visibility.Collapsed;
        };
        root.PreviewMouseMove += (_, e) =>
        {
            if (e.GetPosition(root).X >= root.ActualWidth - 16 || _toolbar.IsMouseOver) RevealToolbar();
        };
        _clipboard.Tick += (_, _) => WatchClipboard();
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) _sequence = ClipboardSequence();
            else ReleaseInput();
        };
        _canvas.SizeChanged += (_, _) => UpdateGeometry();
        Status = ProtocolHostStatus.Initialized;
    }

    public override ProtocolHostType GetProtocolHostType() => ProtocolHostType.Native;
    public override IntPtr GetHostHwnd() => IntPtr.Zero;
    public override void FocusOnMe()
    {
        if (IsVisible && Status == ProtocolHostStatus.Connected) Keyboard.Focus(_imeEditor);
    }

    public override void Conn()
    {
        if (_disposed || _current != null) return;
        var owner = ParentWindow ?? Window.GetWindow(this) ?? Application.Current.MainWindow;
        if (owner != null) _ = ConnectAsync(owner);
    }

    public override void ReConn()
    {
        if (_disposed) return;
        StopSession();
        Conn();
    }

    public override void Close()
    {
        Dispose();
        base.Close();
    }

    public void Dispose()
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.InvokeAsync(Dispose); return; }
        if (_disposed) return;
        _disposed = true;
        StopSession();
        _hide.Stop();
        DetachWindow();
        _password = null;
        _notice.Children.Clear();
    }

    private void StopSession()
    {
        var attempt = _current;
        _current = null;
        attempt?.Stop.Cancel();
        _clipboard.Stop();
        ReleaseInput();
        _screen.Source = null;
        _stats = null;
        Status = ProtocolHostStatus.Disconnected;
    }

    private void Enqueue(Action<VncClient> action)
    {
        if (_current is not { } attempt || Status != ProtocolHostStatus.Connected) return;
        if (!attempt.Input.Writer.TryWrite(action))
        {
            // Losing a key-up or button-up would leave the server in a stuck state.
            StopSession();
            ShowFailure(new IOException("输入队列已满，连接已断开。"));
        }
    }

    private async Task ConnectAsync(Window owner)
    {
        using var attempt = new Attempt();
        _current = attempt;
        var ct = attempt.Stop.Token;
        Status = ProtocolHostStatus.Connecting;
        Notice("正在连接 " + Profile.Name, Profile.Tunneled ? "SSH 隧道 · " + Profile.Address : "TCP · " + Profile.Address);
        AddAction(_notice, "取消", () => { StopSession(); ShowFailure(new OperationCanceledException()); });
        var surface = new VncBitmapSurface(Dispatcher, bitmap =>
        {
            if (_current != attempt) return;
            _screen.Source = bitmap;
            ResetZoom();
        });
        var login = new VncLogin(_username, _password, _alternateIds);
        using var client = new VncClient(Profile, login, _pins, surface,
            stats => Dispatcher.InvokeAsync(() =>
            {
                if (_current != attempt) return;
                _stats = stats;
                if (Status == ProtocolHostStatus.Connected) return;
                Status = ProtocolHostStatus.Connected;
                _notice.Children.Clear();
                _overlay.Visibility = Visibility.Collapsed;
                _sequence = ClipboardSequence();
                _clipboard.Start();
                RevealToolbar();
                FocusOnMe();
            }), text => Dispatcher.InvokeAsync(() =>
            {
                if (_current == attempt && _sync && Active) ReceiveClipboard(text);
            }))
            { ViewOnly = _viewOnly, ClipboardSync = _sync };

        // All writes are ordered on a worker. A stalled socket must never block the Dispatcher.
        var sender = Task.Run(async () =>
        {
            try
            {
                await foreach (var input in attempt.Input.Reader.ReadAllAsync(ct))
                {
                    ct.ThrowIfCancellationRequested();
                    input(client);
                }
            }
            catch (Exception) when (ct.IsCancellationRequested) { }
            catch (Exception) { client.Dispose(); }
        });
        Exception failure;
        try
        {
            await Task.Run(() => VncTransport.RunAsync(owner, Profile, client, ct), ct);
            failure = new EndOfStreamException();
        }
        catch (Exception ex) { failure = ex; }
        finally
        {
            attempt.Stop.Cancel();
            attempt.Input.Writer.TryComplete();
            await sender;
        }
        if (_current != attempt) return;
        StopSession();
        ShowFailure(failure);
    }

    private void Notice(string headline, string detail)
    {
        _toolbar.Visibility = Visibility.Collapsed;
        _notice.Children.Clear();
        _notice.Children.Add(new TextBlock
        {
            Text = headline, FontSize = 18, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap,
            Foreground = Brushes.White
        });
        _notice.Children.Add(new TextBlock
        {
            Text = detail, Foreground = Brushes.LightSteelBlue, TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 10, 0, 12), LineHeight = 21,
        });
        _overlay.Visibility = Visibility.Visible;
    }

    private void ShowFailure(Exception failure)
    {
        if (failure is VncPinRequired prompt)
        {
            var changed = prompt.Previous != null;
            Notice(changed ? "警告 · VNC 证书已变更" : "首次连接 · 请核对 VNC 证书",
                Profile.Address + "\nSHA-256\n" + prompt.Presented +
                (changed ? "\n原证书\n" + prompt.Previous : "") +
                "\n请通过可信渠道独立核对指纹，无法确认时请取消连接。");
            AddAction(_notice, "取消连接", () => ShowFailure(new OperationCanceledException()));
            AddAction(_notice, changed ? "已核对，替换证书并重连" : "已核对，信任证书并重连", () =>
            {
                try { _pins.Approve(prompt); ReConn(); }
                catch (Exception ex) { ShowFailure(ex); }
            });
            return;
        }
        if (failure is VncLoginRequired required)
        {
            Notice("VNC 登录", Profile.Address + (required.UsernameRequired ? "\n输入系统用户名和密码，仅用于本次会话。" : "\n请输入 VNC 密码，仅用于本次会话。"));
            var user = new TextBox { Text = _username, MaxLength = 128, Padding = new Thickness(8) };
            if (required.UsernameRequired) _notice.Children.Add(user);
            var password = new PasswordBox { MaxLength = 4096, Padding = new Thickness(8), Margin = new Thickness(0, 6, 0, 6) };
            _notice.Children.Add(password);
            var submit = AddAction(_notice, "登录", () =>
            {
                if (required.UsernameRequired && string.IsNullOrWhiteSpace(user.Text)) { user.Focus(); return; }
                _username = user.Text.Trim();
                _password = password.Password;
                password.Clear();
                ReConn();
            });
            submit.IsEnabled = false;
            password.PasswordChanged += (_, _) =>
                submit.IsEnabled = System.Text.Encoding.UTF8.GetByteCount(password.Password) is >= 1 and <= 4096;
            submit.IsDefault = true;
            if (required.UsernameRequired && user.Text.Length == 0) user.Focus(); else password.Focus();
        }
        else
        {
            var detail = failure switch
            {
                OperationCanceledException => "连接已取消或超时。",
                EndOfStreamException => "服务器已关闭连接。",
                _ => failure.Message,
            };
            Notice("VNC 已断开", detail);
            AddAction(_notice, "重新连接", ReConn);
            if (failure is AuthenticationException)
                AddAction(_notice, "重新输入凭据", () => { _password = null; ReConn(); });
        }
        var alternate = new CheckBox
        {
            Content = "兼容旧版 VeNCrypt 子类型编号", IsChecked = _alternateIds,
            Foreground = Brushes.LightSteelBlue, Margin = new Thickness(2, 10, 2, 0),
            ToolTip = "仅用于明确要求另一套编号的服务器。仍须验证 TLS 服务端证书。"
        };
        alternate.Click += (_, _) => _alternateIds = alternate.IsChecked == true;
        _notice.Children.Add(alternate);
    }

    private static Button AddAction(Panel panel, string title, Action action)
    {
        var button = new Button
        {
            Content = title, Padding = new Thickness(10, 6, 10, 6), MinHeight = 32,
            Background = new SolidColorBrush(Color.FromArgb(190, 40, 56, 76)),
            Foreground = Brushes.White, BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand, Margin = new Thickness(2, 2, 2, 2), Focusable = false,
        };
        button.Click += (_, _) => action();
        panel.Children.Add(button);
        return button;
    }

    private void RevealToolbar()
    {
        if (_disposed || Status != ProtocolHostStatus.Connected) return;
        _toolbar.Visibility = Visibility.Visible;
        _hide.Stop();
        _hide.Start();
    }

    private void BuildToolbar()
    {
        var items = new StackPanel();
        _toolbar.HorizontalAlignment = HorizontalAlignment.Right;
        _toolbar.VerticalAlignment = VerticalAlignment.Center;
        _toolbar.Background = new SolidColorBrush(Color.FromArgb(229, 16, 24, 34));
        _toolbar.BorderBrush = new SolidColorBrush(Color.FromArgb(64, 180, 215, 250));
        _toolbar.BorderThickness = new Thickness(1);
        _toolbar.CornerRadius = new CornerRadius(15);
        _toolbar.Margin = new Thickness(8);
        _toolbar.Padding = new Thickness(5);
        _toolbar.Visibility = Visibility.Collapsed;
        _toolbar.Child = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = items, Focusable = false
        };
        void Tool(string name, Action action) => AddAction(items, name, () => { action(); FocusOnMe(); });
        string scale = _scale switch { "fit" => "适应", "fill" => "铺满", _ => "1:1" };
        Tool("缩放 · " + scale, () =>
        {
            _scale = _scale switch { "fit" => "fill", "fill" => "original", _ => "fit" };
            ResetZoom();
            RefreshToolbar();
        });
        Tool(_panning ? "退出平移" : "拖动平移", () => { _panning = !_panning; UpdateGeometry(); RefreshToolbar(); });
        Tool(_viewOnly ? "只读 · 开" : "只读 · 关", () =>
        {
            ReleaseInput();
            bool value = _viewOnly = !_viewOnly;
            Enqueue(c => c.ViewOnly = value);
            RefreshToolbar();
        });
        Tool(_sync ? "剪贴板 · 开" : "剪贴板 · 关", () =>
        {
            bool value = _sync = !_sync;
            _sequence = ClipboardSequence();
            Enqueue(c => c.ClipboardSync = value);
            RefreshToolbar();
        });
        if (!_viewOnly)
        {
            Tool("发送剪贴板", () => SendClipboard(false));
            foreach (var (title, action) in Shortcuts()) Tool(title, action);
        }
        Tool(ParentWindow is FullScreenWindowView ? "退出全屏" : "进入全屏", () =>
        {
            var svc = IoC.Get<SessionControlService>();
            if (ParentWindow is FullScreenWindowView) svc.MoveSessionToTabWindow(ConnectionId);
            else svc.MoveSessionToFullScreen(ConnectionId);
        });
        Tool("连接信息", () => MessageBox.Show(Window.GetWindow(this),
            $"{Profile.Name} · {(Profile.Tunneled ? "SSH 隧道" : "TCP")}\n{Profile.Address}\n{_stats}\n\nCtrl + 滚轮缩放，Shift + 滚轮横向滚动。\n指针移到右边缘可唤出工具栏。",
            "VNC", MessageBoxButton.OK, MessageBoxImage.Information));
        Tool("重新连接", ReConn);
    }

    private void RefreshToolbar()
    {
        BuildToolbar();
        RevealToolbar();
    }

    internal IReadOnlyList<(string Label, Action Action)> Shortcuts()
    {
        if (_viewOnly) return [];
        void Chord(params int[] keys) => Enqueue(c => c.Chord(keys));
        return Profile.TargetOs switch
        {
            "ios" => [
                ("Home", () => Click(4)), ("电源 / 锁屏", () => Click(2)), ("粘贴", () => SendClipboard(true))
            ],
            "macos" => [
                ("⌘ Cmd", () => Chord(VncKeys.Meta)), ("⌥ Option", () => Chord(VncKeys.Alt)),
                ("⌃ Ctrl", () => Chord(VncKeys.Ctrl)), ("⌘ C", () => Chord(VncKeys.Meta, 'c')),
                ("⌘ V", () => Chord(VncKeys.Meta, 'v')), ("⌘ Space", () => Chord(VncKeys.Meta, ' '))
            ],
            _ => [
                ("Ctrl+Alt+Del", SendCtrlAltDel), ("Win / Super", () => Chord(VncKeys.Super)), ("Esc", () => Chord(VncKeys.Esc)),
                ("Tab", () => Chord(VncKeys.Tab)), ("Ctrl+C", () => Chord(VncKeys.Ctrl, 'c')), ("Ctrl+V", () => Chord(VncKeys.Ctrl, 'v'))
            ]
        };
    }

    internal void SendCtrlAltDel() => Enqueue(c => c.Chord(VncKeys.Ctrl, VncKeys.Alt, VncKeys.Delete));
}

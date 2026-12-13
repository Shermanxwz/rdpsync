// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using _1RM.Service;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace _1RM.View.Host.ProtocolHosts;

internal sealed class WebView2SshTerminalRenderer : ISshTerminalRenderer, IDisposable
{
    private readonly WebView2 _browser = new();
    private readonly Grid _root = new();
    private readonly TextBlock _badge;
    private readonly TextBlock _status = new()
    {
        FontSize = 12,
        VerticalAlignment = VerticalAlignment.Center,
        TextTrimming = TextTrimming.CharacterEllipsis,
        Visibility = Visibility.Collapsed,
    };
    private readonly Button _btnSftp;
    private readonly Button _btnFullscreen;
    private readonly SshTerminalWebBridge _bridge = new();
    private readonly SshTerminalBrowserPolicy _policy = new();
    private readonly SshTerminalEmbeddedAssets _assets;
    private readonly TaskCompletionSource<bool> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CoreWebView2? _core;
    private bool _failed;
    private bool _disposed;
    private int _fontSize = 14;
    private Action? _onOpenSftp;
    private Action? _onToggleFullscreen;

    internal Action? OnOpenSftp
    {
        get => _onOpenSftp;
        set
        {
            _onOpenSftp = value;
            _btnSftp.Visibility = value != null ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    internal Action? OnToggleFullscreen
    {
        get => _onToggleFullscreen;
        set
        {
            _onToggleFullscreen = value;
            _btnFullscreen.Visibility = value != null ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    internal WebView2SshTerminalRenderer(string badgeText = "SSH TERMINAL")
    {
        _assets = SshTerminalEmbeddedAssets.LoadPackaged(typeof(WebView2SshTerminalRenderer).Assembly);
        try
        {
            var savedSize = IoC.TryGet<ConfigurationService>()?.General.TerminalFontSize ?? 14;
            _fontSize = Math.Clamp(savedSize, 10, 24);
        }
        catch { _fontSize = 14; }

        // A separate native row stays outside WebView2's HWND and cannot be drawn over by terminal output.
        _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var header = new Grid();
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _badge = new TextBlock
        {
            Text = badgeText,
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 12, 0),
        };
        _badge.SetResourceReference(TextBlock.ForegroundProperty, "RsPrimaryBrush");
        _status.SetResourceReference(TextBlock.ForegroundProperty, "RsTextSecondaryBrush");
        Grid.SetColumn(_status, 1);

        var toolbar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(toolbar, 2);

        _btnSftp = CreateToolbarButton("SFTP", "打开 SFTP 文件管理", () => _onOpenSftp?.Invoke(), isAccent: true);
        _btnSftp.Visibility = Visibility.Collapsed;
        var btnCopy = CreateToolbarButton("复制", "复制选中文本 (Ctrl+Shift+C)", RequestCopy);
        var btnPaste = CreateToolbarButton("粘贴", "粘贴剪贴板文本 (Ctrl+Shift+V)", PasteFromClipboard);
        var btnClear = CreateToolbarButton("清屏", "清空终端屏幕", RequestClear);
        var btnZoomOut = CreateToolbarButton("A-", "缩小字号 (Ctrl+-)", () => AdjustFontSize(-1));
        var btnZoomIn = CreateToolbarButton("A+", "放大字号 (Ctrl++)", () => AdjustFontSize(1));
        _btnFullscreen = CreateToolbarButton("全屏", "切换真全屏模式", () => _onToggleFullscreen?.Invoke());
        _btnFullscreen.Visibility = Visibility.Collapsed;

        toolbar.Children.Add(_btnSftp);
        toolbar.Children.Add(btnCopy);
        toolbar.Children.Add(btnPaste);
        toolbar.Children.Add(btnClear);
        toolbar.Children.Add(btnZoomOut);
        toolbar.Children.Add(btnZoomIn);
        toolbar.Children.Add(_btnFullscreen);

        header.Children.Add(_badge);
        header.Children.Add(_status);
        header.Children.Add(toolbar);

        var strip = new Border
        {
            Padding = new Thickness(12, 6, 10, 6),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = header,
        };
        strip.SetResourceReference(Border.BackgroundProperty, "RsTopBarBrush");
        strip.SetResourceReference(Border.BorderBrushProperty, "RsBorderBrush");
        Grid.SetRow(_browser, 1);
        _root.Children.Add(strip);
        _root.Children.Add(_browser);
    }

    private static Button CreateToolbarButton(string label, string tooltip, Action onClick, bool isAccent = false)
    {
        var borderFactory = new FrameworkElementFactory(typeof(Border));
        borderFactory.Name = "Bd";
        borderFactory.SetValue(Border.CornerRadiusProperty, new CornerRadius(6));
        borderFactory.SetValue(Border.SnapsToDevicePixelsProperty, true);
        borderFactory.SetBinding(Border.BackgroundProperty, new System.Windows.Data.Binding(nameof(Control.Background))
        {
            RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.TemplatedParent)
        });
        borderFactory.SetBinding(Border.BorderBrushProperty, new System.Windows.Data.Binding(nameof(Control.BorderBrush))
        {
            RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.TemplatedParent)
        });
        borderFactory.SetBinding(Border.BorderThicknessProperty, new System.Windows.Data.Binding(nameof(Control.BorderThickness))
        {
            RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.TemplatedParent)
        });
        borderFactory.SetBinding(Border.PaddingProperty, new System.Windows.Data.Binding(nameof(Control.Padding))
        {
            RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.TemplatedParent)
        });
        var presenterFactory = new FrameworkElementFactory(typeof(ContentPresenter));
        presenterFactory.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        presenterFactory.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        borderFactory.AppendChild(presenterFactory);

        var template = new ControlTemplate(typeof(Button)) { VisualTree = borderFactory };
        var hoverTrigger = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hoverTrigger.Setters.Add(new Setter(UIElement.OpacityProperty, 0.86, "Bd"));
        template.Triggers.Add(hoverTrigger);

        var btn = new Button
        {
            Content = label,
            ToolTip = tooltip,
            FontSize = 11.5,
            FontWeight = isAccent ? FontWeights.SemiBold : FontWeights.Normal,
            Padding = new Thickness(9, 3, 9, 3),
            Margin = new Thickness(5, 0, 0, 0),
            MinHeight = 25,
            BorderThickness = new Thickness(1),
            Cursor = System.Windows.Input.Cursors.Hand,
            Focusable = false,
            Template = template
        };
        btn.SetResourceReference(Control.BackgroundProperty, isAccent ? "RsPrimaryContainerBrush" : "RsCardBrush");
        btn.SetResourceReference(Control.ForegroundProperty, isAccent ? "RsPrimaryBrush" : "RsTextPrimaryBrush");
        btn.SetResourceReference(Control.BorderBrushProperty, "RsBorderBrush");
        btn.Click += (_, _) => onClick();
        return btn;
    }

    public FrameworkElement View => _root;
    public event Action<ReadOnlyMemory<byte>>? Input;
    public event Action<uint, uint>? ResizeRequested;

    internal event Action? Failed;
    internal uint Columns { get; private set; } = 80;
    internal uint Rows { get; private set; } = 24;

    internal async Task InitializeAsync(CancellationToken ct)
    {
        _root.Dispatcher.VerifyAccess();
        if (!_root.IsLoaded || _disposed || _core is not null)
            throw new InvalidOperationException("A fresh, mounted terminal is required.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        token.ThrowIfCancellationRequested();
        try
        {
            var data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "RdpSync", "TerminalBrowser");
            var environment = await CoreWebView2Environment.CreateAsync(null, data,
                new CoreWebView2EnvironmentOptions("--disable-background-networking --disable-sync --no-first-run"))
                .WaitAsync(token);
            token.ThrowIfCancellationRequested();
            var options = environment.CreateCoreWebView2ControllerOptions();
            options.IsInPrivateModeEnabled = true;
            await _browser.EnsureCoreWebView2Async(environment, options).WaitAsync(token);
            token.ThrowIfCancellationRequested();
            Attach();
            await _ready.Task.WaitAsync(token);
        }
        catch { Dispose(); throw; }
    }

    private void Attach()
    {
        var core = _browser.CoreWebView2 ?? throw new InvalidOperationException("WebView2 did not initialize.");
        _core = core;
        var settings = core.Settings;
        settings.AreHostObjectsAllowed = false;
        settings.AreDevToolsEnabled = false;
        settings.AreDefaultContextMenusEnabled = false;
        settings.AreDefaultScriptDialogsEnabled = false;
        settings.AreBrowserAcceleratorKeysEnabled = false;
        settings.IsGeneralAutofillEnabled = false;
        settings.IsPasswordAutosaveEnabled = false;
        settings.IsStatusBarEnabled = false;
        settings.IsZoomControlEnabled = false;
        settings.IsWebMessageEnabled = true;
        settings.IsScriptEnabled = true;

        // Register before the sole navigation. Never fall back to a network or filesystem source.
        core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All,
            CoreWebView2WebResourceRequestSourceKinds.All);
        core.WebResourceRequested += (_, e) =>
        {
            try
            {
                var context = e.ResourceContext switch
                {
                    CoreWebView2WebResourceContext.Document => SshTerminalResourceType.Document,
                    CoreWebView2WebResourceContext.Script => SshTerminalResourceType.Script,
                    CoreWebView2WebResourceContext.Stylesheet => SshTerminalResourceType.Style,
                    _ => SshTerminalResourceType.Other,
                };
                var uri = e.Request.Uri;
                var method = e.Request.Method;
                bool fromDocument = e.RequestedSourceKind == CoreWebView2WebResourceRequestSourceKinds.Document;
                if (!_failed && _policy.CanResolve(uri, method, context, fromDocument) &&
                    _assets.TryOpen(uri, method, out var body, out var headers))
                {
                    // WebView2 consumes the stream after this handler returns; keep it open.
                    e.Response = core.Environment.CreateWebResourceResponse(body, 200, "OK", headers);
                    return;
                }
            }
            catch (Exception) { MarkFailed(); }
            e.Response = core.Environment.CreateWebResourceResponse(new MemoryStream(Array.Empty<byte>()),
                403, "Blocked", "Cache-Control: no-store\r\nContent-Type: text/plain\r\n");
        };
        core.NavigationStarting += (_, e) =>
        {
            e.Cancel = _failed || !_policy.TryStart(e.Uri, e.NavigationId, e.IsRedirected, isMainFrame: true);
        };
        core.FrameNavigationStarting += (_, e) => e.Cancel = true;
        core.FrameCreated += (_, _) => MarkFailed();
        core.NewWindowRequested += (_, e) => e.Handled = true;
        core.DownloadStarting += (_, e) => { e.Cancel = true; e.Handled = true; };
        core.PermissionRequested += (_, e) =>
        {
            e.SavesInProfile = false;
            e.State = CoreWebView2PermissionState.Deny;
            e.Handled = true;
        };
        core.ContextMenuRequested += (_, e) => e.Handled = true;
        core.LaunchingExternalUriScheme += (_, e) => e.Cancel = true;
        core.BasicAuthenticationRequested += (_, e) => e.Cancel = true;
        core.ClientCertificateRequested += (_, e) => { e.Cancel = true; e.Handled = true; };
        core.ServerCertificateErrorDetected += (_, e) => e.Action = CoreWebView2ServerCertificateErrorAction.Cancel;
        core.ProcessFailed += (_, _) => MarkFailed();

        core.NavigationCompleted += (_, e) =>
        {
            if (_failed) return;
            if (!_policy.TryComplete(core.Source, e.NavigationId, e.IsSuccess))
            {
                if (!_ready.Task.IsCompleted && !e.IsSuccess) MarkFailed();
                return;
            }
            try { core.PostWebMessageAsJson(_bridge.BeginAfterNavigation(core.Source)); }
            catch (Exception) { MarkFailed(); }
        };
        core.SourceChanged += (_, _) =>
        {
            if (_ready.Task.IsCompletedSuccessfully && !SshTerminalWebBridge.IsMainPage(core.Source))
                MarkFailed();
        };
        core.WebMessageReceived += (_, e) =>
        {
            if (_failed || !_policy.MainDocumentCanMessage(e.Source, core.Source) ||
                !_bridge.Receive(e.Source, e.WebMessageAsJson, out var message)) return;
            switch (message.Kind)
            {
                case SshTerminalMessageKind.Ready:
                    _ready.TrySetResult(true);
                    if (_fontSize != 14) PostSetFontSize(_fontSize);
                    break;
                case SshTerminalMessageKind.Input:
                    Input?.Invoke(message.Bytes);
                    break;
                case SshTerminalMessageKind.Resize:
                    Columns = message.Columns;
                    Rows = message.Rows;
                    ResizeRequested?.Invoke(Columns, Rows);
                    break;
                case SshTerminalMessageKind.Copy:
                    CopyTextToClipboard(Encoding.UTF8.GetString(message.Bytes.Span));
                    break;
                case SshTerminalMessageKind.PasteRequest:
                    PasteFromClipboard();
                    break;
                case SshTerminalMessageKind.ContextMenu:
                    ShowTerminalContextMenu(message.HasSelection);
                    break;
                case SshTerminalMessageKind.FontSize:
                    PersistFontSize((int)message.FontSize);
                    break;
            }
        };

        core.Navigate(SshTerminalWebBridge.Page);
    }

    private void PostCommandSafe(Func<string> buildJson)
    {
        if (_failed || _core is null || !_ready.Task.IsCompletedSuccessfully) return;
        try
        {
            if (_policy.MainDocumentCanMessage(_core.Source, _core.Source))
                _core.PostWebMessageAsJson(buildJson());
        }
        catch { }
    }

    internal void RequestCopy() => PostCommandSafe(() => _bridge.BuildControlCommand("copy_request"));
    internal void RequestSelectAll() => PostCommandSafe(() => _bridge.BuildControlCommand("select_all"));
    internal void RequestClear() => PostCommandSafe(() => _bridge.BuildControlCommand("clear"));

    internal void PasteFromClipboard()
    {
        try
        {
            if (!Clipboard.ContainsText(TextDataFormat.UnicodeText) && !Clipboard.ContainsText()) return;
            var text = Clipboard.GetText(TextDataFormat.UnicodeText);
            if (string.IsNullOrEmpty(text)) return;
            PostCommandSafe(() => _bridge.BuildPasteCommand(text));
        }
        catch { }
    }

    private static void CopyTextToClipboard(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        try { Clipboard.SetText(text, TextDataFormat.UnicodeText); } catch { }
    }

    internal void AdjustFontSize(int delta)
    {
        var next = Math.Clamp(_fontSize + delta, 10, 24);
        PersistFontSize(next);
        PostSetFontSize(next);
    }

    internal void ResetFontSize()
    {
        PersistFontSize(14);
        PostSetFontSize(14);
    }

    private void PostSetFontSize(int size) => PostCommandSafe(() => _bridge.BuildSetFontSizeCommand(size));

    private void PersistFontSize(int size)
    {
        _fontSize = Math.Clamp(size, 10, 24);
        try
        {
            var cfg = IoC.TryGet<ConfigurationService>();
            if (cfg != null && cfg.General.TerminalFontSize != _fontSize)
            {
                cfg.General.TerminalFontSize = _fontSize;
                cfg.Save();
            }
        }
        catch { }
    }

    private void ShowTerminalContextMenu(bool hasSelection)
    {
        var menuBg = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#F00F172A"));
        var menuBorder = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#334155"));
        var textPrimary = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#F1F5F9"));
        var textMuted = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#64748B"));

        var menu = new ContextMenu
        {
            Background = menuBg,
            BorderBrush = menuBorder,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(4),
            PlacementTarget = _browser
        };

        MenuItem MakeItem(string header, Action action, bool enabled = true)
        {
            var item = new MenuItem
            {
                Header = header,
                IsEnabled = enabled,
                Foreground = enabled ? textPrimary : textMuted,
                Background = Brushes.Transparent,
                FontSize = 13,
                Padding = new Thickness(10, 6, 14, 6)
            };
            item.Click += (_, _) => action();
            return item;
        }

        menu.Items.Add(MakeItem("复制", RequestCopy, enabled: hasSelection));
        menu.Items.Add(MakeItem("粘贴", PasteFromClipboard));
        menu.Items.Add(MakeItem("全选", RequestSelectAll));
        menu.Items.Add(MakeItem("清屏", RequestClear));
        menu.Items.Add(new Separator { Background = menuBorder, Margin = new Thickness(6, 3, 6, 3) });
        menu.Items.Add(MakeItem("放大字号", () => AdjustFontSize(1)));
        menu.Items.Add(MakeItem("缩小字号", () => AdjustFontSize(-1)));
        menu.Items.Add(MakeItem("重置字号", ResetFontSize));
        if (_onOpenSftp != null)
        {
            menu.Items.Add(new Separator { Background = menuBorder, Margin = new Thickness(6, 3, 6, 3) });
            menu.Items.Add(MakeItem("打开 SFTP", () => _onOpenSftp?.Invoke()));
        }
        menu.IsOpen = true;
    }

    public Task RenderBytesAsync(ReadOnlyMemory<byte> frame, CancellationToken ct)
    {
        _root.Dispatcher.VerifyAccess();
        return _bridge.SendOutputAsync(frame, (json, token) =>
            _root.Dispatcher.InvokeAsync(() =>
            {
                token.ThrowIfCancellationRequested();
                if (_failed || _core is null || !_policy.MainDocumentCanMessage(_core.Source, _core.Source))
                    throw new IOException("The local SSH terminal renderer is unavailable.");
                _core.PostWebMessageAsJson(json);
            }, DispatcherPriority.Normal, token).Task, ct);
    }

    public void ShowStatus(string message)
    {
        _root.Dispatcher.VerifyAccess();
        _status.Text = message;
        _status.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
    }

    public void Focus() { if (!_failed) _browser.Focus(); }

    private void MarkFailed()
    {
        if (_failed) return;
        _failed = true;
        _policy.Close();
        _bridge.Dispose();
        _ready.TrySetException(new IOException("The isolated SSH terminal renderer failed."));
        _browser.IsEnabled = false;
        if (!_disposed) Failed?.Invoke();
    }

    public void Dispose()
    {
        _root.Dispatcher.VerifyAccess();
        if (_disposed) return;
        _disposed = true;
        MarkFailed();
        _core = null;
        _browser.Dispose();
    }
}

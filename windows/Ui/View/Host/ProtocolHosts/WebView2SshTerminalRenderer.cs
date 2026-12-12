// SPDX-License-Identifier: GPL-3.0-only
// CI-only candidate. Do not define this symbol in release builds or register a production runner.
#if RDPSYNC_WEBVIEW2_TERMINAL_CI
using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace _1RM.View.Host.ProtocolHosts;

internal sealed class WebView2SshTerminalRenderer : ISshTerminalRenderer, IDisposable
{
    private readonly WebView2 _browser = new();
    private readonly Grid _root = new();
    private readonly TextBlock _status = new()
    {
        FontSize = 12,
        VerticalAlignment = VerticalAlignment.Center,
        TextTrimming = TextTrimming.CharacterEllipsis,
        Visibility = Visibility.Collapsed,
    };
    private readonly SshTerminalWebBridge _bridge = new();
    private readonly SshTerminalBrowserPolicy _policy = new();
    private readonly SshTerminalEmbeddedAssets _assets;
    private readonly ContentControl _mount;
    private readonly TaskCompletionSource<bool> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CoreWebView2? _core;
    private bool _failed;
    private bool _disposed;

    private WebView2SshTerminalRenderer(SshTerminalEmbeddedAssets assets, ContentControl mount)
    {
        _assets = assets;
        _mount = mount;
        // A separate native row stays outside WebView2's HWND and cannot be drawn over by terminal output.
        _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        var header = new Grid();
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var title = new TextBlock
        {
            Text = "SSH TERMINAL",
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 12, 0),
        };
        title.SetResourceReference(TextBlock.ForegroundProperty, "RsPrimaryBrush");
        _status.SetResourceReference(TextBlock.ForegroundProperty, "RsTextSecondaryBrush");
        Grid.SetColumn(_status, 1);
        header.Children.Add(title);
        header.Children.Add(_status);
        var strip = new Border
        {
            Padding = new Thickness(12, 8, 12, 8),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = header,
        };
        strip.SetResourceReference(Border.BackgroundProperty, "RsTopBarBrush");
        strip.SetResourceReference(Border.BorderBrushProperty, "RsBorderBrush");
        Grid.SetRow(_browser, 1);
        _root.Children.Add(strip);
        _root.Children.Add(_browser);
    }

    public FrameworkElement View => _root;
    public event Action<ReadOnlyMemory<byte>>? Input;
    public event Action<uint, uint>? ResizeRequested;

    /// <summary>CI supplies a verified runtime environment (fresh profile, no external network). This never installs one.</summary>
    internal static async Task<WebView2SshTerminalRenderer> CreateForAcceptanceAsync(
        CoreWebView2Environment existingIsolatedEnvironment, ContentControl loadedAcceptanceMount, CancellationToken ct)
    {
        loadedAcceptanceMount.Dispatcher.VerifyAccess();
        ct.ThrowIfCancellationRequested();
        if (!loadedAcceptanceMount.IsLoaded || loadedAcceptanceMount.Content is not null)
            throw new InvalidOperationException("An empty loaded CI viewport is required.");
        // Fail before the WebView/runtime is constructed if any resource is missing or changed.
        var assets = SshTerminalEmbeddedAssets.LoadPackaged(typeof(WebView2SshTerminalRenderer).Assembly);
        var renderer = new WebView2SshTerminalRenderer(assets, loadedAcceptanceMount);
        try
        {
            // Initialization itself is an SDK operation without a CancellationToken. Do not navigate
            // after cancellation; dispose the native control on the UI thread in the catch path.
            loadedAcceptanceMount.Content = renderer.View;
            var options = existingIsolatedEnvironment.CreateCoreWebView2ControllerOptions();
            options.IsInPrivateModeEnabled = true;
            await renderer._browser.EnsureCoreWebView2Async(existingIsolatedEnvironment, options);
            ct.ThrowIfCancellationRequested();
            renderer.Attach();
            await renderer._ready.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            return renderer;
        }
        catch { renderer.Dispose(); throw; }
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
                // Ignore canceled re-navigations after the original main page is ready; they cannot message.
                if (!_ready.Task.IsCompleted && !e.IsSuccess) MarkFailed();
                return;
            }
            try { core.PostWebMessageAsJson(_bridge.BeginAfterNavigation(core.Source)); }
            catch (Exception) { MarkFailed(); }
        };
        core.SourceChanged += (_, _) =>
        {
            // Same-document hash routing does not count as an allowed navigation. No messages afterwards.
            if (_ready.Task.IsCompletedSuccessfully && !SshTerminalWebBridge.IsMainPage(core.Source))
                MarkFailed();
        };
        core.WebMessageReceived += (_, e) =>
        {
            // This is the CoreWebView2 top-level sender event, not a frame event.
            if (_failed || !_policy.MainDocumentCanMessage(e.Source, core.Source) ||
                !_bridge.Receive(e.Source, e.WebMessageAsJson, out var message)) return;
            switch (message.Kind)
            {
                case SshTerminalMessageKind.Ready: _ready.TrySetResult(true); break;
                case SshTerminalMessageKind.Input: Input?.Invoke(message.Bytes); break;
                case SshTerminalMessageKind.Resize: ResizeRequested?.Invoke(message.Columns, message.Rows); break;
            }
        };

        // DOM capture and disabled browser accelerators provide a second layer; keep this guard as well.
        _browser.PreviewKeyDown += (_, e) =>
        {
            var mods = Keyboard.Modifiers;
            if (((mods & ModifierKeys.Control) != 0 && e.Key is Key.V or Key.X or Key.Insert) ||
                ((mods & ModifierKeys.Shift) != 0 && e.Key is Key.Insert or Key.Delete))
                e.Handled = true;
        };
        core.Navigate(SshTerminalWebBridge.Page);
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
    }

    public void Dispose()
    {
        _root.Dispatcher.VerifyAccess();
        if (_disposed) return;
        _disposed = true;
        MarkFailed();
        _core = null;
        _browser.Dispose();
        if (ReferenceEquals(_mount.Content, _root)) _mount.Content = null;
    }
}
#endif

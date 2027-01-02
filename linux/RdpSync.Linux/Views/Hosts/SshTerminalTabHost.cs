// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using RdpSync.Linux.Core.Ssh;
using RdpSync.Linux.Core.Sync;

namespace RdpSync.Linux.Views.Hosts;

public sealed class SshTerminalTabHost : SessionHostBase
{
    private readonly RdpSyncWorkspace _workspace;
    private readonly SshProfileWire _profile;
    private readonly Vt100TerminalBuffer _buffer = new(100, 30);
    private readonly TerminalCanvasControl _canvas;
    private readonly TextBlock _endpointLabel;
    private readonly TextBlock _fontSizeLabel;

    private CancellationTokenSource? _sessionCts;
    private SshTerminalChannel? _activeChannel;

    public override string ProtocolBadge => "SSH";
    public SshProfileWire Profile => _profile;
    public Vt100TerminalBuffer TerminalBuffer => _buffer;
    public TerminalCanvasControl CanvasControl => _canvas;

    public SshTerminalTabHost(RdpSyncWorkspace workspace, SshProfileWire profile)
    {
        _workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
        _profile = profile ?? throw new ArgumentNullException(nameof(profile));
        TabTitle = profile.Name;

        _canvas = new TerminalCanvasControl(_buffer);
        _fontSizeLabel = new TextBlock
        {
            Text = "13.5pt",
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(4, 0),
        };
        _fontSizeLabel[!TextBlock.ForegroundProperty] = this.GetResourceObservable("AppSecondaryTextBrush").ToBinding();

        _endpointLabel = new TextBlock
        {
            Text = $"{profile.Username}@{SshEndpoint.Parse(profile.Host, profile.Port).Label} · xterm-256color",
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        _endpointLabel[!TextBlock.ForegroundProperty] = this.GetResourceObservable("AppSecondaryTextBrush").ToBinding();

        _canvas.UserInputBytes += bytes => _ = SendRawBytesAsync(bytes);
        _canvas.GridDimensionsChanged += (cols, rows) =>
        {
            UpdateToolbarHeader();
            var ch = _activeChannel;
            var cts = _sessionCts;
            if (ch != null && cts is { IsCancellationRequested: false })
            {
                _ = Task.Run(async () =>
                {
                    try { await ch.ResizeAsync((uint)cols, (uint)rows, cts.Token); }
                    catch { }
                });
            }
        };
        _canvas.CopyRequested += () => _ = CopySelectionToClipboardAsync();
        _canvas.PasteRequested += () => _ = PasteFromClipboardAsync();

        var actionsPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
        };
        actionsPanel.Children.Add(MakeToolBtn("A-", () => AdjustFontSize(-1.0)));
        actionsPanel.Children.Add(_fontSizeLabel);
        actionsPanel.Children.Add(MakeToolBtn("A+", () => AdjustFontSize(+1.0)));
        actionsPanel.Children.Add(MakeToolBtn("复制", () => _ = CopySelectionToClipboardAsync()));
        actionsPanel.Children.Add(MakeToolBtn("粘贴", () => _ = PasteFromClipboardAsync()));
        actionsPanel.Children.Add(MakeToolBtn("⇄ SFTP 文件", () => RequestOpenSftpTab?.Invoke(_profile), primary: true));
        actionsPanel.Children.Add(MakeToolBtn("重连", ReconnectSession));
        actionsPanel.Children.Add(MakeToolBtn("全屏", () => RequestToggleFullscreen?.Invoke()));

        var toolbarGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        toolbarGrid.Children.Add(_endpointLabel);
        Grid.SetColumn(actionsPanel, 1);
        toolbarGrid.Children.Add(actionsPanel);

        var toolbarBorder = new Border
        {
            Padding = new Thickness(12, 6),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = toolbarGrid,
        };
        toolbarBorder[!Border.BackgroundProperty] = this.GetResourceObservable("AppTopBarBrush").ToBinding();
        toolbarBorder[!Border.BorderBrushProperty] = this.GetResourceObservable("AppBorderBrush").ToBinding();

        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
        root.Children.Add(toolbarBorder);
        Grid.SetRow(_canvas, 1);
        root.Children.Add(_canvas);

        Content = root;
    }

    private Button MakeToolBtn(string label, Action action, bool primary = false)
    {
        var btn = new Button
        {
            Content = label,
            Padding = new Thickness(9, 4),
            FontSize = 12,
            CornerRadius = new CornerRadius(6),
            Focusable = false,
        };
        btn.Classes.Add(primary ? "cardConnectBtn" : "cardBtn");
        btn.Click += (_, _) =>
        {
            action();
            _canvas.Focus();
        };
        return btn;
    }

    private void AdjustFontSize(double delta)
    {
        _canvas.FontSizePt += delta;
        _fontSizeLabel.Text = $"{_canvas.FontSizePt.ToString("0.#", CultureInfo.InvariantCulture)}pt";
    }

    private void UpdateToolbarHeader()
    {
        var stateTag = ConnectionState switch
        {
            SessionConnectionState.Connected => "已连接",
            SessionConnectionState.Connecting => "连接中…",
            SessionConnectionState.Faulted => "已阻断/断开",
            _ => "已关闭",
        };
        _endpointLabel.Text = $"{_profile.Username}@{SshEndpoint.Parse(_profile.Host, _profile.Port).Label} · xterm-256color · {_buffer.Cols}×{_buffer.Rows} · {stateTag}";
    }

    public override void FocusSessionSurface() => _canvas.Focus();

    public override IReadOnlyList<(string Label, Action Action)> GetExtraOrbActions() =>
    [
        ("打开 SFTP 文件管理", () => RequestOpenSftpTab?.Invoke(_profile)),
    ];

    public async Task CopySelectionToClipboardAsync()
    {
        var text = _canvas.GetSelectedText();
        if (string.IsNullOrEmpty(text)) return;
        var top = TopLevel.GetTopLevel(this);
        if (top?.Clipboard != null)
            await top.Clipboard.SetTextAsync(text);
    }

    public async Task PasteFromClipboardAsync()
    {
        var top = TopLevel.GetTopLevel(this);
        if (top?.Clipboard == null) return;
        var text = await top.Clipboard.GetTextAsync();
        if (!string.IsNullOrEmpty(text))
            await SendRawBytesAsync(_buffer.EncodePasteBytes(text));
    }

    public Task SendCommandTextAsync(string text) =>
        SendRawBytesAsync(Encoding.UTF8.GetBytes(text));

    private async Task SendRawBytesAsync(byte[] bytes)
    {
        var ch = _activeChannel;
        var cts = _sessionCts;
        if (ch == null || cts == null || cts.IsCancellationRequested || bytes.Length == 0) return;
        try
        {
            await ch.WriteInputAsync(bytes, cts.Token).ConfigureAwait(false);
        }
        catch { }
    }

    public override void StartSession()
    {
        CloseSession();
        var cts = new CancellationTokenSource();
        _sessionCts = cts;
        ConnectionState = SessionConnectionState.Connecting;
        StatusText = "核验主机指纹…";
        UpdateToolbarHeader();
        _buffer.FeedText($"\x1b[2J\x1b[H\x1b[36m[RdpSync SSH]\x1b[0m 正在连接 {_profile.Username}@{_profile.Host}:{_profile.Port} ...\r\n");
        _canvas.InvalidateVisual();

        _ = Task.Run(() => RunTerminalAsync(cts.Token));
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
        var ch = Interlocked.Exchange(ref _activeChannel, null);
        ch?.Dispose();
        ConnectionState = SessionConnectionState.Closed;
        StatusText = "已断开";
        UpdateToolbarHeader();
    }

    private async Task RunTerminalAsync(CancellationToken ct)
    {
        SshTerminalChannel? channel = null;
        try
        {
            var endpoint = SshEndpoint.Parse(_profile.Host, _profile.Port);
            var pins = new SshLocalHostPins(_workspace.Paths.SshPinsDir, _workspace.Protector);
            var trust = new SshTrustCoordinator(pins);
            var reviewer = HostKeyReviewer ?? ((_, _) => Task.FromResult<string?>(null));

            channel = await SshTerminalChannel.OpenVerifiedAsync(
                openVerifiedSession: token => trust.ConnectAfterTrustAsync(
                    endpoint,
                    reviewer,
                    async (verifiedPin, innerCt) =>
                    {
                        var sshCoord = _workspace.CreateLocalSshCoordinator();
                        var credStore = new SshDeviceCredentials(_workspace.Paths.SshDir, sshCoord.Scope, _profile, _workspace.Protector);
                        if (!credStore.Exists)
                            throw new InvalidOperationException($"主机“{_profile.Name}”尚未保存密码或私钥，请先在卡片“编辑”中配置凭据。");

                        using var login = credStore.Load(verifiedPin);
                        if (login.Key != null)
                        {
                            using var ms = new MemoryStream(login.Key, writable: false);
                            return await NativeSshSession.ConnectKeyAsync(endpoint.Host, endpoint.Port, _profile.Username, ms, login.Passphrase, verifiedPin, innerCt);
                        }
                        return await NativeSshSession.ConnectPasswordAsync(endpoint.Host, endpoint.Port, _profile.Username, login.Password, verifiedPin, innerCt);
                    },
                    token),
                columns: (uint)Math.Max(20, _buffer.Cols),
                rows: (uint)Math.Max(5, _buffer.Rows),
                ct: ct).ConfigureAwait(false);

            _activeChannel = channel;
            Dispatcher.UIThread.Post(() =>
            {
                ConnectionState = SessionConnectionState.Connected;
                StatusText = "终端在线";
                UpdateToolbarHeader();
                _canvas.Focus();
            });

            await channel.ReadOutputAsync((chunk, _) =>
            {
                _buffer.Feed(chunk.Span);
                Dispatcher.UIThread.Post(() =>
                {
                    if (!string.IsNullOrWhiteSpace(_buffer.WindowTitle))
                        TabTitle = $"{_profile.Name} · {_buffer.WindowTitle}";
                    _canvas.InvalidateVisual();
                });
                return Task.CompletedTask;
            }, ct).ConfigureAwait(false);

            if (!ct.IsCancellationRequested)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    _buffer.FeedText("\r\n\x1b[33m[RdpSync SSH] 远端 Shell 会话已正常退出。\x1b[0m\r\n");
                    ConnectionState = SessionConnectionState.Closed;
                    StatusText = "会话已退出";
                    UpdateToolbarHeader();
                    _canvas.InvalidateVisual();
                });
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _workspace.Logger.Warn("SSH", ex.Message);
            Dispatcher.UIThread.Post(() =>
            {
                _buffer.FeedText($"\r\n\x1b[91m[RdpSync SSH 安全/连接阻断] {ex.Message}\x1b[0m\r\n");
                ConnectionState = SessionConnectionState.Faulted;
                StatusText = "已阻断";
                UpdateToolbarHeader();
                _canvas.InvalidateVisual();
            });
        }
        finally
        {
            Interlocked.CompareExchange(ref _activeChannel, null, channel);
            channel?.Dispose();
        }
    }
}

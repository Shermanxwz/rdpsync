// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using RdpSync.Linux.Core.Ssh;
using RdpSync.Linux.Core.Sync;

namespace RdpSync.Linux.Views.Hosts;

public sealed record LocalFileRow(string Name, string FullPath, bool IsDirectory, long SizeBytes, string SizeText)
{
    public string IconText => IsDirectory ? "[DIR]" : "[FILE]";
}

/// <summary>
/// Dual-pane embedded SFTP file manager supporting Dark & Light themes, path breadcrumbs,
/// hidden-file toggle, mkdir, upload, download, rename, delete confirmation, and live progress bar.
/// </summary>
public sealed class SshSftpTabHost : SessionHostBase
{
    private readonly RdpSyncWorkspace _workspace;
    private readonly SshProfileWire _profile;

    private readonly ObservableCollection<SftpEntryItem> _remoteItems = new();
    private readonly ObservableCollection<LocalFileRow> _localItems = new();

    private readonly StackPanel _breadcrumbPanel;
    private readonly TextBox _remotePathBox;
    private readonly TextBox _localPathBox;
    private readonly CheckBox _showHiddenCheck;
    private readonly ListBox _remoteListBox;
    private readonly ListBox _localListBox;
    private readonly ProgressBar _progressBar;
    private readonly TextBlock _transferStatusText;

    private readonly Border _inlineModalOverlay;
    private readonly TextBlock _modalTitle;
    private readonly TextBlock _modalPrompt;
    private readonly TextBox _modalInputBox;
    private Func<string, Task>? _modalAcceptCallback;

    private CancellationTokenSource? _sessionCts;
    private LinuxSftpService? _sftp;
    private string _currentRemotePath = "/";
    private string _currentLocalPath;

    public override string ProtocolBadge => "SFTP";
    public SshProfileWire Profile => _profile;
    public string CurrentRemotePath => _currentRemotePath;
    public IReadOnlyList<SftpEntryItem> RemoteEntries => _remoteItems;

    public SshSftpTabHost(RdpSyncWorkspace workspace, SshProfileWire profile, string? initialLocalDir = null)
    {
        _workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
        _profile = profile ?? throw new ArgumentNullException(nameof(profile));
        TabTitle = $"{profile.Name} · SFTP";

        _currentLocalPath = !string.IsNullOrWhiteSpace(initialLocalDir) && Directory.Exists(initialLocalDir)
            ? initialLocalDir
            : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(_currentLocalPath) || !Directory.Exists(_currentLocalPath))
            _currentLocalPath = Path.GetTempPath();

        // 1. Top Navigation & Breadcrumb Bar
        _breadcrumbPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            VerticalAlignment = VerticalAlignment.Center,
        };

        _remotePathBox = new TextBox
        {
            Text = "/",
            MinWidth = 200,
            Padding = new Thickness(10, 5),
            FontSize = 12.5,
        };
        _remotePathBox.KeyDown += async (_, e) =>
        {
            if (e.Key is Key.Enter or Key.Return)
            {
                await NavigateRemoteAsync(_remotePathBox.Text ?? "/");
                e.Handled = true;
            }
        };

        _showHiddenCheck = new CheckBox
        {
            Content = "显示隐藏文件",
            IsChecked = false,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0),
        };
        _showHiddenCheck.IsCheckedChanged += async (_, _) => await RefreshRemoteAsync();

        var navRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*,Auto,Auto,Auto"),
        };
        var upBtn = MakeBtn("↑ 上级", async () => await NavigateRemoteAsync(LinuxSftpService.GetParentDirectory(_currentRemotePath)));
        var refreshBtn = MakeBtn("↻ 刷新", async () => { RefreshLocalList(); await RefreshRemoteAsync(); });
        refreshBtn.Margin = new Thickness(6, 0, 10, 0);
        Grid.SetColumn(upBtn, 0);
        Grid.SetColumn(refreshBtn, 1);

        var pathContainer = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
        var bcScroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            MaxWidth = 320,
            Margin = new Thickness(0, 0, 8, 0),
            Content = _breadcrumbPanel,
        };
        Grid.SetColumn(bcScroll, 0);
        Grid.SetColumn(_remotePathBox, 1);
        pathContainer.Children.Add(bcScroll);
        pathContainer.Children.Add(_remotePathBox);
        Grid.SetColumn(pathContainer, 2);

        var goBtn = MakeBtn("跳转", async () => await NavigateRemoteAsync(_remotePathBox.Text ?? "/"));
        goBtn.Margin = new Thickness(6, 0, 6, 0);
        Grid.SetColumn(goBtn, 3);
        Grid.SetColumn(_showHiddenCheck, 4);

        var fsBtn = MakeBtn("全屏", () => RequestToggleFullscreen?.Invoke());
        Grid.SetColumn(fsBtn, 5);

        navRow.Children.Add(upBtn);
        navRow.Children.Add(refreshBtn);
        navRow.Children.Add(pathContainer);
        navRow.Children.Add(goBtn);
        navRow.Children.Add(_showHiddenCheck);
        navRow.Children.Add(fsBtn);

        // 2. Action Toolbar + Live Progress Bar
        var actionPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
        };
        actionPanel.Children.Add(MakeBtn("+ 新建文件夹", PromptNewFolder, primary: true));
        actionPanel.Children.Add(MakeBtn("↑ 上传文件", async () => await TriggerUploadInteractiveAsync()));
        actionPanel.Children.Add(MakeBtn("↓ 下载选中", async () => await TriggerDownloadSelectedAsync()));
        actionPanel.Children.Add(MakeBtn("✎ 重命名", PromptRenameSelected));
        actionPanel.Children.Add(MakeBtn("✕ 删除", PromptDeleteSelected));
        actionPanel.Children.Add(MakeBtn("重连", ReconnectSession));

        _progressBar = new ProgressBar
        {
            Minimum = 0,
            Maximum = 100,
            Value = 0,
            Width = 140,
            Height = 8,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 0, 8, 0),
        };

        _transferStatusText = new TextBlock
        {
            Text = "准备连接 SFTP…",
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        _transferStatusText[!TextBlock.ForegroundProperty] = this.GetResourceObservable("AppSecondaryTextBrush").ToBinding();

        var statusRight = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { _progressBar, _transferStatusText },
        };

        var actionGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            Margin = new Thickness(0, 8, 0, 0),
        };
        actionGrid.Children.Add(actionPanel);
        Grid.SetColumn(statusRight, 1);
        actionGrid.Children.Add(statusRight);

        var topHeaderBorder = new Border
        {
            Padding = new Thickness(14, 10),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = new StackPanel { Children = { navRow, actionGrid } },
        };
        topHeaderBorder[!Border.BackgroundProperty] = this.GetResourceObservable("AppTopBarBrush").ToBinding();
        topHeaderBorder[!Border.BorderBrushProperty] = this.GetResourceObservable("AppBorderBrush").ToBinding();

        // 3. Dual-Pane File Panes (Left: Local Quick Browser | Right: Remote SFTP Table)
        _localPathBox = new TextBox
        {
            Text = _currentLocalPath,
            FontSize = 12,
            Padding = new Thickness(8, 4),
        };
        _localPathBox.KeyDown += (_, e) =>
        {
            if (e.Key is Key.Enter or Key.Return)
            {
                NavigateLocal(_localPathBox.Text ?? _currentLocalPath);
                e.Handled = true;
            }
        };

        _localListBox = new ListBox
        {
            ItemsSource = _localItems,
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
        };
        _localListBox.ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<LocalFileRow>((item, _) =>
        {
            if (item == null) return new TextBlock();
            var g = new Grid { ColumnDefinitions = new ColumnDefinitions("48,*,72"), Margin = new Thickness(4, 2) };
            var t0 = new TextBlock { Text = item.IconText, FontSize = 11.5, FontWeight = FontWeight.SemiBold };
            t0[!TextBlock.ForegroundProperty] = this.GetResourceObservable("AppPrimaryBrush").ToBinding();
            var t1 = new TextBlock { Text = item.Name, FontSize = 12.5, TextTrimming = TextTrimming.CharacterEllipsis };
            var t2 = new TextBlock { Text = item.SizeText, FontSize = 11.5, HorizontalAlignment = HorizontalAlignment.Right };
            t2[!TextBlock.ForegroundProperty] = this.GetResourceObservable("AppSecondaryTextBrush").ToBinding();
            Grid.SetColumn(t1, 1);
            Grid.SetColumn(t2, 2);
            g.Children.Add(t0);
            g.Children.Add(t1);
            g.Children.Add(t2);
            return g;
        });
        _localListBox.DoubleTapped += async (_, _) =>
        {
            if (_localListBox.SelectedItem is LocalFileRow row)
            {
                if (row.IsDirectory) NavigateLocal(row.FullPath);
                else await UploadLocalFileAsync(row.FullPath);
            }
        };

        var localHeader = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), Margin = new Thickness(0, 0, 0, 6) };
        var localTitle = new TextBlock { Text = "本机目录", FontWeight = FontWeight.SemiBold, FontSize = 13, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
        var localUpBtn = MakeBtn("↑", () =>
        {
            var parent = Directory.GetParent(_currentLocalPath)?.FullName;
            if (!string.IsNullOrEmpty(parent)) NavigateLocal(parent);
        });
        localUpBtn.Margin = new Thickness(6, 0, 0, 0);
        Grid.SetColumn(localTitle, 0);
        Grid.SetColumn(_localPathBox, 1);
        Grid.SetColumn(localUpBtn, 2);
        localHeader.Children.Add(localTitle);
        localHeader.Children.Add(_localPathBox);
        localHeader.Children.Add(localUpBtn);

        var localGrid = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
        localGrid.Children.Add(localHeader);
        Grid.SetRow(_localListBox, 1);
        localGrid.Children.Add(_localListBox);

        var localCard = new Border
        {
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10),
            Margin = new Thickness(12, 10, 6, 12),
            Child = localGrid,
        };
        localCard[!Border.BackgroundProperty] = this.GetResourceObservable("AppCardBrush").ToBinding();
        localCard[!Border.BorderBrushProperty] = this.GetResourceObservable("AppBorderBrush").ToBinding();

        // Remote Table Header + ListBox
        var remoteColHeader = new Border
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 6),
            Margin = new Thickness(0, 0, 0, 4),
            Child = BuildRemoteColumnsRow("类型", "名称", "大小", "权限 (Octal)", "修改时间", isHeader: true),
        };
        remoteColHeader[!Border.BackgroundProperty] = this.GetResourceObservable("AppSurfaceHighBrush").ToBinding();

        _remoteListBox = new ListBox
        {
            ItemsSource = _remoteItems,
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
        };
        _remoteListBox.ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<SftpEntryItem>((item, _) =>
        {
            if (item == null) return new TextBlock();
            return BuildRemoteColumnsRow(item.IconText, item.Name, item.SizeText, item.PermissionsText, item.ModifiedText, isHeader: false, isDir: item.IsDirectory);
        });
        _remoteListBox.DoubleTapped += async (_, _) =>
        {
            if (_remoteListBox.SelectedItem is SftpEntryItem entry && entry.IsDirectory)
                await NavigateRemoteAsync(entry.FullPath);
        };

        var remoteGrid = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,*") };
        var remoteTitle = new TextBlock
        {
            Text = $"远端 SFTP 文件 ({profile.Username}@{profile.Host}:{profile.Port})",
            FontWeight = FontWeight.SemiBold,
            FontSize = 13,
            Margin = new Thickness(2, 0, 0, 6),
        };
        remoteGrid.Children.Add(remoteTitle);
        Grid.SetRow(remoteColHeader, 1);
        remoteGrid.Children.Add(remoteColHeader);
        Grid.SetRow(_remoteListBox, 2);
        remoteGrid.Children.Add(_remoteListBox);

        var remoteCard = new Border
        {
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10),
            Margin = new Thickness(6, 10, 12, 12),
            Child = remoteGrid,
        };
        remoteCard[!Border.BackgroundProperty] = this.GetResourceObservable("AppCardBrush").ToBinding();
        remoteCard[!Border.BorderBrushProperty] = this.GetResourceObservable("AppBorderBrush").ToBinding();

        var dualPaneGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("310,*"),
        };
        dualPaneGrid.Children.Add(localCard);
        Grid.SetColumn(remoteCard, 1);
        dualPaneGrid.Children.Add(remoteCard);

        // 4. Inline Modal Dialog for Mkdir / Rename / Delete Confirm
        _modalTitle = new TextBlock { FontSize = 16, FontWeight = FontWeight.Bold };
        _modalPrompt = new TextBlock { FontSize = 12.5, TextWrapping = TextWrapping.Wrap };
        _modalPrompt[!TextBlock.ForegroundProperty] = this.GetResourceObservable("AppSecondaryTextBrush").ToBinding();
        _modalInputBox = new TextBox { FontSize = 13, Padding = new Thickness(10, 6) };

        _inlineModalOverlay = new Border { IsVisible = false };
        var modalCancelBtn = MakeBtn("取消", () => _inlineModalOverlay.IsVisible = false);
        var modalOkBtn = MakeBtn("确认", async () =>
        {
            var cb = _modalAcceptCallback;
            var val = _modalInputBox.Text ?? string.Empty;
            _inlineModalOverlay.IsVisible = false;
            if (cb != null) await cb(val);
        }, primary: true);

        var modalCard = new Border
        {
            MaxWidth = 420,
            CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(20, 16),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Child = new StackPanel
            {
                Spacing = 10,
                Children =
                {
                    _modalTitle,
                    _modalPrompt,
                    _modalInputBox,
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Spacing = 8,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Children = { modalCancelBtn, modalOkBtn },
                    },
                },
            },
        };
        modalCard[!Border.BackgroundProperty] = this.GetResourceObservable("AppCardBrush").ToBinding();
        modalCard[!Border.BorderBrushProperty] = this.GetResourceObservable("AppBorderBrush").ToBinding();

        _inlineModalOverlay.Child = modalCard;
        _inlineModalOverlay[!Border.BackgroundProperty] = this.GetResourceObservable("AppScrimBrush").ToBinding();

        var mainShell = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
        mainShell.Children.Add(topHeaderBorder);
        Grid.SetRow(dualPaneGrid, 1);
        mainShell.Children.Add(dualPaneGrid);

        Content = new Grid
        {
            Children =
            {
                mainShell,
                _inlineModalOverlay,
            },
        };

        RefreshLocalList();
    }

    private Control BuildRemoteColumnsRow(string c0, string c1, string c2, string c3, string c4, bool isHeader, bool isDir = false)
    {
        var g = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("64,*,96,144,136"),
            Margin = new Thickness(2, 1),
        };
        var t0 = new TextBlock
        {
            Text = c0,
            FontSize = 12,
            FontWeight = isHeader || isDir ? FontWeight.SemiBold : FontWeight.Normal,
        };
        if (isHeader)
            t0[!TextBlock.ForegroundProperty] = this.GetResourceObservable("AppSecondaryTextBrush").ToBinding();
        else if (isDir)
            t0[!TextBlock.ForegroundProperty] = this.GetResourceObservable("AppPrimaryBrush").ToBinding();

        var t1 = new TextBlock
        {
            Text = c1,
            FontSize = 12.5,
            FontWeight = isHeader ? FontWeight.SemiBold : FontWeight.Normal,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        var t2 = new TextBlock
        {
            Text = c2,
            FontSize = 12,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 0, 12, 0),
        };
        t2[!TextBlock.ForegroundProperty] = this.GetResourceObservable("AppSecondaryTextBrush").ToBinding();

        var t3 = new TextBlock
        {
            Text = c3,
            FontSize = 12,
        };
        t3[!TextBlock.ForegroundProperty] = this.GetResourceObservable("AppSecondaryTextBrush").ToBinding();

        var t4 = new TextBlock
        {
            Text = c4,
            FontSize = 12,
        };
        t4[!TextBlock.ForegroundProperty] = this.GetResourceObservable("AppSecondaryTextBrush").ToBinding();

        Grid.SetColumn(t0, 0);
        Grid.SetColumn(t1, 1);
        Grid.SetColumn(t2, 2);
        Grid.SetColumn(t3, 3);
        Grid.SetColumn(t4, 4);
        g.Children.Add(t0);
        g.Children.Add(t1);
        g.Children.Add(t2);
        g.Children.Add(t3);
        g.Children.Add(t4);
        return g;
    }

    private Button MakeBtn(string text, Action onClick, bool primary = false)
    {
        var b = new Button
        {
            Content = text,
            Padding = new Thickness(10, 4),
            FontSize = 12,
            CornerRadius = new CornerRadius(6),
        };
        b.Classes.Add(primary ? "cardConnectBtn" : "cardBtn");
        b.Click += (_, _) => onClick();
        return b;
    }

    public void NavigateLocal(string dirPath)
    {
        if (!Directory.Exists(dirPath)) return;
        _currentLocalPath = Path.GetFullPath(dirPath);
        _localPathBox.Text = _currentLocalPath;
        RefreshLocalList();
    }

    private void RefreshLocalList()
    {
        _localItems.Clear();
        try
        {
            var dirInfo = new DirectoryInfo(_currentLocalPath);
            if (!dirInfo.Exists) return;
            foreach (var d in (dirInfo.GetDirectories() ?? System.Array.Empty<DirectoryInfo>()).OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
            {
                if (d.Name.StartsWith('.')) continue;
                _localItems.Add(new LocalFileRow(d.Name, d.FullName, true, -1, "—"));
            }
            foreach (var f in (dirInfo.GetFiles() ?? System.Array.Empty<FileInfo>()).OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
            {
                if (f.Name.StartsWith('.')) continue;
                _localItems.Add(new LocalFileRow(f.Name, f.FullName, false, f.Length, LinuxSftpService.FormatReadableSize(f.Length)));
            }
        }
        catch { }
    }

    public override void StartSession()
    {
        CloseSession();
        var cts = new CancellationTokenSource();
        _sessionCts = cts;
        ConnectionState = SessionConnectionState.Connecting;
        StatusText = "连接中…";
        _transferStatusText.Text = $"正在连接 SFTP ({_profile.Host}:{_profile.Port})…";
        _ = ConnectAndLoadAsync(cts.Token);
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
        var svc = Interlocked.Exchange(ref _sftp, null);
        svc?.Dispose();
        ConnectionState = SessionConnectionState.Closed;
        StatusText = "已断开";
    }

    private async Task ConnectAndLoadAsync(CancellationToken ct)
    {
        try
        {
            var endpoint = SshEndpoint.Parse(_profile.Host, _profile.Port);
            var pins = new SshLocalHostPins(_workspace.Paths.SshPinsDir, _workspace.Protector);
            var trust = new SshTrustCoordinator(pins);
            var reviewer = HostKeyReviewer ?? ((_, _) => Task.FromResult<string?>(null));

            var svc = await trust.ConnectAfterTrustAsync(
                endpoint,
                reviewer,
                async (verifiedPin, innerCt) =>
                {
                    var sshCoord = _workspace.CreateLocalSshCoordinator();
                    var credStore = new SshDeviceCredentials(_workspace.Paths.SshDir, sshCoord.Scope, _profile, _workspace.Protector);
                    if (!credStore.Exists)
                        throw new InvalidOperationException($"主机“{_profile.Name}”未配置登录凭据。");
                    using var login = credStore.Load(verifiedPin);
                    return await LinuxSftpService.ConnectVerifiedAsync(
                        endpoint.Host,
                        endpoint.Port,
                        _profile.Username,
                        login.Key == null ? login.Password : null,
                        login.Key,
                        login.Passphrase,
                        verifiedPin,
                        innerCt);
                },
                ct).ConfigureAwait(false);

            _sftp = svc;
            var startDir = string.IsNullOrWhiteSpace(svc.WorkingDirectory) ? "/" : svc.WorkingDirectory;
            await Dispatcher.UIThread.InvokeAsync(async () =>
            {
                ConnectionState = SessionConnectionState.Connected;
                StatusText = "SFTP 在线";
                await NavigateRemoteAsync(startDir);
            });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _workspace.Logger.Warn("SFTP", ex.Message);
            Dispatcher.UIThread.Post(() =>
            {
                ConnectionState = SessionConnectionState.Faulted;
                StatusText = "连接失败";
                _transferStatusText.Text = $"SFTP 错误：{ex.Message}";
            });
        }
    }

    public async Task NavigateRemoteAsync(string targetPath)
    {
        if (_sftp == null) return;
        var clean = LinuxSftpService.NormalizeRemotePath(targetPath);
        _currentRemotePath = clean;
        _remotePathBox.Text = clean;
        RebuildBreadcrumbButtons(clean);
        await RefreshRemoteAsync();
    }

    public async Task RefreshRemoteAsync()
    {
        var svc = _sftp;
        var cts = _sessionCts;
        if (svc == null || cts == null || cts.IsCancellationRequested) return;
        try
        {
            var entries = await svc.ListDirectoryAsync(_currentRemotePath, _showHiddenCheck.IsChecked == true, cts.Token);
            _remoteItems.Clear();
            foreach (var e in entries)
                _remoteItems.Add(e);
            if (_remoteItems.Count > 0 && _remoteListBox.SelectedIndex < 0)
                _remoteListBox.SelectedIndex = 0;
            _transferStatusText.Text = $"当前目录共 {_remoteItems.Count} 项";
        }
        catch (Exception ex)
        {
            _transferStatusText.Text = $"读取目录失败：{ex.Message}";
        }
    }

    private void RebuildBreadcrumbButtons(string remotePath)
    {
        _breadcrumbPanel.Children.Clear();
        var segs = LinuxSftpService.BuildBreadcrumbs(remotePath);
        for (int i = 0; i < segs.Count; i++)
        {
            var seg = segs[i];
            var btn = new Button
            {
                Content = seg.Label,
                Padding = new Thickness(7, 3),
                FontSize = 11.5,
                CornerRadius = new CornerRadius(5),
            };
            btn.Classes.Add("cardBtn");
            var target = seg.FullPath;
            btn.Click += async (_, _) => await NavigateRemoteAsync(target);
            _breadcrumbPanel.Children.Add(btn);
        }
    }

    public async Task CreateRemoteFolderAsync(string folderName)
    {
        if (_sftp == null) throw new InvalidOperationException("SFTP 尚未连接。");
        await _sftp.CreateDirectoryAsync(_currentRemotePath, folderName, _sessionCts?.Token ?? default);
        _transferStatusText.Text = $"已创建目录：{folderName}";
        await RefreshRemoteAsync();
    }

    public async Task UploadLocalFileAsync(string localFilePath, string? remoteFileNameOverride = null)
    {
        if (_sftp == null) throw new InvalidOperationException("SFTP 尚未连接。");
        var name = remoteFileNameOverride ?? Path.GetFileName(localFilePath);
        var remoteDest = LinuxSftpService.CombineRemotePath(_currentRemotePath, name);
        _progressBar.Value = 0;
        _transferStatusText.Text = $"正在上传 {name}…";

        await _sftp.UploadFileAsync(
            localFilePath,
            remoteDest,
            p => Dispatcher.UIThread.Post(() =>
            {
                _progressBar.Value = Math.Round(p * 100.0);
                _transferStatusText.Text = $"正在上传 {name} ({_progressBar.Value.ToString("0", CultureInfo.InvariantCulture)}%)";
            }),
            _sessionCts?.Token ?? default);

        _progressBar.Value = 100;
        _transferStatusText.Text = $"上传完成：{name}";
        await RefreshRemoteAsync();
    }

    public async Task DownloadRemoteFileAsync(string remoteFileName, string localDestFilePath)
    {
        if (_sftp == null) throw new InvalidOperationException("SFTP 尚未连接。");
        var remoteSrc = remoteFileName.StartsWith('/')
            ? remoteFileName
            : LinuxSftpService.CombineRemotePath(_currentRemotePath, remoteFileName);
        var shortName = Path.GetFileName(remoteSrc);
        _progressBar.Value = 0;
        _transferStatusText.Text = $"正在下载 {shortName}…";

        await _sftp.DownloadFileAsync(
            remoteSrc,
            localDestFilePath,
            p => Dispatcher.UIThread.Post(() =>
            {
                _progressBar.Value = Math.Round(p * 100.0);
                _transferStatusText.Text = $"正在下载 {shortName} ({_progressBar.Value.ToString("0", CultureInfo.InvariantCulture)}%)";
            }),
            _sessionCts?.Token ?? default);

        _progressBar.Value = 100;
        _transferStatusText.Text = $"下载完成：{shortName}";
        RefreshLocalList();
    }

    public async Task RenameRemoteEntryAsync(string oldName, string newName)
    {
        if (_sftp == null) throw new InvalidOperationException("SFTP 尚未连接。");
        var oldPath = oldName.StartsWith('/') ? oldName : LinuxSftpService.CombineRemotePath(_currentRemotePath, oldName);
        var newPath = newName.StartsWith('/') ? newName : LinuxSftpService.CombineRemotePath(_currentRemotePath, newName);
        await _sftp.RenameAsync(oldPath, newPath, _sessionCts?.Token ?? default);
        _transferStatusText.Text = $"已重命名为：{Path.GetFileName(newPath)}";
        await RefreshRemoteAsync();
    }

    public async Task DeleteRemoteEntryAsync(string nameOrPath, bool isDirectory)
    {
        if (_sftp == null) throw new InvalidOperationException("SFTP 尚未连接。");
        var full = nameOrPath.StartsWith('/') ? nameOrPath : LinuxSftpService.CombineRemotePath(_currentRemotePath, nameOrPath);
        await _sftp.DeleteAsync(full, isDirectory, _sessionCts?.Token ?? default);
        _transferStatusText.Text = $"已删除：{Path.GetFileName(full)}";
        await RefreshRemoteAsync();
    }

    private void PromptNewFolder()
    {
        if (_sftp == null) return;
        ShowInlinePrompt("新建远端文件夹", $"在 {_currentRemotePath} 下创建目录：", "new-folder", includeTextBox: true,
            async name =>
            {
                if (!string.IsNullOrWhiteSpace(name))
                    await CreateRemoteFolderAsync(name.Trim());
            });
    }

    private void PromptRenameSelected()
    {
        if (_remoteListBox.SelectedItem is not SftpEntryItem item) return;
        ShowInlinePrompt("重命名远端项目", $"将“{item.Name}”重命名为：", item.Name, includeTextBox: true,
            async next =>
            {
                if (!string.IsNullOrWhiteSpace(next) && next.Trim() != item.Name)
                    await RenameRemoteEntryAsync(item.FullPath, LinuxSftpService.CombineRemotePath(_currentRemotePath, next.Trim()));
            });
    }

    private void PromptDeleteSelected()
    {
        if (_remoteListBox.SelectedItem is not SftpEntryItem item) return;
        ShowInlinePrompt(
            "确认删除远端项目",
            $"确定永久删除远端{item.TypeLabel}“{item.Name}”吗？此操作不可撤销。",
            string.Empty,
            includeTextBox: false,
            async _ => await DeleteRemoteEntryAsync(item.FullPath, item.IsDirectory));
    }

    private void ShowInlinePrompt(string title, string prompt, string initialText, bool includeTextBox, Func<string, Task> onAccept)
    {
        _modalTitle.Text = title;
        _modalPrompt.Text = prompt;
        _modalInputBox.Text = initialText;
        _modalInputBox.IsVisible = includeTextBox;
        _modalAcceptCallback = onAccept;
        _inlineModalOverlay.IsVisible = true;
    }

    private async Task TriggerUploadInteractiveAsync()
    {
        if (_sftp == null) return;
        if (_localListBox.SelectedItem is LocalFileRow { IsDirectory: false } selectedLocal)
        {
            await UploadLocalFileAsync(selectedLocal.FullPath);
            return;
        }
        var top = TopLevel.GetTopLevel(this);
        if (top?.StorageProvider != null)
        {
            var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "选择要上传到远端的文件",
                AllowMultiple = false,
            });
            var picked = files.FirstOrDefault()?.TryGetLocalPath();
            if (!string.IsNullOrEmpty(picked))
                await UploadLocalFileAsync(picked);
        }
    }

    private async Task TriggerDownloadSelectedAsync()
    {
        if (_sftp == null || _remoteListBox.SelectedItem is not SftpEntryItem { IsDirectory: false } item) return;
        var dest = Path.Combine(_currentLocalPath, item.Name);
        await DownloadRemoteFileAsync(item.FullPath, dest);
    }
}

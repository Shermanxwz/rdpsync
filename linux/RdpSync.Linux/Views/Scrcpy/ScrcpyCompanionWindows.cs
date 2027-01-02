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
using RdpSync.Linux.Core.Scrcpy;
using RdpSync.Linux.Core.Sync;

namespace RdpSync.Linux.Views.Scrcpy;

/// <summary>
/// ADB sync: remote Android file explorer window supporting breadcrumbs, quick directory pills,
/// upload, APK install, download, mkdir, rename, delete confirmation, transfer progress bar, and Dark/Light themes.
/// </summary>
public sealed class ScrcpyFileExplorerWindow : Window
{
    public sealed record FileRowItem(
        string Name,
        string FullPath,
        bool IsDirectory,
        long SizeBytes,
        string TypeLabel,
        string SizeText,
        string ModifiedText)
    {
        public string IconBadge => IsDirectory ? "[DIR]" : $"[{TypeLabel}]";
    }

    private readonly ScrcpySessionController? _controller;
    private readonly Func<string, CancellationToken, Task<IReadOnlyList<AdbDirEntry>>>? _listOverride;
    private readonly ObservableCollection<FileRowItem> _rows = new();
    private readonly StackPanel _breadcrumbPanel;
    private readonly TextBox _pathBox;
    private readonly ListBox _fileListBox;
    private readonly TextBlock _countBadgeText;
    private readonly TextBlock _statusText;
    private readonly Border _progressPanel;
    private readonly TextBlock _progressText;
    private readonly ProgressBar _progressBar;
    private readonly Border _modalOverlay;
    private readonly TextBlock _modalTitle;
    private readonly TextBlock _modalPrompt;
    private readonly TextBox _modalInput;
    private readonly Border _rootSurface;
    private Func<string, Task>? _modalAcceptCallback;

    private string _currentPath;
    private bool _busy;

    public Border CaptureSurface => _rootSurface;
    public string CurrentRemotePath => _currentPath;
    public IReadOnlyList<FileRowItem> CurrentRows => _rows;

    public ScrcpyFileExplorerWindow(
        ScrcpySessionController? controller,
        string deviceLabel,
        string initialPath = "/sdcard/Download",
        Func<string, CancellationToken, Task<IReadOnlyList<AdbDirEntry>>>? listOverride = null)
    {
        _controller = controller;
        _listOverride = listOverride;
        _currentPath = NormalizePath(initialPath);

        Title = $"远程手机文件管理 · {deviceLabel}";
        Width = 980;
        Height = 640;
        MinWidth = 640;
        MinHeight = 440;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var titleBlock = new TextBlock
        {
            Text = "远程手机文件管理器 (ADB Sync)",
            FontSize = 16,
            FontWeight = FontWeight.Bold,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var deviceBadge = new Border
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(9, 3),
            Background = new SolidColorBrush(Color.Parse("#2610B981")),
            BorderBrush = new SolidColorBrush(Color.Parse("#6610B981")),
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = deviceLabel,
                FontSize = 12,
                FontWeight = FontWeight.SemiBold,
                Foreground = new SolidColorBrush(Color.Parse("#FF10B981")),
            },
        };

        _countBadgeText = new TextBlock
        {
            Text = "0 项",
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _countBadgeText[!TextBlock.ForegroundProperty] = this.GetResourceObservable("AppSecondaryTextBrush").ToBinding();

        var actionRow = new WrapPanel { Orientation = Orientation.Horizontal };
        actionRow.Children.Add(MakeBtn("↑ 上级", async () => await NavigateUpAsync()));
        actionRow.Children.Add(MakeBtn("↻ 刷新", async () => await LoadDirectoryAsync(_currentPath)));
        actionRow.Children.Add(MakeBtn("+ 新建目录", PromptMkdir));
        actionRow.Children.Add(MakeBtn("↑ 上传文件", PickAndUploadFilesAsync, primary: true));
        actionRow.Children.Add(MakeBtn("⊞ 安装 APK", PickAndInstallApkAsync));
        actionRow.Children.Add(MakeBtn("↓ 下载", PickAndDownloadSelectedAsync));
        actionRow.Children.Add(MakeBtn("✎ 重命名", PromptRenameSelected));
        actionRow.Children.Add(MakeBtn("✕ 删除", PromptDeleteSelected, danger: true));

        var quickRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            Children =
            {
                new TextBlock
                {
                    Text = "快捷目录：",
                    FontSize = 12,
                    VerticalAlignment = VerticalAlignment.Center,
                    Foreground = new SolidColorBrush(Color.Parse("#FF94A3B8")),
                },
                MakeQuickPill("内部存储 (/sdcard)", "/sdcard"),
                MakeQuickPill("Download", "/sdcard/Download"),
                MakeQuickPill("DCIM 相册", "/sdcard/DCIM"),
                MakeQuickPill("临时目录 (/data/local/tmp)", "/data/local/tmp"),
            },
        };

        _breadcrumbPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 2,
            VerticalAlignment = VerticalAlignment.Center,
        };

        _pathBox = new TextBox
        {
            Text = _currentPath,
            FontSize = 12.5,
            Padding = new Thickness(10, 5),
            MinWidth = 260,
        };
        _pathBox.KeyDown += async (_, e) =>
        {
            if (e.Key == Key.Enter && !string.IsNullOrWhiteSpace(_pathBox.Text))
            {
                e.Handled = true;
                await LoadDirectoryAsync(_pathBox.Text);
            }
        };

        var goBtn = MakeBtn("跳转", async () =>
        {
            if (!string.IsNullOrWhiteSpace(_pathBox.Text))
                await LoadDirectoryAsync(_pathBox.Text);
        });

        var navGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,280,Auto") };
        navGrid.Children.Add(new ScrollViewer
        {
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            Content = _breadcrumbPanel,
        });
        Grid.SetColumn(_pathBox, 1);
        navGrid.Children.Add(_pathBox);
        Grid.SetColumn(goBtn, 2);
        navGrid.Children.Add(goBtn);

        _progressText = new TextBlock { FontSize = 12 };
        _progressBar = new ProgressBar
        {
            Minimum = 0,
            Maximum = 100,
            Value = 0,
            Height = 6,
            CornerRadius = new CornerRadius(3),
        };
        _progressPanel = new Border
        {
            IsVisible = false,
            Padding = new Thickness(0, 4, 0, 0),
            Child = new StackPanel
            {
                Spacing = 4,
                Children = { _progressText, _progressBar },
            },
        };

        var headerCard = new Border
        {
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(14, 12),
            Margin = new Thickness(14, 14, 14, 8),
            Child = new StackPanel
            {
                Spacing = 8,
                Children =
                {
                    new DockPanel
                    {
                        LastChildFill = false,
                        Children =
                        {
                            new StackPanel
                            {
                                Orientation = Orientation.Horizontal,
                                Spacing = 10,
                                Children = { titleBlock, deviceBadge, _countBadgeText },
                            },
                        },
                    },
                    actionRow,
                    quickRow,
                    navGrid,
                    _progressPanel,
                },
            },
        };
        headerCard[!Border.BackgroundProperty] = this.GetResourceObservable("AppCardBrush").ToBinding();
        headerCard[!Border.BorderBrushProperty] = this.GetResourceObservable("AppBorderBrush").ToBinding();

        var colHeader = BuildTableRow("类型", "文件 / 目录名称", "体积", "修改时间", isHeader: true);

        _fileListBox = new ListBox
        {
            ItemsSource = _rows,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
        };
        _fileListBox.ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<FileRowItem>((row, _) =>
        {
            if (row == null) return new Border();
            return BuildTableRow(row.IconBadge, row.Name, row.SizeText, row.ModifiedText, isHeader: false, isDir: row.IsDirectory);
        });
        _fileListBox.DoubleTapped += async (_, _) =>
        {
            if (_fileListBox.SelectedItem is FileRowItem { IsDirectory: true } dir)
                await LoadDirectoryAsync(dir.FullPath);
        };

        var tableCard = new Border
        {
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            Margin = new Thickness(14, 0, 14, 8),
            Padding = new Thickness(12, 8),
            Child = new Grid
            {
                RowDefinitions = new RowDefinitions("Auto,*"),
                Children =
                {
                    colHeader,
                    WithRow(_fileListBox, 1),
                },
            },
        };
        tableCard[!Border.BackgroundProperty] = this.GetResourceObservable("AppCardBrush").ToBinding();
        tableCard[!Border.BorderBrushProperty] = this.GetResourceObservable("AppBorderBrush").ToBinding();

        _statusText = new TextBlock
        {
            Text = "就绪",
            FontSize = 12,
            Margin = new Thickness(16, 0, 16, 12),
        };
        _statusText[!TextBlock.ForegroundProperty] = this.GetResourceObservable("AppSecondaryTextBrush").ToBinding();

        // Inline Modal Overlay
        _modalOverlay = new Border { IsVisible = false };
        _modalTitle = new TextBlock { FontSize = 15.5, FontWeight = FontWeight.Bold };
        _modalPrompt = new TextBlock { FontSize = 12.5, TextWrapping = TextWrapping.Wrap };
        _modalPrompt[!TextBlock.ForegroundProperty] = this.GetResourceObservable("AppSecondaryTextBrush").ToBinding();
        _modalInput = new TextBox { FontSize = 13, Padding = new Thickness(10, 6) };

        var cancelModalBtn = MakeBtn("取消", () =>
        {
            _modalOverlay.IsVisible = false;
            return Task.CompletedTask;
        });
        var okModalBtn = MakeBtn("确定", async () =>
        {
            var cb = _modalAcceptCallback;
            var txt = _modalInput.Text ?? string.Empty;
            _modalOverlay.IsVisible = false;
            if (cb != null) await cb(txt);
        }, primary: true);

        var modalCard = new Border
        {
            Width = 400,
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
                    _modalInput,
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Spacing = 8,
                        Children = { cancelModalBtn, okModalBtn },
                    },
                },
            },
        };
        modalCard[!Border.BackgroundProperty] = this.GetResourceObservable("AppCardBrush").ToBinding();
        modalCard[!Border.BorderBrushProperty] = this.GetResourceObservable("AppBorderBrush").ToBinding();
        _modalOverlay.Child = modalCard;
        _modalOverlay[!Border.BackgroundProperty] = this.GetResourceObservable("AppScrimBrush").ToBinding();

        var layoutGrid = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto") };
        layoutGrid.Children.Add(headerCard);
        Grid.SetRow(tableCard, 1);
        layoutGrid.Children.Add(tableCard);
        Grid.SetRow(_statusText, 2);
        layoutGrid.Children.Add(_statusText);

        _rootSurface = new Border
        {
            Child = new Grid
            {
                Children = { layoutGrid, _modalOverlay },
            },
        };
        _rootSurface[!Border.BackgroundProperty] = this.GetResourceObservable("AppBackgroundBrush").ToBinding();
        Content = _rootSurface;

        Opened += async (_, _) => await LoadDirectoryAsync(_currentPath);
    }

    private static T WithRow<T>(T control, int row) where T : Control
    {
        Grid.SetRow(control, row);
        return control;
    }

    private Control BuildTableRow(string c0, string c1, string c2, string c3, bool isHeader, bool isDir = false)
    {
        var g = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("84,*,110,160"),
            Margin = new Thickness(4, isHeader ? 4 : 2),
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
            FontWeight = isHeader || isDir ? FontWeight.SemiBold : FontWeight.Normal,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        if (isHeader)
            t1[!TextBlock.ForegroundProperty] = this.GetResourceObservable("AppSecondaryTextBrush").ToBinding();

        var t2 = new TextBlock { Text = c2, FontSize = 12 };
        t2[!TextBlock.ForegroundProperty] = this.GetResourceObservable("AppSecondaryTextBrush").ToBinding();

        var t3 = new TextBlock { Text = c3, FontSize = 12 };
        t3[!TextBlock.ForegroundProperty] = this.GetResourceObservable("AppSecondaryTextBrush").ToBinding();

        g.Children.Add(t0);
        Grid.SetColumn(t1, 1); g.Children.Add(t1);
        Grid.SetColumn(t2, 2); g.Children.Add(t2);
        Grid.SetColumn(t3, 3); g.Children.Add(t3);
        return g;
    }

    private Button MakeBtn(string label, Func<Task> onClick, bool primary = false, bool danger = false)
    {
        var b = new Button
        {
            Content = label,
            FontSize = 12,
            Padding = new Thickness(10, 5),
            Margin = new Thickness(0, 0, 6, 4),
            CornerRadius = new CornerRadius(6),
            Cursor = new Cursor(StandardCursorType.Hand),
        };
        if (primary)
        {
            b[!Button.BackgroundProperty] = this.GetResourceObservable("AppPrimaryBrush").ToBinding();
            b[!Button.ForegroundProperty] = this.GetResourceObservable("AppOnPrimaryBrush").ToBinding();
            b.FontWeight = FontWeight.SemiBold;
        }
        else if (danger)
        {
            b.Background = new SolidColorBrush(Color.Parse("#26EF4444"));
            b.Foreground = new SolidColorBrush(Color.Parse("#FFF87171"));
            b.BorderBrush = new SolidColorBrush(Color.Parse("#55EF4444"));
            b.BorderThickness = new Thickness(1);
        }
        b.Click += async (_, _) =>
        {
            if (_busy) return;
            await onClick();
        };
        return b;
    }

    private Button MakeQuickPill(string label, string targetPath)
    {
        var b = new Button
        {
            Content = label,
            FontSize = 11.5,
            Padding = new Thickness(8, 3),
            CornerRadius = new CornerRadius(5),
            Cursor = new Cursor(StandardCursorType.Hand),
        };
        b.Click += async (_, _) => await LoadDirectoryAsync(targetPath);
        return b;
    }

    public async Task LoadDirectoryAsync(string remotePath)
    {
        var target = NormalizePath(remotePath);
        _currentPath = target;
        _pathBox.Text = target;
        RebuildBreadcrumbs(target);
        _busy = true;
        _statusText.Text = $"正在读取 {target} ...";

        try
        {
            IReadOnlyList<AdbDirEntry> entries;
            if (_listOverride != null)
                entries = await _listOverride(target, CancellationToken.None);
            else if (_controller != null)
                entries = await _controller.ListFilesAsync(target);
            else
                entries = Array.Empty<AdbDirEntry>();

            _rows.Clear();
            var ordered = entries
                .Where(e => e.Name is not "." and not "..")
                .OrderByDescending(e => e.IsDirectory)
                .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase);

            foreach (var entry in ordered)
            {
                var full = CombineRemote(target, entry.Name);
                var ext = Path.GetExtension(entry.Name).ToLowerInvariant();
                var typeLabel = entry.IsDirectory
                    ? "目录"
                    : ext switch
                    {
                        ".apk" => "APK",
                        ".png" or ".jpg" or ".jpeg" or ".webp" => "图片",
                        ".mp4" or ".mkv" or ".mov" => "视频",
                        ".mp3" or ".flac" or ".ogg" or ".wav" => "音频",
                        ".zip" or ".tar" or ".gz" or ".7z" => "压缩",
                        ".pdf" or ".txt" or ".md" or ".json" or ".log" => "文档",
                        _ => "文件",
                    };
                var modText = entry.MtimeSeconds > 0
                    ? DateTimeOffset.FromUnixTimeSeconds(entry.MtimeSeconds).ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)
                    : "—";
                _rows.Add(new FileRowItem(
                    entry.Name,
                    full,
                    entry.IsDirectory,
                    entry.Size,
                    typeLabel,
                    entry.IsDirectory ? "—" : FormatSize(entry.Size),
                    modText));
            }

            if (_rows.Count > 0 && _fileListBox.SelectedIndex < 0)
                _fileListBox.SelectedIndex = 0;

            _countBadgeText.Text = $"共 {_rows.Count} 项";
            _statusText.Text = $"当前手机路径：{target}（双击目录可进入）";
        }
        catch (Exception ex)
        {
            _statusText.Text = $"读取目录失败：{ex.Message}";
        }
        finally
        {
            _busy = false;
        }
    }

    public async Task NavigateUpAsync()
    {
        if (_currentPath == "/") return;
        var idx = _currentPath.LastIndexOf('/');
        var parent = idx <= 0 ? "/" : _currentPath[..idx];
        await LoadDirectoryAsync(parent);
    }

    public async Task PushLocalFileAsync(string localPath)
    {
        if (_controller == null || !File.Exists(localPath)) return;
        var name = Path.GetFileName(localPath);
        var remote = CombineRemote(_currentPath, name);
        var fi = new FileInfo(localPath);
        ShowProgress($"正在上传 {name} ...", 0);
        try
        {
            await using var fs = File.OpenRead(localPath);
            await _controller.PushFileAsync(remote, fs, fi.Length, (sent, total) =>
            {
                var pct = total > 0 ? Math.Clamp(sent * 100.0 / total, 0, 100) : 50;
                Dispatcher.UIThread.Post(() => ShowProgress($"正在上传 {name} ({pct:0}%) ...", pct));
            });
            try { _controller.ScanFile(remote); } catch { }
            await LoadDirectoryAsync(_currentPath);
            _statusText.Text = $"已推送至 {remote}";
        }
        finally
        {
            HideProgress();
        }
    }

    public async Task<long> PullEntryToLocalAsync(string remoteName, string localDestPath)
    {
        if (_controller == null) throw new InvalidOperationException("Controller not connected.");
        var item = _rows.FirstOrDefault(r => string.Equals(r.Name, remoteName, StringComparison.Ordinal));
        var remoteFull = item?.FullPath ?? CombineRemote(_currentPath, remoteName);
        var expectedSize = item?.SizeBytes ?? 0;

        var destDir = Path.GetDirectoryName(localDestPath);
        if (!string.IsNullOrEmpty(destDir))
            Directory.CreateDirectory(destDir);

        ShowProgress($"正在下载 {remoteName} ...", 0);
        try
        {
            await using var fs = File.Create(localDestPath);
            var bytes = await _controller.PullFileAsync(remoteFull, fs, rx =>
            {
                var pct = expectedSize > 0 ? Math.Clamp(rx * 100.0 / expectedSize, 0, 100) : 50;
                Dispatcher.UIThread.Post(() => ShowProgress($"正在下载 {remoteName} ({FormatSize(rx)}) ...", pct));
            });
            _statusText.Text = $"已下载 {remoteName} ({FormatSize(bytes)}) -> {localDestPath}";
            return bytes;
        }
        finally
        {
            HideProgress();
        }
    }

    public async Task CreateSubdirectoryAsync(string folderName)
    {
        if (_controller == null || string.IsNullOrWhiteSpace(folderName)) return;
        await _controller.MkdirAsync(CombineRemote(_currentPath, folderName.Trim()));
        await LoadDirectoryAsync(_currentPath);
    }

    public async Task RenameEntryAsync(string oldName, string newName)
    {
        if (_controller == null || string.IsNullOrWhiteSpace(oldName) || string.IsNullOrWhiteSpace(newName)) return;
        await _controller.RenameAsync(CombineRemote(_currentPath, oldName), CombineRemote(_currentPath, newName.Trim()));
        await LoadDirectoryAsync(_currentPath);
    }

    public async Task DeleteEntryByNameAsync(string name)
    {
        if (_controller == null || string.IsNullOrWhiteSpace(name)) return;
        await _controller.DeleteAsync(CombineRemote(_currentPath, name));
        await LoadDirectoryAsync(_currentPath);
    }

    private void RebuildBreadcrumbs(string path)
    {
        _breadcrumbPanel.Children.Clear();
        AddCrumb("/", "/");
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var built = string.Empty;
        foreach (var part in parts)
        {
            _breadcrumbPanel.Children.Add(new TextBlock
            {
                Text = "›",
                Margin = new Thickness(3, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = new SolidColorBrush(Color.Parse("#FF64748B")),
            });
            built += "/" + part;
            AddCrumb(part, built);
        }
    }

    private void AddCrumb(string label, string fullPath)
    {
        var btn = new Button
        {
            Content = label,
            FontSize = 12,
            Padding = new Thickness(6, 2),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Cursor = new Cursor(StandardCursorType.Hand),
        };
        btn.Click += async (_, _) => await LoadDirectoryAsync(fullPath);
        _breadcrumbPanel.Children.Add(btn);
    }

    private Task PromptMkdir()
    {
        ShowModal("新建远程文件夹", $"在 {_currentPath} 下新建目录：", "NewFolder", showInput: true, async val =>
        {
            if (!string.IsNullOrWhiteSpace(val))
                await CreateSubdirectoryAsync(val);
        });
        return Task.CompletedTask;
    }

    private Task PromptRenameSelected()
    {
        if (_fileListBox.SelectedItem is not FileRowItem item)
        {
            _statusText.Text = "请先选择要重命名的文件或文件夹。";
            return Task.CompletedTask;
        }
        ShowModal("重命名", $"将“{item.Name}”重命名为：", item.Name, showInput: true, async val =>
        {
            if (!string.IsNullOrWhiteSpace(val) && val.Trim() != item.Name)
                await RenameEntryAsync(item.Name, val);
        });
        return Task.CompletedTask;
    }

    private Task PromptDeleteSelected()
    {
        if (_fileListBox.SelectedItem is not FileRowItem item)
        {
            _statusText.Text = "请先选择要删除的远程文件或目录。";
            return Task.CompletedTask;
        }
        ShowModal("确认删除远程项目", $"确定要删除远程{(item.IsDirectory ? "文件夹" : "文件")}“{item.Name}”吗？此操作不可撤销。", string.Empty, showInput: false, async _ =>
        {
            await DeleteEntryByNameAsync(item.Name);
        });
        return Task.CompletedTask;
    }

    private async Task PickAndUploadFilesAsync()
    {
        if (_controller == null || StorageProvider == null) return;
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "选择要上传到手机的文件",
            AllowMultiple = true,
        });
        foreach (var file in files)
        {
            var local = file.TryGetLocalPath();
            if (!string.IsNullOrEmpty(local))
                await PushLocalFileAsync(local);
        }
    }

    private async Task PickAndInstallApkAsync()
    {
        if (_controller == null || StorageProvider == null) return;
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "选择要安装的 APK 安装包",
            AllowMultiple = false,
        });
        var local = files.FirstOrDefault()?.TryGetLocalPath();
        if (string.IsNullOrEmpty(local) || !File.Exists(local)) return;

        var name = Path.GetFileName(local);
        var fi = new FileInfo(local);
        ShowProgress($"正在推送并安装 {name} ...", 0);
        try
        {
            await using var fs = File.OpenRead(local);
            var res = await _controller.InstallApkAsync(fs, fi.Length, (sent, total) =>
            {
                var pct = total > 0 ? Math.Clamp(sent * 100.0 / total, 0, 95) : 50;
                Dispatcher.UIThread.Post(() => ShowProgress($"正在安装 {name} ({pct:0}%) ...", pct));
            });
            _statusText.Text = res.Success ? $"APK 安装成功：{name}" : $"APK 安装失败：{res.Output}";
        }
        catch (Exception ex)
        {
            _statusText.Text = $"APK 安装失败：{ex.Message}";
        }
        finally
        {
            HideProgress();
        }
    }

    private async Task PickAndDownloadSelectedAsync()
    {
        if (_controller == null || StorageProvider == null) return;
        if (_fileListBox.SelectedItem is not FileRowItem item || item.IsDirectory)
        {
            _statusText.Text = "请先选择一个远程文件后再下载。";
            return;
        }
        var target = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "保存远程文件到本地",
            SuggestedFileName = item.Name,
        });
        var local = target?.TryGetLocalPath();
        if (!string.IsNullOrEmpty(local))
            await PullEntryToLocalAsync(item.Name, local);
    }

    private void ShowModal(string title, string prompt, string initialText, bool showInput, Func<string, Task> onAccept)
    {
        _modalTitle.Text = title;
        _modalPrompt.Text = prompt;
        _modalInput.Text = initialText;
        _modalInput.IsVisible = showInput;
        _modalAcceptCallback = onAccept;
        _modalOverlay.IsVisible = true;
    }

    private void ShowProgress(string text, double pct)
    {
        _progressPanel.IsVisible = true;
        _progressText.Text = text;
        _progressBar.Value = pct;
    }

    private void HideProgress() => _progressPanel.IsVisible = false;

    private static string NormalizePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "/sdcard";
        var cleaned = path.Trim().Replace('\\', '/');
        if (!cleaned.StartsWith('/')) cleaned = "/" + cleaned;
        return cleaned.Length > 1 ? cleaned.TrimEnd('/') : "/";
    }

    private static string CombineRemote(string dir, string name) =>
        dir == "/" ? "/" + name : dir.TrimEnd('/') + "/" + name;

    private static string FormatSize(long bytes)
    {
        if (bytes < 0) return "—";
        if (bytes < 1024) return $"{bytes} B";
        double kb = bytes / 1024.0;
        if (kb < 1024.0) return $"{kb:0.0} KB";
        double mb = kb / 1024.0;
        if (mb < 1024.0) return $"{mb:0.0} MB";
        return $"{mb / 1024.0:0.00} GB";
    }
}

/// <summary>
/// Lists installed Android packages via scrcpy-server list_apps / pm list packages with live search and 1-click launch.
/// </summary>
public sealed class ScrcpyAppLauncherWindow : Window
{
    public sealed record AppRow(string Name, string PackageName, bool IsSystem)
    {
        public string Badge => IsSystem ? "系统" : "用户";
    }

    private readonly ScrcpySessionController _controller;
    private readonly ObservableCollection<AppRow> _filtered = new();
    private readonly TextBox _searchBox;
    private readonly ListBox _listBox;
    private readonly TextBlock _statusText;
    private readonly Border _rootSurface;
    private List<AppRow> _all = new();
    private int _filterMode; // 0 = all, 1 = user, 2 = system

    public Border CaptureSurface => _rootSurface;
    public IReadOnlyList<AppRow> AllLoadedApps => _all;

    public ScrcpyAppLauncherWindow(ScrcpySessionController controller, string? deviceName = null)
    {
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
        Title = string.IsNullOrWhiteSpace(deviceName) ? "远程应用启动器" : $"远程应用启动器 · {deviceName}";
        Width = 620;
        Height = 560;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        _searchBox = new TextBox
        {
            Watermark = "搜索应用名称或包名 (如 settings / chrome)...",
            FontSize = 13,
            Padding = new Thickness(10, 6),
        };
        _searchBox.TextChanged += (_, _) => ApplyFilter();

        var filterAllBtn = MakeFilterBtn("全部", 0);
        var filterUserBtn = MakeFilterBtn("用户应用", 1);
        var filterSysBtn = MakeFilterBtn("系统应用", 2);
        var refreshBtn = new Button
        {
            Content = "↻ 刷新",
            FontSize = 12,
            Padding = new Thickness(10, 5),
            CornerRadius = new CornerRadius(6),
        };
        refreshBtn.Click += async (_, _) => await ReloadAppsAsync();

        var launchBtn = new Button
        {
            Content = "启动选中应用",
            FontSize = 12.5,
            FontWeight = FontWeight.SemiBold,
            Padding = new Thickness(14, 6),
            CornerRadius = new CornerRadius(6),
        };
        launchBtn[!Button.BackgroundProperty] = this.GetResourceObservable("AppPrimaryBrush").ToBinding();
        launchBtn[!Button.ForegroundProperty] = this.GetResourceObservable("AppOnPrimaryBrush").ToBinding();
        launchBtn.Click += (_, _) => LaunchSelected();

        _listBox = new ListBox
        {
            ItemsSource = _filtered,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
        };
        _listBox.ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<AppRow>((row, _) =>
        {
            if (row == null) return new Border();
            var g = new Grid { ColumnDefinitions = new ColumnDefinitions("58,*,220"), Margin = new Thickness(4, 2) };
            var badge = new TextBlock
            {
                Text = $"[{row.Badge}]",
                FontSize = 11.5,
                Foreground = new SolidColorBrush(Color.Parse(row.IsSystem ? "#FF94A3B8" : "#FF10B981")),
            };
            var name = new TextBlock { Text = row.Name, FontSize = 13, FontWeight = FontWeight.SemiBold };
            var pkg = new TextBlock { Text = row.PackageName, FontSize = 11.5, Foreground = new SolidColorBrush(Color.Parse("#FF94A3B8")) };
            g.Children.Add(badge);
            Grid.SetColumn(name, 1); g.Children.Add(name);
            Grid.SetColumn(pkg, 2); g.Children.Add(pkg);
            return g;
        });
        _listBox.DoubleTapped += (_, _) => LaunchSelected();

        _statusText = new TextBlock { Text = "正在读取应用列表...", FontSize = 12 };
        _statusText[!TextBlock.ForegroundProperty] = this.GetResourceObservable("AppSecondaryTextBrush").ToBinding();

        var card = new Border
        {
            Margin = new Thickness(14),
            Padding = new Thickness(16),
            CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(1),
            Child = new Grid
            {
                RowDefinitions = new RowDefinitions("Auto,Auto,*,Auto"),
                Children =
                {
                    _searchBox,
                    WithGridRow(new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Spacing = 6,
                        Margin = new Thickness(0, 8, 0, 8),
                        Children = { filterAllBtn, filterUserBtn, filterSysBtn, refreshBtn },
                    }, 1),
                    WithGridRow(_listBox, 2),
                    WithGridRow(new DockPanel
                    {
                        Margin = new Thickness(0, 10, 0, 0),
                        Children =
                        {
                            WithDock(launchBtn, Dock.Right),
                            _statusText,
                        },
                    }, 3),
                },
            },
        };
        card[!Border.BackgroundProperty] = this.GetResourceObservable("AppCardBrush").ToBinding();
        card[!Border.BorderBrushProperty] = this.GetResourceObservable("AppBorderBrush").ToBinding();

        _rootSurface = new Border { Child = card };
        _rootSurface[!Border.BackgroundProperty] = this.GetResourceObservable("AppBackgroundBrush").ToBinding();
        Content = _rootSurface;

        Opened += async (_, _) => await ReloadAppsAsync();
    }

    private static T WithGridRow<T>(T c, int r) where T : Control { Grid.SetRow(c, r); return c; }
    private static T WithDock<T>(T c, Dock d) where T : Control { DockPanel.SetDock(c, d); return c; }

    private Button MakeFilterBtn(string label, int mode)
    {
        var b = new Button { Content = label, FontSize = 12, Padding = new Thickness(10, 4), CornerRadius = new CornerRadius(6) };
        b.Click += (_, _) => { _filterMode = mode; ApplyFilter(); };
        return b;
    }

    public async Task ReloadAppsAsync()
    {
        _statusText.Text = "正在获取远程手机应用列表...";
        try
        {
            var apps = await _controller.QueryAppsAsync();
            _all = apps.Select(a => new AppRow(a.Name, a.PackageName, a.IsSystem)).ToList();
            ApplyFilter();
            _statusText.Text = $"共 {_all.Count} 个应用 · 双击或点击右侧按钮启动";
        }
        catch (Exception ex)
        {
            _statusText.Text = $"获取应用列表失败：{ex.Message}";
        }
    }

    private void ApplyFilter()
    {
        var q = (_searchBox.Text ?? string.Empty).Trim();
        _filtered.Clear();
        foreach (var a in _all)
        {
            if (_filterMode == 1 && a.IsSystem) continue;
            if (_filterMode == 2 && !a.IsSystem) continue;
            if (!string.IsNullOrEmpty(q)
                && !a.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
                && !a.PackageName.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            _filtered.Add(a);
        }
        if (_filtered.Count > 0 && _listBox.SelectedIndex < 0)
            _listBox.SelectedIndex = 0;
    }

    public void LaunchPackage(string packageName)
    {
        _controller.StartApp(packageName);
        _statusText.Text = $"已发送启动请求：{packageName}";
    }

    private void LaunchSelected()
    {
        if (_listBox.SelectedItem is not AppRow row) return;
        LaunchPackage(row.PackageName);
    }
}

/// <summary>
/// Standalone Android 11+ Wireless Debugging Pairing window (adb pair host:port code).
/// </summary>
public sealed class ScrcpyWirelessPairWindow : Window
{
    private readonly RdpSyncWorkspace _workspace;
    private readonly TextBox _endpointBox;
    private readonly TextBox _codeBox;
    private readonly TextBox _connectPortBox;
    private readonly TextBox _nameBox;
    private readonly TextBlock _resultText;
    private readonly Button _pairBtn;
    private readonly Button _saveBtn;

    public string? PairedHost { get; private set; }
    public ScrcpyProfile? SavedProfile { get; private set; }

    public ScrcpyWirelessPairWindow(RdpSyncWorkspace workspace)
    {
        _workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
        Title = "Android 11+ 无线调试配对 (ADB Pair)";
        Width = 480;
        Height = 420;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        _nameBox = new TextBox { Text = "无线 Android 设备", Padding = new Thickness(10, 6) };
        _endpointBox = new TextBox { Watermark = "192.168.1.50:37123", Padding = new Thickness(10, 6) };
        _codeBox = new TextBox { Watermark = "6 位无线配对码", Padding = new Thickness(10, 6) };
        _connectPortBox = new TextBox { Text = "5555", Padding = new Thickness(10, 6) };

        _resultText = new TextBlock { FontSize = 12.5, TextWrapping = TextWrapping.Wrap, IsVisible = false };

        _pairBtn = new Button
        {
            Content = "执行 ADB 无线配对",
            FontWeight = FontWeight.SemiBold,
            Padding = new Thickness(14, 7),
            CornerRadius = new CornerRadius(6),
        };
        _pairBtn[!Button.BackgroundProperty] = this.GetResourceObservable("AppPrimaryBrush").ToBinding();
        _pairBtn[!Button.ForegroundProperty] = this.GetResourceObservable("AppOnPrimaryBrush").ToBinding();
        _pairBtn.Click += async (_, _) => await RunPairAsync();

        _saveBtn = new Button
        {
            Content = "保存为无线设备卡片",
            Padding = new Thickness(14, 7),
            CornerRadius = new CornerRadius(6),
            IsVisible = false,
        };
        _saveBtn.Click += (_, _) => SavePairedCard();

        var root = new Border
        {
            Padding = new Thickness(20),
            Child = new StackPanel
            {
                Spacing = 10,
                Children =
                {
                    new TextBlock { Text = "Android 11+ 无线调试配对", FontSize = 16.5, FontWeight = FontWeight.Bold },
                    new TextBlock { Text = "设备名称：", FontSize = 12 },
                    _nameBox,
                    new TextBlock { Text = "配对地址与端口 (IP:配对端口)：", FontSize = 12 },
                    _endpointBox,
                    new TextBlock { Text = "6 位无线配对码：", FontSize = 12 },
                    _codeBox,
                    new TextBlock { Text = "配对后无线连接端口 (如 5555 或无线调试页显示端口)：", FontSize = 12 },
                    _connectPortBox,
                    _resultText,
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Spacing = 10,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Children = { _saveBtn, _pairBtn },
                    },
                },
            },
        };
        root[!Border.BackgroundProperty] = this.GetResourceObservable("AppBackgroundBrush").ToBinding();
        Content = root;
    }

    private async Task RunPairAsync()
    {
        var raw = (_endpointBox.Text ?? string.Empty).Trim();
        var code = (_codeBox.Text ?? string.Empty).Trim();
        var idx = raw.LastIndexOf(':');
        if (idx <= 0 || idx >= raw.Length - 1 ||
            !int.TryParse(raw[(idx + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var port) ||
            port is < 1 or > 65535)
        {
            ShowStatus("请输入正确的配对地址与端口，例如 192.168.1.50:37123", isError: true);
            return;
        }
        if (code.Length < 4)
        {
            ShowStatus("请输入手机无线调试弹窗上显示的 6 位配对码。", isError: true);
            return;
        }

        var host = raw[..idx].Trim('[', ']');
        _pairBtn.IsEnabled = false;
        ShowStatus($"正在向 {host}:{port} 发起 ADB TLS 配对...", isError: false);
        try
        {
            var bridge = new AdbHostBridgeClient();
            var output = await bridge.PairWirelessAsync(host, port, code);
            PairedHost = host;
            _saveBtn.IsVisible = true;
            ShowStatus($"配对成功：{output}", isError: false);
        }
        catch (Exception ex)
        {
            ShowStatus($"配对失败：{ex.Message}", isError: true);
        }
        finally
        {
            _pairBtn.IsEnabled = true;
        }
    }

    private void SavePairedCard()
    {
        if (string.IsNullOrWhiteSpace(PairedHost)) return;
        if (!int.TryParse((_connectPortBox.Text ?? "5555").Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var port)
            || port is < 1 or > 65535)
        {
            port = 5555;
        }

        var all = _workspace.ScrcpyStore.LoadAll();
        var sortOrder = all.Select(x => x.SortOrder).DefaultIfEmpty(-1).Max() + 1;
        var profile = new ScrcpyProfile
        {
            Name = string.IsNullOrWhiteSpace(_nameBox.Text) ? $"Android ({PairedHost})" : _nameBox.Text.Trim(),
            ConnectionMode = ScrcpyConnectionMode.Tcp,
            AdbHost = PairedHost,
            AdbPort = port,
            RemoteAdbHost = PairedHost,
            RemoteAdbPort = port,
            SortOrder = sortOrder,
        };
        _workspace.ScrcpyStore.Upsert(profile);
        SavedProfile = profile;
        Close();
    }

    private void ShowStatus(string text, bool isError)
    {
        _resultText.IsVisible = true;
        _resultText.Text = text;
        _resultText.Foreground = new SolidColorBrush(Color.Parse(isError ? "#FFF87171" : "#FF10B981"));
    }
}

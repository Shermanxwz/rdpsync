// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using _1RM.Service.Scrcpy.Adb;
using _1RM.Service.Scrcpy.Media;
using Microsoft.Win32;

namespace _1RM.View.Scrcpy;

[SupportedOSPlatform("windows")]
public partial class ScrcpyFileExplorerWindow : Window
{
    public sealed record FileRowItem(
        string Name,
        string FullPath,
        bool IsDirectory,
        long SizeBytes,
        string TypeLabel,
        string SizeText,
        string ModifiedText);

    private readonly ScrcpySessionController? _controller;
    private readonly Func<string, CancellationToken, Task<IReadOnlyList<AdbDirEntry>>>? _listOverride;
    private readonly ObservableCollection<FileRowItem> _rows = new();
    private string _currentPath = "/sdcard/Download";
    private bool _busy;

    public ScrcpyFileExplorerWindow(
        ScrcpySessionController? controller,
        string deviceLabel,
        string initialPath = "/sdcard/Download",
        Func<string, CancellationToken, Task<IReadOnlyList<AdbDirEntry>>>? listOverride = null)
        : this(deviceLabel, controller, initialPath, listOverride)
    {
    }

    public ScrcpyFileExplorerWindow(
        string deviceLabel,
        ScrcpySessionController? controller,
        string initialPath = "/sdcard/Download",
        Func<string, CancellationToken, Task<IReadOnlyList<AdbDirEntry>>>? listOverride = null)
    {
        InitializeComponent();
        _controller = controller;
        _listOverride = listOverride;
        _currentPath = NormalizePath(initialPath);
        Title = $"远程手机文件管理 · {deviceLabel}";
        TxtDeviceBadge.Text = deviceLabel;
        FileListView.ItemsSource = _rows;
        Loaded += async (_, _) => await LoadDirectoryAsync(_currentPath);
    }

    public async Task LoadDirectoryAsync(string remotePath)
    {
        var target = NormalizePath(remotePath);
        _currentPath = target;
        RebuildBreadcrumbs(target);
        SetBusy(true, $"正在读取 {target} ...");
        try
        {
            IReadOnlyList<AdbDirEntry> entries;
            if (_listOverride is not null)
                entries = await _listOverride(target, CancellationToken.None);
            else if (_controller is not null)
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
                    ? "文件夹"
                    : ext switch
                    {
                        ".apk" => "APK",
                        ".png" or ".jpg" or ".jpeg" or ".webp" => "图片",
                        ".mp4" or ".mkv" or ".mov" => "视频",
                        ".mp3" or ".flac" or ".ogg" or ".wav" => "音频",
                        ".zip" or ".tar" or ".gz" or ".7z" => "压缩包",
                        ".pdf" or ".txt" or ".md" or ".json" => "文档",
                        _ => "文件",
                    };
                var modText = entry.ModifiedTimeUnix > 0
                    ? DateTimeOffset.FromUnixTimeSeconds(entry.ModifiedTimeUnix).ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)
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

            TxtCount.Text = $"{_rows.Count} 项";
            TxtStatus.Text = $"当前目录：{target}";
        }
        catch (Exception ex)
        {
            TxtStatus.Text = $"读取目录失败：{ex.Message}";
        }
        finally
        {
            SetBusy(false, null);
        }
    }

    private void RebuildBreadcrumbs(string path)
    {
        BreadcrumbPanel.Children.Clear();
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var built = string.Empty;

        AddCrumb("/", "/");
        for (int i = 0; i < parts.Length; i++)
        {
            BreadcrumbPanel.Children.Add(new TextBlock
            {
                Text = "›",
                Margin = new Thickness(4, 0, 4, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = (Brush)FindResource("RsTextSecondaryBrush"),
            });
            built += "/" + parts[i];
            AddCrumb(parts[i], built);
        }
    }

    private void AddCrumb(string label, string fullPath)
    {
        var btn = new Button
        {
            Content = label,
            Tag = fullPath,
            Padding = new Thickness(6, 2, 6, 2),
            Cursor = Cursors.Hand,
            FontSize = 12.5,
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            FocusVisualStyle = null,
        };
        btn.SetResourceReference(ForegroundProperty, "RsTextPrimaryBrush");
        btn.Click += async (_, _) => await LoadDirectoryAsync(fullPath);
        BreadcrumbPanel.Children.Add(btn);
    }

    private async void BtnUp_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPath == "/") return;
        var idx = _currentPath.LastIndexOf('/');
        var parent = idx <= 0 ? "/" : _currentPath[..idx];
        await LoadDirectoryAsync(parent);
    }

    private async void QuickPath_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string p })
            await LoadDirectoryAsync(p);
    }

    private async void BtnRefresh_Click(object sender, RoutedEventArgs e) => await LoadDirectoryAsync(_currentPath);

    private async void FileListView_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (FileListView.SelectedItem is FileRowItem { IsDirectory: true } dir)
            await LoadDirectoryAsync(dir.FullPath);
    }

    private async void BtnUpload_Click(object sender, RoutedEventArgs e)
    {
        if (_controller is null) return;
        var dlg = new OpenFileDialog
        {
            Title = "选择要上传到远程手机的文件",
            Multiselect = true,
            CheckFileExists = true,
        };
        if (dlg.ShowDialog(this) == true && dlg.FileNames.Length > 0)
            await UploadFilesAsync(dlg.FileNames);
    }

    private async void BtnInstallApk_Click(object sender, RoutedEventArgs e)
    {
        if (_controller is null) return;
        var dlg = new OpenFileDialog
        {
            Title = "选择要安装的 Android APK 安装包",
            Filter = "Android 应用安装包 (*.apk)|*.apk",
            Multiselect = false,
            CheckFileExists = true,
        };
        if (dlg.ShowDialog(this) == true)
            await InstallApkFileAsync(dlg.FileName);
    }

    private async void BtnDownload_Click(object sender, RoutedEventArgs e)
    {
        if (_controller is null) return;
        if (FileListView.SelectedItem is not FileRowItem item || item.IsDirectory)
        {
            TxtStatus.Text = "请选择一个远程文件后再下载。";
            return;
        }
        var dlg = new SaveFileDialog
        {
            Title = "保存远程文件到本地",
            FileName = item.Name,
        };
        if (dlg.ShowDialog(this) != true) return;

        ShowProgress($"正在下载 {item.Name}...", 0);
        try
        {
            await using var fs = File.Create(dlg.FileName);
            await _controller.PullFileAsync(item.FullPath, fs, received =>
            {
                var pct = item.SizeBytes > 0 ? Math.Clamp(received * 100.0 / item.SizeBytes, 0, 100) : 50;
                Dispatcher.BeginInvoke(() => ShowProgress($"正在下载 {item.Name} ({FormatSize(received)})...", pct));
            });
            TxtStatus.Text = $"已下载到：{dlg.FileName}";
        }
        catch (Exception ex)
        {
            TxtStatus.Text = $"下载失败：{ex.Message}";
        }
        finally
        {
            HideProgress();
        }
    }

    private async void BtnMkdir_Click(object sender, RoutedEventArgs e)
    {
        if (_controller is null) return;
        var name = PromptInput("新建文件夹", "请输入新文件夹名称：", "NewFolder");
        if (string.IsNullOrWhiteSpace(name)) return;
        try
        {
            await _controller.MkdirAsync(CombineRemote(_currentPath, name.Trim()));
            await LoadDirectoryAsync(_currentPath);
        }
        catch (Exception ex)
        {
            TxtStatus.Text = $"新建文件夹失败：{ex.Message}";
        }
    }

    private async void BtnRename_Click(object sender, RoutedEventArgs e)
    {
        if (_controller is null) return;
        if (FileListView.SelectedItem is not FileRowItem item) return;
        var next = PromptInput("重命名", $"将“{item.Name}”重命名为：", item.Name);
        if (string.IsNullOrWhiteSpace(next) || next.Trim() == item.Name) return;
        try
        {
            await _controller.RenameAsync(item.FullPath, CombineRemote(_currentPath, next.Trim()));
            await LoadDirectoryAsync(_currentPath);
        }
        catch (Exception ex)
        {
            TxtStatus.Text = $"重命名失败：{ex.Message}";
        }
    }

    private async void BtnDelete_Click(object sender, RoutedEventArgs e)
    {
        if (_controller is null) return;
        if (FileListView.SelectedItem is not FileRowItem item) return;
        if (MessageBox.Show(this, $"确定要删除远程{(item.IsDirectory ? "文件夹" : "文件")}“{item.Name}”吗？",
                "确认删除", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        try
        {
            await _controller.DeleteAsync(item.FullPath);
            await LoadDirectoryAsync(_currentPath);
        }
        catch (Exception ex)
        {
            TxtStatus.Text = $"删除失败：{ex.Message}";
        }
    }

    private async void FileListView_Drop(object sender, DragEventArgs e)
    {
        if (_controller is null || !e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        var files = (string[])e.Data.GetData(DataFormats.FileDrop);
        if (files is null || files.Length == 0) return;

        var apks = files.Where(f => f.EndsWith(".apk", StringComparison.OrdinalIgnoreCase)).ToArray();
        var others = files.Where(f => !f.EndsWith(".apk", StringComparison.OrdinalIgnoreCase) && File.Exists(f)).ToArray();
        foreach (var apk in apks) await InstallApkFileAsync(apk);
        if (others.Length > 0) await UploadFilesAsync(others);
    }

    private async Task UploadFilesAsync(IEnumerable<string> localPaths)
    {
        if (_controller is null) return;
        int ok = 0;
        foreach (var local in localPaths)
        {
            if (!File.Exists(local)) continue;
            var name = Path.GetFileName(local);
            var remote = CombineRemote(_currentPath, name);
            var fi = new FileInfo(local);
            ShowProgress($"正在上传 {name}...", 0);
            try
            {
                await using var fs = File.OpenRead(local);
                await _controller.PushFileAsync(remote, fs, fi.Length, (sent, total) =>
                {
                    var pct = total > 0 ? Math.Clamp(sent * 100.0 / total, 0, 100) : 50;
                    Dispatcher.BeginInvoke(() => ShowProgress($"正在上传 {name} ({pct:0}%)...", pct));
                });
                try { _controller.ScanFile(remote); } catch { }
                ok++;
            }
            catch (Exception ex)
            {
                TxtStatus.Text = $"上传 {name} 失败：{ex.Message}";
            }
        }
        HideProgress();
        if (ok > 0)
        {
            await LoadDirectoryAsync(_currentPath);
            TxtStatus.Text = $"已上传 {ok} 个文件并通知手机媒体库刷新。";
        }
    }

    private async Task InstallApkFileAsync(string apkPath)
    {
        if (_controller is null || !File.Exists(apkPath)) return;
        var name = Path.GetFileName(apkPath);
        var fi = new FileInfo(apkPath);
        ShowProgress($"正在推送并安装 {name}...", 0);
        try
        {
            await using var fs = File.OpenRead(apkPath);
            var res = await _controller.InstallApkAsync(fs, fi.Length, (sent, total) =>
            {
                var pct = total > 0 ? Math.Clamp(sent * 100.0 / total, 0, 95) : 50;
                Dispatcher.BeginInvoke(() => ShowProgress($"正在安装 {name} ({pct:0}%)...", pct));
            });
            TxtStatus.Text = res.Success ? $"APK 安装成功：{name}" : $"APK 安装失败：{res.Output}";
        }
        catch (Exception ex)
        {
            TxtStatus.Text = $"APK 安装失败：{ex.Message}";
        }
        finally
        {
            HideProgress();
        }
    }

    private void ShowProgress(string text, double percent)
    {
        ProgressPanel.Visibility = Visibility.Visible;
        TxtProgress.Text = text;
        TransferProgressBar.Value = percent;
    }

    private void HideProgress() => ProgressPanel.Visibility = Visibility.Collapsed;

    private void SetBusy(bool busy, string? statusText)
    {
        _busy = busy;
        BtnUpload.IsEnabled = !busy;
        BtnInstallApk.IsEnabled = !busy;
        BtnDownload.IsEnabled = !busy;
        BtnMkdir.IsEnabled = !busy;
        BtnRename.IsEnabled = !busy;
        BtnDelete.IsEnabled = !busy;
        BtnRefresh.IsEnabled = !busy;
        if (!string.IsNullOrEmpty(statusText)) TxtStatus.Text = statusText;
    }

    private string? PromptInput(string title, string label, string initial)
    {
        var dlg = new Window
        {
            Owner = this,
            Title = title,
            Width = 420,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
        };
        dlg.SetResourceReference(BackgroundProperty, "RsBackgroundBrush");
        dlg.SetResourceReference(ForegroundProperty, "RsTextPrimaryBrush");

        var sp = new StackPanel { Margin = new Thickness(20) };
        sp.Children.Add(new TextBlock { Text = label, FontSize = 13, Margin = new Thickness(0, 0, 0, 8) });
        var tb = new TextBox { Text = initial, Padding = new Thickness(10, 6, 10, 6), FontSize = 13 };
        tb.SetResourceReference(BackgroundProperty, "RsCardBrush");
        tb.SetResourceReference(ForegroundProperty, "RsTextPrimaryBrush");
        tb.SetResourceReference(BorderBrushProperty, "RsBorderBrush");
        sp.Children.Add(tb);

        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        var cancel = new Button { Content = "取消", Width = 78, Height = 32, Margin = new Thickness(0, 0, 8, 0), IsCancel = true };
        var ok = new Button { Content = "确定", Width = 78, Height = 32, IsDefault = true };
        ok.Click += (_, _) => dlg.DialogResult = true;
        row.Children.Add(cancel);
        row.Children.Add(ok);
        sp.Children.Add(row);
        dlg.Content = sp;
        return dlg.ShowDialog() == true ? tb.Text : null;
    }

    private static string NormalizePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "/sdcard";
        var cleaned = path.Trim().Replace('\\', '/');
        if (!cleaned.StartsWith('/')) cleaned = "/" + cleaned;
        return cleaned.Length > 1 ? cleaned.TrimEnd('/') : "/";
    }

    private static string CombineRemote(string dir, string name) => dir == "/" ? "/" + name : dir.TrimEnd('/') + "/" + name;

    private static string FormatSize(long bytes)
    {
        if (bytes < 0) return "—";
        if (bytes < 1024) return $"{bytes} B";
        double kb = bytes / 1024.0;
        if (kb < 1024.0) return $"{kb.ToString("0.0", CultureInfo.InvariantCulture)} KB";
        double mb = kb / 1024.0;
        if (mb < 1024.0) return $"{mb.ToString("0.0", CultureInfo.InvariantCulture)} MB";
        return $"{(mb / 1024.0).ToString("0.0", CultureInfo.InvariantCulture)} GB";
    }
}

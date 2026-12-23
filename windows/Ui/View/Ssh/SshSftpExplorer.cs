// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using _1RM.Service.Ssh;
using Microsoft.Win32;
using Renci.SshNet;
using Renci.SshNet.Sftp;

namespace _1RM.View.Ssh;

internal static class SshSftpExplorer
{
    private sealed record RowItem(string Name, string FullName, bool IsDirectory, bool IsLink, long Length, string Type, string SizeText, string PermText, string OctalPerm, string ModifiedText);

    internal static string FormatReadableSize(long bytes)
    {
        if (bytes < 0) return "—";
        if (bytes < 1024) return $"{bytes} B";
        double kb = bytes / 1024.0;
        if (kb < 1024.0) return $"{kb.ToString("0.0", CultureInfo.InvariantCulture)} KB";
        double mb = kb / 1024.0;
        if (mb < 1024.0) return $"{mb.ToString("0.0", CultureInfo.InvariantCulture)} MB";
        double gb = mb / 1024.0;
        return $"{gb.ToString("0.0", CultureInfo.InvariantCulture)} GB";
    }

    private static ControlTemplate BuildRoundedButtonTemplate() => (ControlTemplate)XamlReader.Parse(
        @"<ControlTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml' TargetType='Button'>
            <Border x:Name='Bd' Background='{TemplateBinding Background}' BorderBrush='{TemplateBinding BorderBrush}'
                    BorderThickness='{TemplateBinding BorderThickness}' CornerRadius='8' Padding='{TemplateBinding Padding}' SnapsToDevicePixels='True'>
                <ContentPresenter HorizontalAlignment='Center' VerticalAlignment='Center' />
            </Border>
            <ControlTemplate.Triggers>
                <Trigger Property='IsMouseOver' Value='True'><Setter TargetName='Bd' Property='Opacity' Value='0.88' /></Trigger>
                <Trigger Property='IsPressed' Value='True'><Setter TargetName='Bd' Property='Opacity' Value='0.75' /></Trigger>
                <Trigger Property='IsEnabled' Value='False'><Setter TargetName='Bd' Property='Opacity' Value='0.45' /></Trigger>
            </ControlTemplate.Triggers>
        </ControlTemplate>");

    private static Button ToolBtn(string text, Action onClick, bool primary = false)
    {
        var btn = new Button
        {
            Content = text,
            Padding = new Thickness(12, 6, 12, 6),
            Margin = new Thickness(0, 0, 6, 0),
            Cursor = Cursors.Hand,
            FontSize = 12.5,
            FontWeight = primary ? FontWeights.SemiBold : FontWeights.Medium,
            BorderThickness = new Thickness(1),
            FocusVisualStyle = null,
            Template = BuildRoundedButtonTemplate()
        };
        btn.SetResourceReference(Control.BackgroundProperty, primary ? "RsPrimaryBrush" : "RsSurfaceHighBrush");
        btn.SetResourceReference(Control.ForegroundProperty, primary ? "RsOnPrimaryBrush" : "RsTextPrimaryBrush");
        btn.SetResourceReference(Control.BorderBrushProperty, primary ? "RsPrimaryBrush" : "RsBorderBrush");
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private static TextBox CreateThemedTextBox(string initial, bool mono = false)
    {
        var tb = new TextBox
        {
            Text = initial,
            Padding = new Thickness(10, 6, 10, 6),
            FontSize = 13,
            BorderThickness = new Thickness(1.2),
            VerticalContentAlignment = VerticalAlignment.Center
        };
        if (mono) tb.FontFamily = new FontFamily("Cascadia Mono, Consolas");
        tb.SetResourceReference(Control.BackgroundProperty, "RsCardBrush");
        tb.SetResourceReference(Control.ForegroundProperty, "RsTextPrimaryBrush");
        tb.SetResourceReference(TextBox.CaretBrushProperty, "RsPrimaryBrush");
        tb.SetResourceReference(Control.BorderBrushProperty, "RsBorderBrush");
        return tb;
    }

    private static ListView CreateThemedListView()
    {
        var list = new ListView { BorderThickness = new Thickness(1.2), FontSize = 13 };
        list.SetResourceReference(Control.BackgroundProperty, "RsCardBrush");
        list.SetResourceReference(Control.ForegroundProperty, "RsTextPrimaryBrush");
        list.SetResourceReference(Control.BorderBrushProperty, "RsBorderBrush");
        var headerStyle = new Style(typeof(GridViewColumnHeader));
        headerStyle.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(8, 6, 8, 6)));
        headerStyle.Setters.Add(new Setter(Control.HorizontalContentAlignmentProperty, HorizontalAlignment.Left));
        headerStyle.Setters.Add(new Setter(Control.FontWeightProperty, FontWeights.SemiBold));
        headerStyle.Setters.Add(new Setter(Control.BackgroundProperty, new DynamicResourceExtension("RsSurfaceHighBrush")));
        headerStyle.Setters.Add(new Setter(Control.ForegroundProperty, new DynamicResourceExtension("RsTextSecondaryBrush")));
        headerStyle.Setters.Add(new Setter(Control.BorderBrushProperty, new DynamicResourceExtension("RsBorderBrush")));
        var view = new GridView { ColumnHeaderContainerStyle = headerStyle };
        foreach (var col in new[] { ("类型", "Type", 66), ("名称", "Name", 300), ("大小", "SizeText", 104), ("权限", "PermText", 148), ("修改时间", "ModifiedText", 150) })
            view.Columns.Add(new GridViewColumn { Header = col.Item1, Width = col.Item3, DisplayMemberBinding = new Binding(col.Item2) });
        list.View = view;
        return list;
    }

    private static (string sym, string oct) FormatPerms(ISftpFile f)
    {
        int o = (f.OwnerCanRead ? 4 : 0) + (f.OwnerCanWrite ? 2 : 0) + (f.OwnerCanExecute ? 1 : 0);
        int g = (f.GroupCanRead ? 4 : 0) + (f.GroupCanWrite ? 2 : 0) + (f.GroupCanExecute ? 1 : 0);
        int t = (f.OthersCanRead ? 4 : 0) + (f.OthersCanWrite ? 2 : 0) + (f.OthersCanExecute ? 1 : 0);
        string B(int v) => ((v & 4) != 0 ? "r" : "-") + ((v & 2) != 0 ? "w" : "-") + ((v & 1) != 0 ? "x" : "-");
        return ($"{B(o)}{B(g)}{B(t)} ({o}{g}{t})", $"{o}{g}{t}");
    }

    private static string CombineRemote(string dir, string name) => dir.EndsWith("/") ? dir + name : dir + "/" + name;

    private static void DeleteRemoteRecursive(SftpClient client, string path)
    {
        foreach (var entry in client.ListDirectory(path))
        {
            if (entry.Name is "." or "..") continue;
            if (entry.IsDirectory && !entry.IsSymbolicLink) DeleteRemoteRecursive(client, entry.FullName);
            else client.DeleteFile(entry.FullName);
        }
        client.DeleteDirectory(path);
    }

    private static void DownloadRemoteDirectoryRecursive(SftpClient client, string remoteDir, string localDir, CancellationToken ct)
    {
        Directory.CreateDirectory(localDir);
        foreach (var entry in client.ListDirectory(remoteDir))
        {
            ct.ThrowIfCancellationRequested();
            if (entry.Name is "." or "..") continue;
            var localTarget = Path.Combine(localDir, entry.Name);
            if (entry.IsDirectory && !entry.IsSymbolicLink)
                DownloadRemoteDirectoryRecursive(client, entry.FullName, localTarget, ct);
            else if (entry.IsRegularFile && !entry.IsSymbolicLink)
            {
                using var fs = File.Create(localTarget);
                client.DownloadFile(entry.FullName, fs);
            }
        }
    }

    private static string? PromptText(Window owner, string title, string label, string initial)
    {
        var dlg = new Window
        {
            Owner = owner, Title = title, Width = 430, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize
        };
        dlg.SetResourceReference(Control.BackgroundProperty, "RsBackgroundBrush");
        dlg.SetResourceReference(Control.ForegroundProperty, "RsTextPrimaryBrush");
        var sp = new StackPanel { Margin = new Thickness(20) };
        var lbl = new TextBlock { Text = label, Margin = new Thickness(0, 0, 0, 8), FontSize = 13 };
        lbl.SetResourceReference(TextBlock.ForegroundProperty, "RsTextPrimaryBrush");
        sp.Children.Add(lbl);
        var tb = CreateThemedTextBox(initial);
        sp.Children.Add(tb);
        var btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        string? res = null;
        btns.Children.Add(ToolBtn("取消", () => dlg.Close()));
        btns.Children.Add(ToolBtn("确定", () => { res = tb.Text; dlg.Close(); }, primary: true));
        sp.Children.Add(btns);
        dlg.Content = sp;
        dlg.Loaded += (_, _) => { tb.Focus(); tb.SelectAll(); };
        dlg.ShowDialog();
        return res;
    }

    internal static Window CreatePreviewWindow(string title, string currentDir)
    {
        var window = new Window
        {
            Title = title, Width = 900, Height = 580, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterScreen
        };
        window.SetResourceReference(Control.BackgroundProperty, "RsBackgroundBrush");
        window.SetResourceReference(Control.ForegroundProperty, "RsTextPrimaryBrush");
        var root = new DockPanel { Margin = new Thickness(14) };
        var pathBox = CreateThemedTextBox(currentDir, mono: true);
        pathBox.Margin = new Thickness(0, 0, 6, 0);
        var status = new TextBlock { Text = $"{currentDir}  ·  共 4 项（双击目录进入，双击文本编辑，支持右键菜单与快捷键）", FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        status.SetResourceReference(TextBlock.ForegroundProperty, "RsTextSecondaryBrush");
        var list = CreateThemedListView();
        list.ItemsSource = new[]
        {
            new RowItem("configs", "/srv/rdpsync/configs", true, false, 0, "目录", "—", "rwxr-xr-x (755)", "755", "2026-12-13 08:20"),
            new RowItem("logs", "/srv/rdpsync/logs", true, false, 0, "目录", "—", "rwxr-xr-x (755)", "755", "2026-12-13 09:05"),
            new RowItem("docker-compose.yml", "/srv/rdpsync/docker-compose.yml", false, false, 2480, "文件", FormatReadableSize(2480), "rw-r--r-- (644)", "644", "2026-12-12 22:14"),
            new RowItem("deploy.sh", "/srv/rdpsync/deploy.sh", false, false, 1024, "文件", FormatReadableSize(1024), "rwxr-xr-x (755)", "755", "2026-12-12 19:40")
        };
        var topBar = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        var leftNav = new StackPanel { Orientation = Orientation.Horizontal };
        leftNav.Children.Add(ToolBtn("↑ 上级", () => { }));
        leftNav.Children.Add(ToolBtn("~ 主目录", () => { }));
        var rightNav = new StackPanel { Orientation = Orientation.Horizontal };
        rightNav.Children.Add(ToolBtn("前往", () => { }));
        rightNav.Children.Add(ToolBtn("刷新", () => { }));
        rightNav.Children.Add(ToolBtn("上传文件", () => { }, primary: true));
        rightNav.Children.Add(ToolBtn("新建目录", () => { }));
        DockPanel.SetDock(leftNav, Dock.Left); DockPanel.SetDock(rightNav, Dock.Right);
        topBar.Children.Add(leftNav); topBar.Children.Add(rightNav); topBar.Children.Add(pathBox);
        var bottomBar = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
        var actBtns = new StackPanel { Orientation = Orientation.Horizontal };
        actBtns.Children.Add(ToolBtn("下载到本地", () => { }, primary: true));
        actBtns.Children.Add(ToolBtn("编辑文本", () => { }));
        actBtns.Children.Add(ToolBtn("修改权限", () => { }));
        actBtns.Children.Add(ToolBtn("重命名", () => { }));
        actBtns.Children.Add(ToolBtn("删除", () => { }));
        DockPanel.SetDock(actBtns, Dock.Left);
        bottomBar.Children.Add(actBtns); bottomBar.Children.Add(status);
        DockPanel.SetDock(topBar, Dock.Top); DockPanel.SetDock(bottomBar, Dock.Bottom);
        root.Children.Add(topBar); root.Children.Add(bottomBar); root.Children.Add(list);
        window.Content = root;
        return window;
    }

    internal static void Show(Window window, VerifiedNativeSsh native)
    {
        var lifetime = new CancellationTokenSource();
        window.Closed += (_, _) => { lifetime.Cancel(); lifetime.Dispose(); };
        window.ContentRendered += Start;
        window.Show();

        async void Start(object? sender, EventArgs args)
        {
            window.ContentRendered -= Start;
            await AttachAsync(window, window, native, lifetime.Token);
        }
    }

    // A tab can be hidden without ending its session. Only its own lifetime may disconnect it.
    internal static async Task<bool> AttachAsync(Window window, ContentControl target, VerifiedNativeSsh native,
        CancellationToken ct)
    {
        var currentDir = ".";
        var homeDir = ".";
        target.SetResourceReference(Control.BackgroundProperty, "RsBackgroundBrush");
        target.SetResourceReference(Control.ForegroundProperty, "RsTextPrimaryBrush");
        var loading = new TextBlock { Text = "SFTP  ·  正在建立加密连接并读取目录…", Margin = new Thickness(20), FontSize = 15 };
        loading.SetResourceReference(TextBlock.ForegroundProperty, "RsTextPrimaryBrush");
        target.Content = loading;
        return await StartAsync();

        async Task<bool> StartAsync()
        {
            try
            {
                var client = await native.OpenSftpClientAsync(ct);
                ct.Register(() => { try { client.Dispose(); } catch { } });
                ct.ThrowIfCancellationRequested();
                homeDir = await Task.Run(() => client.WorkingDirectory, ct);
                currentDir = homeDir;

                var root = new DockPanel { Margin = new Thickness(14) };
                var pathBox = CreateThemedTextBox(currentDir, mono: true);
                pathBox.Margin = new Thickness(0, 0, 6, 0);
                var status = new TextBlock { Text = "就绪", FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
                status.SetResourceReference(TextBlock.ForegroundProperty, "RsTextSecondaryBrush");
                var list = CreateThemedListView();

                async Task LoadDirAsync(string path)
                {
                    if (client == null || !client.IsConnected) return;
                    status.Text = $"正在读取 {path} …";
                    try
                    {
                        var rows = await Task.Run(() =>
                        {
                            var items = new List<RowItem>();
                            foreach (var f in client.ListDirectory(path))
                            {
                                if (f.Name is "." or "..") continue;
                                var (sym, oct) = FormatPerms(f);
                                var type = f.IsSymbolicLink ? "链接" : f.IsDirectory ? "目录" : "文件";
                                var size = f.IsRegularFile && !f.IsSymbolicLink ? FormatReadableSize(f.Length) : "—";
                                items.Add(new RowItem(f.Name, f.FullName, f.IsDirectory, f.IsSymbolicLink, f.Length, type, size, sym, oct, f.LastWriteTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)));
                            }
                            return items.OrderByDescending(i => i.IsDirectory).ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase).ToList();
                        }, ct);
                        currentDir = path;
                        pathBox.Text = currentDir;
                        list.ItemsSource = rows;
                        status.Text = $"{currentDir}  ·  共 {rows.Count} 项（双击目录进入，双击文本编辑）";
                    }
                    catch (Exception ex) { status.Text = $"读取失败：{ex.Message}"; }
                }

                async Task GoParentAsync()
                {
                    var t = currentDir.TrimEnd('/');
                    var s = t.LastIndexOf('/');
                    await LoadDirAsync(s <= 0 ? "/" : t[..s]);
                }

                async Task DownloadSelectedAsync()
                {
                    if (client == null || list.SelectedItem is not RowItem item) { status.Text = "请先选择一个文件或文件夹再下载。"; return; }
                    if (item.IsDirectory && !item.IsLink)
                    {
                        var folderDlg = new OpenFolderDialog { Title = $"选择保存文件夹「{item.Name}」的本地目标目录" };
                        if (folderDlg.ShowDialog(window) != true) return;
                        var destDir = Path.Combine(folderDlg.FolderName, item.Name);
                        status.Text = $"正在递归下载目录 {item.Name} …";
                        try
                        {
                            await Task.Run(() => DownloadRemoteDirectoryRecursive(client, item.FullName, destDir, ct), ct);
                            status.Text = $"已递归下载目录到：{destDir}";
                        }
                        catch (Exception ex) { status.Text = $"目录下载失败：{ex.Message}"; }
                        return;
                    }
                    var dlg = new SaveFileDialog { Title = "保存远端文件到本地", FileName = item.Name };
                    if (dlg.ShowDialog(window) != true) return;
                    status.Text = $"正在下载 {item.Name} …";
                    try
                    {
                        await Task.Run(() => { using var fs = File.Create(dlg.FileName); client.DownloadFile(item.FullName, fs); }, ct);
                        status.Text = $"已下载到：{dlg.FileName}";
                    }
                    catch (Exception ex) { status.Text = $"下载失败：{ex.Message}"; }
                }

                async Task EditSelectedAsync()
                {
                    if (client == null || list.SelectedItem is not RowItem item || item.IsDirectory) { status.Text = "请先选择一个文本文件再编辑。"; return; }
                    if (item.Length > 1024 * 1024) { MessageBox.Show(window, "文件超过 1 MB，请使用「下载到本地」编辑。", "SFTP 编辑"); return; }
                    status.Text = $"正在读取 {item.Name} …";
                    try
                    {
                        var text = await Task.Run(() => client.ReadAllText(item.FullName, Encoding.UTF8), ct);
                        var edWin = new Window { Owner = window, Title = $"编辑  ·  {item.FullName}", Width = 800, Height = 580, WindowStartupLocation = WindowStartupLocation.CenterOwner };
                        edWin.SetResourceReference(Control.BackgroundProperty, "RsBackgroundBrush");
                        edWin.SetResourceReference(Control.ForegroundProperty, "RsTextPrimaryBrush");
                        var dock = new DockPanel { Margin = new Thickness(14) };
                        var edStatus = new TextBlock { Text = "UTF-8", FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
                        edStatus.SetResourceReference(TextBlock.ForegroundProperty, "RsTextSecondaryBrush");
                        var bar = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
                        var btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
                        var tb = CreateThemedTextBox(text, mono: true);
                        tb.AcceptsReturn = true; tb.AcceptsTab = true; tb.VerticalContentAlignment = VerticalAlignment.Top;
                        tb.VerticalScrollBarVisibility = ScrollBarVisibility.Auto; tb.HorizontalScrollBarVisibility = ScrollBarVisibility.Auto;
                        var saved = false;
                        Button? saveBtn = null;
                        btns.Children.Add(ToolBtn("取消", () => edWin.Close()));
                        saveBtn = ToolBtn("保存写回服务器", async () =>
                        {
                            if (saveBtn != null) saveBtn.IsEnabled = false;
                            edStatus.Text = "正在异步写回服务器…";
                            var content = tb.Text;
                            try
                            {
                                await Task.Run(() => client.WriteAllText(item.FullName, content, new UTF8Encoding(false)), ct);
                                saved = true;
                                edWin.Close();
                            }
                            catch (Exception ex)
                            {
                                edStatus.Text = $"保存失败：{ex.Message}";
                                MessageBox.Show(edWin, $"保存失败：{ex.Message}", "SFTP 编辑");
                                if (saveBtn != null) saveBtn.IsEnabled = true;
                            }
                        }, primary: true);
                        btns.Children.Add(saveBtn);
                        DockPanel.SetDock(btns, Dock.Right);
                        bar.Children.Add(btns); bar.Children.Add(edStatus);
                        DockPanel.SetDock(bar, Dock.Bottom);
                        dock.Children.Add(bar); dock.Children.Add(tb);
                        edWin.Content = dock;
                        edWin.ShowDialog();
                        if (saved) await LoadDirAsync(currentDir);
                        status.Text = saved ? $"已保存：{item.Name}" : "已取消编辑";
                    }
                    catch (Exception ex) { status.Text = $"打开编辑失败：{ex.Message}"; }
                }

                async Task ChmodSelectedAsync()
                {
                    if (client == null || list.SelectedItem is not RowItem item) { status.Text = "请先选择一个文件或目录。"; return; }
                    var input = PromptText(window, "修改权限 (chmod)", $"输入 {item.Name} 的新八进制权限（例如 644 / 755 / 600）：", item.OctalPerm);
                    if (string.IsNullOrWhiteSpace(input)) return;
                    try
                    {
                        var mode = Convert.ToInt16(input.Trim(), 8);
                        await Task.Run(() => client.ChangePermissions(item.FullName, mode), ct);
                        await LoadDirAsync(currentDir);
                        status.Text = $"已修改 {item.Name} 权限为 {input.Trim()}";
                    }
                    catch (Exception ex) { status.Text = $"修改权限失败：{ex.Message}"; }
                }

                async Task UploadAsync()
                {
                    if (client == null) return;
                    var dlg = new OpenFileDialog { Title = "选择要上传到当前目录的文件" };
                    if (dlg.ShowDialog(window) != true) return;
                    var remote = CombineRemote(currentDir, Path.GetFileName(dlg.FileName));
                    status.Text = $"正在上传 {Path.GetFileName(dlg.FileName)} …";
                    try
                    {
                        await Task.Run(() => { using var fs = File.OpenRead(dlg.FileName); client.UploadFile(fs, remote, true); }, ct);
                        await LoadDirAsync(currentDir);
                        status.Text = $"已上传：{Path.GetFileName(dlg.FileName)}";
                    }
                    catch (Exception ex) { status.Text = $"上传失败：{ex.Message}"; }
                }

                async Task MkdirAsync()
                {
                    if (client == null) return;
                    var name = PromptText(window, "新建目录", "请输入新目录名称：", "");
                    if (string.IsNullOrWhiteSpace(name)) return;
                    try { await Task.Run(() => client.CreateDirectory(CombineRemote(currentDir, name.Trim())), ct); await LoadDirAsync(currentDir); }
                    catch (Exception ex) { status.Text = $"新建失败：{ex.Message}"; }
                }

                async Task RenameSelectedAsync()
                {
                    if (client == null || list.SelectedItem is not RowItem item) return;
                    var nextName = PromptText(window, "重命名", "请输入新名称：", item.Name);
                    if (string.IsNullOrWhiteSpace(nextName) || nextName.Trim() == item.Name) return;
                    try { await Task.Run(() => client.RenameFile(item.FullName, CombineRemote(currentDir, nextName.Trim())), ct); await LoadDirAsync(currentDir); }
                    catch (Exception ex) { status.Text = $"重命名失败：{ex.Message}"; }
                }

                async Task DeleteSelectedAsync()
                {
                    if (client == null || list.SelectedItem is not RowItem item) return;
                    var warn = item.IsDirectory && !item.IsLink
                        ? $"确定要递归删除目录「{item.Name}」及其全部子文件吗？此操作不可撤销。"
                        : $"确定要删除「{item.Name}」吗？此操作不可撤销。";
                    if (MessageBox.Show(window, warn, "删除确认", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
                    status.Text = $"正在删除 {item.Name} …";
                    try
                    {
                        await Task.Run(() =>
                        {
                            if (item.IsDirectory && !item.IsLink) DeleteRemoteRecursive(client, item.FullName);
                            else client.DeleteFile(item.FullName);
                        }, ct);
                        await LoadDirAsync(currentDir);
                    }
                    catch (Exception ex) { status.Text = $"删除失败：{ex.Message}"; }
                }

                async Task OpenOrEditSelectedAsync()
                {
                    if (list.SelectedItem is not RowItem item) return;
                    if (item.IsDirectory) await LoadDirAsync(item.FullName);
                    else await EditSelectedAsync();
                }

                list.MouseDoubleClick += async (_, _) => await OpenOrEditSelectedAsync();
                list.KeyDown += async (_, e) =>
                {
                    if (e.Key == Key.Enter) { e.Handled = true; await OpenOrEditSelectedAsync(); }
                    else if (e.Key == Key.Back) { e.Handled = true; await GoParentAsync(); }
                    else if (e.Key == Key.F5) { e.Handled = true; await LoadDirAsync(currentDir); }
                    else if (e.Key == Key.Delete) { e.Handled = true; await DeleteSelectedAsync(); }
                };
                pathBox.KeyDown += async (_, e) =>
                {
                    if (e.Key == Key.Enter) { e.Handled = true; await LoadDirAsync(string.IsNullOrWhiteSpace(pathBox.Text) ? homeDir : pathBox.Text.Trim()); }
                };

                var ctx = new ContextMenu();
                MenuItem CtxItem(string header, Func<Task> fn)
                {
                    var mi = new MenuItem { Header = header };
                    mi.Click += async (_, _) => await fn();
                    return mi;
                }
                ctx.Items.Add(CtxItem("打开 / 编辑", OpenOrEditSelectedAsync));
                ctx.Items.Add(CtxItem("下载到本地", DownloadSelectedAsync));
                ctx.Items.Add(new Separator());
                ctx.Items.Add(CtxItem("修改权限 (chmod)", ChmodSelectedAsync));
                ctx.Items.Add(CtxItem("重命名", RenameSelectedAsync));
                ctx.Items.Add(CtxItem("删除", DeleteSelectedAsync));
                list.ContextMenu = ctx;

                var topBar = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
                var leftNav = new StackPanel { Orientation = Orientation.Horizontal };
                leftNav.Children.Add(ToolBtn("↑ 上级", async () => await GoParentAsync()));
                leftNav.Children.Add(ToolBtn("~ 主目录", async () => await LoadDirAsync(homeDir)));
                var rightNav = new StackPanel { Orientation = Orientation.Horizontal };
                rightNav.Children.Add(ToolBtn("前往", async () => await LoadDirAsync(string.IsNullOrWhiteSpace(pathBox.Text) ? homeDir : pathBox.Text.Trim())));
                rightNav.Children.Add(ToolBtn("刷新", async () => await LoadDirAsync(currentDir)));
                rightNav.Children.Add(ToolBtn("上传文件", async () => await UploadAsync(), primary: true));
                rightNav.Children.Add(ToolBtn("新建目录", async () => await MkdirAsync()));
                DockPanel.SetDock(leftNav, Dock.Left); DockPanel.SetDock(rightNav, Dock.Right);
                topBar.Children.Add(leftNav); topBar.Children.Add(rightNav); topBar.Children.Add(pathBox);

                var bottomBar = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
                var actBtns = new StackPanel { Orientation = Orientation.Horizontal };
                actBtns.Children.Add(ToolBtn("下载到本地", async () => await DownloadSelectedAsync(), primary: true));
                actBtns.Children.Add(ToolBtn("编辑文本", async () => await EditSelectedAsync()));
                actBtns.Children.Add(ToolBtn("修改权限", async () => await ChmodSelectedAsync()));
                actBtns.Children.Add(ToolBtn("重命名", async () => await RenameSelectedAsync()));
                actBtns.Children.Add(ToolBtn("删除", async () => await DeleteSelectedAsync()));
                DockPanel.SetDock(actBtns, Dock.Left);
                bottomBar.Children.Add(actBtns); bottomBar.Children.Add(status);

                DockPanel.SetDock(topBar, Dock.Top); DockPanel.SetDock(bottomBar, Dock.Bottom);
                root.Children.Add(topBar); root.Children.Add(bottomBar); root.Children.Add(list);
                ct.ThrowIfCancellationRequested();
                target.Content = root;

                await LoadDirAsync(homeDir);
                return !ct.IsCancellationRequested;
            }
            catch (Exception failure)
            {
                if (!ct.IsCancellationRequested)
                {
                    var err = new TextBlock
                    {
                        Text = failure switch
                        {
                            OperationCanceledException => "已取消或超时。",
                            SshFingerprintRequired => "连接期间主机指纹再次变化，请重新连接。",
                            SshHostTrustException => "未信任此主机，已取消连接。",
                            _ => $"无法连接 SFTP：{failure.Message}"
                        },
                        Margin = new Thickness(20), FontSize = 15, TextWrapping = TextWrapping.Wrap
                    };
                    err.SetResourceReference(TextBlock.ForegroundProperty, "RsTextPrimaryBrush");
                    target.Content = err;
                }
                return false;
            }
        }
    }
}

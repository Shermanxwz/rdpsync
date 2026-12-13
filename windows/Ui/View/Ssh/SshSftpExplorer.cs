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
using System.Windows.Input;
using System.Windows.Media;
using _1RM.Service.Ssh;
using Microsoft.Win32;
using Renci.SshNet;
using Renci.SshNet.Sftp;

namespace _1RM.View.Ssh;

internal static class SshSftpExplorer
{
    private sealed record RowItem(string Name, string FullName, bool IsDirectory, bool IsLink, long Length, string Type, string SizeText, string PermText, string OctalPerm, string ModifiedText);

    private static Button ToolBtn(string text, Action onClick, bool primary = false)
    {
        var btn = new Button
        {
            Content = text, Padding = new Thickness(10, 5, 10, 5), Margin = new Thickness(0, 0, 6, 0),
            Cursor = Cursors.Hand, Foreground = Brushes.White, BorderThickness = new Thickness(1),
            Background = new SolidColorBrush(primary ? Color.FromRgb(15, 118, 110) : Color.FromRgb(28, 40, 48)),
            BorderBrush = new SolidColorBrush(primary ? Color.FromRgb(20, 184, 166) : Color.FromRgb(55, 74, 86))
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private static (string sym, string oct) FormatPerms(ISftpFile f)
    {
        int o = (f.OwnerCanRead ? 4 : 0) + (f.OwnerCanWrite ? 2 : 0) + (f.OwnerCanExecute ? 1 : 0);
        int g = (f.GroupCanRead ? 4 : 0) + (f.GroupCanWrite ? 2 : 0) + (f.GroupCanExecute ? 1 : 0);
        int t = (f.OthersCanRead ? 4 : 0) + (f.OthersCanWrite ? 2 : 0) + (f.OthersCanExecute ? 1 : 0);
        string B(int v) => ((v & 4) != 0 ? "r" : "-") + ((v & 2) != 0 ? "w" : "-") + ((v & 1) != 0 ? "x" : "-");
        return ($"{B(o)}{B(g)}{B(t)} ({o}{g}{t})", $"{o}{g}{t}");
    }

    private static string CombineRemote(string dir, string name) =>
        dir.EndsWith("/") ? dir + name : dir + "/" + name;

    private static string? PromptText(Window owner, string title, string label, string initial)
    {
        var dlg = new Window
        {
            Owner = owner, Title = title, Width = 420, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize,
            Background = new SolidColorBrush(Color.FromRgb(16, 24, 30)), Foreground = Brushes.White
        };
        var sp = new StackPanel { Margin = new Thickness(18) };
        sp.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 0, 0, 8), Foreground = Brushes.White });
        var tb = new TextBox
        {
            Text = initial, Padding = new Thickness(8, 6, 8, 6), FontSize = 13,
            Background = new SolidColorBrush(Color.FromRgb(10, 18, 21)), Foreground = Brushes.White,
            CaretBrush = Brushes.White, BorderBrush = new SolidColorBrush(Color.FromRgb(60, 80, 92))
        };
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

    internal static void Show(Window window, VerifiedNativeSsh native)
    {
        var cancel = new CancellationTokenSource();
        SftpClient? client = null;
        var currentDir = ".";
        var homeDir = ".";
        window.Closed += (_, _) =>
        {
            cancel.Cancel();
            try { client?.Dispose(); } catch { }
            cancel.Dispose();
        };
        window.Content = new TextBlock { Text = "SFTP  ·  正在建立加密连接并读取目录…", Margin = new Thickness(20), Foreground = Brushes.White, FontSize = 15 };
        window.ContentRendered += Start;
        window.Show();

        async void Start(object? sender, EventArgs args)
        {
            window.ContentRendered -= Start;
            try
            {
                client = await native.OpenSftpClientAsync(cancel.Token);
                if (cancel.Token.IsCancellationRequested || !window.IsVisible) { client.Dispose(); return; }
                homeDir = await Task.Run(() => client.WorkingDirectory, cancel.Token);
                currentDir = homeDir;

                var root = new DockPanel { Margin = new Thickness(12) };
                var pathBox = new TextBox
                {
                    Text = currentDir, VerticalContentAlignment = VerticalAlignment.Center, Padding = new Thickness(8, 4, 8, 4),
                    FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 13, Margin = new Thickness(0, 0, 6, 0),
                    Background = new SolidColorBrush(Color.FromRgb(16, 26, 32)), Foreground = Brushes.White, CaretBrush = Brushes.White,
                    BorderBrush = new SolidColorBrush(Color.FromRgb(55, 74, 86))
                };
                var status = new TextBlock { Text = "就绪", Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184)), FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
                var list = new ListView { Background = new SolidColorBrush(Color.FromRgb(12, 20, 25)), Foreground = Brushes.White, BorderBrush = new SolidColorBrush(Color.FromRgb(42, 58, 68)) };
                var view = new GridView();
                foreach (var col in new[] { ("类型", "Type", 64), ("名称", "Name", 300), ("大小", "SizeText", 100), ("权限", "PermText", 145), ("修改时间", "ModifiedText", 145) })
                    view.Columns.Add(new GridViewColumn { Header = col.Item1, Width = col.Item3, DisplayMemberBinding = new System.Windows.Data.Binding(col.Item2) });
                list.View = view;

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
                                var size = f.IsRegularFile && !f.IsSymbolicLink ? f.Length.ToString("N0", CultureInfo.InvariantCulture) : "—";
                                items.Add(new RowItem(f.Name, f.FullName, f.IsDirectory, f.IsSymbolicLink, f.Length, type, size, sym, oct, f.LastWriteTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)));
                            }
                            return items.OrderByDescending(i => i.IsDirectory).ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase).ToList();
                        }, cancel.Token);
                        currentDir = path;
                        pathBox.Text = currentDir;
                        list.ItemsSource = rows;
                        status.Text = $"{currentDir}  ·  共 {rows.Count} 项（双击文件夹进入，双击文本文件编辑）";
                    }
                    catch (Exception ex) { status.Text = $"读取失败：{ex.Message}"; }
                }

                async Task DownloadSelectedAsync()
                {
                    if (client == null || list.SelectedItem is not RowItem item || item.IsDirectory) { status.Text = "请先选择一个文件再下载取出。"; return; }
                    var dlg = new SaveFileDialog { Title = "保存远端文件到本机", FileName = item.Name };
                    if (dlg.ShowDialog(window) != true) return;
                    status.Text = $"正在下载 {item.Name} …";
                    try
                    {
                        await Task.Run(() => { using var fs = File.Create(dlg.FileName); client.DownloadFile(item.FullName, fs); }, cancel.Token);
                        status.Text = $"已下载到：{dlg.FileName}";
                    }
                    catch (Exception ex) { status.Text = $"下载失败：{ex.Message}"; }
                }

                async Task EditSelectedAsync()
                {
                    if (client == null || list.SelectedItem is not RowItem item || item.IsDirectory) { status.Text = "请先选择一个文件再编辑。"; return; }
                    if (item.Length > 1024 * 1024) { MessageBox.Show(window, "文件超过 1 MB，请使用「下载取出」到本机编辑。", "SFTP 编辑"); return; }
                    status.Text = $"正在读取 {item.Name} …";
                    try
                    {
                        var text = await Task.Run(() => client.ReadAllText(item.FullName, Encoding.UTF8), cancel.Token);
                        var edWin = new Window
                        {
                            Owner = window, Title = $"编辑  ·  {item.FullName}", Width = 780, Height = 560,
                            WindowStartupLocation = WindowStartupLocation.CenterOwner,
                            Background = new SolidColorBrush(Color.FromRgb(14, 22, 27)), Foreground = Brushes.White
                        };
                        var dock = new DockPanel { Margin = new Thickness(12) };
                        var bar = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0) };
                        var tb = new TextBox
                        {
                            Text = text, AcceptsReturn = true, AcceptsTab = true, FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 13,
                            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                            Background = new SolidColorBrush(Color.FromRgb(10, 17, 21)), Foreground = Brushes.White, CaretBrush = Brushes.White
                        };
                        var saved = false;
                        bar.Children.Add(ToolBtn("取消", () => edWin.Close()));
                        bar.Children.Add(ToolBtn("保存写回服务器", () =>
                        {
                            try { client.WriteAllText(item.FullName, tb.Text, new UTF8Encoding(false)); saved = true; edWin.Close(); }
                            catch (Exception ex) { MessageBox.Show(edWin, $"保存失败：{ex.Message}", "SFTP 编辑"); }
                        }, primary: true));
                        DockPanel.SetDock(bar, Dock.Bottom);
                        dock.Children.Add(bar);
                        dock.Children.Add(tb);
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
                        await Task.Run(() => client.ChangePermissions(item.FullName, mode), cancel.Token);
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
                        await Task.Run(() => { using var fs = File.OpenRead(dlg.FileName); client.UploadFile(fs, remote, true); }, cancel.Token);
                        await LoadDirAsync(currentDir);
                        status.Text = $"已上传：{Path.GetFileName(dlg.FileName)}";
                    }
                    catch (Exception ex) { status.Text = $"上传失败：{ex.Message}"; }
                }

                async Task MkdirAsync()
                {
                    if (client == null) return;
                    var name = PromptText(window, "新建文件夹", "请输入新文件夹名称：", "");
                    if (string.IsNullOrWhiteSpace(name)) return;
                    try { await Task.Run(() => client.CreateDirectory(CombineRemote(currentDir, name.Trim())), cancel.Token); await LoadDirAsync(currentDir); }
                    catch (Exception ex) { status.Text = $"新建失败：{ex.Message}"; }
                }

                async Task RenameSelectedAsync()
                {
                    if (client == null || list.SelectedItem is not RowItem item) return;
                    var nextName = PromptText(window, "重命名", "请输入新名称：", item.Name);
                    if (string.IsNullOrWhiteSpace(nextName) || nextName.Trim() == item.Name) return;
                    try { await Task.Run(() => client.RenameFile(item.FullName, CombineRemote(currentDir, nextName.Trim())), cancel.Token); await LoadDirAsync(currentDir); }
                    catch (Exception ex) { status.Text = $"重命名失败：{ex.Message}"; }
                }

                async Task DeleteSelectedAsync()
                {
                    if (client == null || list.SelectedItem is not RowItem item) return;
                    if (MessageBox.Show(window, $"确定要删除「{item.Name}」吗？此操作不可撤销。", "删除确认", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
                    try { await Task.Run(() => { if (item.IsDirectory) client.DeleteDirectory(item.FullName); else client.DeleteFile(item.FullName); }, cancel.Token); await LoadDirAsync(currentDir); }
                    catch (Exception ex) { status.Text = $"删除失败：{ex.Message}"; }
                }

                list.MouseDoubleClick += async (_, _) =>
                {
                    if (list.SelectedItem is not RowItem item) return;
                    if (item.IsDirectory) await LoadDirAsync(item.FullName);
                    else await EditSelectedAsync();
                };

                var topBar = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
                var leftNav = new StackPanel { Orientation = Orientation.Horizontal };
                leftNav.Children.Add(ToolBtn("↑ 上级", async () => { var t = currentDir.TrimEnd('/'); var s = t.LastIndexOf('/'); await LoadDirAsync(s <= 0 ? "/" : t[..s]); }));
                leftNav.Children.Add(ToolBtn("~ 主目录", async () => await LoadDirAsync(homeDir)));
                var rightNav = new StackPanel { Orientation = Orientation.Horizontal };
                rightNav.Children.Add(ToolBtn("前往", async () => await LoadDirAsync(string.IsNullOrWhiteSpace(pathBox.Text) ? homeDir : pathBox.Text.Trim())));
                rightNav.Children.Add(ToolBtn("刷新", async () => await LoadDirAsync(currentDir)));
                rightNav.Children.Add(ToolBtn("上传文件", async () => await UploadAsync(), primary: true));
                rightNav.Children.Add(ToolBtn("新建文件夹", async () => await MkdirAsync()));
                DockPanel.SetDock(leftNav, Dock.Left);
                DockPanel.SetDock(rightNav, Dock.Right);
                topBar.Children.Add(leftNav);
                topBar.Children.Add(rightNav);
                topBar.Children.Add(pathBox);

                var bottomBar = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
                var actBtns = new StackPanel { Orientation = Orientation.Horizontal };
                actBtns.Children.Add(ToolBtn("下载取出", async () => await DownloadSelectedAsync(), primary: true));
                actBtns.Children.Add(ToolBtn("编辑文件", async () => await EditSelectedAsync()));
                actBtns.Children.Add(ToolBtn("修改权限", async () => await ChmodSelectedAsync()));
                actBtns.Children.Add(ToolBtn("重命名", async () => await RenameSelectedAsync()));
                actBtns.Children.Add(ToolBtn("删除", async () => await DeleteSelectedAsync()));
                DockPanel.SetDock(actBtns, Dock.Left);
                bottomBar.Children.Add(actBtns);
                bottomBar.Children.Add(status);

                DockPanel.SetDock(topBar, Dock.Top);
                DockPanel.SetDock(bottomBar, Dock.Bottom);
                root.Children.Add(topBar);
                root.Children.Add(bottomBar);
                root.Children.Add(list);
                window.Content = root;

                await LoadDirAsync(homeDir);
            }
            catch (Exception failure)
            {
                if (window.IsVisible)
                    window.Content = new TextBlock
                    {
                        Text = failure switch
                        {
                            OperationCanceledException => "已取消或超时。",
                            SshFingerprintRequired => "连接期间主机指纹再次变化，请重新连接。",
                            SshHostTrustException => "未信任此主机，已取消连接。",
                            _ => $"无法连接 SFTP：{failure.Message}"
                        },
                        Margin = new Thickness(20), Foreground = Brushes.White, FontSize = 15, TextWrapping = TextWrapping.Wrap
                    };
            }
        }
    }
}

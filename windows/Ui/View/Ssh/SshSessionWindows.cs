// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using _1RM.Model.Protocol;
using _1RM.Service;
using _1RM.Service.Ssh;
using _1RM.Service.Sync;
using _1RM.View.Host.ProtocolHosts;
using Microsoft.Win32;

namespace _1RM.View.Ssh;

/// <summary>All credentials are requested on the dispatcher after independent host-key review.</summary>
internal static class SshSessionWindows
{
    internal static readonly string Root = Path.Combine(Environment.GetFolderPath(
        Environment.SpecialFolder.LocalApplicationData), "RdpSync", "Ssh");

    // Defer reading a locally created legacy profile until the SSH key has been verified.
    // Its command, external runner and automatic SFTP flags are intentionally not propagated.
    internal static void OpenLegacy(Window owner, SSH source)
    {
        if (!int.TryParse(source.Port, NumberStyles.None, CultureInfo.InvariantCulture, out var port) ||
            string.IsNullOrWhiteSpace(source.UserName))
        {
            MessageBox.Show(owner, "请先填写 SSH 端口和用户名。", "SSH");
            return;
        }
        var row = new SshProfileWire(Guid.NewGuid().ToString("D"), source.DisplayName, source.Address, port,
            source.UserName, "", Array.Empty<string>(), "", "", 0);
        Open(owner, row, null, false, source);
    }

    internal static void Open(Window parent, SshProfileWire row, SshDeviceCredentials? credentials,
        bool listing, SSH? legacy = null)
    {
        parent.Dispatcher.VerifyAccess();
        try
        {
            var endpoint = SshEndpoint.Parse(row.Host, row.Port);
            var title = row.Username + " @ " + endpoint.Label;
            var window = new Window
            {
                Title = (listing ? "SFTP   ·   " : "SSH   ·   ") + title,
                Width = listing ? 640 : 940, Height = 600, MinWidth = 440, MinHeight = 250,
                WindowStartupLocation = WindowStartupLocation.CenterScreen,
                Background = new SolidColorBrush(Color.FromRgb(10, 18, 21))
            };
            var native = new VerifiedNativeSsh(new SshTrustCoordinator(new SshLocalHostPins()), window, row,
                (pin, ct) => window.Dispatcher.InvokeAsync(() =>
                    Prompt(window, title, pin, credentials, legacy, ct), DispatcherPriority.Normal, ct).Task);
            if (listing) ShowDirectory(window, native);
            else ShowTerminal(window, row, native);
        }
        catch (Exception)
        {
            MessageBox.Show(parent, "无法打开会话，请检查主机信息和本地终端资源。", "SSH");
        }
    }

    private static void ShowTerminal(Window window, SshProfileWire row, VerifiedNativeSsh native)
    {
        var renderer = new WebView2SshTerminalRenderer();
        var cts = new CancellationTokenSource();
        var host = new NativeSshTabHost(new SSH
        {
            DisplayName = row.Name, Address = row.Host, UserName = row.Username,
            Port = row.Port.ToString(CultureInfo.InvariantCulture)
        }, renderer, native.TerminalAsync);
        window.Content = host;
        renderer.Failed += host.RendererFailed;
        renderer.ShowStatus("正在加载本地终端…");
        window.Closed += (_, _) =>
        {
            cts.Cancel();
            host.Close();
            renderer.Failed -= host.RendererFailed;
            renderer.Dispose();
            cts.Dispose();
        };
        window.ContentRendered += Start;
        window.Show();

        async void Start(object? sender, EventArgs args)
        {
            window.ContentRendered -= Start;
            try
            {
                await renderer.InitializeAsync(cts.Token);
                if (!cts.IsCancellationRequested && window.IsVisible) host.Conn();
            }
            catch (Exception)
            {
                if (window.IsVisible)
                    window.Content = Notice("无法加载本地终端。请检查 WebView2 Runtime 与内置资源。未尝试 SSH 登录。");
            }
        }
    }

    private static TextBlock Notice(string text) => new()
    {
        Text = text, Margin = new Thickness(20), TextWrapping = TextWrapping.Wrap,
        Foreground = Brushes.White, FontSize = 15
    };

    private static void ShowDirectory(Window window, VerifiedNativeSsh native)
    {
        var cancel = new CancellationTokenSource();
        var token = cancel.Token;
        window.Closed += (_, _) => { cancel.Cancel(); cancel.Dispose(); };
        window.Content = Notice("SFTP  ·  仅读取主目录，不打开文件或跟随链接。");
        window.ContentRendered += Start;
        window.Show();

        async void Start(object? sender, EventArgs args)
        {
            window.ContentRendered -= Start;
            try
            {
                var listing = await native.ListHomeAsync(token);
                if (token.IsCancellationRequested) return;
                var root = new DockPanel { Margin = new Thickness(10) };
                var title = Notice("主目录  ·  只读  ·  " + listing.Items.Count + " 项" +
                    (listing.Limited ? "  ·  达到显示上限" : ""));
                DockPanel.SetDock(title, Dock.Top);
                root.Children.Add(title);
                var list = new ListView { Background = window.Background, Foreground = Brushes.White };
                var view = new GridView();
                foreach (var field in new[] { ("类型", "Type", 90), ("名称", "Name", 310), ("字节", "Size", 130) })
                    view.Columns.Add(new GridViewColumn { Header = field.Item1, Width = field.Item3,
                        DisplayMemberBinding = new System.Windows.Data.Binding(field.Item2) });
                list.View = view;
                foreach (var entry in listing.Items)
                    list.Items.Add(new { Type = entry.Link ? "链接" : entry.Directory ? "目录" : "文件",
                        entry.Name, Size = entry.Bytes?.ToString("N0") ?? "—" });
                root.Children.Add(list);
                window.Content = root;
            }
            catch (Exception failure)
            {
                if (window.IsVisible) window.Content = Notice(failure switch
                {
                    OperationCanceledException => "已取消或超时。",
                    SshFingerprintRequired => "主机指纹已改变，已阻止认证。",
                    SshHostTrustException => "主机指纹未核验。",
                    _ => "无法列出 SFTP 主目录，请检查登录信息和服务器权限。"
                });
            }
        }
    }

    private static SshLogin Prompt(Window owner, string title, string pin, SshDeviceCredentials? credentials,
        SSH? legacy, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!owner.IsVisible) throw new OperationCanceledException();
        var dialog = new Window { Owner = owner, Title = "SSH 登录", ShowInTaskbar = false,
            Width = 500, SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize, Background = SystemColors.WindowBrush, Foreground = SystemColors.WindowTextBrush };
        var body = new StackPanel { Margin = new Thickness(24) };
        body.Children.Add(new TextBlock { Text = title, FontSize = 17, FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap });
        body.Children.Add(new TextBlock { Text = pin, Margin = new Thickness(0, 8, 0, 18), FontSize = 12,
            TextWrapping = TextWrapping.Wrap, FontFamily = new FontFamily("Consolas") });
        var methods = new ComboBox { MinHeight = 32 };
        var hasSaved = credentials?.Exists == true;
        var hasLegacy = legacy is { AskPasswordWhenConnect: not true } &&
            (!string.IsNullOrEmpty(legacy.Password) || legacy.UsePrivateKeyForConnect == true);
        if (hasSaved) methods.Items.Add("使用此设备已保存的凭据");
        if (hasLegacy) methods.Items.Add("使用本地连接卡片的凭据");
        var passwordMethod = methods.Items.Add("密码");
        var keyMethod = methods.Items.Add("本机私钥文件");
        body.Children.Add(methods);
        string? path = null;
        var choose = new Button { Content = "选择私钥文件…", MinHeight = 32, Margin = new Thickness(0, 10, 0, 0) };
        choose.Click += (_, _) =>
        {
            var picker = new OpenFileDialog { Title = "选择私钥", CheckFileExists = true,
                Multiselect = false, AddToRecent = false, DereferenceLinks = false };
            if (picker.ShowDialog(dialog) == true)
            {
                path = picker.FileName;
                choose.Content = Path.GetFileName(path);
            }
        };
        body.Children.Add(choose);
        var label = new TextBlock { Margin = new Thickness(0, 12, 0, 5) };
        var password = new PasswordBox { MaxLength = 4096, MinHeight = 32 };
        var save = new CheckBox { Content = "仅保存在此设备上，用 Windows 当前用户加密", Margin = new Thickness(0, 12, 0, 0) };
        body.Children.Add(label);
        body.Children.Add(password);
        body.Children.Add(save);
        methods.SelectionChanged += (_, _) =>
        {
            var key = methods.SelectedIndex == keyMethod;
            choose.Visibility = key ? Visibility.Visible : Visibility.Collapsed;
            label.Text = key ? "私钥口令（可留空）" : "密码";
            password.Clear();
            password.Visibility = label.Visibility = methods.SelectedIndex >= passwordMethod ? Visibility.Visible : Visibility.Collapsed;
            save.Visibility = credentials != null ? password.Visibility : Visibility.Collapsed;
            save.IsChecked = false;
        };
        methods.SelectedIndex = 0;
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 18, 0, 0) };
        var accept = new Button { Content = "登录", IsDefault = true, Width = 86, Height = 34 };
        accept.Click += (_, _) =>
        {
            if (methods.SelectedIndex == keyMethod && path == null) { choose.Focus(); return; }
            if (methods.SelectedIndex == passwordMethod && password.Password.Length == 0) { password.Focus(); return; }
            dialog.DialogResult = true;
        };
        buttons.Children.Add(new Button { Content = "取消", IsCancel = true, Width = 86, Height = 34,
            Margin = new Thickness(0, 0, 8, 0) });
        buttons.Children.Add(accept);
        body.Children.Add(buttons);
        dialog.Content = body;
        using var registration = ct.Register(() => owner.Dispatcher.BeginInvoke(new Action(() =>
        {
            if (dialog.IsVisible) dialog.Close();
        })));
        try
        {
            if (dialog.ShowDialog() != true || ct.IsCancellationRequested) throw new OperationCanceledException();
            if (methods.SelectedIndex < passwordMethod)
            {
                if (hasSaved) return credentials!.Load(pin);
                var source = (SSH)legacy!.Clone();
                source.DecryptToConnectLevel();
                return source.UsePrivateKeyForConnect == true
                    ? new SshLogin(source.Password, SshDeviceCredentials.ReadSelectedKey(source.PrivateKey))
                    : new SshLogin(source.Password);
            }
            var login = new SshLogin(password.Password, methods.SelectedIndex == keyMethod
                ? SshDeviceCredentials.ReadSelectedKey(path!) : null);
            try
            {
                if (save.IsChecked == true) credentials!.Save(login, pin);
                return login;
            }
            catch { login.Dispose(); throw; }
        }
        finally { password.Clear(); }
    }
}

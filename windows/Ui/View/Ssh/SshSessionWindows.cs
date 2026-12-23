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
using _1RM.Service.Locality;
using _1RM.Service.Ssh;
using _1RM.Service.Sync;
using _1RM.View.Host.ProtocolHosts;
using Microsoft.Win32;

namespace _1RM.View.Ssh;

/// <summary>Use saved credentials after host trust. The manual picker remains available.</summary>
internal static class SshSessionWindows
{
    internal static readonly string Root = Path.Combine(Environment.GetFolderPath(
        Environment.SpecialFolder.LocalApplicationData), "RdpSync", "Ssh");

    // Defer reading a locally created legacy profile until the SSH key has been verified.
    // Its command, external runner and automatic SFTP flags are intentionally not propagated.
    internal static void OpenLegacy(Window owner, SSH source, bool localCard)
    {
        if (!int.TryParse(source.Port, NumberStyles.None, CultureInfo.InvariantCulture, out var port) ||
            string.IsNullOrWhiteSpace(source.UserName))
        {
            MessageBox.Show(owner, "请先填写 SSH 端口和用户名。", "SSH");
            return;
        }
        var row = new SshProfileWire(Guid.NewGuid().ToString("D"), source.DisplayName, source.Address, port,
            source.UserName, "", Array.Empty<string>(), "", "", 0);
        SshDeviceCredentials? credentials = null;
        if (localCard)
        {
            try
            {
                var endpoint = SshEndpoint.Parse(row.Host, port);
                var stable = row with
                {
                    Id = SshProfileSyncCoordinator.CardProfileId(source.Id, endpoint, row.Username),
                    Host = endpoint.Host
                };
                _ = SshProfileCodec.Encode(new[] { stable });
                credentials = new SshDeviceCredentials(Root, SshProfileSyncCoordinator.LocalOnly(Root).Scope, stable);
                row = stable;
            }
            catch (Exception e) when (e is FormatException or ArgumentException)
            {
                // Cards that cannot be represented by the portable schema still use their original login.
            }
        }
        var chooseLogin = System.Windows.Input.Keyboard.Modifiers.HasFlag(System.Windows.Input.ModifierKeys.Shift);
        Open(owner, row, credentials, false, source, chooseLogin);
    }

    internal static void OpenLegacySftp(Window owner, SFTP source, bool localCard)
    {
        if (!int.TryParse(source.Port, NumberStyles.None, CultureInfo.InvariantCulture, out var port) ||
            string.IsNullOrWhiteSpace(source.UserName))
        {
            MessageBox.Show(owner, "请先填写 SFTP 端口和用户名。", "SFTP");
            return;
        }
        var row = new SshProfileWire(Guid.NewGuid().ToString("D"), source.DisplayName, source.Address, port,
            source.UserName, "", Array.Empty<string>(), "", "", 0);
        var sshAdapter = new SSH
        {
            Id = source.Id,
            DisplayName = source.DisplayName,
            Address = source.Address,
            Port = source.Port,
            UserName = source.UserName,
            Password = source.Password,
            PrivateKey = source.PrivateKey,
            DataSource = source.DataSource
        };
        SshDeviceCredentials? credentials = null;
        if (localCard)
        {
            try
            {
                var endpoint = SshEndpoint.Parse(row.Host, port);
                var stable = row with
                {
                    Id = SshProfileSyncCoordinator.CardProfileId(source.Id, endpoint, row.Username),
                    Host = endpoint.Host
                };
                _ = SshProfileCodec.Encode(new[] { stable });
                credentials = new SshDeviceCredentials(Root, SshProfileSyncCoordinator.LocalOnly(Root).Scope, stable);
                row = stable;
            }
            catch (Exception e) when (e is FormatException or ArgumentException) { }
        }
        var chooseLogin = System.Windows.Input.Keyboard.Modifiers.HasFlag(System.Windows.Input.ModifierKeys.Shift);
        Open(owner, row, credentials, true, sshAdapter, chooseLogin);
    }

    internal static void Open(Window parent, SshProfileWire row, SshDeviceCredentials? credentials,
        bool listing, SSH? legacy = null, bool selectLogin = false,
        string? tabToken = null, string? afterConnectionId = null)
    {
        parent.Dispatcher.VerifyAccess();
        try
        {
            var endpoint = SshEndpoint.Parse(row.Host, row.Port);
            var title = row.Username + " @ " + endpoint.Label;
            VerifiedNativeSsh Native(Window owner) => new(new SshTrustCoordinator(new SshLocalHostPins()), owner, row,
                (pin, ct) => owner.Dispatcher.InvokeAsync(() =>
                    ResolveLogin(owner, title, pin, credentials, legacy, row, ct, selectLogin), DispatcherPriority.Normal, ct).Task);
            if (listing && tabToken != null)
            {
                var host = new NativeSftpTabHost(row, Native);
                var token = IoC.Get<SessionControlService>().OpenCustomHostInTab(host,
                    host.ProtocolServer.DisplayName, tabToken, afterConnectionId);
                if (token.Length == 0) host.Dispose();
                else LocalityConnectRecorder.RecordProfile("SFTP", row.Id);
                return;
            }
            var window = new Window
            {
                Title = (listing ? "SFTP   ·   " : "SSH   ·   ") + title,
                Width = listing ? 880 : 940, Height = 600, MinWidth = 440, MinHeight = 250,
                WindowStartupLocation = WindowStartupLocation.CenterScreen
            };
            SessionWindowSizes.AttachStandalone(window, listing ? "SFTP" : "SSH", legacy?.Id ?? row.Id);
            window.SetResourceReference(Control.BackgroundProperty, "RsBackgroundBrush");
            window.SetResourceReference(Control.ForegroundProperty, "RsTextPrimaryBrush");
            var native = Native(window);
            if (listing) SshSftpExplorer.Show(window, native);
            else ShowTerminal(window, parent, row, credentials, legacy, native);
            if (legacy is null) LocalityConnectRecorder.RecordProfile(listing ? "SFTP" : "SSH", row.Id);
        }
        catch (Exception)
        {
            MessageBox.Show(parent, "无法打开会话，请检查主机信息和本地终端资源。", "SSH");
        }
    }

    private static void ShowTerminal(Window window, Window parent, SshProfileWire row,
        SshDeviceCredentials? credentials, SSH? legacy, VerifiedNativeSsh native)
    {
        var renderer = new WebView2SshTerminalRenderer("SSH TERMINAL");
        var cts = new CancellationTokenSource();
        var host = new NativeSshTabHost(new SSH
        {
            DisplayName = row.Name, Address = row.Host, UserName = row.Username,
            Port = row.Port.ToString(CultureInfo.InvariantCulture)
        }, renderer, native.TerminalAsync);

        bool isFullscreen = false;
        WindowStyle prevStyle = WindowStyle.SingleBorderWindow;
        ResizeMode prevResize = ResizeMode.CanResize;
        WindowState prevState = WindowState.Normal;
        Rect prevBounds = new Rect(100, 100, 940, 600);
        _1RM.View.Host.FullscreenFloatingOrbWindow? orb = null;

        void ExitStandaloneFullscreen()
        {
            if (!isFullscreen) return;
            isFullscreen = false;
            orb?.DetachAndClose();
            orb = null;
            window.WindowStyle = prevStyle;
            window.ResizeMode = prevResize;
            // Restore normal bounds before maximizing, or Restore would expose the full screen size.
            window.Left = prevBounds.Left;
            window.Top = prevBounds.Top;
            window.Width = prevBounds.Width;
            window.Height = prevBounds.Height;
            window.WindowState = prevState;
        }

        void EnterStandaloneFullscreen()
        {
            if (isFullscreen) return;
            isFullscreen = true;
            prevStyle = window.WindowStyle;
            prevResize = window.ResizeMode;
            prevState = window.WindowState;
            prevBounds = prevState == WindowState.Maximized && !window.RestoreBounds.IsEmpty
                ? window.RestoreBounds : new Rect(window.Left, window.Top, window.Width, window.Height);

            var handle = new System.Windows.Interop.WindowInteropHelper(window).Handle;
            var screen = handle != IntPtr.Zero
                ? System.Windows.Forms.Screen.FromHandle(handle)
                : (System.Windows.Forms.Screen.PrimaryScreen ?? System.Windows.Forms.Screen.AllScreens[0]);
            var screenEx = new RdpSync.Platform.DisplayArea(screen);
            var scale = screenEx.ScaleFactor > 0 ? screenEx.ScaleFactor : 1.0;

            window.WindowStyle = WindowStyle.None;
            window.WindowState = WindowState.Normal;
            window.ResizeMode = ResizeMode.NoResize;
            window.Left = screen.Bounds.Left / scale;
            window.Top = screen.Bounds.Top / scale;
            window.Width = Math.Ceiling(screen.Bounds.Width / scale);
            window.Height = Math.Ceiling(screen.Bounds.Height / scale);

            orb?.DetachAndClose();
            orb = new _1RM.View.Host.FullscreenFloatingOrbWindow(
                window,
                onExitFullscreen: ExitStandaloneFullscreen,
                onReconnect: () => host.ReConn(),
                onSendCtrlAltDel: null,
                onDisconnectAndClose: () => window.Close());
            orb.AttachAndShow();
        }

        renderer.OnOpenSftp = () => Open(parent, row, credentials, listing: true, legacy: legacy);
        renderer.OnToggleFullscreen = () =>
        {
            if (isFullscreen) ExitStandaloneFullscreen();
            else EnterStandaloneFullscreen();
        };

        window.Content = host;
        renderer.Failed += host.RendererFailed;
        renderer.ShowStatus("正在加载本地终端…");
        window.Closed += (_, _) =>
        {
            orb?.DetachAndClose();
            orb = null;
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

    private static TextBlock Notice(string text)
    {
        var tb = new TextBlock { Text = text, Margin = new Thickness(20), TextWrapping = TextWrapping.Wrap, FontSize = 15 };
        tb.SetResourceReference(TextBlock.ForegroundProperty, "RsTextPrimaryBrush");
        return tb;
    }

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
                    SshFingerprintRequired => "连接期间主机指纹再次变化，请重新连接。",
                    SshHostTrustException => "未信任此主机，已取消连接。",
                    _ => "无法列出 SFTP 主目录，请检查登录信息和服务器权限。"
                });
            }
        }
    }

    internal static SshLogin ResolveLogin(Window owner, string title, string pin, SshDeviceCredentials? credentials,
        SSH? legacy, SshProfileWire row, CancellationToken ct, bool selectLogin)
    {
        ct.ThrowIfCancellationRequested();
        if (!owner.IsVisible) throw new OperationCanceledException();
        var hasSaved = credentials?.Exists == true;
        var hasLegacy = legacy is { AskPasswordWhenConnect: not true } &&
            (!string.IsNullOrEmpty(legacy.Password) || legacy.UsePrivateKeyForConnect == true);
        SshLogin CardLogin(Action<string, string>? remember = null)
        {
            var source = (SSH)legacy!.Clone();
            source.DecryptToConnectLevel();
            return source.UsePrivateKeyForConnect == true
                ? new SshLogin(source.Password, SshDeviceCredentials.ReadSelectedKey(source.PrivateKey))
                : new SshLogin(source.Password, rememberCardPassword: remember);
        }
        if (!selectLogin)
        {
            if (hasSaved)
            {
                try { return credentials!.Load(pin); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException
                    or System.Security.Cryptography.CryptographicException or SshHostTrustException or ArgumentException)
                { hasSaved = false; }
            }
            if (hasLegacy)
            {
                try { return CardLogin(); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException
                    or System.Security.Cryptography.CryptographicException)
                { hasLegacy = false; }
            }
        }
        var dialog = new Window { Owner = owner, Title = "SSH 登录", ShowInTaskbar = false,
            Width = 500, SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize, Background = SystemColors.WindowBrush, Foreground = SystemColors.WindowTextBrush };
        var body = new StackPanel { Margin = new Thickness(24) };
        body.Children.Add(new TextBlock { Text = title, FontSize = 17, FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap });
        var methods = new ComboBox { MinHeight = 32, Margin = new Thickness(0, 16, 0, 0) };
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
        var save = new CheckBox { Content = "登录成功后加密保存凭据", Margin = new Thickness(0, 12, 0, 0) };
        body.Children.Add(label);
        body.Children.Add(password);
        body.Children.Add(save);
        methods.SelectionChanged += (_, _) =>
        {
            var key = methods.SelectedIndex == keyMethod;
            save.Content = key ? "保存私钥和口令到本机" : legacy != null ? "保存主机和密码到 SSH 主机" : "保存密码";
            choose.Visibility = key ? Visibility.Visible : Visibility.Collapsed;
            label.Text = key ? "私钥口令（可留空）" : "密码";
            password.Clear();
            password.Visibility = label.Visibility = methods.SelectedIndex >= passwordMethod ? Visibility.Visible : Visibility.Collapsed;
            var cardPassword = hasLegacy && legacy?.UsePrivateKeyForConnect != true &&
                methods.SelectedIndex == passwordMethod - 1;
            var canRemember = methods.SelectedIndex == passwordMethod || cardPassword || key && legacy == null;
            save.Visibility = credentials != null && canRemember ? Visibility.Visible : Visibility.Collapsed;
            save.IsChecked = false;
        };
        methods.SelectedIndex = selectLogin ? passwordMethod : 0;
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
            Action<string, string>? rememberCard = legacy != null && credentials != null && save.IsChecked == true
                ? (value, verifiedPin) => SshProfileSyncCoordinator.LocalOnly(Root).RememberCardPassword(row, value, verifiedPin)
                : null;
            if (methods.SelectedIndex < passwordMethod)
            {
                if (hasSaved && methods.SelectedIndex == 0) return credentials!.Load(pin);
                return CardLogin(rememberCard);
            }
            return new SshLogin(password.Password, methods.SelectedIndex == keyMethod
                ? SshDeviceCredentials.ReadSelectedKey(path!) : null,
                rememberOnSuccess: save.IsChecked == true && legacy == null ? credentials : null,
                rememberCardPassword: rememberCard);
        }
        finally { password.Clear(); }
    }
}

// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using _1RM.Service.Ssh;
using _1RM.Service.Sync;

namespace _1RM.View.Ssh;

internal partial class SshProfilesWindow : Window
{
    private readonly Func<WebDavConfig> _settings;
    private readonly string _directory;
    private readonly CancellationTokenSource _closed = new();
    private SshProfileSyncCoordinator _store;
    private IReadOnlyList<SshProfileWire> _rows = Array.Empty<SshProfileWire>();
    private SshProfileWire? Selected => Hosts.SelectedItem as SshProfileWire;
    private bool _busy;
    private bool _readFailed;
    private bool _populating;
    private bool _dirty;
    private bool _stale;

    private bool HasChanges()
    {
        var row = Selected;
        return LoginPassword.Password.Length > 0 || HostName.Text != (row?.Name ?? "") || Address.Text != (row?.Host ?? "") ||
            Port.Text != (row?.Port ?? 22).ToString(CultureInfo.InvariantCulture) ||
            Username.Text != (row?.Username ?? "") || GroupInput.Text != (row?.Group ?? "") ||
            Tags.Text != (row == null ? "" : string.Join(", ", row.Tags));
    }

    private void DraftEdited(object sender, RoutedEventArgs args)
    {
        if (_populating) return;
        bool pending = HasChanges() || _stale;
        if (_dirty == pending) return;
        _dirty = pending;
        Controls();
    }

    private void Discard(object sender, RoutedEventArgs args) => DiscardChanges();

    internal void DiscardChanges()
    {
        if (_stale) Reload(Selected?.Id);
        else Populate();
        if (!_readFailed) Status.Text = "未保存的修改已放弃。";
    }

    internal SshProfilesWindow(Func<WebDavConfig> settings, string? directory = null)
    {
        _settings = settings;
        _directory = directory ?? SshSessionWindows.Root;
        _store = SshProfileSyncCoordinator.LocalOnly(_directory);
        InitializeComponent();
        foreach (var input in new[] { HostName, Address, Port, Username, GroupInput, Tags })
            input.TextChanged += DraftEdited;
        LoginPassword.PasswordChanged += DraftEdited;
        Closing += (_, args) =>
        {
            if (_dirty && !Confirm("主机资料还没有保存。放弃修改并关闭？")) args.Cancel = true;
        };
        Closed += (_, _) => { _populating = true; LoginPassword.Clear(); _closed.Cancel(); _closed.Dispose(); };
        Reload();
    }

    private SshProfileSyncCoordinator Configured(bool local = false)
    {
        var config = _settings();
        var password = config.GetPlainPassword(out var unavailable);
        if (unavailable) throw WebDavSyncException.ConfigurationRequired();
        var dav = new SshProfileDav(config.Url, config.UserName, password);
        return local ? SshProfileSyncCoordinator.ForLocalSync(dav, _directory)
            : new SshProfileSyncCoordinator(dav, _directory);
    }

    private void Controls()
    {
        bool remote = _store.Destination != null;
        ScopeLabel.Text = remote ? "账号资料库" : "本机主机";
        ScopeButton.Content = remote ? "返回本机" : "账号资料库";
        ScopeButton.IsEnabled = !_busy && !_dirty;
        DiscardButton.Visibility = _dirty ? Visibility.Visible : Visibility.Collapsed;
        Search.IsEnabled = Hosts.IsEnabled = NewButton.IsEnabled = !_dirty;
        LocalActions.IsEnabled = OrderButtons.IsEnabled = !_dirty;
        TerminalButton.IsEnabled = SftpButton.IsEnabled = !_dirty && Selected != null;
        CopyButton.Visibility = remote ? Visibility.Visible : Visibility.Collapsed;
        Workspace.IsEnabled = !_busy && !_readFailed;
        SyncMode.IsEnabled = IncludePasswords.IsEnabled = CopyButton.IsEnabled = SyncButton.IsEnabled = Workspace.IsEnabled && !_dirty;
    }

    private void Reload(string? id = null)
    {
        _stale = false;
        _dirty = false;
        try
        {
            _rows = _store.ReadLocalMetadata();
            _readFailed = false;
            Search.Text = "";
            Bind(id);
        }
        catch (Exception)
        {
            _rows = Array.Empty<SshProfileWire>();
            _readFailed = true;
            Bind(null);
            Status.Text = "无法读取本机资料。请检查文件或关闭另一个正在同步的窗口，原数据已保留。";
        }
        Controls();
    }

    private void Bind(string? id)
    {
        var query = Search.Text.Trim();
        bool Matches(string text) => text.Contains(query, StringComparison.OrdinalIgnoreCase);
        var matches = _rows.Where(r => Matches(r.Name) || Matches(r.Host) || Matches(r.Username)
            || Matches(r.Group) || r.Tags.Any(Matches)).ToArray();
        Hosts.ItemsSource = matches;
        Hosts.SelectedItem = matches.FirstOrDefault(x => x.Id == id) ?? matches.FirstOrDefault();
        NoHosts.Visibility = matches.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        NoHosts.Text = _rows.Count == 0 ? "填写右侧资料，保存第一台主机" : "没有匹配的主机";
        CountLabel.Text = $"显示 {matches.Length} / {_rows.Count} 台主机";
        Populate();
    }

    private void Filter(object sender, TextChangedEventArgs args)
    {
        if (!_dirty && Hosts != null && CountLabel != null) Bind(Selected?.Id);
    }

    private void SelectHost(object sender, SelectionChangedEventArgs args) => Populate();

    private void Populate()
    {
        _populating = true;
        var row = Selected;
        Heading.Text = row == null ? "新建主机" : "主机资料";
        HostName.Text = row?.Name ?? "";
        Address.Text = row?.Host ?? "";
        Port.Text = (row?.Port ?? 22).ToString(CultureInfo.InvariantCulture);
        Username.Text = row?.Username ?? "";
        LoginPassword.Clear();
        PasswordHint.Text = row != null && Login(row).Exists
            ? "登录密码（留空沿用已保存的凭据）" : "登录密码（选填）";
        GroupInput.Text = row?.Group ?? "";
        Tags.Text = row == null ? "" : string.Join(", ", row.Tags);
        Address.IsReadOnly = Port.IsReadOnly = Username.IsReadOnly = row != null;
        LocalActions.Visibility = OrderButtons.Visibility = row == null ? Visibility.Collapsed : Visibility.Visible;
        _populating = false;
        _dirty = false;
        Controls();
        IdentityHint.Text = row == null ? "保存后可直接同步到 WebDAV。" :
            "双击主机打开终端。";
    }

    private void NewHost(object sender, RoutedEventArgs args)
    {
        Hosts.SelectedIndex = -1;
        Populate();
        HostName.Focus();
    }

    private void SaveHost(object sender, RoutedEventArgs args) => SaveCurrent();

    internal void SaveCurrent()
    {
        try
        {
            var previous = Selected;
            var port = int.Parse(Port.Text, NumberStyles.None, CultureInfo.InvariantCulture);
            var endpoint = SshEndpoint.Parse(Address.Text.Trim(), port);
            var tags = previous != null && string.Join(", ", previous.Tags) == Tags.Text
                ? previous.Tags : Tags.Text.Split(new[] { ',', '，' }, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            var row = new SshProfileWire(previous?.Id ?? Guid.NewGuid().ToString("D"), HostName.Text.Trim(),
                previous?.Host ?? endpoint.Host, port, previous?.Username ?? Username.Text.Trim(), GroupInput.Text.Trim(),
                tags, previous?.Icon ?? "terminal", previous?.Color ?? "teal",
                previous?.SortOrder ?? (_rows.Count == 0 ? 0 : Math.Min(_rows.Max(x => x.SortOrder) + 1, 1000000)));
            var next = previous == null ? _rows.Append(row) : _rows.Select(x => x.Id == row.Id ? row : x);
            var password = LoginPassword.Password;
            if (System.Text.Encoding.UTF8.GetByteCount(password) > 4096)
            {
                Status.Text = "登录密码不能超过 4096 个 UTF-8 字节。";
                return;
            }
            SaveChanges(next.ToArray(), row.Id, password);
        }
        catch (Exception) { Status.Text = "请核对名称、主机、端口、用户名和标签。没有保存更改。"; }
    }

    private bool SaveChanges(IReadOnlyList<SshProfileWire> next, string? id, string? password = null)
    {
        try { _store.ReplaceLocalMetadata(next, _rows, id, password); }
        catch (SshKeyAlreadySaved)
        {
            Status.Text = "此主机已保存私钥。若要改用密码，请先清除本机凭据。";
            return false;
        }
        catch (SshProfileMergeConflict)
        {
            if (_dirty)
            {
                _stale = true;
                Status.Text = "其他窗口已修改资料。草稿已保留，请复制所需内容后点击“放弃修改”重新载入。";
            }
            else
            {
                Reload();
                Status.Text = "资料已在其他窗口更改。已刷新，请重新确认。";
            }
            return false;
        }
        catch (Exception)
        {
            Status.Text = "无法保存，请检查主机资料或本机目录。";
            return false;
        }
        Reload(id);
        if (!_readFailed) Status.Text = string.IsNullOrEmpty(password) ? "主机已保存。" : "主机和密码已保存。";
        return true;
    }

    private void MoveUp(object sender, RoutedEventArgs args) => Move(-1);
    private void MoveDown(object sender, RoutedEventArgs args) => Move(1);
    private void Move(int delta)
    {
        if (Selected is not { } row) return;
        int from = Hosts.SelectedIndex;
        var next = SshProfileOrder.MoveVisible(_rows, Hosts.Items.Cast<SshProfileWire>().Select(x => x.Id),
            from, from + delta);
        if (next != null) SaveChanges(next, row.Id);
    }

    private bool Confirm(string message) => MessageBox.Show(this, message, "RdpSync  ·  SSH",
        MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;

    private SshDeviceCredentials Login(SshProfileWire row) => new(_directory, _store.Scope, row);

    private void DeleteHost(object sender, RoutedEventArgs args)
    {
        if (Selected is not { } row || !Confirm($"删除“{row.Name}”及其本机凭据？" +
            (_store.Destination == null ? "" : "\n“仅资料”同步会尝试移除远端资料。要从含密码文件中移除，请在删除后选择“含密码 · 上传覆盖”。"))) return;
        var login = Login(row);
        if (!SaveChanges(_rows.Where(x => x.Id != row.Id).ToArray(), null)) return;
        try { login.Forget(); }
        catch (Exception) { Status.Text = "主机已删除，但本机加密凭据清理失败。"; }
    }

    private void ForgetLogin(object sender, RoutedEventArgs args)
    {
        if (Selected is not { } row || !Confirm($"清除“{row.Name}”保存在本机的凭据？")) return;
        try { Login(row).Forget(); Populate(); Status.Text = "本机凭据已清除。远端含密码文件需通过“上传覆盖”更新。"; }
        catch (Exception) { Status.Text = "无法清除本机凭据。"; }
    }

    private void ForgetPin(object sender, RoutedEventArgs args)
    {
        if (Selected is not { } row) return;
        try
        {
            var host = SshEndpoint.Parse(row.Host, row.Port);
            var pins = new SshLocalHostPins();
            var pin = pins.Read(host);
            if (pin == null) { Status.Text = "这个地址尚未核验。"; return; }
            if (!Confirm($"重置 {host.Label} 的本机指纹？\n{pin}\n\n此地址的所有账号都需要重新核验。更换指纹后，旧凭据将无法使用。")) return;
            pins.Forget(host, pin);
            Status.Text = "下次连接时将询问是否信任此主机。";
        }
        catch (Exception) { Status.Text = "无法重置本机指纹。"; }
    }

    private void Connect(object sender, RoutedEventArgs args) => OpenSession(false);
    private void Browse(object sender, RoutedEventArgs args) => OpenSession(true);
    private void SelectLogin(object sender, RoutedEventArgs args) => OpenSession(false, true);
    private void OpenHost(object sender, System.Windows.Input.MouseButtonEventArgs args)
    {
        if (args.ChangedButton != System.Windows.Input.MouseButton.Left || sender is not ListBoxItem { IsSelected: true }) return;
        args.Handled = true;
        OpenSession(false);
    }

    private void OpenSession(bool browse, bool selectLogin = false)
    {
        if (_dirty || _busy || Selected is not { } row) return;
        SshSessionWindows.Open(this, row, Login(row), browse, selectLogin: selectLogin);
    }

    private void SwitchScope(object sender, RoutedEventArgs args)
    {
        try
        {
            _store = _store.Destination == null ? Configured() : SshProfileSyncCoordinator.LocalOnly(_directory);
            SyncMode.SelectedIndex = 0;
            IncludePasswords.IsChecked = false;
            Status.Text = "";
            Reload();
        }
        catch (Exception) { Status.Text = "请先在主窗口配置 HTTPS WebDAV 目录、账号和密码。"; }
    }

    private async void ImportLocal(object sender, RoutedEventArgs args)
    {
        if (_busy || _store.Destination == null) return;
        try
        {
            var local = SshProfileSyncCoordinator.LocalOnly(_directory).ReadLocalMetadata();
            if (local.Count == 0) { Status.Text = "本机资料库还没有主机。"; return; }
            var current = Configured();
            if (current.Scope != _store.Scope) throw WebDavSyncException.ConfigurationRequired();
            var copy = IncludePasswords.IsChecked == true;
            var expected = _rows;
            _busy = true;
            Controls();
            var result = await System.Threading.Tasks.Task.Run(() => current.ImportLocal(expected, local, copy));
            if (!IsVisible) return;
            Reload(Selected?.Id);
            if (!_readFailed) Status.Text = $"已导入 {result.Added} 台主机，更新 {result.Passwords} 个密码。点击“同步”更新远端。";
        }
        catch (Exception) { Status.Text = "导入未完成，请检查当前账号、主机资料和本机凭据。"; }
        finally { _busy = false; if (IsVisible) Controls(); }
    }

    private async void Sync(object sender, RoutedEventArgs args)
    {
        if (_busy || _dirty || _readFailed) return;
        try
        {
            var local = _store.Destination == null;
            var current = Configured(local);
            if (current.Scope != _store.Scope) throw WebDavSyncException.ConfigurationRequired();
            var mode = SyncMode.SelectedIndex switch
            {
                1 => SshSyncMode.Upload, 2 => SshSyncMode.Download, _ => SshSyncMode.Merge
            };
            var passwords = IncludePasswords.IsChecked == true;
            if (mode == SshSyncMode.Upload || passwords && mode == SshSyncMode.Merge)
            {
                var action = mode == SshSyncMode.Upload ? $"用这 {_rows.Count} 台主机覆盖云端列表？" : "合并主机和登录密码？";
                var target = passwords ? current.PasswordDestination : current.Destination;
                var detail = passwords ? "\n文件包含明文登录密码。" : "";
                if (!Confirm($"{action}{detail}\n{target}")) return;
                if (_closed.IsCancellationRequested) return;
            }
            var token = _closed.Token;
            var selected = Selected?.Id;
            _busy = true;
            Controls();
            Status.Text = "正在同步 SSH 主机…";
            var expected = _rows;
            string summary;
            if (passwords)
            {
                var result = await System.Threading.Tasks.Task.Run(
                    () => current.SyncPasswordsAsync(mode, expected, token), token);
                summary = $"已同步 {result.Hosts} 台主机、{result.Passwords} 个密码。" +
                    (result.SkippedKeys > 0 ? $"已保留 {result.SkippedKeys} 个本机私钥。" : "");
            }
            else
            {
                var merged = await System.Threading.Tasks.Task.Run(() => current.ReconcileAsync(token, expected, mode), token);
                summary = $"已同步 {merged.Count} 台主机。本次仅同步资料。";
            }
            if (!IsVisible) return;
            if (!local) _store = current;
            Reload(selected);
            if (!_readFailed) Status.Text = summary;
        }
        catch (Exception error)
        {
            if (!IsVisible) return;
            Status.Text = error switch
            {
                SshProfileMergeConflict or WebDavSyncException { StatusCode: 409 or 412 or 428 } =>
                    "资料冲突，未覆盖。请核对两端更改并重新打开资料库。",
                SshProfileEndpointChanged => "存在指向其他地址或账号的同一主机 ID，同步已阻止。",
                SshProfileSyncWriteUncertain => "远端可能已更新。请核实后手动同步，不会自动重试。",
                SshHostTrustException or System.Security.Cryptography.CryptographicException =>
                    "无法解锁已保存的 SSH 凭据，请核对主机指纹或重新保存凭据。",
                SshDavRecheckFailed e => e.Message,
                WebDavSyncException e => e.Message,
                _ => "同步未完成。请检查网络、WebDAV 权限和资料格式。"
            };
        }
        finally { _busy = false; if (IsVisible) Controls(); }
    }
}

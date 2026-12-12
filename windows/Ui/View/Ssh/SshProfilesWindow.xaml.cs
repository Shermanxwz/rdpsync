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
        return HostName.Text != (row?.Name ?? "") || Address.Text != (row?.Host ?? "") ||
            Port.Text != (row?.Port ?? 22).ToString(CultureInfo.InvariantCulture) ||
            Username.Text != (row?.Username ?? "") || GroupInput.Text != (row?.Group ?? "") ||
            Tags.Text != (row == null ? "" : string.Join(", ", row.Tags));
    }

    private void DraftEdited(object sender, TextChangedEventArgs args)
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
        Closing += (_, args) =>
        {
            if (_dirty && !Confirm("主机资料还没有保存。放弃修改并关闭？")) args.Cancel = true;
        };
        Closed += (_, _) => { _closed.Cancel(); _closed.Dispose(); };
        Reload();
    }

    private SshProfileSyncCoordinator Configured()
    {
        var config = _settings();
        var password = config.GetPlainPassword(out var unavailable);
        if (unavailable) throw WebDavSyncException.ConfigurationRequired();
        return new SshProfileSyncCoordinator(new SshProfileDav(config.Url, config.UserName, password), _directory);
    }

    private void Controls()
    {
        bool remote = _store.Destination != null;
        ScopeLabel.Text = remote ? _store.Destination : "仅本机    ·    在 WebDAV 资料库中可手动同步";
        ScopeLabel.ToolTip = ScopeLabel.Text;
        ScopeButton.Content = remote ? "切换到本机" : "切换到 WebDAV";
        ScopeButton.IsEnabled = !_busy && !_dirty;
        DiscardButton.Visibility = _dirty ? Visibility.Visible : Visibility.Collapsed;
        Search.IsEnabled = Hosts.IsEnabled = NewButton.IsEnabled = !_dirty;
        LocalActions.IsEnabled = OrderButtons.IsEnabled = !_dirty;
        TerminalButton.IsEnabled = SftpButton.IsEnabled = !_dirty && Selected != null;
        CopyButton.Visibility = SyncButton.Visibility = remote ? Visibility.Visible : Visibility.Collapsed;
        Workspace.IsEnabled = !_busy && !_readFailed;
        CopyButton.IsEnabled = SyncButton.IsEnabled = Workspace.IsEnabled && !_dirty;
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
        GroupInput.Text = row?.Group ?? "";
        Tags.Text = row == null ? "" : string.Join(", ", row.Tags);
        Address.IsReadOnly = Port.IsReadOnly = Username.IsReadOnly = row != null;
        LocalActions.Visibility = OrderButtons.Visibility = row == null ? Visibility.Collapsed : Visibility.Visible;
        _populating = false;
        _dirty = false;
        Controls();
        IdentityHint.Text = row == null ? "请勿在主机资料里填写密码、口令或私钥。" :
            "更换地址、端口或用户名时，请新建主机。登录时可使用密码或本机私钥。";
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
            SaveChanges(next.ToArray(), row.Id);
        }
        catch (Exception) { Status.Text = "请核对名称、主机、端口、用户名和标签。没有保存更改。"; }
    }

    private bool SaveChanges(IReadOnlyList<SshProfileWire> next, string? id)
    {
        try { _store.ReplaceLocalMetadata(next, _rows); }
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
        if (!_readFailed) Status.Text = _store.Destination == null ? "已保存到本机。" : "已保存到此账号的本机资料库。点击“同步资料”更新远端。";
        return true;
    }

    private void MoveUp(object sender, RoutedEventArgs args) => Move(-1);
    private void MoveDown(object sender, RoutedEventArgs args) => Move(1);
    private void Move(int delta)
    {
        if (Selected is not { } row) return;
        var next = _rows.ToArray();
        int index = Array.FindIndex(next, x => x.Id == row.Id);
        int visibleIndex = Hosts.SelectedIndex + delta;
        if (visibleIndex < 0 || visibleIndex >= Hosts.Items.Count ||
            Hosts.Items[visibleIndex] is not SshProfileWire neighbor) return;
        int other = Array.FindIndex(next, x => x.Id == neighbor.Id);
        if (index < 0 || other < 0) return;
        (next[index], next[other]) = (next[other], next[index]);
        SaveChanges(next.Select((profile, order) => profile with { SortOrder = order }).ToArray(), row.Id);
    }

    private bool Confirm(string message) => MessageBox.Show(this, message, "RdpSync  ·  SSH",
        MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;

    private SshDeviceCredentials Login(SshProfileWire row) => new(_directory, _store.Scope, row);

    private void DeleteHost(object sender, RoutedEventArgs args)
    {
        if (Selected is not { } row || !Confirm($"删除“{row.Name}”及其本机凭据？" +
            (_store.Destination == null ? "" : "\n下次同步会尝试从远端移除这条资料。"))) return;
        var login = Login(row);
        if (!SaveChanges(_rows.Where(x => x.Id != row.Id).ToArray(), null)) return;
        try { login.Forget(); }
        catch (Exception) { Status.Text = "主机已删除，但本机加密凭据清理失败。"; }
    }

    private void ForgetLogin(object sender, RoutedEventArgs args)
    {
        if (Selected is not { } row || !Confirm($"清除“{row.Name}”保存在本机的凭据？")) return;
        try { Login(row).Forget(); Status.Text = "已清除本机凭据。"; }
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
            Status.Text = "下次连接需要独立核验主机指纹。";
        }
        catch (Exception) { Status.Text = "无法重置本机指纹。"; }
    }

    private void Connect(object sender, RoutedEventArgs args) => OpenSession(false);
    private void Browse(object sender, RoutedEventArgs args) => OpenSession(true);
    private void OpenSession(bool browse)
    {
        if (Selected is not { } row) return;
        if (browse && !Confirm($"只读查看 {row.Username} @ {row.Host} 的 SFTP 主目录？\n仅读取项目列表，不打开文件或跟随链接。")) return;
        SshSessionWindows.Open(this, row, Login(row), browse);
    }

    private void SwitchScope(object sender, RoutedEventArgs args)
    {
        try
        {
            _store = _store.Destination == null ? Configured() : SshProfileSyncCoordinator.LocalOnly(_directory);
            Status.Text = "已切换资料库，尚未联网。";
            Reload();
        }
        catch (Exception) { Status.Text = "请先在主窗口配置 HTTPS WebDAV 目录、账号和密码。"; }
    }

    private void ImportLocal(object sender, RoutedEventArgs args)
    {
        try
        {
            var local = SshProfileSyncCoordinator.LocalOnly(_directory).ReadLocalMetadata();
            var extra = local.Where(x => !_rows.Any(y => y.Id == x.Id)).ToArray();
            if (extra.Length == 0) { Status.Text = "没有可导入的新主机。"; return; }
            if (!Confirm($"将 {extra.Length} 台本机主机的资料复制到当前账号的本机资料库？\n不会复制凭据、覆盖现有记录或立即上传。")) return;
            SaveChanges(_rows.Concat(extra).ToArray(), extra.First().Id);
        }
        catch (Exception) { Status.Text = "无法读取本机主机资料。"; }
    }

    private async void Sync(object sender, RoutedEventArgs args)
    {
        if (_busy || _store.Destination == null) return;
        try
        {
            var settings = _settings();
            var account = settings.UserName;
            if (Configured().Scope != _store.Scope) throw WebDavSyncException.ConfigurationRequired();
            if (!Confirm($"与以下目标双向合并 SSH 资料？\n\n{_store.Destination}\n账号  {account}\n本机资料  {_rows.Count} 条\n\n将同步主机地址、用户名、名称、分组、标签、图标、排序及删除。密码、私钥和主机指纹仅留在本机。"))
                return;
            var current = Configured();
            if (current.Scope != _store.Scope || _settings().UserName != account)
                throw WebDavSyncException.ConfigurationRequired();
            var token = _closed.Token;
            var selected = Selected?.Id;
            _busy = true;
            Controls();
            Status.Text = "正在核对版本并合并…";
            var expected = _rows;
            var merged = await System.Threading.Tasks.Task.Run(() => current.ReconcileAsync(token, expected), token);
            if (!IsVisible) return;
            _store = current;
            Reload(selected);
            if (!_readFailed) Status.Text = $"已同步 {merged.Count} 台主机。登录凭据与信任信息未上传。";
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
                WebDavSyncException e => e.Message,
                _ => "同步未完成。请检查网络、WebDAV 权限和资料格式。"
            };
        }
        finally { _busy = false; if (IsVisible) Controls(); }
    }
}

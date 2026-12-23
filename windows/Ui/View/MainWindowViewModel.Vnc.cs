// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using _1RM.Model.Protocol;
using _1RM.Service.Sync;
using _1RM.Service.Vnc;
using _1RM.View.Scrcpy;
using _1RM.View.Vnc;
using Stylet;

namespace _1RM.View;

public sealed record DeviceCardCommands(RelayCommand Edit, RelayCommand Delete, RelayCommand Open,
    RelayCommand Pin, RelayCommand Previous, RelayCommand Next);

public sealed class VncHostCardItem(VncProfile profile, VNC? legacy = null)
{
    public VncProfile Profile { get; } = profile;
    internal VNC? Legacy { get; } = legacy;
    public string DisplayName => Profile.Name;
    public string EndpointText => Profile.Address;
    public string ProtocolSpecText => (Profile.Tunneled ? "SSH 隧道" : "TCP 直连") +
        (Profile.ViewOnly ? " · 只读" : "") + (Legacy != null ? " · 旧版本机设备" : "");
    public string BadgeText => Profile.OsLabel;
    public string IconText => "VNC";
    public bool HasSftp => Profile.Tunneled && Legacy == null;
    public bool Sortable => Legacy == null;
}

public partial class MainWindowViewModel
{
    private IReadOnlyList<VncProfile> _allVncHosts = [];
    private IEnumerable<VNC> LegacyCards => _appData.VmItemList.Select(x => x.Server).OfType<VNC>();
    private bool _vncReorderMode, _includeVncPasswords;
    private string _vncStatus = "VNC 独立同步 · 不包含其他协议";
    public ObservableCollection<VncHostCardItem> FilteredVncHosts { get; } = new();
    public bool IsFilterVnc => string.Equals(SelectedProtocolTab, "VNC", StringComparison.OrdinalIgnoreCase);
    public bool ShowVncEmptyState => IsFilterVnc && FilteredVncHosts.Count == 0;
    public int VncHostCount => _allVncHosts.Count + LegacyCards.Count();
    public string VncFilterLabel => VncHostCount > 0 ? $"VNC ({VncHostCount})" : "VNC";

    // Both protocols use the same card template and drag handlers. Keep the original
    // commands so WPF's CanExecute state follows the current search projection.
    public DeviceCardCommands CardCommands => IsFilterVnc
        ? new(CmdEditVncHost, CmdDeleteVncHost, CmdConnectVncHost, CmdPinVncTop, CmdMoveVncPrev, CmdMoveVncNext)
        : new(CmdEditSshHost, CmdDeleteSshHost, CmdOpenSshTerminal, CmdPinSshTop, CmdMoveSshPrev, CmdMoveSshNext);

    public bool IncludeVncPasswords
    {
        get => _includeVncPasswords;
        set
        {
            if (SetAndNotifyIfChanged(ref _includeVncPasswords, value)) RaisePropertyChanged(nameof(WebDavFileSummary));
        }
    }

    private RelayCommand? _cmdFilterVnc, _cmdAddVnc, _cmdEditVnc, _cmdConnectVnc, _cmdDeleteVnc;
    public RelayCommand CmdFilterVnc => _cmdFilterVnc ??= new RelayCommand(_ =>
    {
        RefreshVncHosts();
        ProtocolFilter = EnumProtocolFilter.Vnc;
    });
    public RelayCommand CmdAddVncHost => _cmdAddVnc ??= new RelayCommand(_ => OpenVncEditor(null));
    public RelayCommand CmdEditVncHost => _cmdEditVnc ??= new RelayCommand(o =>
    {
        if (o is not VncHostCardItem item) return;
        if (item.Legacy != null) OpenEditProtocolDialog(item.Legacy);
        else OpenVncEditor(item.Profile.Id);
    });
    public RelayCommand CmdConnectVncHost => _cmdConnectVnc ??= new RelayCommand(o =>
    {
        if (o is VncHostCardItem item && View is Window owner) VncSessionLauncher.Open(owner, item.Profile, item.Legacy);
    });
    public RelayCommand CmdDeleteVncHost => _cmdDeleteVnc ??= new RelayCommand(o =>
    {
        if (o is not VncHostCardItem item || IsWebDavSyncing) return;
        if (MessageBox.Show($"确定删除“{item.DisplayName}”及其保存的 VNC 密码吗？", "删除 VNC 设备",
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        try
        {
            if (item.Legacy != null)
            {
                var result = _appData.DeleteServer([item.Legacy]);
                if (!result.IsSuccess) throw new InvalidOperationException(result.ErrorInfo);
            }
            else
            {
                VncSessionLauncher.Store.Edit(s =>
                {
                    if (VncProfileCodec.Encode(s.Profiles) != VncProfileCodec.Encode(_allVncHosts)) throw VncState.Conflict();
                    return s.Update(s.Profiles.Where(p => p.Id != item.Profile.Id).ToArray());
                });
            }
        }
        catch (Exception ex) { ShowSyncBanner(ex.Message, true); }
        RefreshVncHosts();
    });

    public void RefreshVncHosts()
    {
        try { _allVncHosts = VncSessionLauncher.Store.Read().Profiles; }
        catch (Exception)
        {
            _allVncHosts = [];
            ShowSyncBanner("无法读取本机 VNC 设备，请检查当前 Windows 用户与数据目录。", true, vnc: true);
        }
        ApplyVncFilter();
    }

    private void ApplyVncFilter()
    {
        Execute.OnUIThread(() =>
        {
            var query = MainFilterString?.Trim() ?? "";
            bool Matches(string value) => value.Contains(query, StringComparison.OrdinalIgnoreCase);
            FilteredVncHosts.Clear();
            var cards = _allVncHosts.Select(p => new VncHostCardItem(p))
                .Concat(LegacyCards.Select(v => new VncHostCardItem(VncSessionLauncher.FromLegacy(v), v)));
            foreach (var card in cards)
            {
                var p = card.Profile;
                if (Matches(p.Name) || Matches(p.Address) || Matches(p.Username) || Matches(p.OsLabel) ||
                    Matches(p.TargetOs) || Matches(card.ProtocolSpecText) || Matches(p.Group) || p.Tags.Any(Matches))
                    FilteredVncHosts.Add(card);
            }
            if (FilteredVncHosts.Count(c => c.Sortable) < 2) _vncReorderMode = false;
            RaisePropertyChanged(nameof(ShowVncEmptyState));
            RaisePropertyChanged(nameof(VncHostCount));
            RaisePropertyChanged(nameof(VncFilterLabel));
            RaisePropertyChanged(nameof(ServerCountBadgeText));
            if (IsFilterVnc) NotifyReorderControls();
        });
    }

    private void OpenVncEditor(string? id)
    {
        if (View is not Window owner || IsWebDavSyncing) return;
        try
        {
            var store = VncSessionLauncher.Store;
            var before = store.Read();
            var existing = before.Profiles.SingleOrDefault(p => p.Id == id);
            if (id != null && existing == null) throw VncState.Conflict();
            var editor = new VncEditWindow(existing, ScrcpySessionLauncher.LoadAvailableSshProfiles(),
                id != null && before.Passwords.ContainsKey(id), (row, secret) => store.Edit(current =>
                {
                    if (VncProfileCodec.Encode(before.Profiles) != VncProfileCodec.Encode(current.Profiles) ||
                        before.Passwords.GetValueOrDefault(row.Id) != current.Passwords.GetValueOrDefault(row.Id))
                        throw VncState.Conflict();
                    return current.Upsert(row, secret);
                })) { Owner = owner };
            if (editor.ShowDialog() == true) RefreshVncHosts();
        }
        catch (Exception ex) { ShowSyncBanner(ex.Message, true); }
    }

    private RelayCommand? _pinVnc, _prevVnc, _nextVnc;
    public RelayCommand CmdPinVncTop => _pinVnc ??= VncMoveCommand(_ => 0);
    public RelayCommand CmdMoveVncPrev => _prevVnc ??= VncMoveCommand(i => i - 1);
    public RelayCommand CmdMoveVncNext => _nextVnc ??= VncMoveCommand(i => i + 1);

    private RelayCommand VncMoveCommand(Func<int, int> destination)
    {
        bool CanMove(object? value)
        {
            if (!_vncReorderMode || !IsFilterVnc || value is not VncHostCardItem { Sortable: true } item) return false;
            int from = FilteredVncHosts.IndexOf(item);
            int to = destination(from);
            return from >= 0 && to != from && to >= 0 && to < FilteredVncHosts.Count && FilteredVncHosts[to].Sortable;
        }
        return new RelayCommand(value =>
        {
            int from = FilteredVncHosts.IndexOf((VncHostCardItem)value!);
            MoveVncHost(from, destination(from));
        }, CanMove);
    }

    internal void DropVncHost(VncHostCardItem source, VncHostCardItem target, bool afterHalf)
    {
        if (!source.Sortable || !target.Sortable) return;
        int from = FilteredVncHosts.IndexOf(source);
        MoveVncHost(from, CardOrder.DropIndex(from, FilteredVncHosts.IndexOf(target), afterHalf));
    }

    private void MoveVncHost(int from, int to)
    {
        if (!_vncReorderMode || !IsFilterVnc || !CanReorder) return;
        try
        {
            var next = ProfileOrder.MoveVisible(_allVncHosts, FilteredVncHosts.Where(c => c.Sortable).Select(c => c.Profile.Id),
                from, to, p => p.Id, p => p.SortOrder, (p, order) => p with { SortOrder = order }, VncState.Conflict);
            if (next == null) return;
            VncSessionLauncher.Store.Edit(state =>
            {
                if (VncProfileCodec.Encode(_allVncHosts) != VncProfileCodec.Encode(state.Profiles)) throw VncState.Conflict();
                return state.Update(next);
            });
            _allVncHosts = next;
            ApplyVncFilter();
        }
        catch (Exception ex)
        {
            RefreshVncHosts();
            ShowSyncBanner(ex.Message, true);
        }
    }

    private async Task<DeviceSyncResult?> RunVncSyncAsync(SyncDirection direction)
    {
        var config = ConfigurationService.WebDav;
        var url = WebDavSyncService.NormalizeCollectionUrl(config.Url);
        var user = config.UserName;
        var password = config.GetPlainPassword(out var unavailable);
        if (unavailable) throw WebDavSyncException.ConfigurationRequired();
        var dav = new VncProfileDav(url, user, password);
        bool include = IncludeVncPasswords;
        IncludeVncPasswords = false;
        if (include && direction != SyncDirection.Download)
        {
            var consent = MessageBox.Show(
                $"VNC 密码将以明文写入下列 WebDAV 文件。所有可读取该文件或备份的人都能看到密码。\n\n{dav.PasswordDestination}\n\n确认继续吗？",
                "确认同步 VNC 密码", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            if (consent != MessageBoxResult.Yes || user != config.UserName ||
                WebDavSyncService.NormalizeCollectionUrl(config.Url) != url) return null;
        }
        var mode = direction switch
        {
            SyncDirection.Upload => VncSyncMode.Upload,
            SyncDirection.Download => VncSyncMode.Download,
            _ => VncSyncMode.Merge
        };
        await Task.Run(() => VncSessionLauncher.Store.SyncAsync(dav, mode, include));
        RefreshVncHosts();
        _vncStatus = $"VNC 同步完成 · {_allVncHosts.Count} 台" + (include ? " · 含密码" : "");
        RaisePropertyChanged(nameof(WebDavStatusSummary));
        ShowSyncBanner(_vncStatus, false, vnc: true);
        return new DeviceSyncResult(_vncStatus, _allVncHosts.Count);
    }
}

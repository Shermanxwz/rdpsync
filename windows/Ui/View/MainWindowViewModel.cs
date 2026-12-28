using _1RM.Model.Protocol.Base;
using _1RM.Model.Protocol;
using _1RM.Model;
using _1RM.Service;
using _1RM.Service.DataSource;
using _1RM.Service.DataSource.DAO;
using _1RM.Service.Locality;
using _1RM.Service.Sync;
using _1RM.Utils;
using _1RM.Utils.Tracing;
using _1RM.View.Editor;
using _1RM.View.ServerView;
using _1RM.View.Settings;
using _1RM.View.Settings.General;
using _1RM.View.Utils;
using Stylet;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using _1RM.Service.Ssh;
using _1RM.View.Ssh;
using _1RM.Service.Scrcpy;
using _1RM.Service.Scrcpy.Adb;
using _1RM.View.Host.ProtocolHosts;
using _1RM.View.Scrcpy;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using ServerTreeViewModel = _1RM.View.ServerView.Tree.ServerTreeViewModel;
using SetSelfStartingHelper = _1RM.Utils.SetSelfStartingHelper;

namespace _1RM.View
{
    public enum EnumServerViewStatus
    {
        Card,
        List,
        Tree,
    }

    public enum EnumMainWindowPage
    {
        CardView,
        ListView,
        TreeView,
        SettingsGeneral = 4, // Keep saved navigation values stable.
        SettingsData,
        SettingsCredentialVault,
        SettingsLauncher,
        SettingsTheme,
        SettingsRunners,
    }

    public enum EnumProtocolFilter
    {
        All,
        Rdp,
        Ssh,
        Vnc,
        Scrcpy,
    }

    public sealed class ScrcpyHostCardItem
    {
        public ScrcpyProfile Profile { get; }
        public string DisplayName => string.IsNullOrWhiteSpace(Profile.Name) ? Profile.EffectiveAdbHost : Profile.Name;
        public string ModeBadgeText => Profile.ConnectionMode switch
        {
            ScrcpyConnectionMode.SshTunnel => "SSH 隧道",
            ScrcpyConnectionMode.Tcp => "TCP 直连",
            ScrcpyConnectionMode.Usb => "USB 桥接",
            _ => "ADB",
        };
        public string ProtocolSpecText
        {
            get
            {
                var quality = Profile.VideoSource == ScrcpyVideoSource.Camera
                    ? $"摄像头 · {Profile.CameraFacing}"
                    : Profile.QualityPreset switch
                    {
                        ScrcpyQualityPreset.Fast720p => "720p · 60fps",
                        ScrcpyQualityPreset.Balanced1080p => "1080p · 60fps",
                        ScrcpyQualityPreset.Original => "原画 · 60fps",
                        _ => $"{(Profile.MaxSize == 0 ? "原画" : $"{Profile.MaxSize}p")} · {(Profile.MaxFps == 0 ? "自动" : $"{Profile.MaxFps}fps")}",
                    };
                return $"{ModeBadgeText} · {quality}";
            }
        }
        public string EndpointText => Profile.EndpointSummary();
        public string StatusPillText
        {
            get
            {
                var parts = new List<string> { ModeBadgeText };
                if (Profile.NewDisplayEnabled && Profile.VideoSource == ScrcpyVideoSource.Display)
                    parts.Add("虚拟屏");
                else if (Profile.VideoSource == ScrcpyVideoSource.Camera)
                    parts.Add("摄像头");
                if (Profile.TurnScreenOff)
                    parts.Add("自动息屏");
                if (!Profile.AudioEnabled)
                    parts.Add("静音");
                return string.Join(" · ", parts);
            }
        }

        public ScrcpyHostCardItem(ScrcpyProfile profile)
        {
            Profile = profile;
        }
    }

    public sealed class SshHostCardItem
    {
        internal SshProfileWire Profile { get; }
        public string DisplayName => string.IsNullOrWhiteSpace(Profile.Name) ? Profile.Host : Profile.Name;
        public string IconText => ">_";
        public string BadgeText => "SSH · SFTP";
        public bool HasSftp => true;
        public bool Sortable => true;
        public string ProtocolSpecText => $"SSH · {Profile.Port}";
        public string EndpointText => $"{Profile.Username}@{Profile.Host}:{Profile.Port}";
        public IReadOnlyList<string> Tags => Profile.Tags;
        public bool HasTags => Profile.Tags.Count > 0;

        internal SshHostCardItem(SshProfileWire profile)
        {
            Profile = profile;
        }
    }

    public sealed class ProtocolTabItem : NotifyPropertyChangedBase
    {
        public string Protocol { get; }
        public int Count { get; }
        public string Label => Count > 0 ? $"{Protocol} ({Count})" : Protocol;
        private bool _isSelected;
        public bool IsSelected { get => _isSelected; set => SetAndNotifyIfChanged(ref _isSelected, value); }
        public ProtocolTabItem(string protocol, int count, bool isSelected) { Protocol = protocol; Count = count; _isSelected = isSelected; }
    }

    public partial class MainWindowViewModel : MaskLayerContainerScreenBase
    {
        public DataSourceService SourceService { get; }
        public ConfigurationService ConfigurationService { get; }
        public SettingsPageViewModel SettingViewModel { get; } = IoC.Get<SettingsPageViewModel>();
        private readonly GlobalData _appData;
        private readonly RdpSyncWebDavManager _webDavManager = new();

        #region Properties

        private EnumServerViewStatus _currentView;
        public EnumServerViewStatus CurrentView
        {
            get => _currentView;
            set
            {
                if (SetAndNotifyIfChanged(ref _currentView, value) || ActiveServerViewModel == null)
                {
                    IoC.Get<ConfigurationService>().General.ServerViewStatus = value;
                    IoC.Get<ConfigurationService>().Save();
                    ActiveServerViewModel?.Release();
                    switch (value)
                    {
                        case EnumServerViewStatus.Card:
                        case EnumServerViewStatus.List:
                            {
                                var vm = IoC.Get<ServerListPageViewModel>();
                                ActiveServerViewModel = vm;
                                vm.CurrentViewInListPage = value;
                                break;
                            }
                        case EnumServerViewStatus.Tree:
                            {
                                ActiveServerViewModel = IoC.Get<ServerTreeViewModel>();
                                break;
                            }
                        default:
                            throw new ArgumentOutOfRangeException(nameof(value), value, null);
                    }
                    RaisePropertyChanged(nameof(ActiveServerViewModel));
                    NotifyReorderStateChanged();
                }
            }
        }

        public ServerPageViewModelBase? ActiveServerViewModel { get; set; }

        private ServerEditorPageViewModel? _editorViewModel = null;
        public ServerEditorPageViewModel? EditorViewModel
        {
            get => _editorViewModel;
            set
            {
                SetAndNotifyIfChanged(ref _editorViewModel, value);
                RaisePropertyChanged(nameof(IsShownList));
            }
        }

        private bool _showSetting = false;
        public bool ShowSetting
        {
            get => _showSetting;
            set
            {
                if (SetAndNotifyIfChanged(ref _showSetting, value))
                {
                    RaisePropertyChanged(nameof(IsShownList));
                    if (_showSetting)
                        _appData.StopTick();
                    else
                        _appData.StartTick();
                }
            }
        }

        private bool _sshReorderMode;
        public bool IsReorderMode => IsFilterVnc ? _vncReorderMode : IsFilterSsh ? _sshReorderMode :
            ShowRdpSection && (ActiveServerViewModel as ServerListPageViewModel)?.IsReorderMode == true;
        public bool CanReorder => IsFilterVnc ? !IsWebDavSyncing && FilteredVncHosts.Count(c => c.Sortable) >= 2 :
            IsFilterSsh ? !IsWebDavSyncing && FilteredSshHosts.Count >= 2 :
            ShowRdpSection && CurrentView != EnumServerViewStatus.Tree && (IoC.TryGet<ServerListPageViewModel>()?.CanReorder == true);
        public string ReorderButtonText => IsReorderMode ? "✓ 完成" : "⇅ 排序";
        public string ServerCountBadgeText => $"{(IoC.TryGet<ServerListPageViewModel>()?.RealServerCount ?? _appData.VmItemList.Count) + SshHostCount + ScrcpyDeviceCount + _allVncHosts.Count} 台设备";
        public bool IsDarkTheme => IoC.TryGet<ThemeService>()?.IsDarkTheme ?? true;
        public string ThemeButtonText => IsDarkTheme ? "☀" : "☾";

        public void NotifyThemeStateChanged()
        {
            RaisePropertyChanged(nameof(IsDarkTheme));
            RaisePropertyChanged(nameof(ThemeButtonText));
        }

        private IReadOnlyList<SshProfileWire> _allSshHosts = Array.Empty<SshProfileWire>();
        public ObservableCollection<SshHostCardItem> FilteredSshHosts { get; } = new();
        private IReadOnlyList<ScrcpyProfile> _allScrcpyDevices = Array.Empty<ScrcpyProfile>();
        public ObservableCollection<ScrcpyHostCardItem> FilteredScrcpyDevices { get; } = new();

        public ObservableCollection<ProtocolTabItem> ExtraProtocolTabs { get; } = new();
        private string _selectedProtocolTab = "RDP";
        public string SelectedProtocolTab
        {
            get => _selectedProtocolTab;
            set
            {
                var next = string.IsNullOrWhiteSpace(value) ? "RDP" : value.Trim();
                if (SetAndNotifyIfChanged(ref _selectedProtocolTab, next))
                {
                    _protocolFilter = IsFilterVnc ? EnumProtocolFilter.Vnc : string.Equals(next, "SSH", StringComparison.OrdinalIgnoreCase)
                        ? EnumProtocolFilter.Ssh
                        : string.Equals(next, "SCRCPY", StringComparison.OrdinalIgnoreCase)
                            ? EnumProtocolFilter.Scrcpy
                            : EnumProtocolFilter.Rdp;
                    foreach (var tab in ExtraProtocolTabs) tab.IsSelected = string.Equals(tab.Protocol, next, StringComparison.OrdinalIgnoreCase);
                    RaisePropertyChanged(nameof(ProtocolFilter));
                    RaisePropertyChanged(nameof(IsFilterAll));
                    RaisePropertyChanged(nameof(IsFilterRdp));
                    RaisePropertyChanged(nameof(IsFilterSsh));
                    RaisePropertyChanged(nameof(IsFilterScrcpy));
                    RaisePropertyChanged(nameof(ShowRdpSection));
                    RaisePropertyChanged(nameof(ShowSshSection));
                    RaisePropertyChanged(nameof(ShowSshEmptyState));
                    RaisePropertyChanged(nameof(ShowScrcpySection));
                    RaisePropertyChanged(nameof(ShowScrcpyEmptyState));
                    _vncReorderMode = false;
                    IncludeVncPasswords = false;
                    RaisePropertyChanged(nameof(IsFilterVnc));
                    NotifySyncBanner();
                    RaisePropertyChanged(nameof(ShowVncEmptyState));
                    RaisePropertyChanged(nameof(CardCommands));
                    RaisePropertyChanged(nameof(WebDavFileSummary));
                    RaisePropertyChanged(nameof(WebDavStatusSummary));
                    _sshReorderMode = false;
                    if (ActiveServerViewModel is ServerListPageViewModel { IsReorderMode: true } list)
                        list.IsReorderMode = false;
                    NotifyReorderControls();
                    ActiveServerViewModel?.CalcServerVisibleAndRefresh(true);
                }
            }
        }
        private EnumProtocolFilter _protocolFilter = EnumProtocolFilter.Rdp;
        public EnumProtocolFilter ProtocolFilter
        {
            get => _protocolFilter;
            set => SelectedProtocolTab = value switch
            {
                EnumProtocolFilter.Ssh => "SSH",
                EnumProtocolFilter.Vnc => "VNC",
                EnumProtocolFilter.Scrcpy => "SCRCPY",
                _ => "RDP",
            };
        }
        public bool IsFilterAll => false;
        public bool IsFilterRdp => string.Equals(SelectedProtocolTab, "RDP", StringComparison.OrdinalIgnoreCase);
        public bool IsFilterSsh => string.Equals(SelectedProtocolTab, "SSH", StringComparison.OrdinalIgnoreCase);
        public bool IsFilterScrcpy => string.Equals(SelectedProtocolTab, "SCRCPY", StringComparison.OrdinalIgnoreCase);
        public int RdpHostCount => _appData.VmItemList.Count(x => string.Equals(x.Server.Protocol, "RDP", StringComparison.OrdinalIgnoreCase));
        public string RdpFilterLabel => RdpHostCount > 0 ? $"RDP ({RdpHostCount})" : "RDP";
        public int SshHostCount => _allSshHosts.Count;
        public string SshFilterLabel => SshHostCount > 0 ? $"SSH ({SshHostCount})" : "SSH";
        public int ScrcpyDeviceCount => _allScrcpyDevices.Count;
        public string ScrcpyFilterLabel => ScrcpyDeviceCount > 0 ? $"远程手机 ({ScrcpyDeviceCount})" : "远程手机";
        public bool HasSshHosts => FilteredSshHosts.Count > 0;
        public bool HasScrcpyDevices => FilteredScrcpyDevices.Count > 0;
        public bool ShowRdpSection => !IsFilterSsh && !IsFilterScrcpy && !IsFilterVnc;
        public bool ShowSshSection => IsFilterSsh;
        public bool ShowSshEmptyState => IsFilterSsh && !HasSshHosts;
        public bool ShowScrcpySection => IsFilterScrcpy;
        public bool ShowScrcpyEmptyState => IsFilterScrcpy && !HasScrcpyDevices;
        public void RebuildExtraProtocolTabs()
        {
            var groups = _appData.VmItemList
                .Where(x => x.Server is not VNC && !string.IsNullOrWhiteSpace(x.Server.Protocol) && !string.Equals(x.Server.Protocol, "RDP", StringComparison.OrdinalIgnoreCase) && !string.Equals(x.Server.Protocol, "SSH", StringComparison.OrdinalIgnoreCase))
                .GroupBy(x => x.Server.Protocol, StringComparer.OrdinalIgnoreCase)
                .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
                .Select(g => new ProtocolTabItem(g.Key, g.Count(), string.Equals(g.Key, SelectedProtocolTab, StringComparison.OrdinalIgnoreCase)))
                .ToArray();
            Execute.OnUIThread(() =>
            {
                ExtraProtocolTabs.Clear();
                foreach (var tab in groups) ExtraProtocolTabs.Add(tab);
                ApplyVncFilter();
                if (!IsFilterRdp && !IsFilterSsh && !IsFilterScrcpy && !IsFilterVnc && !groups.Any(t => string.Equals(t.Protocol, SelectedProtocolTab, StringComparison.OrdinalIgnoreCase))) SelectedProtocolTab = "RDP";
                RaisePropertyChanged(nameof(RdpHostCount));
                RaisePropertyChanged(nameof(RdpFilterLabel));
                RaisePropertyChanged(nameof(ServerCountBadgeText));
            });
        }
        private RelayCommand? _cmdSelectProtocolTab;
        public RelayCommand CmdSelectProtocolTab => _cmdSelectProtocolTab ??= new RelayCommand(o =>
        {
            if (o is string proto && !string.IsNullOrWhiteSpace(proto)) SelectedProtocolTab = proto;
            else if (o is ProtocolTabItem tab) SelectedProtocolTab = tab.Protocol;
        });

        internal IEnumerable<RecentSession> RecentProfileSessions()
        {
            foreach (var profile in _allSshHosts)
            {
                foreach (var kind in new[] { "SSH", "SFTP" })
                {
                    var used = LocalityConnectRecorder.LastProfileUse(kind, profile.Id);
                    if (used == DateTime.MinValue) continue;
                    var item = new SshHostCardItem(profile);
                    var command = kind == "SSH" ? CmdOpenSshTerminal : CmdOpenSshSftp;
                    yield return new RecentSession($"{kind} · {item.DisplayName}", used, () => command.Execute(item));
                }
            }
            foreach (var profile in _allVncHosts)
            {
                var used = LocalityConnectRecorder.LastProfileUse("VNC", profile.Id);
                if (used == DateTime.MinValue) continue;
                var item = new VncHostCardItem(profile);
                yield return new RecentSession($"VNC · {item.DisplayName}", used, () => CmdConnectVncHost.Execute(item));
            }
            foreach (var profile in _allScrcpyDevices)
            {
                var used = LocalityConnectRecorder.LastProfileUse("SCRCPY", profile.Id);
                if (used == DateTime.MinValue) continue;
                var item = new ScrcpyHostCardItem(profile);
                yield return new RecentSession($"SCRCPY · {item.DisplayName}", used, () => CmdConnectScrcpyDevice.Execute(item));
            }
        }

        public void RefreshSshHosts()
        {
            try
            {
                _allSshHosts = SshProfileSyncCoordinator.LocalOnly(SshSessionWindows.Root).ReadLocalMetadata();
            }
            catch
            {
                _allSshHosts = Array.Empty<SshProfileWire>();
            }
            ApplySshFilter();
        }

        public void ApplySshFilter()
        {
            var query = (MainFilterString ?? string.Empty).Trim();
            bool Matches(string text) => string.IsNullOrEmpty(query) || text.Contains(query, StringComparison.OrdinalIgnoreCase);
            var matched = _allSshHosts
                .Where(r => Matches(r.Name) || Matches(r.Host) || Matches(r.Username) || Matches(r.Group) || r.Tags.Any(Matches))
                .Select(r => new SshHostCardItem(r))
                .ToArray();

            Execute.OnUIThread(() =>
            {
                FilteredSshHosts.Clear();
                foreach (var item in matched)
                    FilteredSshHosts.Add(item);
                RaisePropertyChanged(nameof(SshHostCount));
                RaisePropertyChanged(nameof(SshFilterLabel));
                RaisePropertyChanged(nameof(HasSshHosts));
                RaisePropertyChanged(nameof(ShowSshSection));
                RaisePropertyChanged(nameof(ShowSshEmptyState));
                RaisePropertyChanged(nameof(ServerCountBadgeText));
                RaisePropertyChanged(nameof(RdpFilterLabel));
                if (FilteredSshHosts.Count < 2) _sshReorderMode = false;
                NotifyReorderControls();
            });
        }

        public void RefreshScrcpyDevices()
        {
            try
            {
                _allScrcpyDevices = ScrcpySessionLauncher.ProfilesStore.LoadAll();
            }
            catch
            {
                _allScrcpyDevices = Array.Empty<ScrcpyProfile>();
            }
            ApplyScrcpyFilter();
        }

        public void SetScrcpyPreviewDevices(IEnumerable<ScrcpyProfile> profiles)
        {
            _allScrcpyDevices = ScrcpyProfile.CanonicalSort(profiles);
            ApplyScrcpyFilter();
        }

        public void ApplyScrcpyFilter()
        {
            var query = (MainFilterString ?? string.Empty).Trim();
            bool Matches(string text) => string.IsNullOrEmpty(query) || text.Contains(query, StringComparison.OrdinalIgnoreCase);
            var matched = _allScrcpyDevices
                .Where(p => Matches(p.Name) || Matches(p.Group) || Matches(p.EndpointSummary()) || Matches(p.EffectiveAdbHost) || Matches(p.UsbSerial))
                .Select(p => new ScrcpyHostCardItem(p))
                .ToArray();

            Execute.OnUIThread(() =>
            {
                FilteredScrcpyDevices.Clear();
                foreach (var item in matched)
                    FilteredScrcpyDevices.Add(item);
                RaisePropertyChanged(nameof(ScrcpyDeviceCount));
                RaisePropertyChanged(nameof(ScrcpyFilterLabel));
                RaisePropertyChanged(nameof(HasScrcpyDevices));
                RaisePropertyChanged(nameof(ShowScrcpySection));
                RaisePropertyChanged(nameof(ShowScrcpyEmptyState));
                RaisePropertyChanged(nameof(ServerCountBadgeText));
            });
        }

        private void NotifyReorderControls()
        {
            RaisePropertyChanged(nameof(IsReorderMode));
            RaisePropertyChanged(nameof(CanReorder));
            RaisePropertyChanged(nameof(ReorderButtonText));
            if (IsFilterSsh || IsFilterVnc) System.Windows.Input.CommandManager.InvalidateRequerySuggested();
        }

        public void NotifyReorderStateChanged()
        {
            NotifyReorderControls();
            RaisePropertyChanged(nameof(ServerCountBadgeText));
            RaisePropertyChanged(nameof(RdpFilterLabel));
            RebuildExtraProtocolTabs();
        }

        #region WebDAV State

        private bool _isWebDavMenuOpen = false;
        public bool IsWebDavMenuOpen
        {
            get => _isWebDavMenuOpen;
            set => SetAndNotifyIfChanged(ref _isWebDavMenuOpen, value);
        }

        private bool _isWebDavSyncing = false;
        public bool IsWebDavSyncing
        {
            get => _isWebDavSyncing;
            set
            {
                if (SetAndNotifyIfChanged(ref _isWebDavSyncing, value))
                {
                    if (value) _sshReorderMode = _vncReorderMode = false;
                    NotifyReorderControls();
                    RaisePropertyChanged(nameof(WebDavSyncButtonText));
                }
            }
        }

        public string WebDavSyncButtonText => IsWebDavSyncing ? "同步中…" : "☁ WebDAV";
        public bool IsWebDavConfigured => ConfigurationService.WebDav.IsConfigured;
        public string WebDavStatusSummary => IsFilterVnc ? _vncStatus : string.IsNullOrWhiteSpace(ConfigurationService.WebDav.LastSyncSummary)
            ? (IsWebDavConfigured ? $"已连接：{ConfigurationService.WebDav.Url}" : "尚未配置 WebDAV 服务器")
            : ConfigurationService.WebDav.LastSyncSummary;

        public string WebDavFileSummary => IsFilterVnc
            ? (IncludeVncPasswords ? "VNC · 含明文密码，上传前需确认" : "仅同步 VNC 配置，不含密码")
            : ConfigurationService.WebDav.IncludePasswords
            ? "含明文密码/私钥 · 上传前需确认"
            : "仅同步 RDP 配置";

        private bool _webDavEditIncludePasswords;
        public bool WebDavEditIncludePasswords
        {
            get => _webDavEditIncludePasswords;
            set => SetAndNotifyIfChanged(ref _webDavEditIncludePasswords, value);
        }

        private void DestinationEdited()
        {
            if (!IsWebDavDialogOpen) return;
            WebDavEditPassword = string.Empty;
            WebDavEditIncludePasswords = false;
            InvalidateWebDavTest();
        }

        private int _webDavEditRevision;
        private void InvalidateWebDavTest()
        {
            _webDavEditRevision++;
            WebDavDialogMessage = string.Empty;
            IsWebDavDialogError = false;
        }

        private (string Text, bool Error) _sharedBanner = (string.Empty, false);
        private (string Text, bool Error) _vncBanner = (string.Empty, false);
        public string SyncBannerText => IsFilterVnc ? _vncBanner.Text : _sharedBanner.Text;
        public bool HasSyncBanner => !string.IsNullOrWhiteSpace(SyncBannerText);
        public bool IsSyncBannerError => IsFilterVnc ? _vncBanner.Error : _sharedBanner.Error;

        private void NotifySyncBanner()
        {
            RaisePropertyChanged(nameof(IsSyncBannerError));
            RaisePropertyChanged(nameof(SyncBannerText));
            RaisePropertyChanged(nameof(HasSyncBanner));
        }

        private bool _isWebDavDialogOpen = false;
        public bool IsWebDavDialogOpen
        {
            get => _isWebDavDialogOpen;
            set
            {
                if (SetAndNotifyIfChanged(ref _isWebDavDialogOpen, value) && !value)
                {
                    WebDavEditPassword = string.Empty;
                    WebDavEditIncludePasswords = false;
                    _webDavEditRevision++;
                }
            }
        }

        private string _webDavEditUrl = string.Empty;
        public string WebDavEditUrl
        {
            get => _webDavEditUrl;
            set
            {
                if (SetAndNotifyIfChanged(ref _webDavEditUrl, value)) DestinationEdited();
            }
        }

        private string _webDavEditUserName = string.Empty;
        public string WebDavEditUserName
        {
            get => _webDavEditUserName;
            set
            {
                if (SetAndNotifyIfChanged(ref _webDavEditUserName, value)) DestinationEdited();
            }
        }

        private string _webDavEditPassword = string.Empty;
        public string WebDavEditPassword
        {
            get => _webDavEditPassword;
            set
            {
                if (SetAndNotifyIfChanged(ref _webDavEditPassword, value)) InvalidateWebDavTest();
            }
        }

        private bool _webDavShowPassword = false;
        public bool WebDavShowPassword
        {
            get => _webDavShowPassword;
            set => SetAndNotifyIfChanged(ref _webDavShowPassword, value);
        }

        private bool _isWebDavTesting = false;
        public bool IsWebDavTesting
        {
            get => _isWebDavTesting;
            set
            {
                if (SetAndNotifyIfChanged(ref _isWebDavTesting, value))
                {
                    RaisePropertyChanged(nameof(WebDavTestButtonText));
                }
            }
        }

        public string WebDavTestButtonText => IsWebDavTesting ? "正在测试连接…" : "测试连接";

        private string _webDavDialogMessage = string.Empty;
        public string WebDavDialogMessage
        {
            get => _webDavDialogMessage;
            set
            {
                if (SetAndNotifyIfChanged(ref _webDavDialogMessage, value))
                {
                    RaisePropertyChanged(nameof(HasWebDavDialogMessage));
                }
            }
        }

        public bool HasWebDavDialogMessage => !string.IsNullOrWhiteSpace(_webDavDialogMessage);

        private bool _isWebDavDialogError = false;
        public bool IsWebDavDialogError
        {
            get => _isWebDavDialogError;
            set => SetAndNotifyIfChanged(ref _isWebDavDialogError, value);
        }

        public void OpenWebDavDialog()
        {
            IsWebDavMenuOpen = false;
            if (IsWebDavSyncing || IsWebDavDialogOpen) return;
            var cfg = ConfigurationService.WebDav;
            WebDavEditUrl = cfg.Url;
            WebDavEditUserName = cfg.UserName;
            WebDavEditPassword = cfg.GetPlainPassword(out var unavailable);
            WebDavEditIncludePasswords = cfg.IncludePasswords;
            WebDavDialogMessage = unavailable && !string.IsNullOrEmpty(cfg.EncryptedPassword)
                ? "当前 Windows 账户无法解密旧的 WebDAV 密码，请重新输入并保存。"
                : string.Empty;
            IsWebDavDialogError = unavailable && !string.IsNullOrEmpty(cfg.EncryptedPassword);
            IsWebDavDialogOpen = true;
        }

        public async Task<bool> TestWebDavSettingsAsync(string url, string username, string password)
        {
            if (IsWebDavTesting) return false;
            int revision = _webDavEditRevision;
            IsWebDavTesting = true;
            WebDavDialogMessage = string.Empty;
            try
            {
                var svc = new WebDavSyncService();
                var msg = await svc.TestConnectionAsync(url, username, password);
                if (revision != _webDavEditRevision) return false;
                IsWebDavDialogError = false;
                WebDavDialogMessage = msg;
                return true;
            }
            catch (Exception ex)
            {
                if (revision != _webDavEditRevision) return false;
                IsWebDavDialogError = true;
                WebDavDialogMessage = ex is WebDavSyncException ? ex.Message : "WebDAV 连接测试失败。";
                return false;
            }
            finally
            {
                IsWebDavTesting = false;
            }
        }

        public void SaveWebDavSettings()
        {
            if (IsWebDavSyncing || IsWebDavTesting || !IsWebDavDialogOpen) return;
            var cfg = ConfigurationService.WebDav;
            try
            {
                string url = WebDavSyncService.NormalizeCollectionUrl(WebDavEditUrl);
                string userName = WebDavEditUserName.Trim();
                if (string.IsNullOrWhiteSpace(userName) || string.IsNullOrWhiteSpace(WebDavEditPassword))
                    throw WebDavSyncException.ConfigurationRequired();
                // Protect before changing the destination. A DPAPI error must not pair
                // the previous password with a newly entered server.
                var draft = new WebDavConfig();
                draft.SetPlainPassword(WebDavEditPassword);
                if (cfg.Url != url || cfg.UserName != userName)
                {
                    cfg.LastSyncSummary = string.Empty;
                    cfg.LastSyncTime = null;
                }
                cfg.Url = url;
                cfg.UserName = userName;
                cfg.EncryptedPassword = draft.EncryptedPassword;
                cfg.IncludePasswords = WebDavEditIncludePasswords;
                ConfigurationService.Save();
            }
            catch (Exception ex)
            {
                IsWebDavDialogError = true;
                WebDavDialogMessage = ex is WebDavSyncException ? ex.Message : "保存失败，请检查本机凭据保护和写入权限。";
                return;
            }
            RaisePropertyChanged(nameof(IsWebDavConfigured));
            RaisePropertyChanged(nameof(WebDavStatusSummary));
            RaisePropertyChanged(nameof(WebDavFileSummary));
            IsWebDavDialogOpen = false;
            ShowSyncBanner("WebDAV 密码已加密保存至本机。", isError: false);
        }

        public async Task<DeviceSyncResult?> RunWebDavSyncAsync(SyncDirection direction)
        {
            IsWebDavMenuOpen = false;
            if (!ConfigurationService.WebDav.IsConfigured)
            {
                OpenWebDavDialog();
                IsWebDavDialogError = true;
                WebDavDialogMessage = "请先填写 WebDAV 地址、用户名与密码后再同步。";
                return null;
            }

            if (IsWebDavSyncing || IsWebDavDialogOpen) return null;
            IsWebDavSyncing = true;
            var syncVnc = IsFilterVnc;
            try
            {
                if (syncVnc) return await RunVncSyncAsync(direction);
                var target = ConfigurationService.WebDav;
                var url = WebDavSyncService.NormalizeCollectionUrl(target.Url);
                var user = target.UserName;
                bool includePw = target.IncludePasswords;
                if (includePw && direction != SyncDirection.Download)
                {
                    var consent = System.Windows.MessageBox.Show(
                        $"将以 {user} 把 RDP、SSH 与远程手机登录密码及 SSH 私钥（含口令）以明文写入 WebDAV 同步文件。\n\n{url}rdpsync_devices.json\n{url}rdpsync_ssh_devices.json\n{url}rdpsync_scrcpy_devices.json\n\n有权读取文件或备份的人均可看到这些密码与私钥。继续上传吗？",
                        "确认上传明文密码与私钥", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
                    if (consent != MessageBoxResult.Yes || target.UserName != user ||
                        WebDavSyncService.NormalizeCollectionUrl(target.Url) != url || !target.IncludePasswords)
                        return null;
                }
                var result = await _webDavManager.ExecuteSyncAsync(
                    direction, includePw, target, _appData, SourceService);

                var partialFailure = false;
                string sshNote = string.Empty;
                try
                {
                    var davPw = target.GetPlainPassword(out var pwUnavailable);
                    if (!pwUnavailable)
                    {
                        var sshDav = new SshProfileDav(target.Url, target.UserName, davPw);
                        var sshCoord = SshProfileSyncCoordinator.ForLocalSync(sshDav, SshSessionWindows.Root);
                        var expectedSsh = sshCoord.ReadLocalMetadata();
                        var sshMode = direction switch
                        {
                            SyncDirection.Upload => SshSyncMode.Upload,
                            SyncDirection.Download => SshSyncMode.Download,
                            _ => SshSyncMode.Merge
                        };
                        if (includePw)
                        {
                            var sshRes = await Task.Run(() => sshCoord.SyncPasswordsAsync(sshMode, expectedSsh));
                            sshNote = sshRes.PrivateKeys > 0
                                ? $" · SSH {sshRes.Hosts} 台（含 {sshRes.Passwords} 个密码、{sshRes.PrivateKeys} 个私钥）"
                                : $" · SSH {sshRes.Hosts} 台（含 {sshRes.Passwords} 个密码）";
                        }
                        else
                        {
                            var mergedSsh = await Task.Run(() => sshCoord.ReconcileAsync(default, expectedSsh, sshMode));
                            sshNote = $" · SSH {mergedSsh.Count} 台";
                        }
                    }
                }
                catch (SshProfileMergeConflict) when (direction == SyncDirection.Download) { sshNote = " · 云端尚无 SSH 列表"; }
                catch (Exception sshEx) { partialFailure = true; sshNote = $" · SSH 同步提示：{FormatSyncErrorMessage(sshEx)}"; }

                string scrcpyNote = string.Empty;
                try
                {
                    var davPw2 = target.GetPlainPassword(out var pwUnavailable2);
                    if (!pwUnavailable2)
                    {
                        var scrcpyDav = new ScrcpyProfileDav(target.Url, target.UserName, davPw2);
                        var scrcpyCoord = new ScrcpySyncCoordinator(
                            ScrcpySessionLauncher.ProfilesStore,
                            ScrcpySessionLauncher.CredentialsStore,
                            scrcpyDav);
                        var scrcpyMode = direction switch
                        {
                            SyncDirection.Upload => ScrcpySyncMode.Upload,
                            SyncDirection.Download => ScrcpySyncMode.Download,
                            _ => ScrcpySyncMode.Merge
                        };
                        var scrcpyRes = await Task.Run(() => scrcpyCoord.SyncAsync(scrcpyMode, includePasswords: includePw));
                        scrcpyNote = includePw && scrcpyRes.PasswordCount > 0
                            ? $" · 远程手机 {scrcpyRes.ProfileCount} 台（含 {scrcpyRes.PasswordCount} 个凭据）"
                            : $" · 远程手机 {scrcpyRes.ProfileCount} 台";
                    }
                }
                catch (System.IO.FileNotFoundException) when (direction == SyncDirection.Download) { scrcpyNote = " · 云端尚无远程手机列表"; }
                catch (Exception scEx) { partialFailure = true; scrcpyNote = $" · 远程手机同步提示：{FormatSyncErrorMessage(scEx)}"; }

                RefreshSshHosts();
                RefreshScrcpyDevices();
                RaisePropertyChanged(nameof(WebDavStatusSummary));
                NotifyReorderStateChanged();
                ShowSyncBanner(result.Message + sshNote + scrcpyNote, isError: partialFailure, vnc: false);
                return result;
            }
            catch (Exception ex)
            {
                ShowSyncBanner(FormatSyncErrorMessage(ex), isError: true, vnc: syncVnc);
                return null;
            }
            finally
            {
                IsWebDavSyncing = false;
            }
        }

        public void ShowSyncBanner(string text, bool isError, bool? vnc = null)
        {
            Execute.OnUIThread(() =>
            {
                // A background sync may complete while another protocol tab is visible.
                var targetVnc = vnc ?? IsFilterVnc;
                if (targetVnc) _vncBanner = (text, isError);
                else _sharedBanner = (text, isError);
                if (targetVnc == IsFilterVnc) NotifySyncBanner();
            });
        }

        internal static string FormatSyncErrorMessage(Exception ex)
        {
            var msg = (ex?.Message ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(msg)) return "同步过程中发生未知错误，请稍后重试。";
            if (msg.Contains("requires an HTTPS WebDAV", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("HTTPS WebDAV configuration", StringComparison.OrdinalIgnoreCase))
                return "请先配置有效的 HTTPS WebDAV 地址与账号后再启用同步";
            if (msg.Contains("401", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("Unauthorized", StringComparison.OrdinalIgnoreCase))
                return "WebDAV 账号或密码验证失败（401），请检查凭据";
            if (msg.Contains("403", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("Forbidden", StringComparison.OrdinalIgnoreCase))
                return "WebDAV 服务器拒绝访问（403），请检查目录权限";
            if (msg.Contains("404", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("Not Found", StringComparison.OrdinalIgnoreCase))
                return "云端同步目录或文件不存在（404）";
            if (msg.Contains("timed out", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("timeout", StringComparison.OrdinalIgnoreCase))
                return "连接 WebDAV 服务器超时，请检查网络";
            if (msg.Contains("No such host", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("NameResolutionFailure", StringComparison.OrdinalIgnoreCase))
                return "无法解析 WebDAV 服务器域名，请检查地址与网络";
            return msg;
        }

        #endregion

        public EnumServerOrderBy ServerOrderBy
        {
            get => CurrentView == EnumServerViewStatus.Tree ? LocalityTreeViewService.Settings.ServerOrderBy : LocalityListViewService.Settings.ServerOrderBy;
            set
            {
                if (CurrentView == EnumServerViewStatus.Tree)
                {
                    LocalityTreeViewService.ServerOrderBySet(value);
                }
                else
                {
                    LocalityListViewService.ServerOrderBySet(value);
                }
                RaisePropertyChanged();
            }
        }

        public void SetServerOrderBy(object? o)
        {
            var newOrderBy = EnumServerOrderBy.IdAsc;
            if (int.TryParse(o?.ToString(), out var ot)
                && ot is >= (int)EnumServerOrderBy.IdAsc and <= (int)EnumServerOrderBy.Custom)
            {
                newOrderBy = (EnumServerOrderBy)ot;
            }
            else if (o is EnumServerOrderBy x)
            {
                newOrderBy = x;
            }

            if (newOrderBy is EnumServerOrderBy.IdAsc or EnumServerOrderBy.Custom)
            {
                ServerOrderBy = newOrderBy;
            }
            else
            {
                try
                {
                    if (ServerOrderBy == newOrderBy + 1)
                        newOrderBy = EnumServerOrderBy.IdAsc;
                    else if (ServerOrderBy == newOrderBy)
                        newOrderBy += 1;
                }
                catch
                {
                    newOrderBy = EnumServerOrderBy.IdAsc;
                }
                finally
                {
                    ServerOrderBy = newOrderBy;
                }
            }
        }

        #endregion Properties

        public MainWindowViewModel(GlobalData appData, DataSourceService sourceService, ConfigurationService configurationService)
        {
            IoC.Get<ReleaseUpdateService>().StartVersionCheckTimer();
            _appData = appData;
            SourceService = sourceService;
            ConfigurationService = configurationService;
            CurrentView = EnumServerViewStatus.Card;
        }

        public Action? OnMainWindowViewLoaded = null;
        protected override void OnViewLoaded()
        {
            base.OnViewLoaded();

            GlobalEventHelper.OnGoToServerAddPage += async void (tagNames, _, preset) =>
            {
                try
                {
                    var source = preset?.DataSource ?? SourceService.LocalDataSource ?? await DataSourceSelectorViewModel.SelectDataSourceAsync();
                    if (source == null) return;
                    if (source.IsWritable)
                    {
                        if (preset != null)
                        {
                            preset.TagNames = tagNames ?? new List<string>();
                        }
                        EditorViewModel = ServerEditorPageViewModel.Add(_appData, source, preset);
                        ShowMe();
                    }
                    else
                    {
                        MessageBoxHelper.ErrorAlert($"Can not add server to DataSource ({source.DataSourceName}) since it is not writable.");
                    }
                }
                catch (Exception e)
                {
                    LocalDiagnostics.Record(LocalDiagnostics.Level.Error, e);
                    UnifyTracing.Error(e);
                }
            };

            _appData.OnReloadAll += RebuildExtraProtocolTabs;

            GlobalEventHelper.OnRequestGoToServerDuplicatePage += (_, _) =>
            {
                // Duplicate flow retired in favor of clean single-device modal creation.
            };

            GlobalEventHelper.OnRequestGoToServerEditPage += (serverToEdit, _) =>
            {
                if (serverToEdit is VncProtocolAdapter vnc)
                {
                    ShowMe(isForceActivate: true);
                    SelectedProtocolTab = "VNC";
                    if (vnc.Legacy != null) OpenEditProtocolDialog(vnc.Legacy);
                    else OpenVncEditor(vnc.Id);
                    return;
                }
                // A phone tab carries an adapter, not an RDP database record. It can
                // outlive an edit, WebDAV refresh or deletion of its backing profile.
                if (serverToEdit is ScrcpyProtocolAdapter phone)
                {
                    ShowMe(isForceActivate: true);
                    SelectedProtocolTab = "SCRCPY";
                    try
                    {
                        var current = ScrcpySessionLauncher.ProfilesStore.Find(phone.Id);
                        if (current == null)
                            MessageBoxHelper.ErrorAlert("未找到此远程手机，请刷新设备列表后重试。");
                        else
                            OpenScrcpyEditorDialog(current);
                    }
                    catch (Exception ex)
                    {
                        MessageBoxHelper.ErrorAlert($"编辑远程手机失败：{ex.Message}");
                    }
                    return;
                }

                var server = _appData.VmItemList.FirstOrDefault(x => x.Id == serverToEdit.Id && x.DataSource == serverToEdit.DataSource)?.Server;
                if (server is not { DataSource: { IsWritable: true } })
                {
                    MessageBoxHelper.ErrorAlert("该设备所在资料库不可写，无法编辑。");
                }
                else
                {
                    OpenEditProtocolDialog(server);
                    ShowMe();
                }
            };

            GlobalEventHelper.OnRequestGoToServerMultipleEditPage += (servers, _) =>
            {
                var serverBases = servers.Where(x => x.DataSource is { IsWritable: true, Status: EnumDatabaseStatus.OK }).ToArray();
                if (serverBases.Length == 1)
                {
                    OpenEditProtocolDialog(serverBases[0]);
                    ShowMe();
                    return;
                }
                MessageBoxHelper.ErrorAlert("请单选设备后点击编辑按钮修改配置。");
            };

            RefreshSshHosts();
            RefreshScrcpyDevices();
            RefreshVncHosts();
            RebuildExtraProtocolTabs();
            OnMainWindowViewLoaded?.Invoke();
        }

        protected override void OnClose()
        {
            App.Close();
        }

        public override void OnShowProcessingRing(long layerId, Visibility visibility, string msg)
        {
            if (this.View is not MainWindowView { IsClosing: false }) return;
            base.OnShowProcessingRing(layerId, visibility, msg);
        }

        public void ShowList(bool clearSelection)
        {
            if (this.View is not MainWindowView { IsClosing: false }) return;
            EditorViewModel = null;
            ShowSetting = false;
            if (clearSelection && ActiveServerViewModel != null)
            {
                ActiveServerViewModel.ClearSelection();
                ActiveServerViewModel.CmdCancelSelected.Execute();
            }
        }

        public bool IsShownList => EditorViewModel is null && ShowSetting == false;

        #region CMD

        private RelayCommand? _cmdAddNewServer;
        public RelayCommand CmdAddNewServer => _cmdAddNewServer ??= new RelayCommand(_ =>
        {
            ShowList(false);
            if (IsFilterVnc) { OpenVncEditor(null); return; }
            if (IsFilterScrcpy)
            {
                OpenScrcpyEditorDialog(null);
                return;
            }
            OpenUnifiedDeviceDialog(null, SelectedProtocolTab);
        });

        public IReadOnlyList<string> AvailableProtocols { get; } = new[]
        {
            "RDP", "SSH", "SFTP", "FTP", "RemoteApp", "APP", "VNC", "Telnet", "Serial"
        };

        private ObservableCollection<ProtocolOptionItem>? _protocolOptions;
        public ObservableCollection<ProtocolOptionItem> ProtocolOptions => _protocolOptions ??= new ObservableCollection<ProtocolOptionItem>(
            AvailableProtocols.Select(p => new ProtocolOptionItem(p, string.Equals(p, _newDeviceProtocol, StringComparison.OrdinalIgnoreCase))));

        private RelayCommand? _cmdSelectNewDeviceProtocol;
        public RelayCommand CmdSelectNewDeviceProtocol => _cmdSelectNewDeviceProtocol ??= new RelayCommand(o =>
        {
            if (o is string proto && !string.IsNullOrWhiteSpace(proto) && !IsEditExisting)
            {
                if (proto == "VNC")
                {
                    IsSshDialogOpen = false;
                    ProtocolFilter = EnumProtocolFilter.Vnc;
                    OpenVncEditor(null);
                }
                else NewDeviceProtocol = proto;
            }
        });

        private string _newDeviceProtocol = "RDP";
        public string NewDeviceProtocol
        {
            get => _newDeviceProtocol;
            set
            {
                var next = string.IsNullOrWhiteSpace(value) ? "RDP" : value.Trim();
                if (SetAndNotifyIfChanged(ref _newDeviceProtocol, next))
                {
                    foreach (var opt in ProtocolOptions) opt.IsSelected = string.Equals(opt.Name, next, StringComparison.OrdinalIgnoreCase);
                    if (!IsEditExisting)
                    {
                        SshEditPort = next switch { "RDP" or "RemoteApp" => "3389", "SSH" or "SFTP" => "22", "FTP" => "21", "VNC" => "5900", "Telnet" => "23", "Serial" => "9600", _ => string.Empty };
                        if (next is "RDP" or "RemoteApp" && string.IsNullOrWhiteSpace(SshEditUsername)) SshEditUsername = "Administrator";
                        else if (next is "SSH" or "SFTP" && string.Equals(SshEditUsername, "Administrator", StringComparison.Ordinal)) SshEditUsername = "root";
                        if (next == "Serial" && string.IsNullOrWhiteSpace(NewDeviceExtra1)) NewDeviceExtra1 = "COM1";
                        else if (next != "Serial" && NewDeviceExtra1 == "COM1") NewDeviceExtra1 = string.Empty;
                    }
                    NotifyDialogLayoutChanged();
                }
            }
        }

        private void NotifyDialogLayoutChanged()
        {
            RaisePropertyChanged(nameof(IsSshEditExisting)); RaisePropertyChanged(nameof(IsEditExisting));
            RaisePropertyChanged(nameof(SshDialogTitle)); RaisePropertyChanged(nameof(NewDeviceSubtitle));
            RaisePropertyChanged(nameof(NewDeviceIconText)); RaisePropertyChanged(nameof(SshPasswordHint));
            RaisePropertyChanged(nameof(ShowNetworkFields)); RaisePropertyChanged(nameof(ShowAuthFields));
            RaisePropertyChanged(nameof(ShowRemoteAppField)); RaisePropertyChanged(nameof(ShowSerialFields));
            RaisePropertyChanged(nameof(ShowLocalAppFields));
            RaisePropertyChanged(nameof(ShowRdpSharingOptions)); RaisePropertyChanged(nameof(ShowRdpDisplayModeOptions));
            RaisePropertyChanged(nameof(ShowSshKeyField)); RaisePropertyChanged(nameof(ShowDeviceAdvancedSection));
            RaisePropertyChanged(nameof(DeviceAdvancedSummary));
            NotifySshCredentialStateChanged();
        }

        private SshSavedCredentialInfo _sshSavedCredential;
        private bool _sshClearSavedCredential;
        private string _sshEditKeyPassphrase = string.Empty;

        public bool HasSavedSshPrivateKey => ShowSshKeyField && _sshSavedCredential.Kind == SshSavedCredentialKind.PrivateKey;
        public bool HasSavedSshPassword => ShowSshKeyField && _sshSavedCredential.Kind == SshSavedCredentialKind.Password;
        public bool ShowSshSavedCredentialBanner => ShowSshKeyField && _sshSavedCredential.Kind != SshSavedCredentialKind.None;
        public bool ShowSshSavedKeyHint => HasSavedSshPrivateKey && !SshClearSavedCredential;
        public bool SshClearSavedCredential
        {
            get => _sshClearSavedCredential;
            set { if (SetAndNotifyIfChanged(ref _sshClearSavedCredential, value)) NotifySshCredentialStateChanged(); }
        }
        public string SshSavedCredentialStatusText => SshClearSavedCredential
            ? "保存后将清除本机已保存的 SSH 凭据"
            : _sshSavedCredential.Kind switch
            {
                SshSavedCredentialKind.PrivateKey => _sshSavedCredential.HasPassphrase
                    ? "已保存 SSH 私钥（含口令 · 已加密存储，支持 WebDAV 同步）"
                    : "已保存 SSH 私钥（已加密存储，支持 WebDAV 同步）",
                SshSavedCredentialKind.Password => "已保存 SSH 登录密码（已加密存储，支持 WebDAV 同步）",
                SshSavedCredentialKind.Unavailable => "已保存本机 SSH 凭据（如需更换可输入密码或导入新私钥）",
                _ => string.Empty
            };
        public string SshClearCredentialButtonText => SshClearSavedCredential ? "撤销清除" : "清除凭据";
        public string SshEditKeyPassphrase
        {
            get => _sshEditKeyPassphrase;
            set => SetAndNotifyIfChanged(ref _sshEditKeyPassphrase, value);
        }

        private RelayCommand? _cmdToggleClearSshCredential;
        public RelayCommand CmdToggleClearSshCredential => _cmdToggleClearSshCredential ??= new RelayCommand(_ =>
        {
            SshClearSavedCredential = !SshClearSavedCredential;
            if (SshClearSavedCredential)
            {
                SshEditPrivateKeyPath = string.Empty;
                SshEditKeyPassphrase = string.Empty;
            }
        });

        private void NotifySshCredentialStateChanged()
        {
            RaisePropertyChanged(nameof(HasSavedSshPrivateKey));
            RaisePropertyChanged(nameof(HasSavedSshPassword));
            RaisePropertyChanged(nameof(ShowSshSavedCredentialBanner));
            RaisePropertyChanged(nameof(ShowSshSavedKeyHint));
            RaisePropertyChanged(nameof(SshSavedCredentialStatusText));
            RaisePropertyChanged(nameof(SshClearCredentialButtonText));
            RaisePropertyChanged(nameof(SshPasswordHint));
            RaisePropertyChanged(nameof(DeviceAdvancedSummary));
        }

        public bool ShowRdpSharingOptions => NewDeviceProtocol is "RDP" or "RemoteApp";
        public bool ShowRdpDisplayModeOptions => string.Equals(NewDeviceProtocol, "RDP", StringComparison.OrdinalIgnoreCase);
        public bool ShowSshKeyField => string.Equals(NewDeviceProtocol, "SSH", StringComparison.OrdinalIgnoreCase);
        public bool ShowDeviceAdvancedSection => ShowRdpSharingOptions || ShowSshKeyField;

        private bool _isDeviceAdvancedExpanded;
        public bool IsDeviceAdvancedExpanded
        {
            get => _isDeviceAdvancedExpanded;
            set
            {
                if (SetAndNotifyIfChanged(ref _isDeviceAdvancedExpanded, value))
                    RaisePropertyChanged(nameof(DeviceAdvancedChevron));
            }
        }
        public string DeviceAdvancedChevron => IsDeviceAdvancedExpanded ? "▾" : "▸";

        private RelayCommand? _cmdToggleDeviceAdvanced;
        public RelayCommand CmdToggleDeviceAdvanced => _cmdToggleDeviceAdvanced ??= new RelayCommand(_ => IsDeviceAdvancedExpanded = !IsDeviceAdvancedExpanded);

        public string DeviceAdvancedSummary
        {
            get
            {
                if (ShowSshKeyField)
                {
                    if (!string.IsNullOrWhiteSpace(SshEditPrivateKeyPath))
                        return $"将导入私钥 · {System.IO.Path.GetFileName(SshEditPrivateKeyPath)}（保存后可同步）";
                    if (SshClearSavedCredential)
                        return "保存后将清除已保存凭据";
                    if (_sshSavedCredential.Kind == SshSavedCredentialKind.PrivateKey)
                        return _sshSavedCredential.HasPassphrase
                            ? "已保存 SSH 私钥（含口令 · 支持 WebDAV 同步）"
                            : "已保存 SSH 私钥（支持 WebDAV 同步）";
                    if (_sshSavedCredential.Kind == SshSavedCredentialKind.Password)
                        return "已保存登录密码 · 可展开导入 SSH 私钥";
                    if (_sshSavedCredential.Kind == SshSavedCredentialKind.Unavailable)
                        return "已保存本机凭据 · 可展开导入新私钥";
                    return "可展开导入 SSH 私钥（支持 WebDAV 同步）";
                }
                var parts = new List<string>();
                if (RdpOptEnableClipboard) parts.Add("剪贴板");
                if (RdpOptAudioModeIndex == 0) parts.Add("本地声音");
                else if (RdpOptAudioModeIndex == 1) parts.Add("远端声音");
                else parts.Add("静音");
                if (RdpOptEnableDiskDrives) parts.Add("本地磁盘");
                if (RdpOptEnableDrivesPlugIn) parts.Add("热插拔 U 盘");
                if (RdpOptEnableAudioCapture) parts.Add("麦克风");
                if (RdpOptEnablePrinters) parts.Add("打印机");
                if (RdpOptEnableCameras) parts.Add("摄像头");
                if (RdpOptEnableSmartCards) parts.Add("智能卡");
                if (RdpOptEnablePorts) parts.Add("本地端口");
                if (ShowRdpDisplayModeOptions)
                {
                    if (RdpOptDisplayModeIndex == 1) parts.Add("启动全屏");
                    else if (RdpOptDisplayModeIndex == 2) parts.Add("多屏全屏");
                }
                return parts.Count > 0 ? string.Join(" · ", parts) : "未启用重定向";
            }
        }

        private bool _rdpOptEnableClipboard = true;
        public bool RdpOptEnableClipboard { get => _rdpOptEnableClipboard; set { if (SetAndNotifyIfChanged(ref _rdpOptEnableClipboard, value)) RaisePropertyChanged(nameof(DeviceAdvancedSummary)); } }
        private bool _rdpOptEnableDiskDrives;
        public bool RdpOptEnableDiskDrives { get => _rdpOptEnableDiskDrives; set { if (SetAndNotifyIfChanged(ref _rdpOptEnableDiskDrives, value)) RaisePropertyChanged(nameof(DeviceAdvancedSummary)); } }
        private bool _rdpOptEnableDrivesPlugIn;
        public bool RdpOptEnableDrivesPlugIn { get => _rdpOptEnableDrivesPlugIn; set { if (SetAndNotifyIfChanged(ref _rdpOptEnableDrivesPlugIn, value)) RaisePropertyChanged(nameof(DeviceAdvancedSummary)); } }
        private int _rdpOptAudioModeIndex;
        public int RdpOptAudioModeIndex { get => _rdpOptAudioModeIndex; set { if (SetAndNotifyIfChanged(ref _rdpOptAudioModeIndex, value)) RaisePropertyChanged(nameof(DeviceAdvancedSummary)); } }
        private bool _rdpOptEnableAudioCapture;
        public bool RdpOptEnableAudioCapture { get => _rdpOptEnableAudioCapture; set { if (SetAndNotifyIfChanged(ref _rdpOptEnableAudioCapture, value)) RaisePropertyChanged(nameof(DeviceAdvancedSummary)); } }
        private bool _rdpOptEnablePrinters;
        public bool RdpOptEnablePrinters { get => _rdpOptEnablePrinters; set { if (SetAndNotifyIfChanged(ref _rdpOptEnablePrinters, value)) RaisePropertyChanged(nameof(DeviceAdvancedSummary)); } }
        private bool _rdpOptEnableCameras;
        public bool RdpOptEnableCameras { get => _rdpOptEnableCameras; set { if (SetAndNotifyIfChanged(ref _rdpOptEnableCameras, value)) RaisePropertyChanged(nameof(DeviceAdvancedSummary)); } }
        private bool _rdpOptEnableSmartCards;
        public bool RdpOptEnableSmartCards { get => _rdpOptEnableSmartCards; set { if (SetAndNotifyIfChanged(ref _rdpOptEnableSmartCards, value)) RaisePropertyChanged(nameof(DeviceAdvancedSummary)); } }
        private bool _rdpOptEnablePorts;
        public bool RdpOptEnablePorts { get => _rdpOptEnablePorts; set { if (SetAndNotifyIfChanged(ref _rdpOptEnablePorts, value)) RaisePropertyChanged(nameof(DeviceAdvancedSummary)); } }
        private int _rdpOptDisplayModeIndex;
        public int RdpOptDisplayModeIndex { get => _rdpOptDisplayModeIndex; set { if (SetAndNotifyIfChanged(ref _rdpOptDisplayModeIndex, value)) RaisePropertyChanged(nameof(DeviceAdvancedSummary)); } }
        private string _rdpOptDomain = string.Empty;
        public string RdpOptDomain { get => _rdpOptDomain; set => SetAndNotifyIfChanged(ref _rdpOptDomain, value); }

        public IReadOnlyList<string> RdpAudioModes { get; } = new[] { "本地播放", "保留远端", "静音" };
        public IReadOnlyList<string> RdpDisplayModes { get; } = new[] { "窗口自适应", "启动时直接全屏", "多显示器全屏" };

        private string _sshEditPrivateKeyPath = string.Empty;
        public string SshEditPrivateKeyPath
        {
            get => _sshEditPrivateKeyPath;
            set
            {
                if (SetAndNotifyIfChanged(ref _sshEditPrivateKeyPath, value))
                {
                    if (!string.IsNullOrWhiteSpace(value) && _sshClearSavedCredential)
                        SshClearSavedCredential = false;
                    RaisePropertyChanged(nameof(DeviceAdvancedSummary));
                }
            }
        }

        private RelayCommand? _cmdBrowseSshPrivateKey;
        public RelayCommand CmdBrowseSshPrivateKey => _cmdBrowseSshPrivateKey ??= new RelayCommand(_ =>
        {
            var picker = new Microsoft.Win32.OpenFileDialog
            {
                Title = "选择要导入的 SSH 私钥文件（OpenSSH / PEM）",
                CheckFileExists = true,
                Multiselect = false,
                AddToRecent = false
            };
            if (picker.ShowDialog() == true)
                SshEditPrivateKeyPath = picker.FileName;
        });

        public ObservableCollection<string> SerialAvailablePorts { get; } = new();
        public IReadOnlyList<string> SerialBaudRates { get; } = new[] { "9600", "19200", "38400", "57600", "115200", "230400", "921600" };
        public IReadOnlyList<string> SerialDataBitsOptions { get; } = new[] { "8", "7", "6", "5" };
        public IReadOnlyList<string> SerialParityOptions { get; } = new[] { "NONE", "ODD", "EVEN", "MARK", "SPACE" };
        public IReadOnlyList<string> SerialStopBitsOptions { get; } = new[] { "1", "1.5", "2" };

        private string _serialEditDataBits = "8";
        public string SerialEditDataBits { get => _serialEditDataBits; set => SetAndNotifyIfChanged(ref _serialEditDataBits, value); }
        private string _serialEditParity = "NONE";
        public string SerialEditParity { get => _serialEditParity; set => SetAndNotifyIfChanged(ref _serialEditParity, value); }
        private string _serialEditStopBits = "1";
        public string SerialEditStopBits { get => _serialEditStopBits; set => SetAndNotifyIfChanged(ref _serialEditStopBits, value); }

        private void RefreshSerialPorts(string? ensurePort = null)
        {
            SerialAvailablePorts.Clear();
            try
            {
                foreach (var p in System.IO.Ports.SerialPort.GetPortNames().OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
                    SerialAvailablePorts.Add(p);
            }
            catch { }
            if (!string.IsNullOrWhiteSpace(ensurePort) && !SerialAvailablePorts.Contains(ensurePort, StringComparer.OrdinalIgnoreCase))
                SerialAvailablePorts.Insert(0, ensurePort);
            if (SerialAvailablePorts.Count == 0)
                SerialAvailablePorts.Add("COM1");
        }

        private void LoadRdpDefaultsIntoDialog()
        {
            var d = ConfigurationService.RdpDefaults;
            RdpOptEnableClipboard = d.EnableClipboard;
            RdpOptEnableDiskDrives = d.EnableDiskDrives;
            RdpOptEnableDrivesPlugIn = d.EnableRedirectDrivesPlugIn;
            RdpOptAudioModeIndex = d.AudioRedirectionMode switch
            {
                EAudioRedirectionMode.LeaveOnRemote => 1,
                EAudioRedirectionMode.Disabled => 2,
                _ => 0
            };
            RdpOptEnableAudioCapture = d.EnableAudioCapture;
            RdpOptEnablePrinters = d.EnablePrinters;
            RdpOptEnableCameras = d.EnableRedirectCameras;
            RdpOptEnableSmartCards = d.EnableSmartCardsAndWinHello;
            RdpOptEnablePorts = d.EnablePorts;
            RdpOptDisplayModeIndex = d.RdpFullScreenFlag == ERdpFullScreenFlag.EnableFullAllScreens
                ? 2
                : (d.IsConnWithFullScreen ? 1 : 0);
            RdpOptDomain = string.Empty;
        }

        public string NewDeviceIconText => NewDeviceProtocol switch
        {
            "SSH" or "Telnet" => ">_", "SFTP" or "FTP" => "📁", "RDP" or "RemoteApp" => "🖥",
            "VNC" => "📺", "Serial" => "🔌", "APP" => "⚙", _ => "⚡"
        };
        public string NewDeviceSubtitle => NewDeviceProtocol switch
        {
            "RDP" => "内置 RDP 引擎 · 保存后归入 RDP 分栏",
            "SSH" => "内置 SSH 终端 + SFTP · 支持 WebDAV 跨端同步",
            "SFTP" => "内置双主题 SFTP 文件管理器 · 自动生成 SFTP 分栏",
            "FTP" => "内置 FTP 文件管理器 · 自动生成 FTP 分栏",
            "RemoteApp" => "内置 RDP RemoteApp · 自动生成 RemoteApp 分栏",
            "APP" => "内置本地程序集成 · 自动生成 APP 分栏",
            "Telnet" => "内置终端引擎 · 原生 TCP 交互式终端",
            "Serial" => "内置串口终端 · 原生 COM 串口通信",
            "VNC" => "内置 VNC 会话 · 旧版数据库设备仅保存在本机",
            _ => "保存后自动按协议类型归类展示"
        };
        public bool ShowNetworkFields => NewDeviceProtocol is not ("Serial" or "APP");
        public bool ShowAuthFields => NewDeviceProtocol is not ("Serial" or "APP" or "Telnet");
        public bool ShowRemoteAppField => string.Equals(NewDeviceProtocol, "RemoteApp", StringComparison.OrdinalIgnoreCase);
        public bool ShowSerialFields => string.Equals(NewDeviceProtocol, "Serial", StringComparison.OrdinalIgnoreCase);
        public bool ShowLocalAppFields => string.Equals(NewDeviceProtocol, "APP", StringComparison.OrdinalIgnoreCase);

        private string _newDeviceExtra1 = string.Empty;
        public string NewDeviceExtra1 { get => _newDeviceExtra1; set => SetAndNotifyIfChanged(ref _newDeviceExtra1, value); }
        private string _newDeviceExtra2 = string.Empty;
        public string NewDeviceExtra2 { get => _newDeviceExtra2; set => SetAndNotifyIfChanged(ref _newDeviceExtra2, value); }

        private bool _isSshDialogOpen;
        public bool IsSshDialogOpen
        {
            get => _isSshDialogOpen;
            set
            {
                if (SetAndNotifyIfChanged(ref _isSshDialogOpen, value) && !value)
                {
                    SshEditPassword = string.Empty;
                    SshEditPrivateKeyPath = string.Empty;
                    SshEditKeyPassphrase = string.Empty;
                    _sshClearSavedCredential = false;
                    _sshSavedCredential = default;
                    SshDialogError = string.Empty;
                    _editingProtocolServer = null;
                    NotifySshCredentialStateChanged();
                }
            }
        }
        private string? _sshEditId;
        private ProtocolBase? _editingProtocolServer;
        public bool IsSshEditExisting => !string.IsNullOrEmpty(_sshEditId);
        public bool IsEditExisting => IsSshEditExisting || _editingProtocolServer != null;
        public string SshDialogTitle => IsEditExisting ? $"编辑 {NewDeviceProtocol} 设备" : $"新建 {NewDeviceProtocol} 设备";
        public string SshPasswordHint
        {
            get
            {
                if (ShowSshKeyField && HasSavedSshPrivateKey && !SshClearSavedCredential)
                    return "登录密码（当前已保存私钥，留空继续使用私钥；填写将改用密码）";
                if (ShowSshKeyField && HasSavedSshPassword && !SshClearSavedCredential)
                    return "登录密码（留空沿用已保存密码）";
                return IsEditExisting ? "登录密码（留空沿用已保存凭据）" : "登录密码（选填，本机加密保存）";
            }
        }
        private string _sshEditName = string.Empty;
        public string SshEditName { get => _sshEditName; set => SetAndNotifyIfChanged(ref _sshEditName, value); }
        private string _sshEditHost = string.Empty;
        public string SshEditHost { get => _sshEditHost; set => SetAndNotifyIfChanged(ref _sshEditHost, value); }
        private string _sshEditPort = "3389";
        public string SshEditPort { get => _sshEditPort; set => SetAndNotifyIfChanged(ref _sshEditPort, value); }
        private string _sshEditUsername = string.Empty;
        public string SshEditUsername { get => _sshEditUsername; set => SetAndNotifyIfChanged(ref _sshEditUsername, value); }
        private string _sshEditPassword = string.Empty;
        public string SshEditPassword { get => _sshEditPassword; set => SetAndNotifyIfChanged(ref _sshEditPassword, value); }
        private string _sshDialogError = string.Empty;
        public string SshDialogError { get => _sshDialogError; set { if (SetAndNotifyIfChanged(ref _sshDialogError, value)) RaisePropertyChanged(nameof(HasSshDialogError)); } }
        public bool HasSshDialogError => !string.IsNullOrWhiteSpace(_sshDialogError);

        public void OpenSshEditorDialog(SshHostCardItem? item) => OpenUnifiedDeviceDialog(item, "SSH");

        public void OpenEditProtocolDialog(ProtocolBase server)
        {
            _sshEditId = null;
            _editingProtocolServer = server;
            var proto = server switch { RdpApp => "RemoteApp", LocalApp => "APP", _ => AvailableProtocols.FirstOrDefault(p => string.Equals(p, server.Protocol, StringComparison.OrdinalIgnoreCase)) ?? "RDP" };
            _newDeviceProtocol = proto;
            foreach (var opt in ProtocolOptions) opt.IsSelected = string.Equals(opt.Name, proto, StringComparison.OrdinalIgnoreCase);
            SshEditName = server.DisplayName ?? string.Empty;
            SshEditHost = server is ProtocolBaseWithAddressPort ap ? ap.Address ?? string.Empty : string.Empty;
            SshEditPort = server is Serial ser ? (ser.BitRate ?? "9600") : server is ProtocolBaseWithAddressPort ap2 ? (ap2.Port ?? string.Empty) : string.Empty;
            SshEditUsername = server is ProtocolBaseWithAddressPortUserPwd up ? (up.UserName ?? string.Empty) : string.Empty;
            SshEditPassword = string.Empty;
            NewDeviceExtra1 = server switch { RdpApp ra => ra.RemoteApplicationName ?? string.Empty, Serial s1 => s1.SerialPort ?? "COM1", LocalApp la => la.ExePath ?? string.Empty, _ => string.Empty };
            NewDeviceExtra2 = server switch { RdpApp ra2 => ra2.RemoteApplicationProgram ?? string.Empty, LocalApp la2 => la2.GetArguments(false) ?? string.Empty, _ => string.Empty };
            IsDeviceAdvancedExpanded = false;
            if (server is RDP rdpEdit)
            {
                RdpOptEnableClipboard = rdpEdit.EnableClipboard ?? true;
                RdpOptEnableDiskDrives = rdpEdit.EnableDiskDrives ?? false;
                RdpOptEnableDrivesPlugIn = rdpEdit.EnableRedirectDrivesPlugIn ?? false;
                RdpOptAudioModeIndex = rdpEdit.AudioRedirectionMode switch { EAudioRedirectionMode.LeaveOnRemote => 1, EAudioRedirectionMode.Disabled => 2, _ => 0 };
                RdpOptEnableAudioCapture = rdpEdit.EnableAudioCapture ?? false;
                RdpOptEnablePrinters = rdpEdit.EnablePrinters ?? false;
                RdpOptEnableCameras = rdpEdit.EnableRedirectCameras ?? false;
                RdpOptEnableSmartCards = rdpEdit.EnableSmartCardsAndWinHello ?? false;
                RdpOptEnablePorts = rdpEdit.EnablePorts ?? false;
                RdpOptDisplayModeIndex = rdpEdit.RdpFullScreenFlag == ERdpFullScreenFlag.EnableFullAllScreens ? 2 : (rdpEdit.IsConnWithFullScreen == true ? 1 : 0);
                RdpOptDomain = rdpEdit.Domain ?? string.Empty;
            }
            else if (server is RdpApp raEdit)
            {
                RdpOptEnableClipboard = raEdit.EnableClipboard ?? true;
                RdpOptEnableDiskDrives = raEdit.EnableDiskDrives ?? false;
                RdpOptEnableDrivesPlugIn = raEdit.EnableRedirectDrivesPlugIn ?? false;
                RdpOptAudioModeIndex = raEdit.AudioRedirectionMode switch { EAudioRedirectionMode.LeaveOnRemote => 1, EAudioRedirectionMode.Disabled => 2, _ => 0 };
                RdpOptEnableAudioCapture = raEdit.EnableAudioCapture ?? false;
                RdpOptEnablePrinters = raEdit.EnablePrinters ?? false;
                RdpOptEnableCameras = raEdit.EnableRedirectCameras ?? false;
                RdpOptEnableSmartCards = raEdit.EnableSmartCardsAndWinHello ?? false;
                RdpOptEnablePorts = raEdit.EnablePorts ?? false;
                RdpOptDomain = raEdit.Domain ?? string.Empty;
            }
            else if (server is Serial serEdit)
            {
                RefreshSerialPorts(serEdit.SerialPort);
                SerialEditDataBits = string.IsNullOrWhiteSpace(serEdit.DataBits) ? "8" : serEdit.DataBits;
                SerialEditParity = string.IsNullOrWhiteSpace(serEdit.Parity) ? "NONE" : serEdit.Parity.ToUpperInvariant();
                SerialEditStopBits = string.IsNullOrWhiteSpace(serEdit.StopBits) ? "1" : serEdit.StopBits;
            }
            SshDialogError = string.Empty;
            RaisePropertyChanged(nameof(NewDeviceProtocol));
            NotifyDialogLayoutChanged();
            IsSshDialogOpen = true;
        }

        public void OpenUnifiedDeviceDialog(SshHostCardItem? sshItem, string? defaultProtocol)
        {
            _editingProtocolServer = null;
            var row = sshItem?.Profile;
            _sshEditId = row?.Id;
            var proto = row != null ? "SSH" : (AvailableProtocols.Contains(defaultProtocol ?? "RDP") ? defaultProtocol! : "RDP");
            _newDeviceProtocol = proto;
            foreach (var opt in ProtocolOptions) opt.IsSelected = string.Equals(opt.Name, proto, StringComparison.OrdinalIgnoreCase);
            SshEditName = row?.Name ?? string.Empty;
            SshEditHost = row?.Host ?? string.Empty;
            SshEditPort = row != null ? row.Port.ToString(System.Globalization.CultureInfo.InvariantCulture)
                : proto switch { "RDP" or "RemoteApp" => "3389", "SSH" or "SFTP" => "22", "FTP" => "21", "VNC" => "5900", "Telnet" => "23", "Serial" => "9600", _ => string.Empty };
            SshEditUsername = row?.Username ?? (proto is "RDP" or "RemoteApp" ? "Administrator" : proto is "SSH" or "SFTP" ? "root" : string.Empty);
            SshEditPassword = string.Empty;
            RefreshSerialPorts(null);
            NewDeviceExtra1 = proto == "Serial" ? (SerialAvailablePorts.FirstOrDefault() ?? "COM1") : string.Empty;
            NewDeviceExtra2 = string.Empty;
            SerialEditDataBits = "8";
            SerialEditParity = "NONE";
            SerialEditStopBits = "1";
            IsDeviceAdvancedExpanded = false;
            LoadRdpDefaultsIntoDialog();
            SshEditPrivateKeyPath = string.Empty;
            SshEditKeyPassphrase = string.Empty;
            _sshClearSavedCredential = false;
            _sshSavedCredential = row != null
                ? SshProfileSyncCoordinator.LocalOnly(SshSessionWindows.Root).InspectLocalCredential(row)
                : default;
            SshDialogError = string.Empty;
            RaisePropertyChanged(nameof(NewDeviceProtocol));
            NotifyDialogLayoutChanged();
            IsSshDialogOpen = true;
        }

        private void SaveSshHostDialog()
        {
            try
            {
                var name = (SshEditName ?? string.Empty).Trim();
                var proto = IsSshEditExisting ? "SSH" : NewDeviceProtocol;
                if (string.IsNullOrWhiteSpace(name)) { SshDialogError = "请填写设备名称。"; return; }
                if (string.Equals(proto, "SSH", StringComparison.OrdinalIgnoreCase))
                {
                    var host = (SshEditHost ?? string.Empty).Trim();
                    var user = (SshEditUsername ?? string.Empty).Trim();
                    if (string.IsNullOrWhiteSpace(host) || string.IsNullOrWhiteSpace(user)) { SshDialogError = "请填写主机地址和用户名。"; return; }
                    if (!int.TryParse((SshEditPort ?? "22").Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var port) || port is < 1 or > 65535) { SshDialogError = "端口必须为 1–65535 之间的整数。"; return; }
                    var endpoint = SshEndpoint.Parse(host, port);
                    var pw = SshEditPassword ?? string.Empty;
                    if (System.Text.Encoding.UTF8.GetByteCount(pw) > 4096) { SshDialogError = "登录密码不能超过 4096 字节。"; return; }
                    var keyPath = (SshEditPrivateKeyPath ?? string.Empty).Trim();
                    var keyPass = SshEditKeyPassphrase ?? string.Empty;
                    if (System.Text.Encoding.UTF8.GetByteCount(keyPass) > 4096) { SshDialogError = "私钥口令不能超过 4096 字节。"; return; }
                    SshPrivateKeyPayload? importedKey = null;
                    if (!string.IsNullOrEmpty(keyPath))
                    {
                        byte[]? rawKey = null;
                        try
                        {
                            rawKey = SshDeviceCredentials.ReadSelectedKey(keyPath);
                            if (!SshDeviceDocument.IsValidPrivateKeyBytes(rawKey))
                            {
                                SshDialogError = "无法导入该私钥文件：请选择有效的 OpenSSH 或 PEM 私钥文件（不超过 64 KiB）。";
                                return;
                            }
                            var strictUtf8 = new System.Text.UTF8Encoding(false, true);
                            var keyText = strictUtf8.GetString(rawKey);
                            var candidate = new SshPrivateKeyPayload(keyText, string.IsNullOrEmpty(keyPass) ? null : keyPass);
                            if (!SshDeviceDocument.IsValidPrivateKeyPayload(candidate))
                            {
                                SshDialogError = "私钥内容或口令格式无效，请检查后重试。";
                                return;
                            }
                            importedKey = candidate;
                        }
                        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException
                            or System.Text.DecoderFallbackException or ArgumentException)
                        {
                            SshDialogError = "无法读取所选私钥文件：请选择本机有效的 OpenSSH 或 PEM 私钥文件（不超过 64 KiB）。";
                            return;
                        }
                        finally
                        {
                            if (rawKey != null) System.Security.Cryptography.CryptographicOperations.ZeroMemory(rawKey);
                        }
                    }
                    var store = SshProfileSyncCoordinator.LocalOnly(SshSessionWindows.Root);
                    var existing = store.ReadLocalMetadata();
                    var prev = string.IsNullOrEmpty(_sshEditId) ? null : existing.FirstOrDefault(x => x.Id == _sshEditId);
                    var id = prev?.Id ?? Guid.NewGuid().ToString("D");
                    var row = new SshProfileWire(id, name, endpoint.Host, port, user,
                        prev?.Group ?? string.Empty, prev?.Tags ?? Array.Empty<string>(), prev?.Icon ?? "terminal", prev?.Color ?? "teal",
                        prev?.SortOrder ?? (existing.Count == 0 ? 0 : Math.Min(existing.Max(x => x.SortOrder) + 1, 1000000)));
                    var next = prev == null ? existing.Append(row).ToArray() : existing.Select(x => x.Id == row.Id ? row : x).ToArray();
                    var cleared = importedKey == null && string.IsNullOrEmpty(pw) && SshClearSavedCredential;
                    store.ReplaceLocalMetadataWithCredential(
                        next,
                        existing,
                        credentialId: id,
                        newPassword: importedKey == null && !string.IsNullOrEmpty(pw) ? pw : null,
                        newPrivateKey: importedKey,
                        allowReplaceKey: true,
                        clearCredential: cleared);
                    if (ConfigurationService.General.SshHostKeyPaths.Remove(id))
                        ConfigurationService.Save();
                    IsSshDialogOpen = false;
                    RefreshSshHosts();
                    SelectedProtocolTab = "SSH";
                    var banner = importedKey != null
                        ? $"已保存 SSH 主机并导入私钥：{name}（可直接通过 WebDAV 同步）"
                        : !string.IsNullOrEmpty(pw)
                        ? $"已保存 SSH 主机及密码：{name}"
                        : cleared
                        ? $"已保存 SSH 主机并清除本机凭据：{name}"
                        : $"已保存 SSH 主机：{name}";
                    ShowSyncBanner(banner, isError: false);
                    return;
                }

                var isUpdating = _editingProtocolServer != null;
                ProtocolBase target = _editingProtocolServer ?? (proto switch
                {
                    "RDP" => new RDP(), "SFTP" => new SFTP(), "FTP" => new FTP(), "RemoteApp" => new RdpApp(),
                    "VNC" => new VNC(), "Telnet" => new Telnet(), "Serial" => new Serial(), "APP" => new LocalApp(), _ => new RDP(),
                });
                target.DisplayName = name;
                if (target is Serial serial)
                {
                    var com = (NewDeviceExtra1 ?? string.Empty).Trim();
                    if (string.IsNullOrWhiteSpace(com)) { SshDialogError = "请填写串口名称（例如 COM3）。"; return; }
                    serial.SerialPort = com;
                    serial.BitRate = string.IsNullOrWhiteSpace(SshEditPort) ? "9600" : SshEditPort.Trim();
                    serial.DataBits = string.IsNullOrWhiteSpace(SerialEditDataBits) ? "8" : SerialEditDataBits.Trim();
                    serial.Parity = string.IsNullOrWhiteSpace(SerialEditParity) ? "NONE" : SerialEditParity.Trim().ToUpperInvariant();
                    serial.StopBits = string.IsNullOrWhiteSpace(SerialEditStopBits) ? "1" : SerialEditStopBits.Trim();
                }
                else if (target is LocalApp app)
                {
                    var exe = (NewDeviceExtra1 ?? string.Empty).Trim();
                    if (string.IsNullOrWhiteSpace(exe)) { SshDialogError = "请填写本地程序路径。"; return; }
                    app.ExePath = exe;
                    var rawArgs = (NewDeviceExtra2 ?? string.Empty).Trim();
                    app.ArgumentList.Clear();
                    if (!string.IsNullOrEmpty(rawArgs))
                    {
                        app.ArgumentList.Add(new AppArgument
                        {
                            Type = AppArgumentType.Const,
                            Name = "Args",
                            Value = rawArgs
                        });
                    }
                }
                else
                {
                    var host = (SshEditHost ?? string.Empty).Trim();
                    if (string.IsNullOrWhiteSpace(host)) { SshDialogError = "请填写主机地址 / IP。"; return; }
                    if (!int.TryParse((SshEditPort ?? string.Empty).Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var port) || port is < 1 or > 65535)
                    { SshDialogError = "端口必须为 1–65535 之间的整数。"; return; }
                    if (target is ProtocolBaseWithAddressPort ap) { ap.Address = host; ap.Port = port.ToString(System.Globalization.CultureInfo.InvariantCulture); }
                    if (target is ProtocolBaseWithAddressPortUserPwd up)
                    {
                        up.UserName = (SshEditUsername ?? string.Empty).Trim();
                        if (!isUpdating || !string.IsNullOrEmpty(SshEditPassword))
                            up.Password = SshEditPassword ?? string.Empty;
                    }
                    var selectedAudio = RdpOptAudioModeIndex switch
                    {
                        1 => EAudioRedirectionMode.LeaveOnRemote,
                        2 => EAudioRedirectionMode.Disabled,
                        _ => EAudioRedirectionMode.RedirectToLocal
                    };
                    if (target is RDP rdpTarget)
                    {
                        rdpTarget.Domain = (RdpOptDomain ?? string.Empty).Trim();
                        rdpTarget.EnableClipboard = RdpOptEnableClipboard;
                        rdpTarget.EnableDiskDrives = RdpOptEnableDiskDrives;
                        rdpTarget.EnableRedirectDrivesPlugIn = RdpOptEnableDrivesPlugIn;
                        rdpTarget.AudioRedirectionMode = selectedAudio;
                        rdpTarget.EnableAudioCapture = RdpOptEnableAudioCapture;
                        rdpTarget.EnablePrinters = RdpOptEnablePrinters;
                        rdpTarget.EnableRedirectCameras = RdpOptEnableCameras;
                        rdpTarget.EnableSmartCardsAndWinHello = RdpOptEnableSmartCards;
                        rdpTarget.EnablePorts = RdpOptEnablePorts;
                        rdpTarget.IsFullScreenWithConnectionBar = false;
                        if (RdpOptDisplayModeIndex == 2)
                        {
                            rdpTarget.RdpFullScreenFlag = ERdpFullScreenFlag.EnableFullAllScreens;
                            rdpTarget.IsConnWithFullScreen = true;
                        }
                        else if (RdpOptDisplayModeIndex == 1)
                        {
                            rdpTarget.RdpFullScreenFlag = ERdpFullScreenFlag.EnableFullScreen;
                            rdpTarget.IsConnWithFullScreen = true;
                        }
                        else
                        {
                            rdpTarget.RdpFullScreenFlag = ERdpFullScreenFlag.EnableFullScreen;
                            rdpTarget.IsConnWithFullScreen = false;
                            rdpTarget.RdpWindowResizeMode = ERdpWindowResizeMode.AutoResize;
                        }
                        ConfigurationService.RdpDefaults.CaptureFrom(rdpTarget);
                        ConfigurationService.Save();
                    }
                    if (target is RdpApp rdpApp)
                    {
                        var appName = (NewDeviceExtra1 ?? string.Empty).Trim();
                        rdpApp.RemoteApplicationName = appName;
                        rdpApp.RemoteApplicationProgram = string.IsNullOrWhiteSpace(NewDeviceExtra2) ? appName : NewDeviceExtra2.Trim();
                        rdpApp.Domain = (RdpOptDomain ?? string.Empty).Trim();
                        rdpApp.EnableClipboard = RdpOptEnableClipboard;
                        rdpApp.EnableDiskDrives = RdpOptEnableDiskDrives;
                        rdpApp.EnableRedirectDrivesPlugIn = RdpOptEnableDrivesPlugIn;
                        rdpApp.AudioRedirectionMode = selectedAudio;
                        rdpApp.EnableAudioCapture = RdpOptEnableAudioCapture;
                        rdpApp.EnablePrinters = RdpOptEnablePrinters;
                        rdpApp.EnableRedirectCameras = RdpOptEnableCameras;
                        rdpApp.EnableSmartCardsAndWinHello = RdpOptEnableSmartCards;
                        rdpApp.EnablePorts = RdpOptEnablePorts;
                    }
                }
                if (isUpdating)
                {
                    var updRes = _appData.UpdateServer(target);
                    if (!updRes.IsSuccess) { SshDialogError = string.IsNullOrWhiteSpace(updRes.ErrorInfo) ? "更新设备配置失败。" : $"更新失败：{updRes.ErrorInfo}"; return; }
                    IsSshDialogOpen = false;
                    RebuildExtraProtocolTabs();
                    SelectedProtocolTab = target.Protocol;
                    ActiveServerViewModel?.CalcServerVisibleAndRefresh(true);
                    ShowSyncBanner($"已更新 {target.Protocol} 设备：{name}", isError: false);
                    return;
                }
                var localSource = SourceService.LocalDataSource;
                if (localSource == null) { SshDialogError = "本地资料库未就绪，请重启应用后重试。"; return; }
                var addRes = _appData.AddServer(target, localSource);
                if (!addRes.IsSuccess) { SshDialogError = string.IsNullOrWhiteSpace(addRes.ErrorInfo) ? "写入本地资料库失败，请检查数据目录权限。" : $"写入本地资料库失败：{addRes.ErrorInfo}"; return; }
                IsSshDialogOpen = false;
                RebuildExtraProtocolTabs();
                SelectedProtocolTab = target.Protocol;
                ActiveServerViewModel?.CalcServerVisibleAndRefresh(true);
                ShowSyncBanner($"已新增 {target.Protocol} 设备：{name}", isError: false);
            }
            catch (SshProfileEndpointChanged) { SshDialogError = "SSH 主机的地址、端口或用户名保存后不可直接修改；如需更换请新建主机。"; }
            catch (SshKeyAlreadySaved) { SshDialogError = "此主机已保存私钥，暂无法直接覆盖为密码。"; }
            catch (Exception ex) { SshDialogError = $"保存失败：{ex.Message}"; }
        }

        private RelayCommand? _cmdAddSshHost;
        public RelayCommand CmdAddSshHost => _cmdAddSshHost ??= new RelayCommand(_ => OpenSshEditorDialog(null));
        private RelayCommand? _cmdEditSshHost;
        public RelayCommand CmdEditSshHost => _cmdEditSshHost ??= new RelayCommand(o => { if (o is SshHostCardItem item) OpenSshEditorDialog(item); });
        private RelayCommand? _cmdDeleteSshHost;
        public RelayCommand CmdDeleteSshHost => _cmdDeleteSshHost ??= new RelayCommand(o =>
        {
            if (o is not SshHostCardItem item) return;
            if (System.Windows.MessageBox.Show($"确定要删除 SSH 主机“{item.DisplayName}”及其本机保存的凭据吗？", "删除 SSH 主机", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            try
            {
                var store = SshProfileSyncCoordinator.LocalOnly(SshSessionWindows.Root);
                var existing = store.ReadLocalMetadata();
                store.ReplaceLocalMetadata(existing.Where(x => x.Id != item.Profile.Id).ToArray(), existing);
                try { new SshDeviceCredentials(SshSessionWindows.Root, store.Scope, item.Profile).Forget(); } catch { }
                RefreshSshHosts();
                ShowSyncBanner($"已删除 SSH 主机：{item.DisplayName}", isError: false);
            }
            catch (Exception ex) { ShowSyncBanner($"删除 SSH 主机失败：{ex.Message}", isError: true); }
        });
        private RelayCommand? _cmdSaveSshHost;
        public RelayCommand CmdSaveSshHost => _cmdSaveSshHost ??= new RelayCommand(_ => SaveSshHostDialog());
        private RelayCommand? _cmdCloseSshDialog;
        public RelayCommand CmdCloseSshDialog => _cmdCloseSshDialog ??= new RelayCommand(_ => IsSshDialogOpen = false);

        private RelayCommand? _cmdToggleReorderMode;
        public RelayCommand CmdToggleReorderMode => _cmdToggleReorderMode ??= new RelayCommand(_ =>
        {
            if (IsFilterVnc)
            {
                _vncReorderMode = CanReorder && !_vncReorderMode;
                NotifyReorderControls();
                return;
            }
            if (IsFilterSsh)
            {
                _sshReorderMode = CanReorder && !_sshReorderMode;
                NotifyReorderControls();
                return;
            }
            if (!ShowRdpSection) return;
            if (CurrentView == EnumServerViewStatus.Tree)
                CurrentView = EnumServerViewStatus.Card;
            var listVm = IoC.TryGet<ServerListPageViewModel>();
            if (listVm != null)
            {
                listVm.IsReorderMode = !listVm.IsReorderMode;
                NotifyReorderStateChanged();
            }
        });

        private RelayCommand? _cmdPinSshTop, _cmdMoveSshPrev, _cmdMoveSshNext;
        public RelayCommand CmdPinSshTop => _cmdPinSshTop ??= SshMoveCommand(_ => 0);
        public RelayCommand CmdMoveSshPrev => _cmdMoveSshPrev ??= SshMoveCommand(i => i - 1);
        public RelayCommand CmdMoveSshNext => _cmdMoveSshNext ??= SshMoveCommand(i => i + 1);

        private RelayCommand SshMoveCommand(Func<int, int> destination)
        {
            bool CanMove(object? value)
            {
                if (!_sshReorderMode || !IsFilterSsh || value is not SshHostCardItem item) return false;
                int from = FilteredSshHosts.IndexOf(item);
                int to = destination(from);
                return from >= 0 && to != from && to >= 0 && to < FilteredSshHosts.Count;
            }

            return new RelayCommand(value =>
            {
                int from = FilteredSshHosts.IndexOf((SshHostCardItem)value!);
                MoveSshHost(from, destination(from));
            }, CanMove);
        }

        internal void DropSshHost(SshHostCardItem source, SshHostCardItem target, bool afterHalf)
        {
            int from = FilteredSshHosts.IndexOf(source);
            MoveSshHost(from, CardOrder.DropIndex(from, FilteredSshHosts.IndexOf(target), afterHalf));
        }

        private void MoveSshHost(int from, int to)
        {
            if (!IsFilterSsh || !_sshReorderMode || !CanReorder) return;
            try
            {
                var next = SshProfileOrder.MoveVisible(_allSshHosts,
                    FilteredSshHosts.Select(item => item.Profile.Id), from, to);
                if (next == null) return;
                // Compare the displayed snapshot under the catalog lock. Never overwrite a concurrent edit.
                SshProfileSyncCoordinator.LocalOnly(SshSessionWindows.Root).ReplaceLocalMetadata(next, _allSshHosts);
                _allSshHosts = next;
                ApplySshFilter();
            }
            catch (SshProfileMergeConflict)
            {
                RefreshSshHosts();
                ShowSyncBanner("SSH 主机列表已有更新，已重新加载，请重新排序。", isError: true);
            }
            catch (Exception ex)
            {
                ShowSyncBanner($"无法保存 SSH 顺序，请稍后重试。{FormatSyncErrorMessage(ex)}", isError: true);
            }
        }

        private RelayCommand? _cmdToggleTheme;
        public RelayCommand CmdToggleTheme => _cmdToggleTheme ??= new RelayCommand(_ =>
        {
            var themeSvc = IoC.Get<ThemeService>();
            string targetName = themeSvc.IsDarkTheme ? "Light" : "Dark";
            if (themeSvc.Themes.TryGetValue(targetName, out var preset))
            {
                ConfigurationService.Theme.ThemeName = targetName;
                ConfigurationService.Theme.PrimaryMidColor = preset.PrimaryMidColor;
                ConfigurationService.Theme.PrimaryLightColor = preset.PrimaryLightColor;
                ConfigurationService.Theme.PrimaryDarkColor = preset.PrimaryDarkColor;
                ConfigurationService.Theme.PrimaryTextColor = preset.PrimaryTextColor;
                ConfigurationService.Theme.AccentMidColor = preset.AccentMidColor;
                ConfigurationService.Theme.AccentLightColor = preset.AccentLightColor;
                ConfigurationService.Theme.AccentDarkColor = preset.AccentDarkColor;
                ConfigurationService.Theme.AccentTextColor = preset.AccentTextColor;
                ConfigurationService.Theme.BackgroundColor = preset.BackgroundColor;
                ConfigurationService.Theme.BackgroundTextColor = preset.BackgroundTextColor;
                themeSvc.ApplyTheme(ConfigurationService.Theme);
                ConfigurationService.Save();
                NotifyThemeStateChanged();
                SettingViewModel.ShowPage(EnumMainWindowPage.SettingsGeneral);
            }
        });

        private RelayCommand? _cmdOpenWebDavDialog;
        public RelayCommand CmdOpenWebDavDialog => _cmdOpenWebDavDialog ??= new RelayCommand(_ => OpenWebDavDialog());

        private RelayCommand? _cmdCloseWebDavDialog;
        public RelayCommand CmdCloseWebDavDialog => _cmdCloseWebDavDialog ??= new RelayCommand(_ => IsWebDavDialogOpen = false);

        private RelayCommand? _cmdTestWebDav;
        public RelayCommand CmdTestWebDav => _cmdTestWebDav ??= new RelayCommand(async _ =>
        {
            await TestWebDavSettingsAsync(WebDavEditUrl, WebDavEditUserName, WebDavEditPassword);
        });

        private RelayCommand? _cmdSaveWebDav;
        public RelayCommand CmdSaveWebDav => _cmdSaveWebDav ??= new RelayCommand(_ => SaveWebDavSettings());

        private RelayCommand? _cmdWebDavMerge;
        public RelayCommand CmdWebDavMerge => _cmdWebDavMerge ??= new RelayCommand(async _ =>
        {
            await RunWebDavSyncAsync(SyncDirection.Merge);
        });

        private RelayCommand? _cmdWebDavUpload;
        public RelayCommand CmdWebDavUpload => _cmdWebDavUpload ??= new RelayCommand(async _ =>
        {
            await RunWebDavSyncAsync(SyncDirection.Upload);
        });

        private RelayCommand? _cmdWebDavDownload;
        public RelayCommand CmdWebDavDownload => _cmdWebDavDownload ??= new RelayCommand(async _ =>
        {
            await RunWebDavSyncAsync(SyncDirection.Download);
        });

        private RelayCommand? _cmdDismissSyncBanner;
        public RelayCommand CmdDismissSyncBanner => _cmdDismissSyncBanner ??= new RelayCommand(_ =>
        {
            ShowSyncBanner(string.Empty, false);
        });

        private RelayCommand? _cmdFilterAll;
        public RelayCommand CmdFilterAll => _cmdFilterAll ??= new RelayCommand(_ => ProtocolFilter = EnumProtocolFilter.All);

        private RelayCommand? _cmdFilterRdp;
        public RelayCommand CmdFilterRdp => _cmdFilterRdp ??= new RelayCommand(_ => ProtocolFilter = EnumProtocolFilter.Rdp);

        private RelayCommand? _cmdFilterSsh;
        public RelayCommand CmdFilterSsh => _cmdFilterSsh ??= new RelayCommand(_ =>
        {
            RefreshSshHosts();
            ProtocolFilter = EnumProtocolFilter.Ssh;
        });

        private RelayCommand? _cmdFilterScrcpy;
        public RelayCommand CmdFilterScrcpy => _cmdFilterScrcpy ??= new RelayCommand(_ =>
        {
            RefreshScrcpyDevices();
            ProtocolFilter = EnumProtocolFilter.Scrcpy;
        });

        private RelayCommand? _cmdAddScrcpyDevice;
        public RelayCommand CmdAddScrcpyDevice => _cmdAddScrcpyDevice ??= new RelayCommand(_ => OpenScrcpyEditorDialog(null));

        private RelayCommand? _cmdEditScrcpyDevice;
        public RelayCommand CmdEditScrcpyDevice => _cmdEditScrcpyDevice ??= new RelayCommand(o =>
        {
            if (o is ScrcpyHostCardItem item)
                OpenScrcpyEditorDialog(item.Profile);
        });

        private RelayCommand? _cmdDeleteScrcpyDevice;
        public RelayCommand CmdDeleteScrcpyDevice => _cmdDeleteScrcpyDevice ??= new RelayCommand(o =>
        {
            if (o is not ScrcpyHostCardItem item) return;
            var owner = this.View as Window ?? Application.Current.MainWindow;
            var confirm = MessageBox.Show(
                owner,
                $"确定删除远程手机「{item.DisplayName}」吗？\n本机加密保存的关联隧道凭据也将一并清理。",
                "删除远程手机",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning,
                MessageBoxResult.No);
            if (confirm != MessageBoxResult.Yes) return;
            ScrcpySessionLauncher.ProfilesStore.Delete(item.Profile.Id);
            try { ScrcpySessionLauncher.CredentialsStore.Delete(item.Profile.Id); } catch { }
            RefreshScrcpyDevices();
        });

        private RelayCommand? _cmdConnectScrcpyDevice;
        public RelayCommand CmdConnectScrcpyDevice => _cmdConnectScrcpyDevice ??= new RelayCommand(o =>
        {
            if (o is not ScrcpyHostCardItem item) return;
            var owner = this.View as Window ?? Application.Current.MainWindow;
            if (owner != null)
                ScrcpySessionLauncher.OpenSessionInTab(owner, item.Profile);
        });

        private RelayCommand? _cmdOpenScrcpyFiles;
        public RelayCommand CmdOpenScrcpyFiles => _cmdOpenScrcpyFiles ??= new RelayCommand(o =>
        {
            if (o is not ScrcpyHostCardItem item) return;
            var owner = this.View as Window ?? Application.Current.MainWindow;
            if (owner != null)
                ScrcpySessionLauncher.OpenStandaloneFileExplorer(owner, item.Profile);
        });

        private RelayCommand? _cmdOpenScrcpyWirelessPair;
        public RelayCommand CmdOpenScrcpyWirelessPair => _cmdOpenScrcpyWirelessPair ??= new RelayCommand(_ =>
        {
            var owner = this.View as Window ?? Application.Current.MainWindow;
            var pairWin = new ScrcpyWirelessPairWindow { Owner = owner };
            if (pairWin.ShowDialog() == true && !string.IsNullOrWhiteSpace(pairWin.PairedHost))
            {
                var prefill = new ScrcpyProfile
                {
                    Id = Guid.NewGuid().ToString("D"),
                    Name = $"无线手机 ({pairWin.PairedHost})",
                    ConnectionMode = ScrcpyConnectionMode.Tcp,
                    AdbHost = pairWin.PairedHost,
                    AdbPort = 5555,
                    RemoteAdbHost = pairWin.PairedHost,
                    RemoteAdbPort = 5555,
                };
                OpenScrcpyEditorDialog(prefill, isPrefillNew: true);
            }
        });

        private RelayCommand? _cmdScanScrcpyUsb;
        public RelayCommand CmdScanScrcpyUsb => _cmdScanScrcpyUsb ??= new RelayCommand(async _ =>
        {
            try
            {
                ShowSyncBanner("正在扫描本机 USB Android 设备…", isError: false);
                var bridge = new AdbHostBridgeClient();
                var devices = await bridge.ListDevicesAsync();
                if (devices.Count == 0)
                {
                    ShowSyncBanner("未检测到 USB 设备，请确认已开启开发者选项与 USB 调试。", isError: true);
                    return;
                }
                var first = devices.FirstOrDefault(d => string.Equals(d.State, "device", StringComparison.OrdinalIgnoreCase)) ?? devices[0];
                var existing = _allScrcpyDevices.FirstOrDefault(p =>
                    p.ConnectionMode == ScrcpyConnectionMode.Usb &&
                    string.Equals(p.UsbSerial, first.Serial, StringComparison.OrdinalIgnoreCase));
                if (existing != null)
                {
                    ShowSyncBanner($"已检测到 USB 设备 {first.Serial}（{existing.Name}），双击卡片即可投屏。", isError: false);
                    return;
                }
                var prefill = new ScrcpyProfile
                {
                    Id = Guid.NewGuid().ToString("D"),
                    Name = string.IsNullOrWhiteSpace(first.Model) ? $"USB 手机 ({first.Serial})" : first.Model,
                    ConnectionMode = ScrcpyConnectionMode.Usb,
                    UsbSerial = first.Serial,
                    AdbHost = "127.0.0.1",
                    AdbPort = 5555,
                };
                ShowSyncBanner($"检测到 {devices.Count} 台 USB 设备，已带入 {first.Serial}。", isError: false);
                OpenScrcpyEditorDialog(prefill, isPrefillNew: true);
            }
            catch (Exception ex)
            {
                ShowSyncBanner($"USB 扫描失败：{ex.Message}", isError: true);
            }
        });

        private void OpenScrcpyEditorDialog(ScrcpyProfile? existing, bool isPrefillNew = false)
        {
            var owner = this.View as Window ?? Application.Current.MainWindow;
            var sshList = ScrcpySessionLauncher.LoadAvailableSshProfiles();
            var hasSavedPw = existing != null && !isPrefillNew &&
                !string.IsNullOrEmpty(ScrcpySessionLauncher.CredentialsStore.ReadSshPassword(existing.Id));
            var dlg = new ScrcpyEditWindow(existing, sshList, hasSavedPw) { Owner = owner };
            if (dlg.ShowDialog() == true && dlg.SavedProfile is { } saved)
            {
                ScrcpySessionLauncher.ProfilesStore.Upsert(saved);
                if (!string.IsNullOrEmpty(dlg.ManualSshPassword))
                    ScrcpySessionLauncher.CredentialsStore.SaveSshPassword(saved.Id, dlg.ManualSshPassword);
                if (dlg.ManualPrivateKeyBytes is { Length: > 0 })
                    ScrcpySessionLauncher.CredentialsStore.SaveSshPrivateKey(saved.Id, dlg.ManualPrivateKeyBytes, dlg.ManualPrivateKeyPassphrase);
                RefreshScrcpyDevices();
                SelectedProtocolTab = "SCRCPY";
            }
        }

        private RelayCommand? _cmdOpenSshTerminal;
        public RelayCommand CmdOpenSshTerminal => _cmdOpenSshTerminal ??= new RelayCommand(o =>
        {
            if (o is not SshHostCardItem item || this.View is not Window owner) return;
            var scope = SshProfileSyncCoordinator.LocalOnly(SshSessionWindows.Root).Scope;
            var creds = new SshDeviceCredentials(SshSessionWindows.Root, scope, item.Profile);
            SshSessionWindows.Open(owner, item.Profile, creds, listing: false);
        });

        private RelayCommand? _cmdOpenSshSftp;
        public RelayCommand CmdOpenSshSftp => _cmdOpenSshSftp ??= new RelayCommand(o =>
        {
            if (o is VncHostCardItem { HasSftp: true } vnc && View is Window parent)
            {
                var message = Vnc.VncSessionLauncher.OpenFiles(parent, vnc.Profile);
                if (message != null) ShowSyncBanner(message, true, vnc: true);
                return;
            }
            if (o is not SshHostCardItem item || this.View is not Window owner) return;
            var scope = SshProfileSyncCoordinator.LocalOnly(SshSessionWindows.Root).Scope;
            var creds = new SshDeviceCredentials(SshSessionWindows.Root, scope, item.Profile);
            SshSessionWindows.Open(owner, item.Profile, creds, listing: true);
        });

        private RelayCommand? _cmdGoSysOptionsPage;
        public RelayCommand CmdGoSysOptionsPage
        {
            get
            {
                return _cmdGoSysOptionsPage ??= new RelayCommand((o) =>
                {
                    ShowSetting = true;
                    EditorViewModel = null;
                    IoC.Get<GeneralSettingViewModel>().AppStartAutomatically = SetSelfStartingHelper.IsSelfStart(Assert.APP_NAME);
                }, o => IsShownList);
            }
        }

        private RelayCommand? _cmdToggleCardView;
        public RelayCommand CmdToggleCardView => _cmdToggleCardView ??= new RelayCommand(_ =>
        {
            CurrentView = EnumServerViewStatus.Card;
        }, _ => CurrentView != EnumServerViewStatus.Card);

        private RelayCommand? _cmdToggleListView;
        public RelayCommand CmdToggleListView => _cmdToggleListView ??= new RelayCommand(_ =>
        {
            CurrentView = EnumServerViewStatus.List;
        }, _ => CurrentView != EnumServerViewStatus.List);

        private RelayCommand? _cmdToggleTreeView;
        public RelayCommand CmdToggleTreeView => _cmdToggleTreeView ??= new RelayCommand(_ =>
        {
            CurrentView = EnumServerViewStatus.Tree;
        }, _ => CurrentView != EnumServerViewStatus.Tree);

        private RelayCommand? _cmdReOrder;
        public RelayCommand CmdReOrder
        {
            get
            {
                return _cmdReOrder ??= new RelayCommand((o) =>
                {
                    SetServerOrderBy(o);
                    ActiveServerViewModel?.ApplySort();
                });
            }
        }

        #endregion CMD

        public void ShowMe(bool isForceActivate = false, EnumMainWindowPage? goPage = null)
        {
            if (this.View is not MainWindowView)
            {
                Execute.OnUIThreadSync(() =>
                {
                    IoC.Get<IWindowManager>().ShowWindow(this);
                });
                return;
            }
            if (this.View is not MainWindowView { IsClosing: false } window) return;

            if (goPage != null)
            {
                switch (goPage)
                {
                    case EnumMainWindowPage.CardView:
                        CurrentView = EnumServerViewStatus.Card;
                        ShowList(false);
                        break;
                    case EnumMainWindowPage.ListView:
                        CurrentView = EnumServerViewStatus.List;
                        ShowList(false);
                        break;
                    case EnumMainWindowPage.TreeView:
                        CurrentView = EnumServerViewStatus.Tree;
                        ShowList(false);
                        break;
                    case EnumMainWindowPage.SettingsGeneral:
                    case EnumMainWindowPage.SettingsData:
                    case EnumMainWindowPage.SettingsRunners:
                    case EnumMainWindowPage.SettingsLauncher:
                    case EnumMainWindowPage.SettingsTheme:
                        SettingViewModel.ShowPage((EnumMainWindowPage)goPage);
                        CmdGoSysOptionsPage?.Execute();
                        break;
                    default:
                        throw new ArgumentOutOfRangeException(nameof(goPage), goPage, null);
                }
            }

            Execute.OnUIThread(() =>
            {
                lock (window)
                {
                    if (window.WindowState == WindowState.Minimized)
                        window.WindowState = WindowState.Normal;
                    if (!window.IsVisible)
                    {
                        if (isForceActivate) HideMe();
                        window.Show();
                        window.ShowInTaskbar = true;
                    }
                    window.Topmost = true;
                    window.Activate();
                    window.Topmost = false;
                    window.Focus();
                }
            });
        }

        public void HideMe()
        {
            if (this.View is not MainWindowView { IsClosing: false } window) return;
            if (ConsoleWindow.HasConsole)
                ConsoleWindow.Hide();
            Execute.OnUIThread(() =>
            {
                window.ShowInTaskbar = false;
                window.Hide();
                window.Visibility = Visibility.Hidden;
                try
                {
                    System.Diagnostics.Process.GetCurrentProcess().MinWorkingSet = System.Diagnostics.Process.GetCurrentProcess().MinWorkingSet;
                }
                catch { }
            });
        }

        private RelayCommand? _cmdExit;
        public RelayCommand CmdExit => _cmdExit ??= new RelayCommand(_ => App.Close());

        #region MainFilter
        private bool _mainFilterIsFocused = false;
        public bool MainFilterIsFocused
        {
            get => _mainFilterIsFocused;
            set => SetAndNotifyIfChanged(ref _mainFilterIsFocused, value);
        }

        private int _mainFilterCaretIndex = 0;
        public int MainFilterCaretIndex
        {
            get => _mainFilterCaretIndex;
            set => SetAndNotifyIfChanged(ref _mainFilterCaretIndex, value);
        }

        private readonly UiDebounce _debounceDispatcher = new();
        private string _mainFilterString = "";
        public string MainFilterString
        {
            get => _mainFilterString;
            set
            {
                if (SetAndNotifyIfChanged(ref _mainFilterString, value))
                {
                    _debounceDispatcher.Debounce(IoC.Get<GlobalData>().VmItemList.Count > 100 ? 200 : 100, (obj) =>
                    {
                        if (_mainFilterString != MainFilterString) return;
                        ActiveServerViewModel?.CalcServerVisibleAndRefresh();
                        ApplySshFilter();
                        ApplyVncFilter();
                        ApplyScrcpyFilter();
                    });
                }
            }
        }

        public void SetMainFilterString(List<TagFilter>? tags, List<string>? keywords)
        {
            if (tags?.Count == 1 && tags.First().TagName is ServerPageViewModelBase.TAB_TAGS_LIST_NAME)
            {
                _mainFilterString = ServerPageViewModelBase.TAB_TAGS_LIST_NAME;
                RaisePropertyChanged(nameof(MainFilterString));
            }
            else
            {
                MainFilterString = TagAndKeywordEncodeHelper.EncodeKeyword(tags, keywords);
                MainFilterCaretIndex = MainFilterString?.Length ?? 0;
            }
        }
        #endregion
    }

    public sealed class ProtocolOptionItem : NotifyPropertyChangedBase
    {
        public string Name { get; }
        private bool _isSelected;
        public bool IsSelected { get => _isSelected; set => SetAndNotifyIfChanged(ref _isSelected, value); }
        public ProtocolOptionItem(string name, bool isSelected) { Name = name; _isSelected = isSelected; }
    }
}

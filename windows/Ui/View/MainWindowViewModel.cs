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
        About,
        SettingsGeneral,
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
    }

    public sealed class SshHostCardItem
    {
        internal SshProfileWire Profile { get; }
        public string DisplayName => string.IsNullOrWhiteSpace(Profile.Name) ? Profile.Host : Profile.Name;
        public string ProtocolSpecText => $"SSH · {Profile.Port}";
        public string EndpointText => $"{Profile.Username}@{Profile.Host}:{Profile.Port}";
        public IReadOnlyList<string> Tags => Profile.Tags;
        public bool HasTags => Profile.Tags.Count > 0;

        internal SshHostCardItem(SshProfileWire profile)
        {
            Profile = profile;
        }
    }

    public class MainWindowViewModel : MaskLayerContainerScreenBase
    {
        public DataSourceService SourceService { get; }
        public ConfigurationService ConfigurationService { get; }
        public SettingsPageViewModel SettingViewModel { get; } = IoC.Get<SettingsPageViewModel>();
        public AboutPageViewModel AboutViewModel { get; } = IoC.Get<AboutPageViewModel>();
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

        public bool IsReorderMode => (ActiveServerViewModel as ServerListPageViewModel)?.IsReorderMode == true;
        public bool CanReorder => CurrentView != EnumServerViewStatus.Tree && (IoC.TryGet<ServerListPageViewModel>()?.CanReorder == true);
        public string ReorderButtonText => IsReorderMode ? "✓ 完成" : "⇅ 排序";
        public string ServerCountBadgeText => $"{(IoC.TryGet<ServerListPageViewModel>()?.RealServerCount ?? _appData.VmItemList.Count) + SshHostCount} 台设备";
        public bool IsDarkTheme => IoC.TryGet<ThemeService>()?.IsDarkTheme ?? true;
        public string ThemeButtonText => IsDarkTheme ? "☀" : "☾";

        public void NotifyThemeStateChanged()
        {
            RaisePropertyChanged(nameof(IsDarkTheme));
            RaisePropertyChanged(nameof(ThemeButtonText));
        }

        private IReadOnlyList<SshProfileWire> _allSshHosts = Array.Empty<SshProfileWire>();
        public ObservableCollection<SshHostCardItem> FilteredSshHosts { get; } = new();

        private EnumProtocolFilter _protocolFilter = EnumProtocolFilter.Rdp;
        public EnumProtocolFilter ProtocolFilter
        {
            get => _protocolFilter;
            set
            {
                if (SetAndNotifyIfChanged(ref _protocolFilter, value))
                {
                    RaisePropertyChanged(nameof(IsFilterAll));
                    RaisePropertyChanged(nameof(IsFilterRdp));
                    RaisePropertyChanged(nameof(IsFilterSsh));
                    RaisePropertyChanged(nameof(ShowRdpSection));
                    RaisePropertyChanged(nameof(ShowSshSection));
                    RaisePropertyChanged(nameof(ShowSshEmptyState));
                }
            }
        }

        public bool IsFilterAll => ProtocolFilter == EnumProtocolFilter.All;
        public bool IsFilterRdp => ProtocolFilter == EnumProtocolFilter.Rdp;
        public bool IsFilterSsh => ProtocolFilter == EnumProtocolFilter.Ssh;
        public int RdpHostCount => IoC.TryGet<ServerListPageViewModel>()?.RealServerCount ?? _appData.VmItemList.Count;
        public string RdpFilterLabel => RdpHostCount > 0 ? $"RDP ({RdpHostCount})" : "RDP";
        public int SshHostCount => _allSshHosts.Count;
        public string SshFilterLabel => SshHostCount > 0 ? $"SSH ({SshHostCount})" : "SSH";
        public bool HasSshHosts => FilteredSshHosts.Count > 0;
        public bool ShowRdpSection => ProtocolFilter != EnumProtocolFilter.Ssh;
        public bool ShowSshSection => ProtocolFilter == EnumProtocolFilter.Ssh;
        public bool ShowSshEmptyState => ProtocolFilter == EnumProtocolFilter.Ssh && !HasSshHosts;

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
            });
        }

        public void NotifyReorderStateChanged()
        {
            RaisePropertyChanged(nameof(IsReorderMode));
            RaisePropertyChanged(nameof(CanReorder));
            RaisePropertyChanged(nameof(ReorderButtonText));
            RaisePropertyChanged(nameof(ServerCountBadgeText));
            RaisePropertyChanged(nameof(RdpFilterLabel));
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
                    RaisePropertyChanged(nameof(WebDavSyncButtonText));
                }
            }
        }

        public string WebDavSyncButtonText => IsWebDavSyncing ? "同步中…" : "☁ WebDAV";
        public bool IsWebDavConfigured => ConfigurationService.WebDav.IsConfigured;
        public string WebDavStatusSummary => string.IsNullOrWhiteSpace(ConfigurationService.WebDav.LastSyncSummary)
            ? (IsWebDavConfigured ? $"已连接：{ConfigurationService.WebDav.Url}" : "尚未配置 WebDAV 服务器")
            : ConfigurationService.WebDav.LastSyncSummary;

        public string WebDavFileSummary => ConfigurationService.WebDav.IncludePasswords
            ? "含明文密码 · 上传前需确认"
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

        private string _syncBannerText = string.Empty;
        public string SyncBannerText
        {
            get => _syncBannerText;
            set
            {
                if (SetAndNotifyIfChanged(ref _syncBannerText, value))
                {
                    RaisePropertyChanged(nameof(HasSyncBanner));
                }
            }
        }

        public bool HasSyncBanner => !string.IsNullOrWhiteSpace(_syncBannerText);

        private bool _isSyncBannerError = false;
        public bool IsSyncBannerError
        {
            get => _isSyncBannerError;
            set => SetAndNotifyIfChanged(ref _isSyncBannerError, value);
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
            try
            {
                var target = ConfigurationService.WebDav;
                var url = WebDavSyncService.NormalizeCollectionUrl(target.Url);
                var user = target.UserName;
                bool includePw = target.IncludePasswords;
                if (includePw && direction != SyncDirection.Download)
                {
                    var consent = System.Windows.MessageBox.Show(
                        $"将以 {user} 把 RDP 与 SSH 登录密码以明文写入 WebDAV 同步文件。\n\n{url}rdpsync_devices.json\n{url}rdpsync_ssh_devices.json\n\n有权读取文件或备份的人均可看到这些密码。继续上传吗？",
                        "确认上传明文密码", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
                    if (consent != MessageBoxResult.Yes || target.UserName != user ||
                        WebDavSyncService.NormalizeCollectionUrl(target.Url) != url || !target.IncludePasswords)
                        return null;
                }
                var result = await _webDavManager.ExecuteSyncAsync(
                    direction, includePw, target, _appData, SourceService);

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
                            sshNote = $" · SSH {sshRes.Hosts} 台（含 {sshRes.Passwords} 个密码）";
                        }
                        else
                        {
                            var mergedSsh = await Task.Run(() => sshCoord.ReconcileAsync(default, expectedSsh, sshMode));
                            sshNote = $" · SSH {mergedSsh.Count} 台";
                        }
                    }
                }
                catch (SshProfileMergeConflict) when (direction == SyncDirection.Download) { sshNote = " · 云端尚无 SSH 列表"; }
                catch (Exception sshEx) { sshNote = $" · SSH 同步提示：{sshEx.Message}"; }

                RefreshSshHosts();
                RaisePropertyChanged(nameof(WebDavStatusSummary));
                NotifyReorderStateChanged();
                ShowSyncBanner(result.Message + sshNote, isError: false);
                return result;
            }
            catch (Exception ex)
            {
                ShowSyncBanner(ex.Message, isError: true);
                return null;
            }
            finally
            {
                IsWebDavSyncing = false;
            }
        }

        public void ShowSyncBanner(string text, bool isError)
        {
            Execute.OnUIThread(() =>
            {
                IsSyncBannerError = isError;
                SyncBannerText = text;
            });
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

            GlobalEventHelper.OnRequestGoToServerDuplicatePage += async void (server, isInAnimationShow) =>
            {
                try
                {
                    var source = SourceService.LocalDataSource ?? await DataSourceSelectorViewModel.SelectDataSourceAsync();
                    if (source == null) return;
                    if (source.IsWritable)
                    {
                        EditorViewModel = ServerEditorPageViewModel.Duplicate(_appData, source, server);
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

            GlobalEventHelper.OnRequestGoToServerEditPage += (serverToEdit, isInAnimationShow) =>
            {
                var server = _appData.VmItemList.FirstOrDefault(x => x.Id == serverToEdit.Id && x.DataSource == serverToEdit.DataSource)?.Server;
                if (server is not { DataSource: { IsWritable: true } })
                {
                    MessageBoxHelper.ErrorAlert("Can not edit server since it is not writable.");
                }
                else
                {
                    EditorViewModel = ServerEditorPageViewModel.Edit(_appData, server);
                    ShowMe();
                }
            };

            GlobalEventHelper.OnRequestGoToServerMultipleEditPage += (servers, isInAnimationShow) =>
            {
                var serverBases = servers.Where(x => x.DataSource is { IsWritable: true, Status: EnumDatabaseStatus.OK }).ToArray();
                EditorViewModel = null;
                EditorViewModel = serverBases.Length switch
                {
                    > 1 => ServerEditorPageViewModel.BuckEdit(_appData, serverBases),
                    1 => ServerEditorPageViewModel.Edit(_appData, serverBases.First()),
                    _ => EditorViewModel
                };
                if (EditorViewModel == null)
                {
                    MessageBoxHelper.ErrorAlert("Can not edit multiple servers since they are all not writable.");
                    return;
                }
                ShowMe();
            };

            RefreshSshHosts();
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
            if (IsFilterSsh) { OpenSshEditorDialog(null); return; }
            ShowList(false);
            var tags = ActiveServerViewModel?.TagFilters?.Where(x => x.IsIncluded).Select(x => x.TagName).ToList() ?? new List<string>();
            GlobalEventHelper.OnGoToServerAddPage?.Invoke(tags, SourceService.LocalDataSource);
        });

        private bool _isSshDialogOpen;
        public bool IsSshDialogOpen
        {
            get => _isSshDialogOpen;
            set { if (SetAndNotifyIfChanged(ref _isSshDialogOpen, value) && !value) { SshEditPassword = string.Empty; SshDialogError = string.Empty; } }
        }
        private string? _sshEditId;
        public bool IsSshEditExisting => !string.IsNullOrEmpty(_sshEditId);
        public string SshDialogTitle => IsSshEditExisting ? "编辑 SSH 主机" : "新建 SSH 主机";
        public string SshPasswordHint => IsSshEditExisting ? "登录密码（留空沿用已保存凭据）" : "登录密码（选填，本机加密保存）";
        private string _sshEditName = string.Empty;
        public string SshEditName { get => _sshEditName; set => SetAndNotifyIfChanged(ref _sshEditName, value); }
        private string _sshEditHost = string.Empty;
        public string SshEditHost { get => _sshEditHost; set => SetAndNotifyIfChanged(ref _sshEditHost, value); }
        private string _sshEditPort = "22";
        public string SshEditPort { get => _sshEditPort; set => SetAndNotifyIfChanged(ref _sshEditPort, value); }
        private string _sshEditUsername = string.Empty;
        public string SshEditUsername { get => _sshEditUsername; set => SetAndNotifyIfChanged(ref _sshEditUsername, value); }
        private string _sshEditPassword = string.Empty;
        public string SshEditPassword { get => _sshEditPassword; set => SetAndNotifyIfChanged(ref _sshEditPassword, value); }
        private string _sshDialogError = string.Empty;
        public string SshDialogError { get => _sshDialogError; set { if (SetAndNotifyIfChanged(ref _sshDialogError, value)) RaisePropertyChanged(nameof(HasSshDialogError)); } }
        public bool HasSshDialogError => !string.IsNullOrWhiteSpace(_sshDialogError);

        public void OpenSshEditorDialog(SshHostCardItem? item)
        {
            var row = item?.Profile;
            _sshEditId = row?.Id;
            SshEditName = row?.Name ?? string.Empty;
            SshEditHost = row?.Host ?? string.Empty;
            SshEditPort = (row?.Port ?? 22).ToString(System.Globalization.CultureInfo.InvariantCulture);
            SshEditUsername = row?.Username ?? string.Empty;
            SshEditPassword = string.Empty;
            SshDialogError = string.Empty;
            RaisePropertyChanged(nameof(IsSshEditExisting));
            RaisePropertyChanged(nameof(SshDialogTitle));
            RaisePropertyChanged(nameof(SshPasswordHint));
            IsSshDialogOpen = true;
        }

        private void SaveSshHostDialog()
        {
            try
            {
                var name = (SshEditName ?? string.Empty).Trim();
                var host = (SshEditHost ?? string.Empty).Trim();
                var user = (SshEditUsername ?? string.Empty).Trim();
                if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(host) || string.IsNullOrWhiteSpace(user)) { SshDialogError = "请填写主机名称、地址和用户名。"; return; }
                if (!int.TryParse((SshEditPort ?? "22").Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var port) || port is < 1 or > 65535) { SshDialogError = "端口必须为 1–65535 之间的整数。"; return; }
                var endpoint = SshEndpoint.Parse(host, port);
                var pw = SshEditPassword ?? string.Empty;
                if (System.Text.Encoding.UTF8.GetByteCount(pw) > 4096) { SshDialogError = "登录密码不能超过 4096 字节。"; return; }
                var store = SshProfileSyncCoordinator.LocalOnly(SshSessionWindows.Root);
                var existing = store.ReadLocalMetadata();
                var prev = string.IsNullOrEmpty(_sshEditId) ? null : existing.FirstOrDefault(x => x.Id == _sshEditId);
                var id = prev?.Id ?? Guid.NewGuid().ToString("D");
                var row = new SshProfileWire(id, name, prev?.Host ?? endpoint.Host, prev?.Port ?? port, prev?.Username ?? user,
                    prev?.Group ?? string.Empty, prev?.Tags ?? Array.Empty<string>(), prev?.Icon ?? "terminal", prev?.Color ?? "teal",
                    prev?.SortOrder ?? (existing.Count == 0 ? 0 : Math.Min(existing.Max(x => x.SortOrder) + 1, 1000000)));
                var next = prev == null ? existing.Append(row).ToArray() : existing.Select(x => x.Id == row.Id ? row : x).ToArray();
                store.ReplaceLocalMetadata(next, existing, id, string.IsNullOrEmpty(pw) ? null : pw);
                IsSshDialogOpen = false;
                RefreshSshHosts();
                ShowSyncBanner($"已保存 SSH 主机：{name}", isError: false);
            }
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
            if (CurrentView == EnumServerViewStatus.Tree)
                CurrentView = EnumServerViewStatus.Card;
            var listVm = IoC.TryGet<ServerListPageViewModel>();
            if (listVm != null)
            {
                listVm.IsReorderMode = !listVm.IsReorderMode;
                NotifyReorderStateChanged();
            }
        });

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
            SyncBannerText = string.Empty;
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

        private RelayCommand? _cmdGoAboutPage;
        public RelayCommand CmdGoAboutPage
        {
            get
            {
                return _cmdGoAboutPage ??= new RelayCommand((o) =>
                {
                    MaskLayerController.ShowWindowWithMask(AboutViewModel, this);
                });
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
                    case EnumMainWindowPage.About:
                        CmdGoAboutPage?.Execute();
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
                System.Diagnostics.Process.GetCurrentProcess().MinWorkingSet = System.Diagnostics.Process.GetCurrentProcess().MinWorkingSet;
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
}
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
using Shawn.Utils;
using Shawn.Utils.Wpf;
using Stylet;
using System;
using System.Collections.Generic;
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
                Execute.OnUIThread(() =>
                {
                    if (this.View is MainWindowView v)
                        v.PopupMenu.IsOpen = false;
                });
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
        public string ServerCountBadgeText => $"{IoC.TryGet<ServerListPageViewModel>()?.RealServerCount ?? _appData.VmItemList.Count} 台设备";
        public bool IsDarkTheme => IoC.TryGet<ThemeService>()?.IsDarkTheme ?? true;
        public string ThemeButtonText => IsDarkTheme ? "☀" : "☾";

        public void NotifyReorderStateChanged()
        {
            RaisePropertyChanged(nameof(IsReorderMode));
            RaisePropertyChanged(nameof(CanReorder));
            RaisePropertyChanged(nameof(ReorderButtonText));
            RaisePropertyChanged(nameof(ServerCountBadgeText));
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

        public bool WebDavIncludePasswords
        {
            get => ConfigurationService.WebDav.IncludePasswords;
            set
            {
                if (ConfigurationService.WebDav.IncludePasswords != value)
                {
                    ConfigurationService.WebDav.IncludePasswords = value;
                    ConfigurationService.Save();
                    RaisePropertyChanged();
                }
            }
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
            set => SetAndNotifyIfChanged(ref _isWebDavDialogOpen, value);
        }

        private string _webDavEditUrl = string.Empty;
        public string WebDavEditUrl
        {
            get => _webDavEditUrl;
            set => SetAndNotifyIfChanged(ref _webDavEditUrl, value);
        }

        private string _webDavEditUserName = string.Empty;
        public string WebDavEditUserName
        {
            get => _webDavEditUserName;
            set => SetAndNotifyIfChanged(ref _webDavEditUserName, value);
        }

        private string _webDavEditPassword = string.Empty;
        public string WebDavEditPassword
        {
            get => _webDavEditPassword;
            set => SetAndNotifyIfChanged(ref _webDavEditPassword, value);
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
            var cfg = ConfigurationService.WebDav;
            WebDavEditUrl = cfg.Url;
            WebDavEditUserName = cfg.UserName;
            WebDavEditPassword = cfg.GetPlainPassword(out var unavailable);
            WebDavDialogMessage = unavailable && !string.IsNullOrEmpty(cfg.EncryptedPassword)
                ? "当前 Windows 账户无法解密旧的 WebDAV 密码，请重新输入并保存。"
                : string.Empty;
            IsWebDavDialogError = unavailable && !string.IsNullOrEmpty(cfg.EncryptedPassword);
            IsWebDavDialogOpen = true;
        }

        public async Task<bool> TestWebDavSettingsAsync(string url, string username, string password)
        {
            IsWebDavTesting = true;
            WebDavDialogMessage = string.Empty;
            try
            {
                var svc = new WebDavSyncService();
                var msg = await svc.TestConnectionAsync(url, username, password);
                IsWebDavDialogError = false;
                WebDavDialogMessage = msg;
                return true;
            }
            catch (Exception ex)
            {
                IsWebDavDialogError = true;
                WebDavDialogMessage = ex.Message;
                return false;
            }
            finally
            {
                IsWebDavTesting = false;
            }
        }

        public void SaveWebDavSettings(string url, string username, string password, bool? includePasswords = null)
        {
            var cfg = ConfigurationService.WebDav;
            cfg.Url = (url ?? string.Empty).Trim();
            cfg.UserName = (username ?? string.Empty).Trim();
            cfg.SetPlainPassword(password ?? string.Empty);
            if (includePasswords.HasValue)
                cfg.IncludePasswords = includePasswords.Value;
            ConfigurationService.Save();

            RaisePropertyChanged(nameof(IsWebDavConfigured));
            RaisePropertyChanged(nameof(WebDavStatusSummary));
            RaisePropertyChanged(nameof(WebDavIncludePasswords));
            IsWebDavDialogOpen = false;
            ShowSyncBanner("WebDAV 设置已加密保存至本机。", isError: false);
        }

        public async Task<DeviceSyncResult?> RunWebDavSyncAsync(SyncDirection direction, bool? includePasswordsOverride = null)
        {
            IsWebDavMenuOpen = false;
            if (!ConfigurationService.WebDav.IsConfigured)
            {
                OpenWebDavDialog();
                IsWebDavDialogError = true;
                WebDavDialogMessage = "请先填写 WebDAV 地址、用户名与密码后再同步。";
                return null;
            }

            if (IsWebDavSyncing) return null;
            IsWebDavSyncing = true;
            try
            {
                bool includePw = includePasswordsOverride ?? ConfigurationService.WebDav.IncludePasswords;
                var result = await _webDavManager.ExecuteSyncAsync(
                    direction,
                    includePw,
                    ConfigurationService.WebDav,
                    _appData,
                    SourceService);

                RaisePropertyChanged(nameof(WebDavStatusSummary));
                NotifyReorderStateChanged();
                ShowSyncBanner(result.Message, isError: false);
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
            CurrentView = IoC.Get<ConfigurationService>().General.ServerViewStatus;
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
            var tags = ActiveServerViewModel?.TagFilters?.Where(x => x.IsIncluded).Select(x => x.TagName).ToList() ?? new List<string>();
            GlobalEventHelper.OnGoToServerAddPage?.Invoke(tags, SourceService.LocalDataSource);
        });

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
                RaisePropertyChanged(nameof(IsDarkTheme));
                RaisePropertyChanged(nameof(ThemeButtonText));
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
        public RelayCommand CmdSaveWebDav => _cmdSaveWebDav ??= new RelayCommand(_ =>
        {
            if (string.IsNullOrWhiteSpace(WebDavEditUrl) || string.IsNullOrWhiteSpace(WebDavEditUserName) || string.IsNullOrEmpty(WebDavEditPassword))
            {
                IsWebDavDialogError = true;
                WebDavDialogMessage = "请完整填写 WebDAV 目录地址、用户名与密码。";
                return;
            }
            SaveWebDavSettings(WebDavEditUrl, WebDavEditUserName, WebDavEditPassword);
        });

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
                    if (this.View is MainWindowView v)
                        v.PopupMenu.IsOpen = false;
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
                    if (this.View is MainWindowView v)
                        v.PopupMenu.IsOpen = false;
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
                    if (this.View is MainWindowView v)
                        v.PopupMenu.IsOpen = false;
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
            if (ConsoleManager.HasConsole)
                ConsoleManager.Hide();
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

        private readonly DebounceDispatcher _debounceDispatcher = new();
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
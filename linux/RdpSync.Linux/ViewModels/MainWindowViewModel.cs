// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using RdpSync.Linux.Core.Rdp;
using RdpSync.Linux.Core.Scrcpy;
using RdpSync.Linux.Core.Security;
using RdpSync.Linux.Core.Ssh;
using RdpSync.Linux.Core.Sync;
using RdpSync.Linux.Core.Vnc;
using RdpSync.Linux.Services;

namespace RdpSync.Linux.ViewModels;

public sealed class MainWindowViewModel : ObservableObject
{
    private IReadOnlyList<RdpDeviceProfile> _rdpProfiles = Array.Empty<RdpDeviceProfile>();
    private IReadOnlyList<SshProfileWire> _sshProfiles = Array.Empty<SshProfileWire>();
    private VncState _vncState = new();
    private IReadOnlyList<ScrcpyProfile> _scrcpyProfiles = Array.Empty<ScrcpyProfile>();

    private ProtocolTabKind _selectedTab = ProtocolTabKind.Rdp;
    private string _searchQuery = string.Empty;
    private bool _isReorderMode;
    private bool _isSettingsPageOpen;
    private bool _isWebDavMenuOpen;
    private bool _isWebDavSyncing;

    private string _bannerMessage = string.Empty;
    private bool _isBannerError;
    private bool _isBannerVisible;

    private int _cardGridColumns = 4;
    private bool _isNarrowLayout;

    private WebDavDialogViewModel? _webDavDialog;
    private RdpEditorViewModel? _rdpEditor;
    private SshEditorViewModel? _sshEditor;
    private VncEditorViewModel? _vncEditor;
    private ScrcpyEditorViewModel? _scrcpyEditor;
    private WirelessPairDialogViewModel? _wirelessPairDialog;
    private ConfirmDialogViewModel? _confirmDialog;

    public RdpSyncWorkspace Workspace { get; }
    public LanguageService Lang { get; } = new();
    public Action<string>? ThemeApplyCallback { get; set; }

    public ObservableCollection<DeviceCardViewModel> VisibleCards { get; } = new();

    public IReadOnlyList<string> ThemeOptions { get; } = ["深色主题 (Dark · 默认)", "浅色主题 (Light)"];
    public IReadOnlyList<string> LanguageOptions { get; } = ["简体中文 (zh-CN)", "繁體中文 (zh-TW)", "English (en-US)"];
    public IReadOnlyList<string> CloseBehaviorOptions { get; } = ["退出程序", "最小化到系统托盘"];

    public ProtocolTabKind SelectedTab
    {
        get => _selectedTab;
        set
        {
            if (SetProperty(ref _selectedTab, value))
            {
                IsReorderMode = false;
                IsWebDavMenuOpen = false;
                RaiseTabFlags();
                RebuildVisibleCards();
            }
        }
    }

    public bool IsRdpTab => _selectedTab == ProtocolTabKind.Rdp;
    public bool IsSshTab => _selectedTab == ProtocolTabKind.Ssh;
    public bool IsVncTab => _selectedTab == ProtocolTabKind.Vnc;
    public bool IsScrcpyTab => _selectedTab == ProtocolTabKind.Scrcpy;

    public string RdpTabLabel => $"RDP ({_rdpProfiles.Count})";
    public string SshTabLabel => $"SSH ({_sshProfiles.Count})";
    public string VncTabLabel => $"VNC ({_vncState.Profiles.Count})";
    public string ScrcpyTabLabel => $"{Lang.PhoneTabTitle} ({_scrcpyProfiles.Count})";

    public int TotalDeviceCount => _rdpProfiles.Count + _sshProfiles.Count + _vncState.Profiles.Count + _scrcpyProfiles.Count;
    public string DeviceCountBadgeText => Lang.FormatDeviceCount(TotalDeviceCount);

    public string SearchQuery
    {
        get => _searchQuery;
        set
        {
            if (SetProperty(ref _searchQuery, value))
            {
                RaisePropertyChanged(nameof(HasSearchQuery));
                RebuildVisibleCards();
            }
        }
    }

    public bool HasSearchQuery => !string.IsNullOrEmpty(_searchQuery);

    public bool IsReorderMode
    {
        get => _isReorderMode;
        set
        {
            if (SetProperty(ref _isReorderMode, value))
            {
                UpdateCardReorderFlags();
            }
        }
    }

    public bool CanEnterReorderMode => VisibleCards.Count >= 2 && !_isWebDavSyncing;

    public bool IsSettingsPageOpen
    {
        get => _isSettingsPageOpen;
        set
        {
            if (SetProperty(ref _isSettingsPageOpen, value))
            {
                IsWebDavMenuOpen = false;
                RaisePropertyChanged(nameof(IsMainViewVisible));
            }
        }
    }

    public bool IsMainViewVisible => !_isSettingsPageOpen;

    public bool IsWebDavMenuOpen
    {
        get => _isWebDavMenuOpen;
        set => SetProperty(ref _isWebDavMenuOpen, value);
    }

    public bool IsWebDavSyncing
    {
        get => _isWebDavSyncing;
        set
        {
            if (SetProperty(ref _isWebDavSyncing, value))
            {
                RaisePropertyChanged(nameof(CanEnterReorderMode));
            }
        }
    }

    public string BannerMessage
    {
        get => _bannerMessage;
        set => SetProperty(ref _bannerMessage, value);
    }

    public bool IsBannerError
    {
        get => _isBannerError;
        set
        {
            if (SetProperty(ref _isBannerError, value))
                RaisePropertyChanged(nameof(IsBannerInfo));
        }
    }

    public bool IsBannerInfo => !_isBannerError;

    public bool IsBannerVisible
    {
        get => _isBannerVisible;
        set => SetProperty(ref _isBannerVisible, value);
    }

    public int CardGridColumns
    {
        get => _cardGridColumns;
        set => SetProperty(ref _cardGridColumns, Math.Clamp(value, 1, 4));
    }

    public bool IsNarrowLayout
    {
        get => _isNarrowLayout;
        set
        {
            if (SetProperty(ref _isNarrowLayout, value))
                RaisePropertyChanged(nameof(IsWideLayout));
        }
    }

    public bool IsWideLayout => !_isNarrowLayout;

    public bool ShowEmptyState => VisibleCards.Count == 0;

    public string EmptyStateTitle => _selectedTab switch
    {
        ProtocolTabKind.Rdp => string.IsNullOrWhiteSpace(_searchQuery) ? "尚无 RDP 远程桌面设备" : "未找到匹配的 RDP 设备",
        ProtocolTabKind.Ssh => string.IsNullOrWhiteSpace(_searchQuery) ? "尚无 SSH 主机" : "未找到匹配的 SSH 主机",
        ProtocolTabKind.Vnc => string.IsNullOrWhiteSpace(_searchQuery) ? "尚无 VNC 远程屏幕设备" : "未找到匹配的 VNC 设备",
        ProtocolTabKind.Scrcpy => string.IsNullOrWhiteSpace(_searchQuery) ? "尚无远程手机 (Scrcpy) 设备" : "未找到匹配的远程手机",
        _ => "暂无设备",
    };

    public string EmptyStateSubtitle => string.IsNullOrWhiteSpace(_searchQuery)
        ? "点击右上角“+ 新建”添加本机卡片，或点击“☁ WebDAV”与 Windows / Android 端一键同步全部 4 类协议配置。"
        : "请尝试更换关键词，或清空搜索框查看当前协议下的全部设备。";

    public string ThemeQuickToggleGlyph => IsLightTheme ? "☾" : "☀";
    public string ThemeQuickToggleTooltip => IsLightTheme ? "切换到深色主题" : "切换到浅色主题";

    public bool IsLightTheme => ThemeService.IsLightTheme(Workspace.ConfigService.Current.ThemeName);

    // Settings bindings
    public int SelectedThemeIndex
    {
        get => IsLightTheme ? 1 : 0;
        set
        {
            var nextName = value == 1 ? ThemeService.LightThemeName : ThemeService.DarkThemeName;
            if (!string.Equals(Workspace.ConfigService.Current.ThemeName, nextName, StringComparison.OrdinalIgnoreCase))
            {
                Workspace.ConfigService.Current.ThemeName = nextName;
                Workspace.ConfigService.Save();
                ThemeApplyCallback?.Invoke(nextName);
                RaisePropertyChanged();
                RaisePropertyChanged(nameof(IsLightTheme));
                RaisePropertyChanged(nameof(ThemeQuickToggleGlyph));
                RaisePropertyChanged(nameof(ThemeQuickToggleTooltip));
            }
        }
    }

    public int SelectedLanguageIndex
    {
        get => Workspace.ConfigService.Current.Language switch
        {
            "zh-TW" => 1,
            "en-US" => 2,
            _ => 0,
        };
        set
        {
            var code = value switch
            {
                1 => "zh-TW",
                2 => "en-US",
                _ => "zh-CN",
            };
            if (!string.Equals(Workspace.ConfigService.Current.Language, code, StringComparison.Ordinal))
            {
                Workspace.ConfigService.Current.Language = code;
                Workspace.ConfigService.Save();
                Lang.SetLanguage(code);
                RaisePropertyChanged();
                RaisePropertyChanged(nameof(DeviceCountBadgeText));
                RaisePropertyChanged(nameof(ScrcpyTabLabel));
            }
        }
    }

    public bool IsAutostartEnabled
    {
        get => Workspace.Autostart.IsEnabled();
        set
        {
            try
            {
                Workspace.Autostart.SetEnabled(value);
                RaisePropertyChanged();
                ShowBanner(value
                    ? $"已启用开机自启：{Workspace.Autostart.DesktopFilePath}"
                    : "已关闭开机自动启动。", isError: false);
            }
            catch (Exception ex)
            {
                ShowBanner($"更新开机自启失败：{ex.Message}", isError: true);
            }
        }
    }

    public int CloseButtonBehaviorIndex
    {
        get => Math.Clamp(Workspace.ConfigService.Current.CloseButtonBehavior, 0, 1);
        set
        {
            var clamped = Math.Clamp(value, 0, 1);
            if (Workspace.ConfigService.Current.CloseButtonBehavior != clamped)
            {
                Workspace.ConfigService.Current.CloseButtonBehavior = clamped;
                Workspace.ConfigService.Save();
                RaisePropertyChanged();
            }
        }
    }

    public bool ConfirmBeforeClosingSession
    {
        get => Workspace.ConfigService.Current.ConfirmBeforeClosingSession;
        set
        {
            if (Workspace.ConfigService.Current.ConfirmBeforeClosingSession != value)
            {
                Workspace.ConfigService.Current.ConfirmBeforeClosingSession = value;
                Workspace.ConfigService.Save();
                RaisePropertyChanged();
            }
        }
    }

    public bool CopyPortWhenCopyAddress
    {
        get => Workspace.ConfigService.Current.CopyPortWhenCopyAddress;
        set
        {
            if (Workspace.ConfigService.Current.CopyPortWhenCopyAddress != value)
            {
                Workspace.ConfigService.Current.CopyPortWhenCopyAddress = value;
                Workspace.ConfigService.Save();
                RaisePropertyChanged();
            }
        }
    }

    public bool ShowSessionIconInSessionWindow
    {
        get => Workspace.ConfigService.Current.ShowSessionIconInSessionWindow;
        set
        {
            if (Workspace.ConfigService.Current.ShowSessionIconInSessionWindow != value)
            {
                Workspace.ConfigService.Current.ShowSessionIconInSessionWindow = value;
                Workspace.ConfigService.Save();
                RaisePropertyChanged();
            }
        }
    }

    public bool ReleaseFocusOnMouseLeaveRdp
    {
        get => Workspace.ConfigService.Current.ReleaseFocusOnMouseLeaveRdp;
        set
        {
            if (Workspace.ConfigService.Current.ReleaseFocusOnMouseLeaveRdp != value)
            {
                Workspace.ConfigService.Current.ReleaseFocusOnMouseLeaveRdp = value;
                Workspace.ConfigService.Save();
                RaisePropertyChanged();
            }
        }
    }

    public string SecretBackendDescription => Workspace.Protector.ActiveBackend == SecretBackendKind.LibSecretKeyring
        ? "Freedesktop Secret Service (libsecret-1 桌面密钥环 + AES-256-GCM)"
        : "用户独占 0600 主密钥 + HKDF-SHA256 + AES-256-GCM 认证加密";

    public string ConfigDirectoryText => Workspace.Paths.ConfigDir;
    public string DataDirectoryText => Workspace.Paths.DataDir;
    public string LogFilePathText => Workspace.Paths.DiagnosticLogFile;
    public string WebDavSummaryText => string.IsNullOrWhiteSpace(Workspace.ConfigService.Current.WebDav.LastSyncSummary)
        ? (Workspace.ConfigService.Current.WebDav.IsConfigured(Workspace.Protector)
            ? $"已配置：{Workspace.ConfigService.Current.WebDav.Url}"
            : "尚未配置 WebDAV 云同步")
        : Workspace.ConfigService.Current.WebDav.LastSyncSummary;

    // Modals
    public WebDavDialogViewModel? WebDavDialog
    {
        get => _webDavDialog;
        private set { if (SetProperty(ref _webDavDialog, value)) RaiseModalFlags(); }
    }

    public RdpEditorViewModel? RdpEditor
    {
        get => _rdpEditor;
        private set { if (SetProperty(ref _rdpEditor, value)) RaiseModalFlags(); }
    }

    public SshEditorViewModel? SshEditor
    {
        get => _sshEditor;
        private set { if (SetProperty(ref _sshEditor, value)) RaiseModalFlags(); }
    }

    public VncEditorViewModel? VncEditor
    {
        get => _vncEditor;
        private set { if (SetProperty(ref _vncEditor, value)) RaiseModalFlags(); }
    }

    public ScrcpyEditorViewModel? ScrcpyEditor
    {
        get => _scrcpyEditor;
        private set { if (SetProperty(ref _scrcpyEditor, value)) RaiseModalFlags(); }
    }

    public WirelessPairDialogViewModel? WirelessPairDialog
    {
        get => _wirelessPairDialog;
        private set { if (SetProperty(ref _wirelessPairDialog, value)) RaiseModalFlags(); }
    }

    public ConfirmDialogViewModel? ConfirmDialog
    {
        get => _confirmDialog;
        private set { if (SetProperty(ref _confirmDialog, value)) RaiseModalFlags(); }
    }

    public bool IsWebDavModalOpen => WebDavDialog != null;
    public bool IsRdpModalOpen => RdpEditor != null;
    public bool IsSshModalOpen => SshEditor != null;
    public bool IsVncModalOpen => VncEditor != null;
    public bool IsScrcpyModalOpen => ScrcpyEditor != null;
    public bool IsWirelessModalOpen => WirelessPairDialog != null;
    public bool IsConfirmModalOpen => ConfirmDialog != null;

    // Commands
    public RelayCommand SelectRdpTabCommand { get; }
    public RelayCommand SelectSshTabCommand { get; }
    public RelayCommand SelectVncTabCommand { get; }
    public RelayCommand SelectScrcpyTabCommand { get; }

    public RelayCommand ClearSearchCommand { get; }
    public RelayCommand ToggleReorderCommand { get; }
    public RelayCommand FinishReorderCommand { get; }
    public RelayCommand ToggleWebDavMenuCommand { get; }
    public RelayCommand OpenWebDavDialogCommand { get; }
    public AsyncRelayCommand WebDavPullCommand { get; }
    public AsyncRelayCommand WebDavMergeCommand { get; }
    public AsyncRelayCommand WebDavPushCommand { get; }

    public RelayCommand CreateNewDeviceCommand { get; }
    public RelayCommand ToggleThemeQuickCommand { get; }
    public RelayCommand OpenSettingsCommand { get; }
    public RelayCommand CloseSettingsCommand { get; }
    public RelayCommand DismissBannerCommand { get; }

    public RelayCommand EditCardCommand { get; }
    public RelayCommand DeleteCardCommand { get; }
    public RelayCommand ConnectCardCommand { get; }
    public RelayCommand OpenCardFilesCommand { get; }
    public RelayCommand PinCardTopCommand { get; }
    public RelayCommand MoveCardPrevCommand { get; }
    public RelayCommand MoveCardNextCommand { get; }

    public RelayCommand OpenWirelessPairCommand { get; }
    public RelayCommand ScanUsbDevicesCommand { get; }

    public RelayCommand ConfirmDialogAcceptCommand { get; }
    public RelayCommand ConfirmDialogCancelCommand { get; }

    public RelayCommand OpenDataDirectoryCommand { get; }
    public RelayCommand LocateLogFileCommand { get; }

    public MainWindowViewModel(RdpSyncWorkspace workspace)
    {
        Workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
        Lang.SetLanguage(workspace.ConfigService.Current.Language);

        SelectRdpTabCommand = new RelayCommand(_ => SelectedTab = ProtocolTabKind.Rdp);
        SelectSshTabCommand = new RelayCommand(_ => SelectedTab = ProtocolTabKind.Ssh);
        SelectVncTabCommand = new RelayCommand(_ => SelectedTab = ProtocolTabKind.Vnc);
        SelectScrcpyTabCommand = new RelayCommand(_ => SelectedTab = ProtocolTabKind.Scrcpy);

        ClearSearchCommand = new RelayCommand(_ => SearchQuery = string.Empty);
        ToggleReorderCommand = new RelayCommand(_ =>
        {
            if (IsReorderMode) IsReorderMode = false;
            else if (CanEnterReorderMode) IsReorderMode = true;
        });
        FinishReorderCommand = new RelayCommand(_ => IsReorderMode = false);

        ToggleWebDavMenuCommand = new RelayCommand(_ => IsWebDavMenuOpen = !IsWebDavMenuOpen);
        OpenWebDavDialogCommand = new RelayCommand(_ => OpenWebDavModal());
        WebDavPullCommand = new AsyncRelayCommand(_ => TriggerWebDavSyncFromUiAsync(SyncDirection.Download));
        WebDavMergeCommand = new AsyncRelayCommand(_ => TriggerWebDavSyncFromUiAsync(SyncDirection.Merge));
        WebDavPushCommand = new AsyncRelayCommand(_ => TriggerWebDavSyncFromUiAsync(SyncDirection.Upload));

        CreateNewDeviceCommand = new RelayCommand(_ => OpenCreateModalForActiveTab());
        ToggleThemeQuickCommand = new RelayCommand(_ => SelectedThemeIndex = IsLightTheme ? 0 : 1);
        OpenSettingsCommand = new RelayCommand(_ => IsSettingsPageOpen = true);
        CloseSettingsCommand = new RelayCommand(_ => IsSettingsPageOpen = false);
        DismissBannerCommand = new RelayCommand(_ => IsBannerVisible = false);

        EditCardCommand = new RelayCommand(p => { if (p is DeviceCardViewModel c) OpenEditModal(c); });
        DeleteCardCommand = new RelayCommand(p => { if (p is DeviceCardViewModel c) PromptDeleteCard(c); });
        ConnectCardCommand = new RelayCommand(p => { if (p is DeviceCardViewModel c) ConnectCard(c); });
        OpenCardFilesCommand = new RelayCommand(p => { if (p is DeviceCardViewModel c) OpenCardFiles(c); });

        PinCardTopCommand = new RelayCommand(p => { if (p is DeviceCardViewModel c) MoveCard(c, _ => 0); });
        MoveCardPrevCommand = new RelayCommand(p => { if (p is DeviceCardViewModel c) MoveCard(c, idx => idx - 1); });
        MoveCardNextCommand = new RelayCommand(p => { if (p is DeviceCardViewModel c) MoveCard(c, idx => idx + 1); });

        OpenWirelessPairCommand = new RelayCommand(_ => OpenWirelessPairModal());
        ScanUsbDevicesCommand = new RelayCommand(_ => ScanUsbDevices());

        ConfirmDialogAcceptCommand = new RelayCommand(async _ =>
        {
            var dlg = ConfirmDialog;
            ConfirmDialog = null;
            if (dlg?.OnConfirmAsync != null)
                await dlg.OnConfirmAsync();
        });
        ConfirmDialogCancelCommand = new RelayCommand(_ => ConfirmDialog = null);

        OpenDataDirectoryCommand = new RelayCommand(_ => OpenPathInDesktop(Workspace.Paths.DataDir, "本机数据目录"));
        LocateLogFileCommand = new RelayCommand(_ =>
        {
            Workspace.Logger.Info("Diagnostics", "用户查看诊断日志路径。");
            OpenPathInDesktop(Workspace.Paths.StateLogDir, $"诊断日志：{Workspace.Paths.DiagnosticLogFile}");
        });

        RefreshAll();
    }

    public void UpdateViewportWidth(double width)
    {
        if (width <= 0) return;
        IsNarrowLayout = width < 760;
        CardGridColumns = width >= 1020 ? 4 : width >= 760 ? 3 : width >= 540 ? 2 : 1;
    }

    public void RefreshAll()
    {
        try
        {
            _rdpProfiles = Workspace.RdpStore.LoadAll();
        }
        catch (Exception ex)
        {
            _rdpProfiles = Array.Empty<RdpDeviceProfile>();
            ShowBanner($"读取本机 RDP 数据库失败：{ex.Message}", isError: true);
        }

        try
        {
            _sshProfiles = Workspace.CreateLocalSshCoordinator().ReadLocalMetadata();
        }
        catch (Exception ex)
        {
            _sshProfiles = Array.Empty<SshProfileWire>();
            ShowBanner($"读取本机 SSH 配置失败：{ex.Message}", isError: true);
        }

        try
        {
            _vncState = Workspace.VncStore.Read();
        }
        catch (Exception ex)
        {
            _vncState = new VncState();
            ShowBanner($"读取本机 VNC 目录失败：{ex.Message}", isError: true);
        }

        try
        {
            _scrcpyProfiles = Workspace.ScrcpyStore.LoadAll();
        }
        catch (Exception ex)
        {
            _scrcpyProfiles = Array.Empty<ScrcpyProfile>();
            ShowBanner($"读取本机远程手机配置失败：{ex.Message}", isError: true);
        }

        RaiseCountProperties();
        RebuildVisibleCards();
    }

    public void ShowBanner(string message, bool isError)
    {
        BannerMessage = message;
        IsBannerError = isError;
        IsBannerVisible = !string.IsNullOrWhiteSpace(message);
    }

    public void OpenWebDavModal()
    {
        IsWebDavMenuOpen = false;
        CloseAllModals();
        WebDavDialog = new WebDavDialogViewModel(
            Workspace,
            onSaved: () =>
            {
                WebDavDialog = null;
                RaisePropertyChanged(nameof(WebDavSummaryText));
                ShowBanner("WebDAV 同步凭据已加密保存至本机。", isError: false);
            },
            onCancel: () => WebDavDialog = null);
    }

    public void OpenCreateModalForActiveTab()
    {
        IsWebDavMenuOpen = false;
        IsSettingsPageOpen = false;
        CloseAllModals();
        switch (_selectedTab)
        {
            case ProtocolTabKind.Rdp:
                RdpEditor = new RdpEditorViewModel(Workspace, null, OnEditorSaved("已新建 RDP 设备卡片。"), () => RdpEditor = null);
                break;
            case ProtocolTabKind.Ssh:
                SshEditor = new SshEditorViewModel(Workspace, null, OnEditorSaved("已新建 SSH 主机卡片。"), () => SshEditor = null);
                break;
            case ProtocolTabKind.Vnc:
                VncEditor = new VncEditorViewModel(Workspace, null, OnEditorSaved("已新建 VNC 设备卡片。"), () => VncEditor = null);
                break;
            case ProtocolTabKind.Scrcpy:
                ScrcpyEditor = new ScrcpyEditorViewModel(Workspace, null, OnEditorSaved("已新建远程手机卡片。"), () => ScrcpyEditor = null);
                break;
        }
    }

    public void OpenEditModal(DeviceCardViewModel card)
    {
        IsWebDavMenuOpen = false;
        CloseAllModals();
        switch (card.RawProfile)
        {
            case RdpDeviceProfile rdp:
                RdpEditor = new RdpEditorViewModel(Workspace, rdp, OnEditorSaved($"已保存 RDP 设备“{rdp.EffectiveDisplayName}”。"), () => RdpEditor = null);
                break;
            case SshProfileWire ssh:
                SshEditor = new SshEditorViewModel(Workspace, ssh, OnEditorSaved($"已保存 SSH 主机“{ssh.Name}”。"), () => SshEditor = null);
                break;
            case VncProfile vnc:
                VncEditor = new VncEditorViewModel(Workspace, vnc, OnEditorSaved($"已保存 VNC 设备“{vnc.Name}”。"), () => VncEditor = null);
                break;
            case ScrcpyProfile sc:
                ScrcpyEditor = new ScrcpyEditorViewModel(Workspace, sc, OnEditorSaved($"已保存远程手机“{sc.Name}”。"), () => ScrcpyEditor = null);
                break;
        }
    }

    public void OpenWirelessPairModal()
    {
        CloseAllModals();
        WirelessPairDialog = new WirelessPairDialogViewModel(
            Workspace,
            onPaired: msg =>
            {
                WirelessPairDialog = null;
                RefreshAll();
                ShowBanner(msg, isError: false);
            },
            onCancel: () => WirelessPairDialog = null);
    }

    private async void ScanUsbDevices()
    {
        try
        {
            var bridge = new AdbHostBridgeClient();
            if (!bridge.IsAdbInstalled)
            {
                ShowBanner("未检测到系统 adb 工具，请先安装 android-tools-adb / adb。", isError: true);
                return;
            }
            var devices = await bridge.ListDevicesAsync();
            if (devices.Count == 0)
            {
                ShowBanner("ADB USB 扫描完成：当前未检测到已连接的物理 USB Android 设备。", isError: false);
                return;
            }

            var existing = Workspace.ScrcpyStore.LoadAll();
            int imported = 0;
            int nextOrder = existing.Select(x => x.SortOrder).DefaultIfEmpty(-1).Max() + 1;
            foreach (var dev in devices)
            {
                if (existing.Any(x => x.ConnectionMode == ScrcpyConnectionMode.Usb
                    && string.Equals(x.UsbSerial, dev.Serial, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }
                var label = !string.IsNullOrWhiteSpace(dev.Model) ? dev.Model.Replace('_', ' ') : $"USB Android ({dev.Serial})";
                Workspace.ScrcpyStore.Upsert(new ScrcpyProfile
                {
                    Name = label,
                    ConnectionMode = ScrcpyConnectionMode.Usb,
                    UsbSerial = dev.Serial,
                    Group = "USB 真机",
                    SortOrder = nextOrder++,
                });
                imported++;
            }
            RefreshAll();
            ShowBanner($"ADB USB 扫描完成：发现 {devices.Count} 台设备，新增导入 {imported} 张设备卡片。", isError: false);
        }
        catch (Exception ex)
        {
            ShowBanner($"USB 设备扫描失败：{ex.Message}", isError: true);
        }
    }

    public void PromptDeleteCard(DeviceCardViewModel card)
    {
        CloseAllModals();
        ConfirmDialog = new ConfirmDialogViewModel
        {
            Title = $"删除 {card.ProtocolIconText} 设备",
            Message = $"确定从本机删除“{card.DisplayName}”({card.EndpointText}) 及其保存的本地加密凭据吗？",
            ConfirmText = "确认删除",
            IsDanger = true,
            OnConfirmAsync = () =>
            {
                DeleteCardImmediate(card);
                return Task.CompletedTask;
            },
        };
    }

    public void DeleteCardImmediate(DeviceCardViewModel card)
    {
        try
        {
            switch (card.RawProfile)
            {
                case RdpDeviceProfile rdp:
                    Workspace.RdpStore.Delete(rdp.Id);
                    break;
                case SshProfileWire ssh:
                {
                    var coord = Workspace.CreateLocalSshCoordinator();
                    var current = coord.ReadLocalMetadata();
                    var remaining = current.Where(x => x.Id != ssh.Id).ToArray();
                    new SshDeviceCredentials(Workspace.Paths.SshDir, coord.Scope, ssh, Workspace.Protector).Forget();
                    coord.ReplaceLocalMetadataWithCredential(profiles: remaining, expected: current);
                    break;
                }
                case VncProfile vnc:
                    Workspace.VncStore.Edit(s => s.Update(s.Profiles.Where(p => p.Id != vnc.Id).ToArray()));
                    break;
                case ScrcpyProfile sc:
                    Workspace.ScrcpyStore.Delete(sc.Id);
                    Workspace.ScrcpyCredentials.Delete(sc.Id);
                    break;
            }
            RefreshAll();
            ShowBanner($"已删除设备“{card.DisplayName}”。", isError: false);
        }
        catch (Exception ex)
        {
            ShowBanner($"删除设备失败：{ex.Message}", isError: true);
        }
    }

    private void ConnectCard(DeviceCardViewModel card)
    {
        var outcome = card.RawProfile switch
        {
            RdpDeviceProfile rdp => Workspace.SessionLauncher.LaunchRdp(rdp),
            SshProfileWire ssh => Workspace.SessionLauncher.LaunchSshTerminal(ssh),
            VncProfile vnc => Workspace.SessionLauncher.LaunchVnc(vnc),
            ScrcpyProfile sc => Workspace.SessionLauncher.LaunchScrcpy(sc),
            _ => null,
        };
        if (outcome != null)
            ShowBanner(outcome.NoticeMessage, isError: false);
    }

    private void OpenCardFiles(DeviceCardViewModel card)
    {
        var outcome = card.RawProfile switch
        {
            SshProfileWire ssh => Workspace.SessionLauncher.LaunchSshFiles(ssh),
            VncProfile vnc => Workspace.SessionLauncher.LaunchVncFiles(vnc),
            ScrcpyProfile sc => Workspace.SessionLauncher.LaunchScrcpyFiles(sc),
            _ => null,
        };
        if (outcome != null)
            ShowBanner(outcome.NoticeMessage, isError: false);
    }

    public void MoveCard(DeviceCardViewModel card, Func<int, int> targetSelector)
    {
        if (!IsReorderMode) return;
        var from = VisibleCards.IndexOf(card);
        if (from < 0) return;
        var to = targetSelector(from);
        if (to < 0 || to >= VisibleCards.Count || to == from) return;

        var visibleIds = VisibleCards.Select(c => c.Id).ToArray();
        try
        {
            switch (_selectedTab)
            {
                case ProtocolTabKind.Rdp:
                {
                    var next = ProfileOrder.MoveVisible(
                        _rdpProfiles,
                        visibleIds,
                        from,
                        to,
                        p => p.Id,
                        p => p.SortOrder,
                        (p, order) => p with { SortOrder = order },
                        () => new InvalidOperationException("RDP 卡片排序状态不一致，请刷新后重试。"));
                    if (next == null) return;
                    Workspace.RdpStore.ReplaceAll(next);
                    break;
                }
                case ProtocolTabKind.Ssh:
                {
                    var coord = Workspace.CreateLocalSshCoordinator();
                    var current = coord.ReadLocalMetadata();
                    var next = SshProfileOrder.MoveVisible(current, visibleIds, from, to);
                    if (next == null) return;
                    coord.ReplaceLocalMetadataWithCredential(profiles: next, expected: current);
                    break;
                }
                case ProtocolTabKind.Vnc:
                {
                    var next = ProfileOrder.MoveVisible(
                        _vncState.Profiles,
                        visibleIds,
                        from,
                        to,
                        p => p.Id,
                        p => p.SortOrder,
                        (p, order) => p with { SortOrder = order },
                        VncState.Conflict);
                    if (next == null) return;
                    Workspace.VncStore.Edit(s => s.Update(next));
                    break;
                }
                case ProtocolTabKind.Scrcpy:
                {
                    var next = ProfileOrder.MoveVisible(
                        _scrcpyProfiles,
                        visibleIds,
                        from,
                        to,
                        p => p.Id,
                        p => p.SortOrder,
                        (p, order) => p with { SortOrder = order },
                        () => new InvalidOperationException("远程手机卡片排序状态不一致，请刷新后重试。"));
                    if (next == null) return;
                    Workspace.ScrcpyStore.SaveAll(next);
                    break;
                }
            }
            RefreshAll();
        }
        catch (Exception ex)
        {
            RefreshAll();
            ShowBanner($"调整卡片顺序失败：{ex.Message}", isError: true);
        }
    }

    private async Task TriggerWebDavSyncFromUiAsync(SyncDirection direction)
    {
        IsWebDavMenuOpen = false;
        var cfg = Workspace.ConfigService.Current.WebDav;
        if (!cfg.IsConfigured(Workspace.Protector))
        {
            OpenWebDavModal();
            if (WebDavDialog != null)
            {
                WebDavDialog.IsError = true;
                WebDavDialog.StatusMessage = "请先配置 WebDAV 地址、用户名与密码后再执行同步。";
            }
            return;
        }

        if (cfg.IncludePasswords && direction != SyncDirection.Download)
        {
            var cleanUrl = WebDavSyncService.NormalizeCollectionUrl(cfg.Url);
            ConfirmDialog = new ConfirmDialogViewModel
            {
                Title = "确认上传明文密码与 SSH 私钥",
                Message = $"将以账号 {cfg.UserName} 把 RDP、SSH、VNC 与远程手机密码及 SSH 私钥写入云端 WebDAV：\n\n"
                    + $"{cleanUrl}rdpsync_devices.json\n"
                    + $"{cleanUrl}rdpsync_ssh_devices.json\n"
                    + $"{cleanUrl}rdpsync_vnc_devices.json\n"
                    + $"{cleanUrl}rdpsync_scrcpy_devices.json\n\n"
                    + "任何拥有该 WebDAV 目录读取权限的人均可读取其中的凭据。确定继续同步吗？",
                ConfirmText = "继续上传",
                IsDanger = true,
                OnConfirmAsync = () => ExecuteWebDavSyncAsync(direction),
            };
            return;
        }

        await ExecuteWebDavSyncAsync(direction);
    }

    public async Task<UnifiedSyncReport?> ExecuteWebDavSyncAsync(SyncDirection direction)
    {
        if (IsWebDavSyncing) return null;
        IsWebDavSyncing = true;
        try
        {
            var report = await Workspace.SyncOrchestrator.SyncAllAsync(direction);
            RefreshAll();
            RaisePropertyChanged(nameof(WebDavSummaryText));
            ShowBanner(report.SummaryMessage, isError: report.HasPartialWarning);
            return report;
        }
        catch (Exception ex)
        {
            Workspace.Logger.Error("WebDAV", ex.Message);
            ShowBanner($"WebDAV 同步失败：{ex.Message}", isError: true);
            return null;
        }
        finally
        {
            IsWebDavSyncing = false;
        }
    }

    public void CloseAllModals()
    {
        WebDavDialog = null;
        RdpEditor = null;
        SshEditor = null;
        VncEditor = null;
        ScrcpyEditor = null;
        WirelessPairDialog = null;
        ConfirmDialog = null;
    }

    private Action OnEditorSaved(string notice) => () =>
    {
        CloseAllModals();
        RefreshAll();
        ShowBanner(notice, isError: false);
    };

    private void RebuildVisibleCards()
    {
        var q = _searchQuery.Trim();
        var items = new List<DeviceCardViewModel>();

        switch (_selectedTab)
        {
            case ProtocolTabKind.Rdp:
                foreach (var rdp in _rdpProfiles)
                {
                    var vm = DeviceCardViewModel.FromRdp(rdp);
                    if (vm.MatchesQuery(q)) items.Add(vm);
                }
                break;

            case ProtocolTabKind.Ssh:
            {
                var coord = Workspace.CreateLocalSshCoordinator();
                foreach (var ssh in _sshProfiles)
                {
                    var cred = coord.InspectLocalCredential(ssh);
                    var vm = DeviceCardViewModel.FromSsh(ssh, cred);
                    if (vm.MatchesQuery(q)) items.Add(vm);
                }
                break;
            }

            case ProtocolTabKind.Vnc:
                foreach (var vnc in _vncState.Profiles)
                {
                    var vm = DeviceCardViewModel.FromVnc(vnc, _vncState.Passwords.ContainsKey(vnc.Id));
                    if (vm.MatchesQuery(q)) items.Add(vm);
                }
                break;

            case ProtocolTabKind.Scrcpy:
                foreach (var sc in _scrcpyProfiles)
                {
                    var vm = DeviceCardViewModel.FromScrcpy(sc, Workspace.ScrcpyCredentials.HasAnyCredential(sc.Id));
                    if (vm.MatchesQuery(q)) items.Add(vm);
                }
                break;
        }

        VisibleCards.Clear();
        foreach (var card in items)
            VisibleCards.Add(card);

        if (VisibleCards.Count < 2 && _isReorderMode)
            _isReorderMode = false;

        UpdateCardReorderFlags();
        RaisePropertyChanged(nameof(ShowEmptyState));
        RaisePropertyChanged(nameof(EmptyStateTitle));
        RaisePropertyChanged(nameof(EmptyStateSubtitle));
        RaisePropertyChanged(nameof(CanEnterReorderMode));
        RaisePropertyChanged(nameof(IsReorderMode));
    }

    private void UpdateCardReorderFlags()
    {
        for (int i = 0; i < VisibleCards.Count; i++)
        {
            var c = VisibleCards[i];
            c.IsReorderMode = _isReorderMode;
            c.CanMoveTop = _isReorderMode && i > 0;
            c.CanMovePrev = _isReorderMode && i > 0;
            c.CanMoveNext = _isReorderMode && i < VisibleCards.Count - 1;
        }
    }

    private void RaiseTabFlags()
    {
        RaisePropertyChanged(nameof(IsRdpTab));
        RaisePropertyChanged(nameof(IsSshTab));
        RaisePropertyChanged(nameof(IsVncTab));
        RaisePropertyChanged(nameof(IsScrcpyTab));
    }

    private void RaiseCountProperties()
    {
        RaisePropertyChanged(nameof(RdpTabLabel));
        RaisePropertyChanged(nameof(SshTabLabel));
        RaisePropertyChanged(nameof(VncTabLabel));
        RaisePropertyChanged(nameof(ScrcpyTabLabel));
        RaisePropertyChanged(nameof(TotalDeviceCount));
        RaisePropertyChanged(nameof(DeviceCountBadgeText));
    }

    private void RaiseModalFlags()
    {
        RaisePropertyChanged(nameof(IsWebDavModalOpen));
        RaisePropertyChanged(nameof(IsRdpModalOpen));
        RaisePropertyChanged(nameof(IsSshModalOpen));
        RaisePropertyChanged(nameof(IsVncModalOpen));
        RaisePropertyChanged(nameof(IsScrcpyModalOpen));
        RaisePropertyChanged(nameof(IsWirelessModalOpen));
        RaisePropertyChanged(nameof(IsConfirmModalOpen));
    }

    private void OpenPathInDesktop(string directoryPath, string label)
    {
        ShowBanner($"{label}：{directoryPath}", isError: false);
        try
        {
            if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DISPLAY"))
                || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "xdg-open",
                    ArgumentList = { directoryPath },
                    UseShellExecute = false,
                    CreateNoWindow = true,
                });
            }
        }
        catch
        {
            // Headless / minimal environments may not install xdg-utils; banner already shows exact path.
        }
    }
}

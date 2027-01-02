// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using RdpSync.Linux.Core.Rdp;
using RdpSync.Linux.Core.Scrcpy;
using RdpSync.Linux.Core.Ssh;
using RdpSync.Linux.Core.Sync;
using RdpSync.Linux.Core.Vnc;

namespace RdpSync.Linux.ViewModels;

public sealed class ConfirmDialogViewModel : ObservableObject
{
    public string Title { get; init; } = string.Empty;
    public string Message { get; init; } = string.Empty;
    public string ConfirmText { get; init; } = "确定";
    public string CancelText { get; init; } = "取消";
    public bool IsDanger { get; init; }
    public Func<Task>? OnConfirmAsync { get; init; }
}

public sealed class WebDavDialogViewModel : ObservableObject
{
    private readonly RdpSyncWorkspace _workspace;
    private readonly Action _onSaved;
    private readonly Action _onCancel;

    private string _url;
    private string _userName;
    private string _password = string.Empty;
    private bool _includePasswords;
    private string _statusMessage = string.Empty;
    private bool _isError;
    private bool _isTesting;

    public bool HasExistingPassword { get; }

    public string Url
    {
        get => _url;
        set { if (SetProperty(ref _url, value)) RaisePropertyChanged(nameof(FilePreviewText)); }
    }

    public string UserName
    {
        get => _userName;
        set => SetProperty(ref _userName, value);
    }

    public string Password
    {
        get => _password;
        set => SetProperty(ref _password, value);
    }

    public bool IncludePasswords
    {
        get => _includePasswords;
        set { if (SetProperty(ref _includePasswords, value)) RaisePropertyChanged(nameof(FilePreviewText)); }
    }

    public string StatusMessage
    {
        get => _statusMessage;
        set
        {
            if (SetProperty(ref _statusMessage, value))
                RaisePropertyChanged(nameof(HasStatusMessage));
        }
    }

    public bool HasStatusMessage => !string.IsNullOrWhiteSpace(_statusMessage);

    public bool IsError
    {
        get => _isError;
        set => SetProperty(ref _isError, value);
    }

    public bool IsTesting
    {
        get => _isTesting;
        set => SetProperty(ref _isTesting, value);
    }

    public string PasswordWatermark => HasExistingPassword
        ? "已加密保存密码（留空保持不变）"
        : "输入 WebDAV 应用密码";

    public string FilePreviewText => IncludePasswords
        ? "同步文件（含凭据模式）：rdpsync_devices.json · rdpsync_ssh_devices.json · rdpsync_vnc_devices.json · rdpsync_scrcpy_devices.json"
        : "同步文件（仅配置模式）：rdpsync_profiles.json · rdpsync_ssh_profiles.json · rdpsync_vnc_profiles.json · rdpsync_scrcpy_profiles.json";

    public AsyncRelayCommand TestConnectionCommand { get; }
    public RelayCommand SaveCommand { get; }
    public RelayCommand CancelCommand { get; }

    public WebDavDialogViewModel(RdpSyncWorkspace workspace, Action onSaved, Action onCancel)
    {
        _workspace = workspace;
        _onSaved = onSaved;
        _onCancel = onCancel;

        var cfg = workspace.ConfigService.Current.WebDav;
        _url = cfg.Url;
        _userName = cfg.UserName;
        _includePasswords = cfg.IncludePasswords;
        var existingPw = cfg.GetPlainPassword(workspace.Protector, out var unavail);
        HasExistingPassword = !unavail && !string.IsNullOrEmpty(existingPw);

        TestConnectionCommand = new AsyncRelayCommand(_ => RunTestAsync());
        SaveCommand = new RelayCommand(_ => Save());
        CancelCommand = new RelayCommand(_ => _onCancel());
    }

    public async Task<bool> RunTestAsync()
    {
        IsTesting = true;
        IsError = false;
        StatusMessage = "正在测试 WebDAV 连接与目录访问权限…";
        try
        {
            var effectivePw = ResolvePassword();
            if (string.IsNullOrWhiteSpace(Url) || string.IsNullOrWhiteSpace(UserName) || string.IsNullOrEmpty(effectivePw))
                throw new FormatException("请完整填写 WebDAV 地址、用户名与密码。");

            var msg = await _workspace.SyncOrchestrator.TestConnectionAsync(Url.Trim(), UserName.Trim(), effectivePw);
            IsError = false;
            StatusMessage = msg;
            return true;
        }
        catch (Exception ex)
        {
            IsError = true;
            StatusMessage = ex.Message;
            return false;
        }
        finally
        {
            IsTesting = false;
        }
    }

    public bool Save()
    {
        try
        {
            var cleanUrl = WebDavSyncService.NormalizeCollectionUrl(Url);
            var cleanUser = UserName.Trim();
            var effectivePw = ResolvePassword();
            if (string.IsNullOrWhiteSpace(cleanUser) || cleanUser.Contains(':'))
                throw new FormatException("请输入有效的 WebDAV 用户名（不能包含冒号）。");
            if (string.IsNullOrEmpty(effectivePw))
                throw new FormatException("请输入 WebDAV 密码。");

            var cfg = _workspace.ConfigService.Current.WebDav;
            cfg.Url = cleanUrl;
            cfg.UserName = cleanUser;
            cfg.IncludePasswords = IncludePasswords;
            if (!string.IsNullOrEmpty(Password))
                cfg.SetPlainPassword(_workspace.Protector, Password);
            _workspace.ConfigService.Save();
            _onSaved();
            return true;
        }
        catch (Exception ex)
        {
            IsError = true;
            StatusMessage = ex.Message;
            return false;
        }
    }

    private string ResolvePassword()
    {
        if (!string.IsNullOrEmpty(Password))
            return Password;
        var existing = _workspace.ConfigService.Current.WebDav.GetPlainPassword(_workspace.Protector, out var unavail);
        return unavail ? string.Empty : existing;
    }
}

public sealed class RdpEditorViewModel : ObservableObject
{
    private readonly RdpSyncWorkspace _workspace;
    private readonly RdpDeviceProfile? _existing;
    private readonly Action _onSaved;
    private readonly Action _onCancel;

    private string _name;
    private string _host;
    private string _portText;
    private string _username;
    private string _password = string.Empty;
    private bool _clearSavedPassword;
    private string _tagsText;
    private bool _isAdvancedExpanded;
    private string _widthText;
    private string _heightText;
    private int _resizeModeIndex;
    private int _fullScreenIndex;
    private int _audioModeIndex;
    private string _domain;
    private string _rdpServerName;
    private string _colorHex;
    private bool _enableClipboard;
    private bool _enableDiskDrives;
    private bool _enableAudioCapture;
    private string _sharedDirectory;
    private string _errorMessage = string.Empty;

    public string Title => _existing == null ? "新建 RDP 远程桌面" : "编辑 RDP 远程桌面";
    public bool HasSavedPassword { get; }
    public string PasswordWatermark => HasSavedPassword ? "已加密保存密码（留空保持不变）" : "登录密码（可留空，连接时询问）";

    public IReadOnlyList<string> ResizeModeOptions { get; } = ["自适应窗口分辨率", "原始分辨率（滚动）", "拉伸填满窗口", "固定分辨率"];
    public IReadOnlyList<string> FullScreenOptions { get; } = ["窗口化 / 标签页模式", "单显示器全屏", "多显示器跨越全屏"];
    public IReadOnlyList<string> AudioModeOptions { get; } = ["在本机播放远程音频", "在远程计算机上播放", "禁用远程音频"];

    public string Name { get => _name; set => SetProperty(ref _name, value); }
    public string Host { get => _host; set => SetProperty(ref _host, value); }
    public string PortText { get => _portText; set => SetProperty(ref _portText, value); }
    public string Username { get => _username; set => SetProperty(ref _username, value); }
    public string Password { get => _password; set => SetProperty(ref _password, value); }
    public bool ClearSavedPassword { get => _clearSavedPassword; set => SetProperty(ref _clearSavedPassword, value); }
    public string TagsText { get => _tagsText; set => SetProperty(ref _tagsText, value); }

    public bool IsAdvancedExpanded
    {
        get => _isAdvancedExpanded;
        set
        {
            if (SetProperty(ref _isAdvancedExpanded, value))
                RaisePropertyChanged(nameof(AdvancedExpanderLabel));
        }
    }

    public string AdvancedExpanderLabel => _isAdvancedExpanded
        ? "▾ 收起高级 RDP 参数（分辨率 / 域 / 剪贴板 / 音频 / 共享目录）"
        : "▸ 展开高级 RDP 参数（分辨率 / 域 / 剪贴板 / 音频 / 共享目录）";

    public string WidthText { get => _widthText; set => SetProperty(ref _widthText, value); }
    public string HeightText { get => _heightText; set => SetProperty(ref _heightText, value); }
    public int ResizeModeIndex { get => _resizeModeIndex; set => SetProperty(ref _resizeModeIndex, value); }
    public int FullScreenIndex { get => _fullScreenIndex; set => SetProperty(ref _fullScreenIndex, value); }
    public int AudioModeIndex { get => _audioModeIndex; set => SetProperty(ref _audioModeIndex, value); }
    public string Domain { get => _domain; set => SetProperty(ref _domain, value); }
    public string RdpServerName { get => _rdpServerName; set => SetProperty(ref _rdpServerName, value); }
    public string ColorHex { get => _colorHex; set => SetProperty(ref _colorHex, value); }
    public bool EnableClipboard { get => _enableClipboard; set => SetProperty(ref _enableClipboard, value); }
    public bool EnableDiskDrives { get => _enableDiskDrives; set => SetProperty(ref _enableDiskDrives, value); }
    public bool EnableAudioCapture { get => _enableAudioCapture; set => SetProperty(ref _enableAudioCapture, value); }
    public string SharedDirectory { get => _sharedDirectory; set => SetProperty(ref _sharedDirectory, value); }

    public string ErrorMessage
    {
        get => _errorMessage;
        set { if (SetProperty(ref _errorMessage, value)) RaisePropertyChanged(nameof(HasError)); }
    }

    public bool HasError => !string.IsNullOrWhiteSpace(_errorMessage);

    public RelayCommand ToggleAdvancedCommand { get; }
    public RelayCommand SaveCommand { get; }
    public RelayCommand CancelCommand { get; }

    public RdpEditorViewModel(RdpSyncWorkspace workspace, RdpDeviceProfile? existing, Action onSaved, Action onCancel)
    {
        _workspace = workspace;
        _existing = existing;
        _onSaved = onSaved;
        _onCancel = onCancel;

        var p = existing ?? new RdpDeviceProfile();
        HasSavedPassword = existing != null && !string.IsNullOrEmpty(existing.EncryptedPassword);
        _name = p.Name;
        _host = p.Host;
        _portText = p.Port.ToString(CultureInfo.InvariantCulture);
        _username = p.Username;
        _tagsText = string.Join(", ", p.Tags);
        _widthText = p.Width.ToString(CultureInfo.InvariantCulture);
        _heightText = p.Height.ToString(CultureInfo.InvariantCulture);
        _resizeModeIndex = p.ResizeMode switch
        {
            RdpResizeMode.AutoResize => 0,
            RdpResizeMode.Fixed => 1,
            RdpResizeMode.Stretch => 2,
            RdpResizeMode.FixedFullScreen => 3,
            _ => 0,
        };
        _fullScreenIndex = p.FullScreenFlag switch
        {
            RdpFullScreenFlag.Disable => 0,
            RdpFullScreenFlag.EnableFullScreen => 1,
            RdpFullScreenFlag.EnableFullAllScreens => 2,
            _ => 1,
        };
        _audioModeIndex = (int)p.AudioMode;
        _domain = p.Domain;
        _rdpServerName = p.RdpServerName;
        _colorHex = p.ColorHex;
        _enableClipboard = p.EnableClipboard;
        _enableDiskDrives = p.EnableDiskDrives;
        _enableAudioCapture = p.EnableAudioCapture;
        _sharedDirectory = p.SharedDirectory;

        ToggleAdvancedCommand = new RelayCommand(_ => IsAdvancedExpanded = !IsAdvancedExpanded);
        SaveCommand = new RelayCommand(_ => Save());
        CancelCommand = new RelayCommand(_ => _onCancel());
    }

    public bool Save()
    {
        try
        {
            var host = Host.Trim();
            if (string.IsNullOrWhiteSpace(host))
                throw new FormatException("请输入 RDP 目标主机或 IP 地址。");
            if (!int.TryParse(PortText.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port is < 1 or > 65535)
                throw new FormatException("端口号必须为 1 ~ 65535 之间的整数。");
            if (!int.TryParse(WidthText.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var width) || width is < 320 or > 16384)
                throw new FormatException("宽度必须在 320 ~ 16384 之间。");
            if (!int.TryParse(HeightText.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var height) || height is < 240 or > 16384)
                throw new FormatException("高度必须在 240 ~ 16384 之间。");
            if (!string.IsNullOrEmpty(Password) && ClearSavedPassword)
                throw new FormatException("输入新密码时请取消勾选“清除已保存密码”。");

            var all = _workspace.RdpStore.LoadAll();
            var sortOrder = _existing?.SortOrder ?? (all.Select(x => x.SortOrder).DefaultIfEmpty(-1).Max() + 1);
            var tags = TagsText.Split(new char[] { ',', '，' }, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

            var next = (_existing ?? new RdpDeviceProfile()) with
            {
                Name = string.IsNullOrWhiteSpace(Name) ? host : Name.Trim(),
                Host = host,
                Port = port,
                Username = string.IsNullOrWhiteSpace(Username) ? "Administrator" : Username.Trim(),
                Domain = Domain.Trim(),
                RdpServerName = RdpServerName.Trim(),
                Width = width,
                Height = height,
                ResizeMode = ResizeModeIndex switch
                {
                    1 => RdpResizeMode.Fixed,
                    2 => RdpResizeMode.Stretch,
                    3 => RdpResizeMode.FixedFullScreen,
                    _ => RdpResizeMode.AutoResize,
                },
                FullScreenFlag = FullScreenIndex switch
                {
                    0 => RdpFullScreenFlag.Disable,
                    2 => RdpFullScreenFlag.EnableFullAllScreens,
                    _ => RdpFullScreenFlag.EnableFullScreen,
                },
                AudioMode = AudioModeIndex switch
                {
                    1 => RdpAudioMode.PlayOnRemote,
                    2 => RdpAudioMode.Disabled,
                    _ => RdpAudioMode.PlayOnLocal,
                },
                ColorHex = ColorHex.Trim(),
                EnableClipboard = EnableClipboard,
                EnableDiskDrives = EnableDiskDrives,
                EnableAudioCapture = EnableAudioCapture,
                SharedDirectory = SharedDirectory.Trim(),
                Tags = tags,
                SortOrder = sortOrder,
            };

            _workspace.RdpStore.Upsert(
                next,
                newPlainPassword: string.IsNullOrEmpty(Password) ? null : Password,
                clearPassword: ClearSavedPassword);
            _onSaved();
            return true;
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
            return false;
        }
    }
}

public sealed class SshEditorViewModel : ObservableObject
{
    private readonly RdpSyncWorkspace _workspace;
    private readonly SshProfileWire? _existing;
    private readonly Action _onSaved;
    private readonly Action _onCancel;

    private string _name;
    private string _host;
    private string _portText;
    private string _username;
    private string _group;
    private string _tagsText;
    private int _authModeIndex;
    private string _password = string.Empty;
    private string _privateKeyText = string.Empty;
    private string _passphrase = string.Empty;
    private string _keyFilePath = string.Empty;
    private bool _clearSavedCredential;
    private string _errorMessage = string.Empty;

    public string Title => _existing == null ? "新建 SSH 主机" : "编辑 SSH 主机";
    public bool IsEndpointEditable => _existing == null;
    public bool HasExistingCredential { get; }
    public string ExistingCredentialSummary { get; }
    public IReadOnlyList<string> AuthModeOptions { get; } = ["密码认证 (Password)", "私钥认证 (OpenSSH / PEM)"];

    public string Name { get => _name; set => SetProperty(ref _name, value); }
    public string Host { get => _host; set => SetProperty(ref _host, value); }
    public string PortText { get => _portText; set => SetProperty(ref _portText, value); }
    public string Username { get => _username; set => SetProperty(ref _username, value); }
    public string Group { get => _group; set => SetProperty(ref _group, value); }
    public string TagsText { get => _tagsText; set => SetProperty(ref _tagsText, value); }

    public int AuthModeIndex
    {
        get => _authModeIndex;
        set
        {
            if (SetProperty(ref _authModeIndex, value))
            {
                RaisePropertyChanged(nameof(IsPasswordAuth));
                RaisePropertyChanged(nameof(IsPrivateKeyAuth));
            }
        }
    }

    public bool IsPasswordAuth => _authModeIndex == 0;
    public bool IsPrivateKeyAuth => _authModeIndex == 1;

    public string Password { get => _password; set => SetProperty(ref _password, value); }
    public string PrivateKeyText { get => _privateKeyText; set => SetProperty(ref _privateKeyText, value); }
    public string Passphrase { get => _passphrase; set => SetProperty(ref _passphrase, value); }
    public string KeyFilePath { get => _keyFilePath; set => SetProperty(ref _keyFilePath, value); }
    public bool ClearSavedCredential { get => _clearSavedCredential; set => SetProperty(ref _clearSavedCredential, value); }

    public string ErrorMessage
    {
        get => _errorMessage;
        set { if (SetProperty(ref _errorMessage, value)) RaisePropertyChanged(nameof(HasError)); }
    }

    public bool HasError => !string.IsNullOrWhiteSpace(_errorMessage);

    public RelayCommand LoadKeyFileCommand { get; }
    public RelayCommand SaveCommand { get; }
    public RelayCommand CancelCommand { get; }

    public SshEditorViewModel(RdpSyncWorkspace workspace, SshProfileWire? existing, Action onSaved, Action onCancel)
    {
        _workspace = workspace;
        _existing = existing;
        _onSaved = onSaved;
        _onCancel = onCancel;

        var coord = workspace.CreateLocalSshCoordinator();
        var cred = existing != null ? coord.InspectLocalCredential(existing) : new SshSavedCredentialInfo(SshSavedCredentialKind.None);
        HasExistingCredential = cred.Kind != SshSavedCredentialKind.None;
        ExistingCredentialSummary = cred.Kind switch
        {
            SshSavedCredentialKind.PrivateKey => cred.HasPassphrase ? "本机已加密保存私钥与口令（留空保持不变）" : "本机已加密保存私钥（留空保持不变）",
            SshSavedCredentialKind.Password => "本机已加密保存登录密码（留空保持不变）",
            _ => "未保存凭据（可在此填写密码或导入私钥）",
        };

        _name = existing?.Name ?? string.Empty;
        _host = existing?.Host ?? string.Empty;
        _portText = (existing?.Port ?? 22).ToString(CultureInfo.InvariantCulture);
        _username = existing?.Username ?? "root";
        _group = existing?.Group ?? string.Empty;
        _tagsText = existing != null ? string.Join(", ", existing.Tags) : string.Empty;
        _authModeIndex = cred.Kind == SshSavedCredentialKind.PrivateKey ? 1 : 0;

        LoadKeyFileCommand = new RelayCommand(_ => LoadKeyFromPath());
        SaveCommand = new RelayCommand(_ => Save());
        CancelCommand = new RelayCommand(_ => _onCancel());
    }

    public void LoadKeyFromPath()
    {
        try
        {
            var p = KeyFilePath.Trim();
            if (string.IsNullOrWhiteSpace(p))
                throw new FormatException("请先输入本机私钥文件路径。");
            var bytes = SshDeviceCredentials.ReadSelectedKey(p);
            PrivateKeyText = Encoding.UTF8.GetString(bytes);
            ErrorMessage = string.Empty;
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
        }
    }

    public bool Save()
    {
        try
        {
            if (!int.TryParse(PortText.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port is < 1 or > 65535)
                throw new FormatException("SSH 端口必须为 1 ~ 65535 之间的整数。");

            var coord = _workspace.CreateLocalSshCoordinator();
            var current = coord.ReadLocalMetadata();
            var endpoint = SshEndpoint.Parse(Host.Trim(), port);
            var cleanUser = Username.Trim();
            if (string.IsNullOrWhiteSpace(cleanUser))
                throw new FormatException("请输入 SSH 用户名。");

            var cleanName = string.IsNullOrWhiteSpace(Name) ? $"{cleanUser}@{endpoint.Host}" : Name.Trim();
            var tags = TagsText.Split(new char[] { ',', '，' }, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            var sortOrder = _existing?.SortOrder ?? (current.Select(x => x.SortOrder).DefaultIfEmpty(-1).Max() + 1);
            var id = _existing?.Id ?? Guid.NewGuid().ToString("D");

            var updatedRow = new SshProfileWire(
                Id: id,
                Name: cleanName,
                Host: endpoint.Host,
                Port: endpoint.Port,
                Username: cleanUser,
                Group: Group.Trim(),
                Tags: tags,
                Icon: _existing?.Icon ?? string.Empty,
                Color: _existing?.Color ?? string.Empty,
                SortOrder: sortOrder);

            var nextRows = current.Where(r => r.Id != id).Append(updatedRow).ToArray();
            _ = SshProfileCodec.Encode(nextRows);

            string? newPw = null;
            SshPrivateKeyPayload? newKeyPayload = null;

            if (!ClearSavedCredential)
            {
                if (IsPasswordAuth && !string.IsNullOrEmpty(Password))
                {
                    newPw = Password;
                }
                else if (IsPrivateKeyAuth && !string.IsNullOrWhiteSpace(PrivateKeyText))
                {
                    var normalizedKey = PrivateKeyText.Trim() + "\n";
                    var keyBytes = new UTF8Encoding(false, true).GetBytes(normalizedKey);
                    if (!SshDeviceDocument.IsValidPrivateKeyBytes(keyBytes))
                        throw new FormatException("私钥格式无效，请粘贴完整的 OpenSSH / PEM 私钥文本（含 BEGIN/END PRIVATE KEY）。");
                    newKeyPayload = new SshPrivateKeyPayload(normalizedKey, string.IsNullOrEmpty(Passphrase) ? null : Passphrase);
                }
            }

            coord.ReplaceLocalMetadataWithCredential(
                profiles: SshProfileMerge.Ordered(nextRows),
                expected: current,
                credentialId: updatedRow.Id,
                newPassword: newPw,
                newPrivateKey: newKeyPayload,
                allowReplaceKey: true,
                clearCredential: ClearSavedCredential);

            _onSaved();
            return true;
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
            return false;
        }
    }
}

public sealed class VncEditorViewModel : ObservableObject
{
    private static readonly string[] Systems = ["generic", "ios", "macos", "linux"];
    private static readonly string[] Scales = ["fit", "fill", "original"];
    private static readonly string[] Qualities = ["auto", "balanced", "high", "low"];
    private static readonly string[] Inputs = ["touch", "trackpad"];

    private readonly RdpSyncWorkspace _workspace;
    private readonly VncProfile? _existing;
    private readonly VncState _beforeState;
    private readonly IReadOnlyList<SshProfileWire> _sshHosts;
    private readonly Action _onSaved;
    private readonly Action _onCancel;

    private string _name;
    private int _connectionModeIndex;
    private int _selectedSshIndex;
    private string _host;
    private string _portText;
    private string _username;
    private int _targetOsIndex;
    private int _scaleModeIndex;
    private int _qualityPresetIndex;
    private int _inputModeIndex;
    private bool _viewOnly;
    private bool _clipboardSync;
    private string _group;
    private string _tagsText;
    private string _password = string.Empty;
    private bool _forgetSavedPassword;
    private string _errorMessage = string.Empty;

    public string Title => _existing == null ? "新建 VNC 设备" : "编辑 VNC 设备";
    public bool IsCreateMode => _existing == null;
    public bool HasSavedPassword { get; }

    public IReadOnlyList<string> ConnectionModeOptions { get; } = ["TCP 直连", "SSH 跳板隧道"];
    public IReadOnlyList<string> SshHostLabels { get; }
    public IReadOnlyList<string> TargetOsOptions { get; } = ["通用", "iPhone · TrollVNC", "macOS 屏幕共享", "Linux / TigerVNC"];
    public IReadOnlyList<string> ScaleModeOptions { get; } = ["适应屏幕", "铺满窗口", "1:1 原尺寸"];
    public IReadOnlyList<string> QualityOptions { get; } = ["自动", "均衡", "高清", "省流"];
    public IReadOnlyList<string> InputModeOptions { get; } = ["直触模式", "触控板模式"];

    public string Name { get => _name; set => SetProperty(ref _name, value); }

    public int ConnectionModeIndex
    {
        get => _connectionModeIndex;
        set
        {
            if (SetProperty(ref _connectionModeIndex, value))
            {
                if (_connectionModeIndex == 1 && string.IsNullOrWhiteSpace(_host))
                    Host = "127.0.0.1";
                RaisePropertyChanged(nameof(IsSshTunnel));
                RaisePropertyChanged(nameof(HostFieldLabel));
                RaisePropertyChanged(nameof(HintText));
            }
        }
    }

    public bool IsSshTunnel => _connectionModeIndex == 1;
    public string HostFieldLabel => IsSshTunnel ? "目标主机（从 SSH 跳板机访问）" : "目标主机 / IP";
    public string HintText => !IsCreateMode
        ? "端点与用户名已与该设备 UUID 绑定；若需更换目标地址或账号请新建卡片。"
        : (IsSshTunnel
            ? "连接前将核验 SSH 跳板主机指纹；下方密码用于远程 VNC 登录。"
            : "跨公网连接建议使用 SSH 跳板隧道或启用 VeNCrypt TLS 加密。");

    public int SelectedSshIndex { get => _selectedSshIndex; set => SetProperty(ref _selectedSshIndex, value); }
    public string Host { get => _host; set => SetProperty(ref _host, value); }
    public string PortText { get => _portText; set => SetProperty(ref _portText, value); }
    public string Username { get => _username; set => SetProperty(ref _username, value); }
    public int TargetOsIndex { get => _targetOsIndex; set => SetProperty(ref _targetOsIndex, value); }
    public int ScaleModeIndex { get => _scaleModeIndex; set => SetProperty(ref _scaleModeIndex, value); }
    public int QualityPresetIndex { get => _qualityPresetIndex; set => SetProperty(ref _qualityPresetIndex, value); }
    public int InputModeIndex { get => _inputModeIndex; set => SetProperty(ref _inputModeIndex, value); }
    public bool ViewOnly { get => _viewOnly; set => SetProperty(ref _viewOnly, value); }
    public bool ClipboardSync { get => _clipboardSync; set => SetProperty(ref _clipboardSync, value); }
    public string Group { get => _group; set => SetProperty(ref _group, value); }
    public string TagsText { get => _tagsText; set => SetProperty(ref _tagsText, value); }
    public string Password { get => _password; set => SetProperty(ref _password, value); }
    public bool ForgetSavedPassword { get => _forgetSavedPassword; set => SetProperty(ref _forgetSavedPassword, value); }

    public string PasswordWatermark => HasSavedPassword ? "已加密保存密码（留空保持不变）" : "VNC 访问密码（可选）";

    public string ErrorMessage
    {
        get => _errorMessage;
        set { if (SetProperty(ref _errorMessage, value)) RaisePropertyChanged(nameof(HasError)); }
    }

    public bool HasError => !string.IsNullOrWhiteSpace(_errorMessage);

    public RelayCommand SetPort5900Command { get; }
    public RelayCommand SetPort5901IphoneCommand { get; }
    public RelayCommand SaveCommand { get; }
    public RelayCommand CancelCommand { get; }

    public VncEditorViewModel(RdpSyncWorkspace workspace, VncProfile? existing, Action onSaved, Action onCancel)
    {
        _workspace = workspace;
        _existing = existing;
        _onSaved = onSaved;
        _onCancel = onCancel;

        _beforeState = workspace.VncStore.Read();
        _sshHosts = workspace.CreateLocalSshCoordinator().ReadLocalMetadata();
        SshHostLabels = _sshHosts.Count > 0
            ? _sshHosts.Select(s => $"{s.Name}  ·  {s.Username}@{s.Host}:{s.Port}").ToArray()
            : ["（当前暂无本地 SSH 主机，请先新建或同步 SSH）"];

        var p = existing ?? new VncProfile();
        HasSavedPassword = existing != null && _beforeState.Passwords.ContainsKey(existing.Id);
        _name = p.Name;
        _connectionModeIndex = p.Tunneled ? 1 : 0;
        _selectedSshIndex = Math.Max(0, _sshHosts.ToList().FindIndex(s => s.Id == p.SshProfileId));
        _host = p.Host;
        _portText = p.Port.ToString(CultureInfo.InvariantCulture);
        _username = p.Username;
        _targetOsIndex = Math.Max(0, Array.IndexOf(Systems, p.TargetOs));
        _scaleModeIndex = Math.Max(0, Array.IndexOf(Scales, p.ScaleMode));
        _qualityPresetIndex = Math.Max(0, Array.IndexOf(Qualities, p.QualityPreset));
        _inputModeIndex = Math.Max(0, Array.IndexOf(Inputs, p.InputMode));
        _viewOnly = p.ViewOnly;
        _clipboardSync = p.ClipboardSync;
        _group = p.Group;
        _tagsText = string.Join(", ", p.Tags);

        SetPort5900Command = new RelayCommand(_ => PortText = "5900");
        SetPort5901IphoneCommand = new RelayCommand(_ =>
        {
            PortText = "5901";
            TargetOsIndex = 1;
        });
        SaveCommand = new RelayCommand(_ => Save());
        CancelCommand = new RelayCommand(_ => _onCancel());
    }

    public bool Save()
    {
        try
        {
            if (!int.TryParse(PortText.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port is < 1 or > 65535)
                throw new FormatException("请输入 1 ~ 65535 之间的端口号。");
            if (IsCreateMode && IsSshTunnel && _sshHosts.Count == 0)
                throw new FormatException("请先添加或同步至少一台 SSH 跳板主机。");

            var original = _existing ?? new VncProfile();
            var host = Host.Trim();
            if (host.StartsWith('[') && host.EndsWith(']'))
                host = host[1..^1];

            string? sshId = null;
            if (IsSshTunnel)
            {
                sshId = original.SshProfileId
                    ?? (_selectedSshIndex >= 0 && _selectedSshIndex < _sshHosts.Count ? _sshHosts[_selectedSshIndex].Id : null);
            }

            var row = original with
            {
                Name = Name.Trim(),
                ConnectionMode = IsSshTunnel ? "ssh_tunnel" : "direct",
                SshProfileId = sshId,
                Host = IsCreateMode ? host : original.Host,
                Port = IsCreateMode ? port : original.Port,
                Username = IsCreateMode ? Username.Trim() : original.Username,
                TargetOs = Systems[Math.Clamp(TargetOsIndex, 0, Systems.Length - 1)],
                ScaleMode = Scales[Math.Clamp(ScaleModeIndex, 0, Scales.Length - 1)],
                QualityPreset = Qualities[Math.Clamp(QualityPresetIndex, 0, Qualities.Length - 1)],
                InputMode = Inputs[Math.Clamp(InputModeIndex, 0, Inputs.Length - 1)],
                ViewOnly = ViewOnly,
                ClipboardSync = ClipboardSync,
                Group = Group.Trim(),
                Tags = TagsText.Split(new char[] { ',', '，' }, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries),
            };
            row.Validate();

            if (Encoding.UTF8.GetByteCount(Password) > 4096)
                throw new FormatException("VNC 密码长度不能超过 4096 字节。");
            if (!string.IsNullOrEmpty(Password) && ForgetSavedPassword)
                throw new FormatException("输入新密码时请取消勾选“清除已保存密码”。");

            var secretArg = ForgetSavedPassword ? string.Empty : (string.IsNullOrEmpty(Password) ? null : Password);
            _workspace.VncStore.Edit(current =>
            {
                if (VncProfileCodec.Encode(_beforeState.Profiles) != VncProfileCodec.Encode(current.Profiles))
                    throw VncState.Conflict();
                return current.Upsert(row, secretArg);
            });

            _onSaved();
            return true;
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
            return false;
        }
    }
}

public sealed class ScrcpyEditorViewModel : ObservableObject
{
    private readonly RdpSyncWorkspace _workspace;
    private readonly ScrcpyProfile? _existing;
    private readonly IReadOnlyList<SshProfileWire> _sshHosts;
    private readonly Action _onSaved;
    private readonly Action _onCancel;

    private string _name;
    private string _group;
    private int _connectionModeIndex;
    private int _sshSourceIndex;
    private int _selectedLinkedSshIndex;
    private string _sshHost;
    private string _sshPortText;
    private string _sshUsername;
    private int _sshAuthMethodIndex;
    private string _sshPassword = string.Empty;
    private string _sshPrivateKeyText = string.Empty;
    private string _sshPassphrase = string.Empty;
    private bool _clearSavedCredential;
    private string _adbHost;
    private string _adbPortText;
    private string _usbSerial;
    private int _qualityPresetIndex;
    private int _videoCodecIndex;
    private int _displayScaleIndex;
    private int _audioCodecIndex;
    private bool _audioEnabled;
    private bool _clipboardAutosync;
    private bool _stayAwake;
    private bool _turnScreenOff;
    private bool _showTouches;
    private bool _newDisplayEnabled;
    private string _newDisplaySpec;
    private string _errorMessage = string.Empty;

    public string Title => _existing == null ? "新建远程手机 (Scrcpy)" : "编辑远程手机 (Scrcpy)";
    public bool HasSavedCredential { get; }

    public IReadOnlyList<string> ConnectionModeOptions { get; } = ["SSH 隧道（云手机 / 跨网推荐）", "无线 ADB (TCP 直连)", "USB 有线直连"];
    public IReadOnlyList<string> SshSourceOptions { get; } = ["复用已保存的 SSH 主机", "单独填写 SSH 隧道主机与凭据"];
    public IReadOnlyList<string> LinkedSshLabels { get; }
    public IReadOnlyList<string> SshAuthOptions { get; } = ["SSH 密码认证", "SSH 私钥认证"];
    public IReadOnlyList<string> QualityPresetOptions { get; } = ["自动适配 (Auto)", "流畅 720p", "均衡 1080p", "原画无损", "自定义码率"];
    public IReadOnlyList<string> VideoCodecOptions { get; } = ["H.264 (兼容性最佳)", "H.265 / HEVC", "AV1"];
    public IReadOnlyList<string> DisplayScaleOptions { get; } = ["等比适应窗口 (Fit)", "铺满画面 (Fill)"];
    public IReadOnlyList<string> AudioCodecOptions { get; } = ["Opus (低延迟推荐)", "AAC", "RAW PCM"];

    public string Name { get => _name; set => SetProperty(ref _name, value); }
    public string Group { get => _group; set => SetProperty(ref _group, value); }

    public int ConnectionModeIndex
    {
        get => _connectionModeIndex;
        set
        {
            if (SetProperty(ref _connectionModeIndex, value))
            {
                RaisePropertyChanged(nameof(IsSshTunnelMode));
                RaisePropertyChanged(nameof(IsTcpOrTunnelMode));
                RaisePropertyChanged(nameof(IsUsbMode));
                RaisePropertyChanged(nameof(IsInlineSshFieldsVisible));
                RaisePropertyChanged(nameof(IsLinkedSshPickerVisible));
            }
        }
    }

    public int SshSourceIndex
    {
        get => _sshSourceIndex;
        set
        {
            if (SetProperty(ref _sshSourceIndex, value))
            {
                RaisePropertyChanged(nameof(IsInlineSshFieldsVisible));
                RaisePropertyChanged(nameof(IsLinkedSshPickerVisible));
            }
        }
    }

    public bool IsSshTunnelMode => _connectionModeIndex == 0;
    public bool IsTcpOrTunnelMode => _connectionModeIndex is 0 or 1;
    public bool IsUsbMode => _connectionModeIndex == 2;
    public bool IsLinkedSshPickerVisible => IsSshTunnelMode && _sshSourceIndex == 0;
    public bool IsInlineSshFieldsVisible => IsSshTunnelMode && _sshSourceIndex == 1;

    public int SelectedLinkedSshIndex { get => _selectedLinkedSshIndex; set => SetProperty(ref _selectedLinkedSshIndex, value); }
    public string SshHost { get => _sshHost; set => SetProperty(ref _sshHost, value); }
    public string SshPortText { get => _sshPortText; set => SetProperty(ref _sshPortText, value); }
    public string SshUsername { get => _sshUsername; set => SetProperty(ref _sshUsername, value); }

    public int SshAuthMethodIndex
    {
        get => _sshAuthMethodIndex;
        set
        {
            if (SetProperty(ref _sshAuthMethodIndex, value))
            {
                RaisePropertyChanged(nameof(IsInlinePasswordVisible));
                RaisePropertyChanged(nameof(IsInlinePrivateKeyVisible));
            }
        }
    }

    public bool IsInlinePasswordVisible => _sshAuthMethodIndex == 0;
    public bool IsInlinePrivateKeyVisible => _sshAuthMethodIndex == 1;

    public string SshPassword { get => _sshPassword; set => SetProperty(ref _sshPassword, value); }
    public string SshPrivateKeyText { get => _sshPrivateKeyText; set => SetProperty(ref _sshPrivateKeyText, value); }
    public string SshPassphrase { get => _sshPassphrase; set => SetProperty(ref _sshPassphrase, value); }
    public bool ClearSavedCredential { get => _clearSavedCredential; set => SetProperty(ref _clearSavedCredential, value); }

    public string AdbHost { get => _adbHost; set => SetProperty(ref _adbHost, value); }
    public string AdbPortText { get => _adbPortText; set => SetProperty(ref _adbPortText, value); }
    public string UsbSerial { get => _usbSerial; set => SetProperty(ref _usbSerial, value); }

    public int QualityPresetIndex { get => _qualityPresetIndex; set => SetProperty(ref _qualityPresetIndex, value); }
    public int VideoCodecIndex { get => _videoCodecIndex; set => SetProperty(ref _videoCodecIndex, value); }
    public int DisplayScaleIndex { get => _displayScaleIndex; set => SetProperty(ref _displayScaleIndex, value); }
    public int AudioCodecIndex { get => _audioCodecIndex; set => SetProperty(ref _audioCodecIndex, value); }

    public bool AudioEnabled { get => _audioEnabled; set => SetProperty(ref _audioEnabled, value); }
    public bool ClipboardAutosync { get => _clipboardAutosync; set => SetProperty(ref _clipboardAutosync, value); }
    public bool StayAwake { get => _stayAwake; set => SetProperty(ref _stayAwake, value); }
    public bool TurnScreenOff { get => _turnScreenOff; set => SetProperty(ref _turnScreenOff, value); }
    public bool ShowTouches { get => _showTouches; set => SetProperty(ref _showTouches, value); }
    public bool NewDisplayEnabled { get => _newDisplayEnabled; set => SetProperty(ref _newDisplayEnabled, value); }
    public string NewDisplaySpec { get => _newDisplaySpec; set => SetProperty(ref _newDisplaySpec, value); }

    public string ErrorMessage
    {
        get => _errorMessage;
        set { if (SetProperty(ref _errorMessage, value)) RaisePropertyChanged(nameof(HasError)); }
    }

    public bool HasError => !string.IsNullOrWhiteSpace(_errorMessage);

    public RelayCommand SaveCommand { get; }
    public RelayCommand CancelCommand { get; }

    public ScrcpyEditorViewModel(RdpSyncWorkspace workspace, ScrcpyProfile? existing, Action onSaved, Action onCancel)
    {
        _workspace = workspace;
        _existing = existing;
        _onSaved = onSaved;
        _onCancel = onCancel;

        _sshHosts = workspace.CreateLocalSshCoordinator().ReadLocalMetadata();
        LinkedSshLabels = _sshHosts.Count > 0
            ? _sshHosts.Select(s => $"{s.Name}  ·  {s.Username}@{s.Host}:{s.Port}").ToArray()
            : ["（当前暂无本地 SSH 主机，可改选“单独填写 SSH 隧道参数”）"];

        var p = existing ?? new ScrcpyProfile();
        HasSavedCredential = existing != null && workspace.ScrcpyCredentials.HasAnyCredential(existing.Id);

        _name = p.Name;
        _group = p.Group;
        _connectionModeIndex = p.ConnectionMode switch
        {
            ScrcpyConnectionMode.Tcp => 1,
            ScrcpyConnectionMode.Usb => 2,
            _ => 0,
        };

        var linkedIdx = !string.IsNullOrEmpty(p.LinkedSshProfileId)
            ? _sshHosts.ToList().FindIndex(s => s.Id == p.LinkedSshProfileId)
            : -1;
        _sshSourceIndex = (!string.IsNullOrEmpty(p.LinkedSshProfileId) || (existing == null && _sshHosts.Count > 0)) ? 0 : 1;
        _selectedLinkedSshIndex = Math.Max(0, linkedIdx);

        _sshHost = p.SshHost;
        _sshPortText = p.SshPort.ToString(CultureInfo.InvariantCulture);
        _sshUsername = string.IsNullOrWhiteSpace(p.SshUsername) ? "root" : p.SshUsername;
        _sshAuthMethodIndex = p.SshAuthMethod == ScrcpySshAuthMethod.PrivateKey ? 1 : 0;

        _adbHost = p.EffectiveAdbHost;
        _adbPortText = p.EffectiveAdbPort.ToString(CultureInfo.InvariantCulture);
        _usbSerial = p.UsbSerial;

        _qualityPresetIndex = p.QualityPreset switch
        {
            ScrcpyQualityPreset.Fast720p => 1,
            ScrcpyQualityPreset.Balanced1080p => 2,
            ScrcpyQualityPreset.Original => 3,
            ScrcpyQualityPreset.Custom => 4,
            _ => 0,
        };
        _videoCodecIndex = p.VideoCodec switch
        {
            ScrcpyVideoCodec.H265 => 1,
            ScrcpyVideoCodec.Av1 => 2,
            _ => 0,
        };
        _displayScaleIndex = p.DisplayScaleMode == ScrcpyDisplayScaleMode.Fill ? 1 : 0;
        _audioCodecIndex = p.AudioCodec switch
        {
            ScrcpyAudioCodec.Aac => 1,
            ScrcpyAudioCodec.Raw => 2,
            _ => 0,
        };

        _audioEnabled = p.AudioEnabled;
        _clipboardAutosync = p.ClipboardAutosync;
        _stayAwake = p.StayAwake;
        _turnScreenOff = p.TurnScreenOff;
        _showTouches = p.ShowTouches;
        _newDisplayEnabled = p.NewDisplayEnabled;
        _newDisplaySpec = p.NewDisplaySpec ?? string.Empty;

        SaveCommand = new RelayCommand(_ => Save());
        CancelCommand = new RelayCommand(_ => _onCancel());
    }

    public bool Save()
    {
        try
        {
            if (!int.TryParse(AdbPortText.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var adbPort) || adbPort is < 1 or > 65535)
                throw new FormatException("ADB 端口必须为 1 ~ 65535 之间的整数。");
            if (!int.TryParse(SshPortText.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var sshPort) || sshPort is < 1 or > 65535)
                sshPort = 22;

            var mode = ConnectionModeIndex switch
            {
                1 => ScrcpyConnectionMode.Tcp,
                2 => ScrcpyConnectionMode.Usb,
                _ => ScrcpyConnectionMode.SshTunnel,
            };

            string? linkedId = null;
            string sshHost = string.Empty;
            string sshUser = string.Empty;

            if (mode == ScrcpyConnectionMode.SshTunnel)
            {
                if (_sshSourceIndex == 0)
                {
                    if (_sshHosts.Count == 0 || SelectedLinkedSshIndex < 0 || SelectedLinkedSshIndex >= _sshHosts.Count)
                        throw new FormatException("请选择要复用的 SSH 主机，或切换为“单独填写 SSH 隧道参数”。");
                    linkedId = _sshHosts[SelectedLinkedSshIndex].Id;
                }
                else
                {
                    sshHost = SshHost.Trim();
                    sshUser = SshUsername.Trim();
                }
            }

            var preset = QualityPresetIndex switch
            {
                1 => ScrcpyQualityPreset.Fast720p,
                2 => ScrcpyQualityPreset.Balanced1080p,
                3 => ScrcpyQualityPreset.Original,
                4 => ScrcpyQualityPreset.Custom,
                _ => ScrcpyQualityPreset.Auto,
            };

            var (maxSize, bitRate) = preset switch
            {
                ScrcpyQualityPreset.Fast720p => (1280, 4_000_000),
                ScrcpyQualityPreset.Original => (0, 16_000_000),
                _ => (_existing?.MaxSize ?? 1920, _existing?.VideoBitRate ?? 8_000_000),
            };

            var all = _workspace.ScrcpyStore.LoadAll();
            var sortOrder = _existing?.SortOrder ?? (all.Select(x => x.SortOrder).DefaultIfEmpty(-1).Max() + 1);
            var cleanAdbHost = string.IsNullOrWhiteSpace(AdbHost) ? "127.0.0.1" : AdbHost.Trim();

            var profile = (_existing ?? new ScrcpyProfile()) with
            {
                Name = Name.Trim(),
                Group = Group.Trim(),
                SortOrder = sortOrder,
                ConnectionMode = mode,
                AdbHost = cleanAdbHost,
                AdbPort = adbPort,
                RemoteAdbHost = cleanAdbHost,
                RemoteAdbPort = adbPort,
                UsbSerial = mode == ScrcpyConnectionMode.Usb ? UsbSerial.Trim() : string.Empty,
                LinkedSshProfileId = linkedId,
                SshHost = sshHost,
                SshPort = sshPort,
                SshUsername = sshUser,
                SshAuthMethod = SshAuthMethodIndex == 1 ? ScrcpySshAuthMethod.PrivateKey : ScrcpySshAuthMethod.Password,
                QualityPreset = preset,
                MaxSize = maxSize,
                VideoBitRate = bitRate,
                VideoCodec = VideoCodecIndex switch
                {
                    1 => ScrcpyVideoCodec.H265,
                    2 => ScrcpyVideoCodec.Av1,
                    _ => ScrcpyVideoCodec.H264,
                },
                DisplayScaleMode = DisplayScaleIndex == 1 ? ScrcpyDisplayScaleMode.Fill : ScrcpyDisplayScaleMode.Fit,
                AudioCodec = AudioCodecIndex switch
                {
                    1 => ScrcpyAudioCodec.Aac,
                    2 => ScrcpyAudioCodec.Raw,
                    _ => ScrcpyAudioCodec.Opus,
                },
                AudioEnabled = AudioEnabled,
                ClipboardAutosync = ClipboardAutosync,
                StayAwake = StayAwake,
                TurnScreenOff = TurnScreenOff,
                ShowTouches = ShowTouches,
                NewDisplayEnabled = NewDisplayEnabled,
                NewDisplaySpec = NewDisplayEnabled && !string.IsNullOrWhiteSpace(NewDisplaySpec) ? NewDisplaySpec.Trim() : null,
            };

            profile.Validate();
            _workspace.ScrcpyStore.Upsert(profile);

            if (ClearSavedCredential || !string.IsNullOrEmpty(linkedId))
            {
                if (ClearSavedCredential)
                    _workspace.ScrcpyCredentials.Delete(profile.Id);
            }
            else if (mode == ScrcpyConnectionMode.SshTunnel)
            {
                if (SshAuthMethodIndex == 0 && !string.IsNullOrEmpty(SshPassword))
                {
                    _workspace.ScrcpyCredentials.SaveSshPassword(profile.Id, SshPassword);
                }
                else if (SshAuthMethodIndex == 1 && !string.IsNullOrWhiteSpace(SshPrivateKeyText))
                {
                    var keyBytes = new UTF8Encoding(false, true).GetBytes(SshPrivateKeyText.Trim() + "\n");
                    _workspace.ScrcpyCredentials.SaveSshPrivateKey(
                        profile.Id,
                        keyBytes,
                        string.IsNullOrEmpty(SshPassphrase) ? null : SshPassphrase);
                }
            }

            _onSaved();
            return true;
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
            return false;
        }
    }
}

public sealed class WirelessPairDialogViewModel : ObservableObject
{
    private readonly RdpSyncWorkspace _workspace;
    private readonly Action<string> _onPaired;
    private readonly Action _onCancel;

    private string _deviceName = "无线 Android 设备";
    private string _host = "192.168.1.50";
    private string _pairingPortText = "37123";
    private string _pairingCode = string.Empty;
    private string _connectPortText = "5555";
    private string _errorMessage = string.Empty;

    public string DeviceName { get => _deviceName; set => SetProperty(ref _deviceName, value); }
    public string Host { get => _host; set => SetProperty(ref _host, value); }
    public string PairingPortText { get => _pairingPortText; set => SetProperty(ref _pairingPortText, value); }
    public string PairingCode { get => _pairingCode; set => SetProperty(ref _pairingCode, value); }
    public string ConnectPortText { get => _connectPortText; set => SetProperty(ref _connectPortText, value); }

    public string ErrorMessage
    {
        get => _errorMessage;
        set { if (SetProperty(ref _errorMessage, value)) RaisePropertyChanged(nameof(HasError)); }
    }

    public bool HasError => !string.IsNullOrWhiteSpace(_errorMessage);

    public RelayCommand SaveWirelessCardCommand { get; }
    public RelayCommand CancelCommand { get; }

    public WirelessPairDialogViewModel(RdpSyncWorkspace workspace, Action<string> onPaired, Action onCancel)
    {
        _workspace = workspace;
        _onPaired = onPaired;
        _onCancel = onCancel;
        SaveWirelessCardCommand = new RelayCommand(_ => SaveCard());
        CancelCommand = new RelayCommand(_ => _onCancel());
    }

    private void SaveCard()
    {
        try
        {
            var cleanHost = Host.Trim();
            if (!ScrcpyProfile.HostRegex.IsMatch(cleanHost))
                throw new FormatException("请输入有效的局域网 IPv4 / IPv6 地址。");
            if (!int.TryParse(ConnectPortText.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var adbPort) || adbPort is < 1 or > 65535)
                throw new FormatException("无线调试连接端口必须在 1 ~ 65535 之间。");

            var all = _workspace.ScrcpyStore.LoadAll();
            var sortOrder = all.Select(x => x.SortOrder).DefaultIfEmpty(-1).Max() + 1;
            var profile = new ScrcpyProfile
            {
                Name = string.IsNullOrWhiteSpace(DeviceName) ? $"Android ({cleanHost})" : DeviceName.Trim(),
                ConnectionMode = ScrcpyConnectionMode.Tcp,
                AdbHost = cleanHost,
                AdbPort = adbPort,
                RemoteAdbHost = cleanHost,
                RemoteAdbPort = adbPort,
                SortOrder = sortOrder,
            };
            profile.Validate();
            _workspace.ScrcpyStore.Upsert(profile);
            string pairSummary = string.Empty;
            if (!string.IsNullOrWhiteSpace(PairingCode) &&
                int.TryParse(PairingPortText.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var pairPort) &&
                pairPort is >= 1 and <= 65535)
            {
                var bridge = new AdbHostBridgeClient();
                var outText = bridge.PairWirelessAsync(cleanHost, pairPort, PairingCode.Trim()).GetAwaiter().GetResult();
                pairSummary = $"（已完成 ADB 配对：{outText}）";
            }
            _onPaired($"已保存无线调试设备卡片“{profile.Name}”({cleanHost}:{adbPort}){pairSummary}");
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
        }
    }
}

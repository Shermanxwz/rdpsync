// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Linq;
using RdpSync.Linux.Core.Rdp;
using RdpSync.Linux.Core.Scrcpy;
using RdpSync.Linux.Core.Ssh;
using RdpSync.Linux.Core.Vnc;

namespace RdpSync.Linux.ViewModels;

public enum ProtocolTabKind
{
    Rdp,
    Ssh,
    Vnc,
    Scrcpy,
}

public sealed class DeviceCardViewModel : ObservableObject
{
    private bool _isReorderMode;
    private bool _canMoveTop;
    private bool _canMovePrev;
    private bool _canMoveNext;

    public ProtocolTabKind Protocol { get; init; }
    public string Id { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public string ProtocolIconText { get; init; } = "RDP";
    public string CapabilityBadgeText { get; init; } = string.Empty;
    public string ProtocolSpecText { get; init; } = string.Empty;
    public string EndpointText { get; init; } = string.Empty;
    public string TagsText { get; init; } = string.Empty;
    public bool HasTags => !string.IsNullOrWhiteSpace(TagsText);
    public bool HasFilesAction { get; init; }
    public string FilesActionLabel { get; init; } = "SFTP";
    public object RawProfile { get; init; } = null!;

    public bool IsReorderMode
    {
        get => _isReorderMode;
        set
        {
            if (SetProperty(ref _isReorderMode, value))
                RaisePropertyChanged(nameof(IsNormalMode));
        }
    }

    public bool IsNormalMode => !_isReorderMode;

    public bool CanMoveTop
    {
        get => _canMoveTop;
        set => SetProperty(ref _canMoveTop, value);
    }

    public bool CanMovePrev
    {
        get => _canMovePrev;
        set => SetProperty(ref _canMovePrev, value);
    }

    public bool CanMoveNext
    {
        get => _canMoveNext;
        set => SetProperty(ref _canMoveNext, value);
    }

    public bool MatchesQuery(string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return true;
        return DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase)
            || EndpointText.Contains(query, StringComparison.OrdinalIgnoreCase)
            || ProtocolSpecText.Contains(query, StringComparison.OrdinalIgnoreCase)
            || CapabilityBadgeText.Contains(query, StringComparison.OrdinalIgnoreCase)
            || TagsText.Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    public static DeviceCardViewModel FromRdp(RdpDeviceProfile p)
    {
        var hasPw = !string.IsNullOrEmpty(p.EncryptedPassword);
        var resText = p.ResizeMode == RdpResizeMode.AutoResize ? "自适应窗口" : $"{p.Width}×{p.Height}";
        return new DeviceCardViewModel
        {
            Protocol = ProtocolTabKind.Rdp,
            Id = p.Id,
            DisplayName = p.EffectiveDisplayName,
            ProtocolIconText = "RDP",
            CapabilityBadgeText = hasPw ? "已存凭据" : "连接时询问",
            ProtocolSpecText = $"RDP · {p.Port} · {resText}",
            EndpointText = p.EndpointDisplay,
            TagsText = p.Tags.Count > 0 ? string.Join(" · ", p.Tags) : p.Domain,
            HasFilesAction = false,
            RawProfile = p,
        };
    }

    public static DeviceCardViewModel FromSsh(SshProfileWire p, SshSavedCredentialInfo cred)
    {
        var authBadge = cred.Kind switch
        {
            SshSavedCredentialKind.PrivateKey => "私钥 · SFTP",
            SshSavedCredentialKind.Password => "密码 · SFTP",
            _ => "SSH · SFTP",
        };
        var tags = string.IsNullOrWhiteSpace(p.Group)
            ? string.Join(" · ", p.Tags)
            : (p.Tags.Count > 0 ? $"{p.Group} · {string.Join(" · ", p.Tags)}" : p.Group);

        return new DeviceCardViewModel
        {
            Protocol = ProtocolTabKind.Ssh,
            Id = p.Id,
            DisplayName = p.Name,
            ProtocolIconText = "SSH",
            CapabilityBadgeText = authBadge,
            ProtocolSpecText = $"SSH · {p.Port}",
            EndpointText = $"{p.Username}@{SshEndpoint.Parse(p.Host, p.Port).Label}",
            TagsText = tags,
            HasFilesAction = true,
            FilesActionLabel = "SFTP",
            RawProfile = p,
        };
    }

    public static DeviceCardViewModel FromVnc(VncProfile p, bool hasPassword)
    {
        var modeText = (p.Tunneled ? "SSH 隧道" : "TCP 直连")
            + (p.ViewOnly ? " · 只读" : string.Empty)
            + (hasPassword ? " · 已存密码" : string.Empty);
        var tags = string.IsNullOrWhiteSpace(p.Group)
            ? string.Join(" · ", p.Tags)
            : (p.Tags.Count > 0 ? $"{p.Group} · {string.Join(" · ", p.Tags)}" : p.Group);

        return new DeviceCardViewModel
        {
            Protocol = ProtocolTabKind.Vnc,
            Id = p.Id,
            DisplayName = p.Name,
            ProtocolIconText = "VNC",
            CapabilityBadgeText = p.OsLabel,
            ProtocolSpecText = modeText,
            EndpointText = string.IsNullOrWhiteSpace(p.Username) ? p.Address : $"{p.Username}@{p.Address}",
            TagsText = tags,
            HasFilesAction = p.Tunneled,
            FilesActionLabel = "SFTP",
            RawProfile = p,
        };
    }

    public static DeviceCardViewModel FromScrcpy(ScrcpyProfile p, bool hasSavedSecret)
    {
        var modeBadge = p.ConnectionMode switch
        {
            ScrcpyConnectionMode.SshTunnel => "SSH 隧道",
            ScrcpyConnectionMode.Tcp => "无线 TCP",
            ScrcpyConnectionMode.Usb => "USB 直连",
            _ => "Scrcpy",
        };
        var codec = p.VideoCodec switch
        {
            ScrcpyVideoCodec.H265 => "H.265",
            ScrcpyVideoCodec.Av1 => "AV1",
            _ => "H.264",
        };
        var preset = p.QualityPreset switch
        {
            ScrcpyQualityPreset.Fast720p => "流畅 720p",
            ScrcpyQualityPreset.Balanced1080p => "均衡 1080p",
            ScrcpyQualityPreset.Original => "原画无损",
            ScrcpyQualityPreset.Custom => $"{p.MaxSize}p/{p.MaxFps}fps",
            _ => "自动画质",
        };
        var credSuffix = hasSavedSecret || !string.IsNullOrEmpty(p.LinkedSshProfileId) ? " · 已就绪" : string.Empty;

        return new DeviceCardViewModel
        {
            Protocol = ProtocolTabKind.Scrcpy,
            Id = p.Id,
            DisplayName = p.Name,
            ProtocolIconText = "手机",
            CapabilityBadgeText = modeBadge,
            ProtocolSpecText = $"{codec} · {preset}{credSuffix}",
            EndpointText = p.EndpointSummary(),
            TagsText = p.Group,
            HasFilesAction = true,
            FilesActionLabel = "文件",
            RawProfile = p,
        };
    }
}

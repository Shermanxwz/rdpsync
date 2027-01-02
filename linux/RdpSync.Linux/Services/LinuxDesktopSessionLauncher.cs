// SPDX-License-Identifier: GPL-3.0-only
using System;
using Avalonia.Threading;
using RdpSync.Linux.Core.Rdp;
using RdpSync.Linux.Core.Scrcpy;
using RdpSync.Linux.Core.Session;
using RdpSync.Linux.Core.Ssh;
using RdpSync.Linux.Core.Sync;
using RdpSync.Linux.Core.Vnc;
using RdpSync.Linux.Views.Hosts;

namespace RdpSync.Linux.Services;

/// <summary>
/// M2 production <see cref="ISessionLauncher"/> opening native VNC, SSH PTY Terminal, and SFTP Explorer
/// tabs inside the unified <see cref="SessionTabWindow"/>.
/// </summary>
public sealed class LinuxDesktopSessionLauncher(RdpSyncWorkspace workspace) : ISessionLauncher
{
    private SessionTabWindow? _sessionWindow;

    public SessionTabWindow? ActiveWindow => _sessionWindow;

    public SessionTabWindow EnsureSessionWindow()
    {
        if (_sessionWindow == null || !_sessionWindow.IsVisible)
        {
            _sessionWindow = new SessionTabWindow(workspace);
            _sessionWindow.Closed += (_, _) => _sessionWindow = null;
            _sessionWindow.Show();
        }
        else
        {
            _sessionWindow.Activate();
        }
        return _sessionWindow;
    }

    public VncTabHost OpenVncTab(VncProfile profile)
    {
        var win = EnsureSessionWindow();
        var host = new VncTabHost(workspace, profile);
        win.AddAndStartSession(host);
        return host;
    }

    public SshTerminalTabHost OpenSshTerminalTab(SshProfileWire profile)
    {
        var win = EnsureSessionWindow();
        var host = new SshTerminalTabHost(workspace, profile);
        win.AddAndStartSession(host);
        return host;
    }

    public SshSftpTabHost OpenSshSftpTab(SshProfileWire profile, string? initialLocalDir = null)
    {
        var win = EnsureSessionWindow();
        var host = new SshSftpTabHost(workspace, profile, initialLocalDir);
        win.AddAndStartSession(host);
        return host;
    }

    public SessionLaunchOutcome LaunchRdp(RdpDeviceProfile profile)
    {
        workspace.Logger.Info("Session", $"M4 pending RDP launch: {profile.EffectiveDisplayName}");
        return new SessionLaunchOutcome(
            Handled: true,
            Title: profile.EffectiveDisplayName,
            NoticeMessage: $"已就绪：{profile.EffectiveDisplayName} ({profile.EndpointDisplay}) — 原生 FreeRDP 内嵌会话将在后续里程碑接入。",
            IsPlaceholder: true);
    }

    public SessionLaunchOutcome LaunchSshTerminal(SshProfileWire profile)
    {
        Dispatcher.UIThread.Post(() => OpenSshTerminalTab(profile));
        return new SessionLaunchOutcome(
            Handled: true,
            Title: profile.Name,
            NoticeMessage: $"已在多标签会话工作台中打开 SSH 终端：{profile.Name} ({profile.Username}@{profile.Host}:{profile.Port})",
            IsPlaceholder: false);
    }

    public SessionLaunchOutcome LaunchSshFiles(SshProfileWire profile)
    {
        Dispatcher.UIThread.Post(() => OpenSshSftpTab(profile));
        return new SessionLaunchOutcome(
            Handled: true,
            Title: profile.Name,
            NoticeMessage: $"已在多标签会话工作台中打开 SFTP 文件管理器：{profile.Name}",
            IsPlaceholder: false);
    }

    public SessionLaunchOutcome LaunchVnc(VncProfile profile)
    {
        Dispatcher.UIThread.Post(() => OpenVncTab(profile));
        return new SessionLaunchOutcome(
            Handled: true,
            Title: profile.Name,
            NoticeMessage: $"已在多标签会话工作台中打开原生 VNC 远程桌面：{profile.Name} ({profile.Address})",
            IsPlaceholder: false);
    }

    public SessionLaunchOutcome LaunchVncFiles(VncProfile profile)
    {
        if (profile.Tunneled && !string.IsNullOrEmpty(profile.SshProfileId))
        {
            var jump = System.Linq.Enumerable.FirstOrDefault(
                workspace.CreateLocalSshCoordinator().ReadLocalMetadata(),
                x => x.Id == profile.SshProfileId);
            if (jump != null)
            {
                Dispatcher.UIThread.Post(() => OpenSshSftpTab(jump));
                return new SessionLaunchOutcome(true, jump.Name, $"已打开跳板机 SFTP 文件管理器：{jump.Name}", false);
            }
        }
        return new SessionLaunchOutcome(false, profile.Name, "未找到该 VNC 卡片关联的 SSH 跳板主机。", false);
    }

    public SessionLaunchOutcome LaunchScrcpy(ScrcpyProfile profile)
    {
        workspace.Logger.Info("Session", $"M3 pending Scrcpy launch: {profile.Name}");
        return new SessionLaunchOutcome(
            Handled: true,
            Title: profile.Name,
            NoticeMessage: $"已就绪：{profile.Name} ({profile.EndpointSummary()}) — 原生 Scrcpy 投屏会话将在 M3 阶段接入。",
            IsPlaceholder: true);
    }

    public SessionLaunchOutcome LaunchScrcpyFiles(ScrcpyProfile profile)
    {
        return new SessionLaunchOutcome(
            Handled: true,
            Title: profile.Name,
            NoticeMessage: $"已就绪：{profile.Name} — 远程手机 ADB 文件管理器将在 M3 阶段接入。",
            IsPlaceholder: true);
    }
}

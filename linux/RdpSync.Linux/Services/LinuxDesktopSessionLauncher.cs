// SPDX-License-Identifier: GPL-3.0-only
using System;
using Avalonia.Threading;
using RdpSync.Linux.Core.Rdp;
using RdpSync.Linux.Core.Scrcpy;
using RdpSync.Linux.Core.Session;
using RdpSync.Linux.Core.Ssh;
using RdpSync.Linux.Core.Sync;
using RdpSync.Linux.Core.Vnc;
using System.Threading;
using System.Threading.Tasks;
using RdpSync.Linux.Views.Hosts;
using RdpSync.Linux.Views.Scrcpy;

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

    public RdpTabHost OpenRdpTab(RdpDeviceProfile profile, string? overridePlainPassword = null)
    {
        var win = EnsureSessionWindow();
        var host = new RdpTabHost(workspace, profile, overridePlainPassword);
        win.AddAndStartSession(host);
        return host;
    }

    public SessionLaunchOutcome LaunchRdp(RdpDeviceProfile profile)
    {
        Dispatcher.UIThread.Post(() => OpenRdpTab(profile));
        return new SessionLaunchOutcome(
            Handled: true,
            Title: profile.EffectiveDisplayName,
            NoticeMessage: $"已在多标签会话工作台中打开原生 FreeRDP 远程桌面：{profile.EffectiveDisplayName} ({profile.EndpointDisplay})",
            IsPlaceholder: false);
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

    public ScrcpyTabHost OpenScrcpyTab(
        ScrcpyProfile profile,
        Func<CancellationToken, Task<IAdbTransport>>? customTransportFactory = null)
    {
        var win = EnsureSessionWindow();
        var host = new ScrcpyTabHost(workspace, profile, customTransportFactory);
        win.AddAndStartSession(host);
        return host;
    }

    public SessionLaunchOutcome LaunchScrcpy(ScrcpyProfile profile)
    {
        Dispatcher.UIThread.Post(() => OpenScrcpyTab(profile));
        return new SessionLaunchOutcome(
            Handled: true,
            Title: profile.Name,
            NoticeMessage: $"已在多标签会话工作台中打开原生远程手机投屏：{profile.Name} ({profile.EndpointSummary()})",
            IsPlaceholder: false);
    }

    public SessionLaunchOutcome LaunchScrcpyFiles(ScrcpyProfile profile)
    {
        Dispatcher.UIThread.Post(async () =>
        {
            var win = EnsureSessionWindow();
            var controller = new ScrcpySessionController(workspace.Paths, workspace.Protector);
            try
            {
                if (profile.ConnectionMode == ScrcpyConnectionMode.Usb)
                {
                    await controller.ConnectUsbAsync(profile, enableVideoDecoder: false, enableAudioPlayer: false);
                }
                else
                {
                    await controller.ConnectAsync(
                        profile,
                        ct => TcpAdbTransport.ConnectAsync(profile.AdbHost, profile.AdbPort, ct: ct)
                            .ContinueWith<IAdbTransport>(t => t.Result, ct, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default),
                        enableVideoDecoder: false,
                        enableAudioPlayer: false);
                }

                var explorer = new ScrcpyFileExplorerWindow(controller, profile.Name);
                explorer.Closed += (_, _) => controller.Dispose();
                explorer.Show(win);
            }
            catch
            {
                controller.Dispose();
            }
        });
        return new SessionLaunchOutcome(
            Handled: true,
            Title: profile.Name,
            NoticeMessage: $"正在连接远程手机 ADB 文件管理器：{profile.Name}",
            IsPlaceholder: false);
    }
}

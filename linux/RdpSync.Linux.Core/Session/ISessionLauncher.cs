// SPDX-License-Identifier: GPL-3.0-only
using RdpSync.Linux.Core.Platform;
using RdpSync.Linux.Core.Rdp;
using RdpSync.Linux.Core.Scrcpy;
using RdpSync.Linux.Core.Ssh;
using RdpSync.Linux.Core.Vnc;

namespace RdpSync.Linux.Core.Session;

public sealed record SessionLaunchOutcome(
    bool Handled,
    string Title,
    string NoticeMessage,
    bool IsPlaceholder = false);

/// <summary>
/// Clean protocol session launching seam for M2 (SSH + SFTP), M3 (FreeRDP + VNC), and M4 (Scrcpy + ADB).
/// </summary>
public interface ISessionLauncher
{
    SessionLaunchOutcome LaunchRdp(RdpDeviceProfile profile);
    SessionLaunchOutcome LaunchSshTerminal(SshProfileWire profile);
    SessionLaunchOutcome LaunchSshFiles(SshProfileWire profile);
    SessionLaunchOutcome LaunchVnc(VncProfile profile);
    SessionLaunchOutcome LaunchVncFiles(VncProfile profile);
    SessionLaunchOutcome LaunchScrcpy(ScrcpyProfile profile);
    SessionLaunchOutcome LaunchScrcpyFiles(ScrcpyProfile profile);
}

public sealed class M1PlaceholderSessionLauncher(DiagnosticLogger? logger = null) : ISessionLauncher
{
    public SessionLaunchOutcome LaunchRdp(RdpDeviceProfile profile)
    {
        logger?.Info("Session", $"M1 placeholder launch RDP: {profile.EffectiveDisplayName} ({profile.EndpointDisplay})");
        return new SessionLaunchOutcome(
            Handled: true,
            Title: profile.EffectiveDisplayName,
            NoticeMessage: $"已就绪：{profile.EffectiveDisplayName} ({profile.EndpointDisplay}) — RDP 内嵌会话引擎将在 M3 阶段接入。",
            IsPlaceholder: true);
    }

    public SessionLaunchOutcome LaunchSshTerminal(SshProfileWire profile)
    {
        logger?.Info("Session", $"M1 placeholder launch SSH: {profile.Name} ({profile.Username}@{profile.Host}:{profile.Port})");
        return new SessionLaunchOutcome(
            Handled: true,
            Title: profile.Name,
            NoticeMessage: $"已就绪：{profile.Name} ({profile.Username}@{profile.Host}:{profile.Port}) — SSH 终端会话引擎将在 M2 阶段接入。",
            IsPlaceholder: true);
    }

    public SessionLaunchOutcome LaunchSshFiles(SshProfileWire profile)
    {
        logger?.Info("Session", $"M1 placeholder launch SFTP: {profile.Name}");
        return new SessionLaunchOutcome(
            Handled: true,
            Title: profile.Name,
            NoticeMessage: $"已就绪：{profile.Name} — SFTP 双栏文件管理器将在 M2 阶段接入。",
            IsPlaceholder: true);
    }

    public SessionLaunchOutcome LaunchVnc(VncProfile profile)
    {
        logger?.Info("Session", $"M1 placeholder launch VNC: {profile.Name} ({profile.Address})");
        return new SessionLaunchOutcome(
            Handled: true,
            Title: profile.Name,
            NoticeMessage: $"已就绪：{profile.Name} ({profile.Address}) — VNC 远程桌面引擎将在 M3 阶段接入。",
            IsPlaceholder: true);
    }

    public SessionLaunchOutcome LaunchVncFiles(VncProfile profile)
    {
        logger?.Info("Session", $"M1 placeholder launch VNC SFTP: {profile.Name}");
        return new SessionLaunchOutcome(
            Handled: true,
            Title: profile.Name,
            NoticeMessage: $"已就绪：{profile.Name} — 跳板 SFTP 文件管理器将在 M2/M3 阶段接入。",
            IsPlaceholder: true);
    }

    public SessionLaunchOutcome LaunchScrcpy(ScrcpyProfile profile)
    {
        logger?.Info("Session", $"M1 placeholder launch Scrcpy: {profile.Name} ({profile.EndpointSummary()})");
        return new SessionLaunchOutcome(
            Handled: true,
            Title: profile.Name,
            NoticeMessage: $"已就绪：{profile.Name} ({profile.EndpointSummary()}) — Scrcpy 远程手机投屏将在 M4 阶段接入。",
            IsPlaceholder: true);
    }

    public SessionLaunchOutcome LaunchScrcpyFiles(ScrcpyProfile profile)
    {
        logger?.Info("Session", $"M1 placeholder launch ADB files: {profile.Name}");
        return new SessionLaunchOutcome(
            Handled: true,
            Title: profile.Name,
            NoticeMessage: $"已就绪：{profile.Name} — 远程手机 ADB 文件管理将在 M4 阶段接入。",
            IsPlaceholder: true);
    }
}

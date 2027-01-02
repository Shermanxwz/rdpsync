// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using RdpSync.Linux.Core.Config;
using RdpSync.Linux.Core.Platform;
using RdpSync.Linux.Core.Rdp;
using RdpSync.Linux.Core.Scrcpy;
using RdpSync.Linux.Core.Security;
using RdpSync.Linux.Core.Session;
using RdpSync.Linux.Core.Ssh;
using RdpSync.Linux.Core.Vnc;

namespace RdpSync.Linux.Core.Sync;

public sealed record UnifiedSyncReport(
    bool Success,
    bool HasPartialWarning,
    string SummaryMessage,
    int RdpCount,
    int SshCount,
    int VncCount,
    int ScrcpyCount)
{
    public int TotalDevices => RdpCount + SshCount + VncCount + ScrcpyCount;
}

public sealed class RdpSyncWorkspace
{
    public RdpSyncPaths Paths { get; }
    public LinuxSecretProtector Protector { get; }
    public ConfigurationService ConfigService { get; }
    public LinuxAutostartService Autostart { get; }
    public DiagnosticLogger Logger { get; }
    public RdpSqliteStore RdpStore { get; }
    public RdpWebDavManager RdpWebDav { get; }
    public LocalVncProfiles VncStore { get; }
    public LocalScrcpyProfiles ScrcpyStore { get; }
    public ScrcpyDeviceCredentials ScrcpyCredentials { get; }
    public ISessionLauncher SessionLauncher { get; set; }
    public UnifiedWebDavSyncOrchestrator SyncOrchestrator { get; }

    public RdpSyncWorkspace(RdpSyncPaths paths, bool? allowLibSecret = null, ISessionLauncher? sessionLauncher = null)
    {
        Paths = paths ?? throw new ArgumentNullException(nameof(paths));
        Paths.EnsureDirectories();
        Logger = new DiagnosticLogger(Paths);
        Protector = new LinuxSecretProtector(Paths, allowLibSecret);
        ConfigService = new ConfigurationService(Paths);
        Autostart = new LinuxAutostartService(Paths);
        RdpStore = new RdpSqliteStore(Paths, Protector);
        RdpWebDav = new RdpWebDavManager(RdpStore, Protector);
        VncStore = new LocalVncProfiles(Paths.VncDir, Protector);
        ScrcpyStore = new LocalScrcpyProfiles(Paths.ScrcpyDir);
        ScrcpyCredentials = new ScrcpyDeviceCredentials(Paths.ScrcpyDir, Protector);
        SessionLauncher = sessionLauncher ?? new M1PlaceholderSessionLauncher(Logger);
        SyncOrchestrator = new UnifiedWebDavSyncOrchestrator(this);
    }

    public SshProfileSyncCoordinator CreateLocalSshCoordinator() =>
        SshProfileSyncCoordinator.LocalOnly(Paths.SshDir, Paths.SshPinsDir, Protector);

    public SshProfileSyncCoordinator CreateSyncSshCoordinator(SshProfileDav dav) =>
        SshProfileSyncCoordinator.ForLocalSync(dav, Paths.SshDir, Paths.SshPinsDir, Protector);
}

public sealed class UnifiedWebDavSyncOrchestrator(RdpSyncWorkspace workspace)
{
    public async Task<string> TestConnectionAsync(
        string url,
        string username,
        string password,
        HttpClient? customHttpClient = null,
        CancellationToken ct = default)
    {
        var service = new WebDavSyncService(customHttpClient);
        return await service.TestConnectionAsync(url, username, password, ct).ConfigureAwait(false);
    }

    public async Task<UnifiedSyncReport> SyncAllAsync(
        SyncDirection direction,
        WebDavConfig? overrideConfig = null,
        HttpClient? customHttpClient = null,
        CancellationToken ct = default)
    {
        var config = overrideConfig ?? workspace.ConfigService.Current.WebDav;
        if (!config.IsConfigured(workspace.Protector))
            throw WebDavSyncException.ConfigurationRequired();

        var plainPassword = config.GetPlainPassword(workspace.Protector, out var unavailable);
        if (unavailable || string.IsNullOrEmpty(plainPassword))
            throw WebDavSyncException.ConfigurationRequired();

        var cleanUrl = WebDavSyncService.NormalizeCollectionUrl(config.Url);
        var username = config.UserName.Trim();
        var includePw = config.IncludePasswords;

        var webDavService = new WebDavSyncService(customHttpClient);
        if (direction != SyncDirection.Download)
        {
            await webDavService.EnsureCollectionExistsAsync(cleanUrl, username, plainPassword, ct).ConfigureAwait(false);
        }

        var notes = new List<string>();
        var anyProtocolFoundOnDownload = false;
        var hasWarning = false;

        // 1. RDP (rdpsync_profiles.json / rdpsync_devices.json)
        int rdpCount = workspace.RdpStore.LoadAll().Count;
        try
        {
            var rdpManager = customHttpClient == null
                ? workspace.RdpWebDav
                : new RdpWebDavManager(workspace.RdpStore, workspace.Protector, webDavService);
            var rdpRes = await rdpManager.ExecuteSyncAsync(direction, includePw, config, ct).ConfigureAwait(false);
            rdpCount = rdpRes.TotalCount;
            anyProtocolFoundOnDownload = true;
            notes.Add($"RDP {rdpCount} 台");
        }
        catch (WebDavSyncException ex) when (direction == SyncDirection.Download && ex.StatusCode == 404)
        {
            notes.Add("RDP 云端未建档");
        }

        // 2. SSH (rdpsync_ssh_profiles.json / rdpsync_ssh_devices.json)
        int sshCount = workspace.CreateLocalSshCoordinator().ReadLocalMetadata().Count;
        try
        {
            var sshDav = customHttpClient == null
                ? new SshProfileDav(cleanUrl, username, plainPassword)
                : new SshProfileDav(cleanUrl, username, plainPassword, customHttpClient);
            var sshCoord = workspace.CreateSyncSshCoordinator(sshDav);
            var expectedSsh = sshCoord.ReadLocalMetadata();
            var sshMode = direction switch
            {
                SyncDirection.Upload => SshSyncMode.Upload,
                SyncDirection.Download => SshSyncMode.Download,
                _ => SshSyncMode.Merge,
            };

            if (includePw)
            {
                var sshRes = await sshCoord.SyncPasswordsAsync(sshMode, expectedSsh, ct).ConfigureAwait(false);
                sshCount = sshRes.Hosts;
                anyProtocolFoundOnDownload = true;
                notes.Add(sshRes.PrivateKeys > 0
                    ? $"SSH {sshRes.Hosts} 台（{sshRes.Passwords} 密码/{sshRes.PrivateKeys} 私钥）"
                    : $"SSH {sshRes.Hosts} 台（{sshRes.Passwords} 密码）");
            }
            else
            {
                var mergedSsh = await sshCoord.ReconcileAsync(ct, expectedSsh, sshMode).ConfigureAwait(false);
                sshCount = mergedSsh.Count;
                anyProtocolFoundOnDownload = true;
                notes.Add($"SSH {sshCount} 台");
            }
        }
        catch (SshProfileMergeConflict) when (direction == SyncDirection.Download && workspace.CreateLocalSshCoordinator().ReadLocalMetadata().Count == 0)
        {
            notes.Add("SSH 云端未建档");
        }

        // 3. VNC (rdpsync_vnc_profiles.json / rdpsync_vnc_devices.json)
        int vncCount = workspace.VncStore.Read().Profiles.Count;
        try
        {
            var vncDav = customHttpClient == null
                ? new VncProfileDav(cleanUrl, username, plainPassword)
                : new VncProfileDav(cleanUrl, username, plainPassword, customHttpClient);
            var vncMode = direction switch
            {
                SyncDirection.Upload => VncSyncMode.Upload,
                SyncDirection.Download => VncSyncMode.Download,
                _ => VncSyncMode.Merge,
            };
            var vncState = await workspace.VncStore.SyncAsync(vncDav, vncMode, includePw, ct).ConfigureAwait(false);
            vncCount = vncState.Profiles.Count;
            anyProtocolFoundOnDownload = true;
            notes.Add(includePw && vncState.Passwords.Count > 0
                ? $"VNC {vncCount} 台（{vncState.Passwords.Count} 密码）"
                : $"VNC {vncCount} 台");
        }
        catch (WebDavSyncException ex) when (direction == SyncDirection.Download && ex.StatusCode == 412 && workspace.VncStore.Read().Ancestors.Count == 0)
        {
            notes.Add("VNC 云端未建档");
        }

        // 4. Scrcpy (rdpsync_scrcpy_profiles.json / rdpsync_scrcpy_devices.json)
        int scrcpyCount = workspace.ScrcpyStore.LoadAll().Count;
        try
        {
            var scrcpyDav = customHttpClient == null
                ? new ScrcpyProfileDav(cleanUrl, username, plainPassword)
                : new ScrcpyProfileDav(cleanUrl, username, plainPassword, customHttpClient);
            var scrcpyCoord = new ScrcpySyncCoordinator(workspace.ScrcpyStore, workspace.ScrcpyCredentials, scrcpyDav);
            var scrcpyMode = direction switch
            {
                SyncDirection.Upload => ScrcpySyncMode.Upload,
                SyncDirection.Download => ScrcpySyncMode.Download,
                _ => ScrcpySyncMode.Merge,
            };
            var scrcpyRes = await scrcpyCoord.SyncAsync(scrcpyMode, includePw, ct).ConfigureAwait(false);
            scrcpyCount = scrcpyRes.ProfileCount;
            anyProtocolFoundOnDownload = true;
            notes.Add(includePw && scrcpyRes.PasswordCount > 0
                ? $"远程手机 {scrcpyCount} 台（{scrcpyRes.PasswordCount} 凭据）"
                : $"远程手机 {scrcpyCount} 台");
        }
        catch (FileNotFoundException) when (direction == SyncDirection.Download)
        {
            notes.Add("远程手机云端未建档");
        }

        if (direction == SyncDirection.Download && !anyProtocolFoundOnDownload)
        {
            throw new WebDavSyncException("云端尚未找到任何同步配置文件，请先在已有设备执行“上传到云端”。", 404);
        }

        var verb = direction switch
        {
            SyncDirection.Upload => "已上传到云端",
            SyncDirection.Download => "已从云端拉取",
            _ => "双向合并完成",
        };
        var modeTag = includePw ? "含密码/密钥" : "仅配置";
        var summary = $"{verb}（{modeTag}）：{string.Join(" · ", notes)}";

        config.LastSyncTime = DateTime.Now;
        config.LastSyncSummary = summary;
        if (overrideConfig == null)
            workspace.ConfigService.Save();

        workspace.Logger.Info("WebDAV", summary);
        return new UnifiedSyncReport(true, hasWarning, summary, rdpCount, sshCount, vncCount, scrcpyCount);
    }
}

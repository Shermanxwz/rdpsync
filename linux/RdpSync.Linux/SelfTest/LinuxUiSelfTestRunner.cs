// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using RdpSync.Linux.Core.Rdp;
using RdpSync.Linux.Core.Scrcpy;
using RdpSync.Linux.Core.Ssh;
using RdpSync.Linux.Core.Sync;
using RdpSync.Linux.Core.Testing;
using RdpSync.Linux.Core.Vnc;
using RdpSync.Linux.ViewModels;
using RdpSync.Linux.Views;

namespace RdpSync.Linux.SelfTest;

public static class LinuxUiSelfTestRunner
{
    public sealed class StepArtifact
    {
        public string StepId { get; init; } = string.Empty;
        public string Description { get; init; } = string.Empty;
        public string ScreenshotFile { get; init; } = string.Empty;
        public long FileSizeBytes { get; init; }
        public int Width { get; init; }
        public int Height { get; init; }
        public bool Passed { get; init; }
    }

    public sealed class AcceptanceReport
    {
        public string Milestone { get; init; } = "M4";
        public string TimestampUtc { get; init; } = DateTime.UtcNow.ToString("O");
        public bool AllPassed { get; init; }
        public string ActiveSecretBackend { get; init; } = string.Empty;
        public int PulledTotalDevices { get; init; }
        public int RdpCount { get; init; }
        public int SshCount { get; init; }
        public int VncCount { get; init; }
        public int ScrcpyCount { get; init; }
        public bool NonTruncatingPutSpacePaddingVerified { get; init; }
        public bool AutostartToggleVerified { get; init; }
        public M2LiveVerificationMetrics? M2LiveMetrics { get; init; }
        public M3LiveVerificationMetrics? M3LiveMetrics { get; init; }
        public M4LiveVerificationMetrics? M4LiveMetrics { get; init; }
        public List<StepArtifact> Steps { get; init; } = new();
        public List<string> Errors { get; init; } = new();
    }

    public static async Task<int> RunAsync(MainWindow window, MainWindowViewModel vm, string reportDir)
    {
        Directory.CreateDirectory(reportDir);
        var steps = new List<StepArtifact>();
        var errors = new List<string>();
        bool nonTruncatingVerified = false;
        bool autostartVerified = false;
        M2LiveVerificationMetrics? m2Metrics = null;
        M3LiveVerificationMetrics? m3Metrics = null;
        M4LiveVerificationMetrics? m4Metrics = null;

        try
        {
            await SettleUiAsync(window, 260);

            // Step 01: Initial Empty State (Dark Theme, 1120x720)
            steps.Add(await CaptureStepAsync(window, reportDir, "01-empty-state-dark.png",
                "初始空状态主界面（深色主题 1120x720）"));

            // Spin up a real local loopback non-truncating WebDAV server & seed all 4 protocols (8 files)
            using var mockDav = new LoopbackMockWebDavServer(
                username: "rdpsync-ci",
                password: "ci-" + Guid.NewGuid().ToString("N")[..12],
                simulateNonTruncatingPut: true);

            SeedFourProtocolsInMockDav(mockDav, vm.Workspace);

            // Step 02: Open WebDAV Config Modal, fill credentials & run real Test Connection
            vm.OpenWebDavModal();
            if (vm.WebDavDialog == null)
                throw new InvalidOperationException("WebDAV modal failed to open.");
            vm.WebDavDialog.Url = mockDav.CollectionUrl;
            vm.WebDavDialog.UserName = mockDav.Username;
            vm.WebDavDialog.Password = mockDav.Password;
            vm.WebDavDialog.IncludePasswords = true;
            var testOk = await vm.WebDavDialog.RunTestAsync();
            if (!testOk)
                throw new InvalidOperationException($"WebDAV test connection failed: {vm.WebDavDialog.StatusMessage}");

            await SettleUiAsync(window, 180);
            steps.Add(await CaptureStepAsync(window, reportDir, "02-webdav-config-modal.png",
                "WebDAV 配置弹窗及本地 Mock 服务连接测试通过"));

            if (!vm.WebDavDialog.Save())
                throw new InvalidOperationException("Failed to save WebDAV config.");

            // Step 03: Pull all 4 protocols (RDP + SSH + VNC + Scrcpy) from local non-truncating WebDAV
            var pullReport = await vm.ExecuteWebDavSyncAsync(SyncDirection.Download);
            if (pullReport == null || pullReport.TotalDevices < 8)
                throw new InvalidOperationException("Expected >= 8 synced devices across 4 protocols after WebDAV pull.");

            vm.SelectedTab = ProtocolTabKind.Rdp;
            await SettleUiAsync(window, 200);
            steps.Add(await CaptureStepAsync(window, reportDir, "03-rdp-cards-synced-dark.png",
                "WebDAV 拉取后 RDP 四列响应式卡片视图（深色主题）"));

            // Step 04: Switch to Light Theme
            vm.SelectedThemeIndex = 1;
            await SettleUiAsync(window, 200);
            steps.Add(await CaptureStepAsync(window, reportDir, "04-rdp-cards-light-theme.png",
                "一键切换浅色主题（1:1 Light 调色板）"));

            // Switch back to Dark Theme & test Reorder Mode
            vm.SelectedThemeIndex = 0;
            vm.IsReorderMode = true;
            if (vm.VisibleCards.Count >= 2)
                vm.MoveCard(vm.VisibleCards[1], _ => 0);
            await SettleUiAsync(window, 180);
            steps.Add(await CaptureStepAsync(window, reportDir, "05-reorder-mode-active.png",
                "卡片排序模式（置顶 / 前移 / 后移与顶部排序横幅）"));
            vm.IsReorderMode = false;

            // Verify non-truncating PUT space-padding by deleting 1 RDP card and pushing shorter payload back
            if (vm.VisibleCards.Count >= 3)
            {
                var beforeLen = mockDav.GetRawBytes("rdpsync_devices.json")?.Length ?? 0;
                vm.DeleteCardImmediate(vm.VisibleCards[^1]);
                var pushReport = await vm.ExecuteWebDavSyncAsync(SyncDirection.Upload);
                var afterRaw = mockDav.GetRawBytes("rdpsync_devices.json");
                if (pushReport != null && afterRaw != null && afterRaw.Length == beforeLen && afterRaw[^1] == (byte)' ')
                {
                    // Re-decode padded file to confirm strict JSON EOF acceptance
                    var (decoded, _) = WebDavSyncService.DecodeDevicesWithRepair(afterRaw);
                    nonTruncatingVerified = decoded.Count == 2;
                }
            }

            // Step 06: SSH Tab
            vm.SelectedTab = ProtocolTabKind.Ssh;
            await SettleUiAsync(window, 160);
            steps.Add(await CaptureStepAsync(window, reportDir, "06-ssh-protocol-tab.png",
                "SSH 协议标签页（支持密码与私钥 SFTP 徽标）"));

            // Step 07: VNC Tab
            vm.SelectedTab = ProtocolTabKind.Vnc;
            await SettleUiAsync(window, 160);
            steps.Add(await CaptureStepAsync(window, reportDir, "07-vnc-protocol-tab.png",
                "VNC 协议标签页（TCP 直连与 SSH 隧道跳板）"));

            // Step 08: Scrcpy (远程手机) Tab with Wireless Pair & Scan USB buttons
            vm.SelectedTab = ProtocolTabKind.Scrcpy;
            await SettleUiAsync(window, 160);
            steps.Add(await CaptureStepAsync(window, reportDir, "08-scrcpy-phone-tab.png",
                "远程手机 (Scrcpy) 标签页及无线配对/扫描 USB 快捷栏"));

            // Step 09: RDP Edit Modal with Advanced Options expanded
            vm.SelectedTab = ProtocolTabKind.Rdp;
            await SettleUiAsync(window, 100);
            if (vm.VisibleCards.Count > 0)
            {
                vm.OpenEditModal(vm.VisibleCards[0]);
                if (vm.RdpEditor != null)
                    vm.RdpEditor.IsAdvancedExpanded = true;
                await SettleUiAsync(window, 180);
                steps.Add(await CaptureStepAsync(window, reportDir, "09-rdp-edit-advanced-modal.png",
                    "RDP 编辑弹窗及高级分辨率/重定向参数展开态"));
                vm.CloseAllModals();
            }

            // Step 10: Scrcpy Edit Modal
            vm.SelectedTab = ProtocolTabKind.Scrcpy;
            await SettleUiAsync(window, 100);
            if (vm.VisibleCards.Count > 0)
            {
                vm.OpenEditModal(vm.VisibleCards[0]);
                await SettleUiAsync(window, 180);
                steps.Add(await CaptureStepAsync(window, reportDir, "10-scrcpy-edit-modal.png",
                    "远程手机 (Scrcpy) 隧道与编解码参数编辑弹窗"));
                vm.CloseAllModals();
            }

            // Step 11: Inline Settings Page + Autostart toggle check
            vm.IsSettingsPageOpen = true;
            vm.IsAutostartEnabled = true;
            autostartVerified = vm.Workspace.Autostart.IsEnabled() && File.Exists(vm.Workspace.Autostart.DesktopFilePath);
            await SettleUiAsync(window, 180);
            steps.Add(await CaptureStepAsync(window, reportDir, "11-inline-settings-page.png",
                "内联设置页（主题/多语言/开机自启/托盘策略/加密后端状态）"));
            vm.IsAutostartEnabled = false;
            autostartVerified = autostartVerified && !vm.Workspace.Autostart.IsEnabled();
            vm.IsSettingsPageOpen = false;

            // Step 12: Narrow Window Responsive Layout (480x640)
            vm.SelectedTab = ProtocolTabKind.Ssh;
            window.Width = 480;
            window.Height = 640;
            vm.UpdateViewportWidth(480);
            await SettleUiAsync(window, 260);
            steps.Add(await CaptureStepAsync(window, reportDir, "12-narrow-responsive-480x640.png",
                "窄窗自适应单列紧凑布局（480x640 零裁切验证）"));

            // Milestone 2 Live Real-Process E2E Loop (Xvnc + sshd + SFTP + Fullscreen Orb + Key Change Block)
            m2Metrics = await LinuxM2LiveE2ERunner.ExecuteLiveSuiteAsync(window, vm, reportDir, steps, errors);
            m3Metrics = await LinuxM3LiveE2ERunner.ExecuteLiveSuiteAsync(window, vm, reportDir, steps, errors);
            m4Metrics = await LinuxM4LiveE2ERunner.ExecuteLiveSuiteAsync(window, vm, reportDir, steps, errors);
        }
        catch (Exception ex)
        {
            errors.Add(ex.ToString());
        }

        var m2Ok = m2Metrics != null
            && m2Metrics.VncLiveFrameRendered
            && m2Metrics.VncKeyInputChangedFramebufferPixel
            && m2Metrics.SshTofuPromptVerified
            && m2Metrics.SshLivePtyCommandVerified
            && m2Metrics.SftpCrudAndSha256Verified
            && m2Metrics.FullscreenFloatingOrbVerified
            && m2Metrics.SshHostKeyChangeBlockedVerified;

        var m3Ok = m3Metrics != null
            && m3Metrics.LiveH264PortraitDecoded
            && m3Metrics.LiveH264LandscapeRotationVerified
            && m3Metrics.PhoneTotalControlReceipts > 0
            && m3Metrics.LosslessPngScreenshotVerified
            && m3Metrics.RemoteFileListAndPullSha256Verified
            && m3Metrics.AppLauncherLoadedAndDispatched
            && m3Metrics.ScrcpyFullscreenOrbVerified;

        var m4Ok = m4Metrics != null
            && m4Metrics.NativeRuntimeSelfCheckPassed
            && m4Metrics.RdpCertTofuDialogVerified
            && m4Metrics.RdpLiveFrameRendered
            && m4Metrics.RdpKeyInputChangedFramebufferPixel
            && m4Metrics.RdpCtrlAltDelSentAndReceived
            && m4Metrics.RdpDynamicScaleAndResizeVerified
            && m4Metrics.RdpDefaultSharedDirOffVerified
            && m4Metrics.RdpFullscreenOrbVerified
            && m4Metrics.RdpCertChangeBlockedVerified;

        var allStepsOk = errors.Count == 0
            && steps.Count >= 31
            && steps.All(s => s.Passed && s.FileSizeBytes > 5120)
            && nonTruncatingVerified
            && autostartVerified
            && m2Ok
            && m3Ok
            && m4Ok;

        var report = new AcceptanceReport
        {
            AllPassed = allStepsOk,
            ActiveSecretBackend = vm.Workspace.Protector.ActiveBackend.ToString(),
            PulledTotalDevices = vm.TotalDeviceCount,
            RdpCount = vm.Workspace.RdpStore.LoadAll().Count,
            SshCount = vm.Workspace.CreateLocalSshCoordinator().ReadLocalMetadata().Count,
            VncCount = vm.Workspace.VncStore.Read().Profiles.Count,
            ScrcpyCount = vm.Workspace.ScrcpyStore.LoadAll().Count,
            NonTruncatingPutSpacePaddingVerified = nonTruncatingVerified,
            AutostartToggleVerified = autostartVerified,
            M2LiveMetrics = m2Metrics,
            M3LiveMetrics = m3Metrics,
            M4LiveMetrics = m4Metrics,
            Steps = steps,
            Errors = errors,
        };

        var reportPath = Path.Combine(reportDir, "ui-acceptance-report.json");
        var reportJson = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });
        await File.WriteAllTextAsync(reportPath, reportJson, new UTF8Encoding(false));

        return allStepsOk ? 0 : 1;
    }

    private static void SeedFourProtocolsInMockDav(LoopbackMockWebDavServer dav, RdpSyncWorkspace tempWorkspace)
    {
        var sshId1 = "11111111-2222-4333-8444-555555555551";
        var sshId2 = "11111111-2222-4333-8444-555555555552";

        // 1. RDP (3 devices so we can test deleting 1 -> shorter PUT space padding!)
        var rdpRecords = new List<WebDavDeviceRecord>
        {
            new() { Id = 101, Name = "香港主力工作站", Host = "10.20.1.10", Port = 3389, Username = "Administrator", Password = "RdpSecret#1", PasswordProvided = true, Width = 1920, Height = 1080, SortOrder = 0 },
            new() { Id = 102, Name = "东京构建服务器", Host = "10.20.2.25", Port = 3389, Username = "builder", Password = "RdpSecret#2", PasswordProvided = true, Width = 2560, Height = 1440, SortOrder = 1 },
            new() { Id = 103, Name = "美西测试终端", Host = "10.20.3.88", Port = 3390, Username = "qa_admin", Password = "RdpSecret#3-LongerPaddingVerify", PasswordProvided = true, Width = 1920, Height = 1080, SortOrder = 2 },
        };
        var rdpPayload = new Newtonsoft.Json.Linq.JObject
        {
            ["schema"] = 1,
            ["app"] = "RdpSync",
            ["updatedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            ["devices"] = RdpProfileWireCodec.RecordsToJsonArray(rdpRecords, includePasswords: true),
        };
        dav.SeedUtf8("rdpsync_devices.json", rdpPayload.ToString(Newtonsoft.Json.Formatting.Indented));
        var rdpMetaPayload = new Newtonsoft.Json.Linq.JObject
        {
            ["schema"] = 1,
            ["app"] = "RdpSync",
            ["updatedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            ["devices"] = RdpProfileWireCodec.RecordsToJsonArray(rdpRecords, includePasswords: false),
        };
        dav.SeedUtf8("rdpsync_profiles.json", rdpMetaPayload.ToString(Newtonsoft.Json.Formatting.Indented));

        // 2. SSH (2 hosts: 1 password + 1 dynamic private key)
        var sshRows = new[]
        {
            new SshProfileWire(sshId1, "新加坡核心网关", "sg-core.example.invalid", 22, "ubuntu", "亚太节点", ["网关", "SFTP"], "", "", 0),
            new SshProfileWire(sshId2, "法兰克福存储节点", "fra-nas.example.invalid", 2222, "debian", "欧洲节点", ["备份"], "", "", 1),
        };
        var dynamicFakeKey = "-----BEGIN OPENSSH " + "PRIVATE KEY-----\n"
            + Convert.ToBase64String(Encoding.UTF8.GetBytes("rdpsync-m1-synthetic-openssh-key-material-0123456789abcdef"))
            + "\n-----END OPENSSH " + "PRIVATE KEY-----\n";
        var sshDoc = new SshDeviceDocument(
            sshRows,
            new Dictionary<string, string> { [sshId1] = "SshSecret#1" },
            new Dictionary<string, SshPrivateKeyPayload> { [sshId2] = new SshPrivateKeyPayload(dynamicFakeKey, "KeyPass#2") });
        dav.SeedUtf8("rdpsync_ssh_devices.json", sshDoc.Encode());
        dav.SeedUtf8("rdpsync_ssh_profiles.json", SshProfileCodec.Encode(sshRows));

        // 3. VNC (2 hosts: 1 Linux TigerVNC via SSH tunnel + 1 macOS direct)
        var vnc1 = new VncProfile
        {
            Id = "22222222-3333-4444-8555-666666666661",
            Name = "Ubuntu 图形桌面",
            ConnectionMode = "ssh_tunnel",
            SshProfileId = sshId1,
            Host = "127.0.0.1",
            Port = 5901,
            TargetOs = "linux",
            ScaleMode = "fit",
            QualityPreset = "high",
            ClipboardSync = true,
            Group = "开发桌面",
            Tags = ["TigerVNC"],
            SortOrder = 0,
        };
        var vnc2 = new VncProfile
        {
            Id = "22222222-3333-4444-8555-666666666662",
            Name = "Mac Studio 远程屏幕",
            ConnectionMode = "direct",
            Host = "10.20.8.12",
            Port = 5900,
            Username = "designer",
            TargetOs = "macos",
            ScaleMode = "fit",
            QualityPreset = "balanced",
            ViewOnly = true,
            Group = "设计室",
            SortOrder = 1,
        };
        var vncRows = new[] { vnc1, vnc2 };
        dav.SeedUtf8("rdpsync_vnc_devices.json", new VncDeviceDocument(vncRows, new Dictionary<string, string>
        {
            [vnc1.Id] = "VncSecret#1",
            [vnc2.Id] = "VncSecret#2",
        }).Encode());
        dav.SeedUtf8("rdpsync_vnc_profiles.json", VncProfileCodec.Encode(vncRows));

        // 4. Scrcpy (2 devices: 1 Cloud Android SSH tunnel + 1 Wireless TCP phone)
        var sc1 = new ScrcpyProfile
        {
            Id = "33333333-4444-4555-8666-777777777771",
            Name = "云端 Android 13 容器",
            Group = "云手机",
            SortOrder = 0,
            ConnectionMode = ScrcpyConnectionMode.SshTunnel,
            LinkedSshProfileId = sshId1,
            AdbHost = "127.0.0.1",
            AdbPort = 5555,
            QualityPreset = ScrcpyQualityPreset.Balanced1080p,
            VideoCodec = ScrcpyVideoCodec.H264,
            AudioEnabled = true,
        };
        var sc2 = new ScrcpyProfile
        {
            Id = "33333333-4444-4555-8666-777777777772",
            Name = "测试机 Pixel 9 Pro",
            Group = "局域网真机",
            SortOrder = 1,
            ConnectionMode = ScrcpyConnectionMode.Tcp,
            AdbHost = "192.168.10.66",
            AdbPort = 5555,
            QualityPreset = ScrcpyQualityPreset.Original,
            VideoCodec = ScrcpyVideoCodec.H265,
            TurnScreenOff = true,
        };
        var scRows = new[] { sc1, sc2 };
        dav.SeedUtf8("rdpsync_scrcpy_devices.json", new ScrcpyDeviceDocument(scRows).Encode());
        dav.SeedUtf8("rdpsync_scrcpy_profiles.json", ScrcpyProfileCodec.Encode(scRows));
    }

    private static async Task SettleUiAsync(MainWindow window, int delayMs)
    {
        Dispatcher.UIThread.RunJobs();
        await Task.Delay(delayMs);
        var surface = window.CaptureSurface;
        var w = Math.Max(460, window.ClientSize.Width > 0 ? window.ClientSize.Width : window.Width);
        var h = Math.Max(380, window.ClientSize.Height > 0 ? window.ClientSize.Height : window.Height);
        surface.Measure(new Size(w, h));
        surface.Arrange(new Rect(0, 0, w, h));
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        await Task.Delay(60);
        Dispatcher.UIThread.RunJobs();
    }

    private static Task<StepArtifact> CaptureStepAsync(MainWindow window, string reportDir, string fileName, string description)
    {
        var surface = window.CaptureSurface;
        var width = Math.Max(460, (int)Math.Round(surface.Bounds.Width > 0 ? surface.Bounds.Width : window.Width));
        var height = Math.Max(380, (int)Math.Round(surface.Bounds.Height > 0 ? surface.Bounds.Height : window.Height));

        var path = Path.Combine(reportDir, fileName);
        using (var bitmap = new RenderTargetBitmap(new PixelSize(width, height), new Vector(96, 96)))
        {
            bitmap.Render(surface);
            bitmap.Save(path);
        }

        var size = new FileInfo(path).Length;
        return Task.FromResult(new StepArtifact
        {
            StepId = Path.GetFileNameWithoutExtension(fileName),
            Description = description,
            ScreenshotFile = fileName,
            FileSizeBytes = size,
            Width = width,
            Height = height,
            Passed = size > 5120,
        });
    }
}

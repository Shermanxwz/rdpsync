// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using RdpSync.Linux.Core.Ssh;
using RdpSync.Linux.Core.Vnc;
using RdpSync.Linux.Services;
using RdpSync.Linux.ViewModels;
using RdpSync.Linux.Views;
using RdpSync.Linux.Views.Hosts;

namespace RdpSync.Linux.SelfTest;

public sealed class M2LiveVerificationMetrics
{
    public bool VncLiveFrameRendered { get; set; }
    public bool VncKeyInputChangedFramebufferPixel { get; set; }
    public string VncPixelBeforeKeyHex { get; set; } = string.Empty;
    public string VncPixelAfterKeyHex { get; set; } = string.Empty;
    public int VncDistinctSampledColors { get; set; }
    public bool SshTofuPromptVerified { get; set; }
    public string SshInitialPinnedFingerprint { get; set; } = string.Empty;
    public string SshRotatedPresentedFingerprint { get; set; } = string.Empty;
    public bool SshLivePtyCommandVerified { get; set; }
    public bool SftpCrudAndSha256Verified { get; set; }
    public string SftpPayloadSha256 { get; set; } = string.Empty;
    public bool FullscreenFloatingOrbVerified { get; set; }
    public string PersistedOrbEdge { get; set; } = string.Empty;
    public bool SshHostKeyChangeBlockedVerified { get; set; }
}

public static class LinuxM2LiveE2ERunner
{
    public static async Task<int> RunStandaloneAsync(MainWindow mainWindow, MainWindowViewModel vm, string reportDir)
    {
        Directory.CreateDirectory(reportDir);
        var steps = new List<LinuxUiSelfTestRunner.StepArtifact>();
        var errors = new List<string>();
        var metrics = await ExecuteLiveSuiteAsync(mainWindow, vm, reportDir, steps, errors);

        bool allOk = errors.Count == 0
            && steps.Count >= 9
            && steps.All(s => s.Passed && s.FileSizeBytes > 5120)
            && metrics.VncLiveFrameRendered
            && metrics.VncKeyInputChangedFramebufferPixel
            && metrics.SshTofuPromptVerified
            && metrics.SshLivePtyCommandVerified
            && metrics.SftpCrudAndSha256Verified
            && metrics.FullscreenFloatingOrbVerified
            && metrics.SshHostKeyChangeBlockedVerified;

        var payload = new
        {
            Milestone = "M2-Live-E2E",
            TimestampUtc = DateTime.UtcNow.ToString("O"),
            AllPassed = allOk,
            Metrics = metrics,
            Steps = steps,
            Errors = errors,
        };
        var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
        await File.WriteAllTextAsync(Path.Combine(reportDir, "m2-e2e-acceptance-report.json"), json, new UTF8Encoding(false));
        return allOk ? 0 : 1;
    }

    public static async Task<M2LiveVerificationMetrics> ExecuteLiveSuiteAsync(
        MainWindow mainWindow,
        MainWindowViewModel vm,
        string reportDir,
        List<LinuxUiSelfTestRunner.StepArtifact> steps,
        List<string> errors)
    {
        var metrics = new M2LiveVerificationMetrics();
        var tempDir = Path.Combine(Path.GetTempPath(), "rdpsync-m2-live-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        int xvncDisplay = -1;
        Process? xvncProc = null;
        Process? responderProc = null;
        Process? sshdProc = null;
        SessionTabWindow? sessionWin = null;

        try
        {
            if (vm.Workspace.SessionLauncher is not LinuxDesktopSessionLauncher launcher)
                throw new InvalidOperationException("Workspace.SessionLauncher is not wired to LinuxDesktopSessionLauncher.");

            // Ensure MainWindow is in clean Dark theme 1120x720 baseline
            vm.CloseAllModals();
            vm.IsSettingsPageOpen = false;
            vm.SelectedThemeIndex = 0;
            mainWindow.Width = 1120;
            mainWindow.Height = 720;
            vm.UpdateViewportWidth(1120);
            await SettleWindowAsync(mainWindow, mainWindow.CaptureSurface, 220);

            // =========================================================================
            // PART 1: REAL Xvnc + X11 Interactive Color-Responder Loop
            // =========================================================================
            xvncDisplay = AllocateFreeXDisplay();
            int vncPort = AllocateFreeTcpPort();

            xvncProc = Process.Start(new ProcessStartInfo(
                "/usr/bin/Xvnc",
                $":{xvncDisplay} -rfbport {vncPort} -localhost -SecurityTypes None -geometry 800x600 -depth 24 -AlwaysShared")
            {
                UseShellExecute = false,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
            }) ?? throw new InvalidOperationException("Failed to start Xvnc.");

            await WaitTcpOpenAsync(vncPort, TimeSpan.FromSeconds(6));

            var readyFlag = Path.Combine(tempDir, "x11_responder_ready.flag");
            var responderPy = Path.Combine(tempDir, "x11_responder.py");
            await File.WriteAllTextAsync(responderPy, BuildTkResponderScript(readyFlag), new UTF8Encoding(false));

            var pyPsi = new ProcessStartInfo("/usr/bin/python3", $"\"{responderPy}\"")
            {
                UseShellExecute = false,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
            };
            pyPsi.Environment["DISPLAY"] = $":{xvncDisplay}";
            responderProc = Process.Start(pyPsi) ?? throw new InvalidOperationException("Failed to start X11 responder.");

            await WaitConditionAsync(() => File.Exists(readyFlag), TimeSpan.FromSeconds(6), "X11 tkinter responder ready.flag");

            var liveVncProfile = new VncProfile
            {
                Id = "22222222-3333-4444-8555-666666666699",
                Name = "本地实机 TigerVNC 桌面",
                ConnectionMode = "direct",
                Host = "127.0.0.1",
                Port = vncPort,
                TargetOs = "linux",
                ScaleMode = "fit",
                QualityPreset = "high",
                ClipboardSync = true,
                ViewOnly = false,
                Group = "实机验证",
                Tags = ["Xvnc", "RFB"],
                SortOrder = 0,
            };

            vm.Workspace.VncStore.Edit(state =>
            {
                var merged = new List<VncProfile> { liveVncProfile };
                int idx = 1;
                foreach (var p in state.Profiles.Where(p => p.Id != liveVncProfile.Id))
                    merged.Add(p with { SortOrder = idx++ });
                return state.Update(merged);
            });
            vm.RefreshAll();

            // Capture 28-vnc-cards.png & 29-vnc-editor.png
            vm.SelectedTab = ProtocolTabKind.Vnc;
            await SettleWindowAsync(mainWindow, mainWindow.CaptureSurface, 200);
            steps.Add(await CaptureSurfaceAsync(mainWindow, mainWindow.CaptureSurface, reportDir, "28-vnc-cards.png",
                "VNC 协议卡片页（含本地实机 TigerVNC 节点与隧道节点）"));

            var vncCard = vm.VisibleCards.FirstOrDefault(c => c.Id == liveVncProfile.Id) ?? vm.VisibleCards.First();
            vm.OpenEditModal(vncCard);
            await SettleWindowAsync(mainWindow, mainWindow.CaptureSurface, 180);
            steps.Add(await CaptureSurfaceAsync(mainWindow, mainWindow.CaptureSurface, reportDir, "29-vnc-editor.png",
                "VNC 节点参数编辑弹窗（直连/SSH 跳板/自适应画质/剪贴板同步）"));
            vm.CloseAllModals();

            // Connect VncTabHost inside SessionTabWindow
            var vncHost = launcher.OpenVncTab(liveVncProfile);
            sessionWin = launcher.ActiveWindow ?? throw new InvalidOperationException("SessionTabWindow failed to open.");
            sessionWin.BypassCloseConfirmation = true;
            sessionWin.Width = 1180;
            sessionWin.Height = 760;
            await SettleWindowAsync(sessionWin, sessionWin.CaptureSurface, 220);

            await WaitConditionAsync(() =>
                vncHost.ConnectionState == SessionConnectionState.Connected
                && vncHost.FramebufferSurface.PublishedFrameCount >= 1
                && vncHost.FramebufferSurface.CountDistinctColorsSampled(4) >= 4,
                TimeSpan.FromSeconds(8),
                "VncTabHost live non-solid RFB frame decode");

            // Wait briefly for center target rectangle (400, 300) to settle at initial teal (#14B8A6)
            await Task.Delay(220);
            Dispatcher.UIThread.RunJobs();

            var (_, _, beforeArgb) = vncHost.FramebufferSurface.ReadPixelSafe(400, 300);
            metrics.VncLiveFrameRendered = true;
            metrics.VncDistinctSampledColors = vncHost.FramebufferSurface.CountDistinctColorsSampled(4);
            metrics.VncPixelBeforeKeyHex = $"0x{beforeArgb:X8}";

            // Send real RFB KeyEvent (' ') -> Xvnc -> X11 tkinter responder -> color change -> RFB FramebufferUpdate
            uint afterArgb = beforeArgb;
            var keyDeadline = Stopwatch.StartNew();
            int keyAttempts = 0;
            while (keyDeadline.Elapsed < TimeSpan.FromSeconds(6))
            {
                if (keyAttempts == 0 || keyDeadline.ElapsedMilliseconds > keyAttempts * 600)
                {
                    vncHost.SendKeySymTap(' ');
                    keyAttempts++;
                }
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(80);
                afterArgb = vncHost.FramebufferSurface.ReadPixelSafe(400, 300).SampleArgb;
                if (afterArgb != beforeArgb && afterArgb != 0)
                    break;
            }

            if (afterArgb == beforeArgb)
                throw new InvalidOperationException($"VNC pixel at (400,300) did not change after RFB KeyEvent (stayed 0x{beforeArgb:X8}).");

            metrics.VncPixelAfterKeyHex = $"0x{afterArgb:X8}";
            metrics.VncKeyInputChangedFramebufferPixel = true;

            await SettleWindowAsync(sessionWin, sessionWin.CaptureSurface, 220);
            steps.Add(await CaptureSurfaceAsync(sessionWin, sessionWin.CaptureSurface, reportDir, "30-vnc-native.png",
                $"原生内嵌 VNC 远程桌面实机帧与按键交互闭环 ({metrics.VncPixelBeforeKeyHex} -> {metrics.VncPixelAfterKeyHex})"));

            // =========================================================================
            // PART 2: REAL sshd + TOFU First-Use + Live PTY Shell Execution
            // =========================================================================
            int sshPort = AllocateFreeTcpPort();
            var hostKey1 = Path.Combine(tempDir, "ssh_host_ed25519_1");
            var hostKey2 = Path.Combine(tempDir, "ssh_host_ed25519_2");
            var clientKey = Path.Combine(tempDir, "client_ed25519");
            RunCommandChecked("/usr/bin/ssh-keygen", $"-q -t ed25519 -N \"\" -f \"{hostKey1}\"");
            RunCommandChecked("/usr/bin/ssh-keygen", $"-q -t ed25519 -N \"\" -f \"{hostKey2}\"");
            RunCommandChecked("/usr/bin/ssh-keygen", $"-q -t ed25519 -N \"\" -f \"{clientKey}\"");

            var authKeys = Path.Combine(tempDir, "authorized_keys");
            File.Copy(clientKey + ".pub", authKeys, overwrite: true);

            var currentUser = Environment.UserName;
            var sshdConfig = Path.Combine(tempDir, "sshd_config");
            WriteSshdConfig(sshdConfig, sshPort, hostKey1, authKeys, Path.Combine(tempDir, "sshd1.pid"), currentUser);

            sshdProc = StartSshd(sshdConfig);
            await WaitTcpOpenAsync(sshPort, TimeSpan.FromSeconds(6));

            var liveSshId = "11111111-2222-4333-8444-555555555598";
            var liveSshProfile = new SshProfileWire(
                liveSshId,
                "本地实机 OpenSSH 节点",
                "127.0.0.1",
                sshPort,
                currentUser,
                "实机验证",
                ["Ed25519", "PTY", "SFTP"],
                "",
                "",
                0);

            var clientKeyPem = await File.ReadAllTextAsync(clientKey);
            var sshCoord = vm.Workspace.CreateLocalSshCoordinator();
            var existingSsh = sshCoord.ReadLocalMetadata().Where(p => p.Id != liveSshId).ToList();
            var nextSsh = new List<SshProfileWire> { liveSshProfile };
            int sOrder = 1;
            foreach (var item in existingSsh)
                nextSsh.Add(item with { SortOrder = sOrder++ });

            sshCoord.ReplaceLocalMetadataWithCredential(
                profiles: nextSsh,
                credentialId: liveSshId,
                newPrivateKey: new SshPrivateKeyPayload(clientKeyPem, null),
                allowReplaceKey: true);
            vm.RefreshAll();

            // Open SSH Terminal tab -> triggers TOFU dialog
            var sshHost = launcher.OpenSshTerminalTab(liveSshProfile);
            await WaitConditionAsync(
                () => sessionWin.PendingHostKeyChallenge != null,
                TimeSpan.FromSeconds(6),
                "SSH first-use TOFU fingerprint challenge");

            var tofuChallenge = sessionWin.PendingHostKeyChallenge!;
            if (tofuChallenge.IsKeyChange || !tofuChallenge.Fingerprint.StartsWith("SHA256:", StringComparison.Ordinal))
                throw new InvalidOperationException("Unexpected TOFU challenge state on first connection.");

            metrics.SshTofuPromptVerified = true;
            metrics.SshInitialPinnedFingerprint = tofuChallenge.Fingerprint;

            await SettleWindowAsync(sessionWin, sessionWin.CaptureSurface, 200);
            steps.Add(await CaptureSurfaceAsync(sessionWin, sessionWin.CaptureSurface, reportDir, "08-ssh-first-use.png",
                $"SSH 首次连接 TOFU 主机公钥指纹核验弹窗 ({tofuChallenge.Fingerprint})"));

            // Approve TOFU -> verify live PTY shell execution & ANSI color output
            sessionWin.ApprovePendingHostKeyPrompt();
            await WaitConditionAsync(
                () => sshHost.ConnectionState == SessionConnectionState.Connected,
                TimeSpan.FromSeconds(6),
                "SSH PTY terminal connected after TOFU approval");

            await Task.Delay(250);
            await sshHost.SendCommandTextAsync(
                "printf '\\033[1;32m[RDPSYNC_M2_PTY_OK]\\033[0m kernel=%s arch=%s user=%s\\n' \"$(uname -s -r)\" \"$(uname -m)\" \"$(whoami)\"; ls -la --color=always /\n");

            await WaitConditionAsync(
                () => sshHost.TerminalBuffer.GetVisibleText().Contains("[RDPSYNC_M2_PTY_OK]", StringComparison.Ordinal),
                TimeSpan.FromSeconds(6),
                "Live PTY shell command output rendered in Vt100TerminalBuffer");

            metrics.SshLivePtyCommandVerified = true;
            await SettleWindowAsync(sessionWin, sessionWin.CaptureSurface, 240);
            steps.Add(await CaptureSurfaceAsync(sessionWin, sessionWin.CaptureSurface, reportDir, "21-ssh-terminal-toolbar-dark.png",
                "内嵌自绘 Skia SSH 终端（xterm-256color 实机 PTY 输出与顶部工具栏）"));

            // =========================================================================
            // PART 3: REAL SFTP Explorer CRUD + SHA-256 Roundtrip + Dark/Light Themes
            // =========================================================================
            var localStageDir = Path.Combine(tempDir, "local_stage");
            var remoteSandboxDir = Path.Combine(tempDir, "remote_sftp_root");
            Directory.CreateDirectory(localStageDir);
            Directory.CreateDirectory(remoteSandboxDir);

            var payloadBytes = new byte[48 * 1024];
            RandomNumberGenerator.Fill(payloadBytes);
            var expectedSha256 = Convert.ToHexString(SHA256.HashData(payloadBytes));
            var localPayloadPath = Path.Combine(localStageDir, "artifact_48k.bin");
            var localNotesPath = Path.Combine(localStageDir, "deploy-manifest.json");
            await File.WriteAllBytesAsync(localPayloadPath, payloadBytes);
            await File.WriteAllTextAsync(localNotesPath, "{\n  \"service\": \"rdpsync-linux-m2\",\n  \"verified\": true\n}\n", new UTF8Encoding(false));

            var sftpHost = launcher.OpenSshSftpTab(liveSshProfile, localStageDir);
            await WaitConditionAsync(
                () => sftpHost.ConnectionState == SessionConnectionState.Connected,
                TimeSpan.FromSeconds(6),
                "Embedded SshSftpTabHost connected using pinned TOFU host key");

            await sftpHost.NavigateRemoteAsync(remoteSandboxDir);
            await sftpHost.CreateRemoteFolderAsync("release_2027_01");
            await sftpHost.UploadLocalFileAsync(localPayloadPath);
            await sftpHost.UploadLocalFileAsync(localNotesPath);

            if (!sftpHost.RemoteEntries.Any(e => e.Name == "release_2027_01" && e.IsDirectory)
                || !sftpHost.RemoteEntries.Any(e => e.Name == "artifact_48k.bin" && e.SizeBytes == payloadBytes.Length))
            {
                throw new InvalidOperationException("SFTP remote listing missing created folder or uploaded 48KB payload.");
            }

            await SettleWindowAsync(sessionWin, sessionWin.CaptureSurface, 220);
            steps.Add(await CaptureSurfaceAsync(sessionWin, sessionWin.CaptureSurface, reportDir, "15-sftp-explorer-dark.png",
                "内嵌 SFTP 双栏文件管理器（深色主题：面包屑导航 / 权限 / 体积 / 进度条）"));

            // Light theme SFTP screenshot
            vm.SelectedThemeIndex = 1;
            await SettleWindowAsync(sessionWin, sessionWin.CaptureSurface, 220);
            steps.Add(await CaptureSurfaceAsync(sessionWin, sessionWin.CaptureSurface, reportDir, "16-sftp-explorer-light.png",
                "内嵌 SFTP 双栏文件管理器（浅色主题 1:1 调色板）"));

            // Restore Dark theme & finish Rename -> Download SHA-256 -> Delete verification
            vm.SelectedThemeIndex = 0;
            await SettleWindowAsync(sessionWin, sessionWin.CaptureSurface, 150);

            await sftpHost.RenameRemoteEntryAsync("artifact_48k.bin", "artifact_48k_verified.bin");
            if (!sftpHost.RemoteEntries.Any(e => e.Name == "artifact_48k_verified.bin"))
                throw new InvalidOperationException("SFTP rename verification failed.");

            var downloadedPath = Path.Combine(tempDir, "downloaded_48k.bin");
            await sftpHost.DownloadRemoteFileAsync("artifact_48k_verified.bin", downloadedPath);
            var actualSha256 = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(downloadedPath)));
            if (!string.Equals(expectedSha256, actualSha256, StringComparison.Ordinal))
                throw new InvalidOperationException($"SFTP SHA-256 mismatch: expected {expectedSha256}, got {actualSha256}");

            await sftpHost.DeleteRemoteEntryAsync("artifact_48k_verified.bin", isDirectory: false);
            await sftpHost.DeleteRemoteEntryAsync("release_2027_01", isDirectory: true);
            if (sftpHost.RemoteEntries.Any(e => e.Name is "artifact_48k_verified.bin" or "release_2027_01"))
                throw new InvalidOperationException("SFTP delete verification failed.");

            metrics.SftpCrudAndSha256Verified = true;
            metrics.SftpPayloadSha256 = actualSha256;

            // =========================================================================
            // PART 4: Fullscreen Floating Orb & Edge-Snap Dark Control Menu
            // =========================================================================
            sessionWin.ActivateTab(vncHost);
            sessionWin.EnterFullscreen();
            sessionWin.FloatingOrbWindow?.SnapLocalCoordinatesAndPersist(1148, 180, 1180, 760);
            sessionWin.OpenFullscreenOrbMenu();
            await SettleWindowAsync(sessionWin, sessionWin.CaptureSurface, 220);

            metrics.PersistedOrbEdge = vm.Workspace.ConfigService.Current.FullscreenOrbEdge;
            metrics.FullscreenFloatingOrbVerified = sessionWin.IsSessionFullscreen
                && string.Equals(metrics.PersistedOrbEdge, "Right", StringComparison.Ordinal);

            steps.Add(await CaptureSurfaceAsync(sessionWin, sessionWin.CaptureSurface, reportDir, "20-fullscreen-orb-menu-dark.png",
                "全屏边缘吸附悬浮球及深色控制菜单（退出全屏 / 重连 / 发送 Ctrl+Alt+Del / 画质切换 / 断开关闭）"));

            sessionWin.ExitFullscreen();
            await SettleWindowAsync(sessionWin, sessionWin.CaptureSurface, 140);

            // =========================================================================
            // PART 5: SSH Host-Key Rotation -> Red High-Risk MITM Blocking Alert
            // =========================================================================
            sessionWin.CloseTabImmediate(sftpHost);
            sessionWin.ActivateTab(sshHost);
            sshHost.CloseSession();

            StopProcessSafe(ref sshdProc);
            WriteSshdConfig(sshdConfig, sshPort, hostKey2, authKeys, Path.Combine(tempDir, "sshd2.pid"), currentUser);
            sshdProc = StartSshd(sshdConfig);
            await WaitTcpOpenAsync(sshPort, TimeSpan.FromSeconds(6));

            sshHost.ReconnectSession();
            await WaitConditionAsync(
                () => sessionWin.PendingHostKeyChallenge != null,
                TimeSpan.FromSeconds(6),
                "SSH host-key-change high-risk challenge after rotating sshd Ed25519 host key");

            var keyChangeChallenge = sessionWin.PendingHostKeyChallenge!;
            if (!keyChangeChallenge.IsKeyChange
                || !string.Equals(keyChangeChallenge.PreviousFingerprint, metrics.SshInitialPinnedFingerprint, StringComparison.Ordinal)
                || string.Equals(keyChangeChallenge.Fingerprint, metrics.SshInitialPinnedFingerprint, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Host-key rotation did not produce expected IsKeyChange mismatch challenge.");
            }

            metrics.SshRotatedPresentedFingerprint = keyChangeChallenge.Fingerprint;
            await SettleWindowAsync(sessionWin, sessionWin.CaptureSurface, 220);
            steps.Add(await CaptureSurfaceAsync(sessionWin, sessionWin.CaptureSurface, reportDir, "09-ssh-key-change.png",
                $"SSH 主机密钥变更红色高危阻断告警（旧指纹 {keyChangeChallenge.PreviousFingerprint} vs 新指纹 {keyChangeChallenge.Fingerprint}）"));

            sessionWin.RejectPendingHostKeyPrompt();
            await WaitConditionAsync(
                () => sshHost.ConnectionState == SessionConnectionState.Faulted,
                TimeSpan.FromSeconds(5),
                "SSH session hard-blocked into Faulted state after rejecting rotated host key");

            metrics.SshHostKeyChangeBlockedVerified = true;
        }
        catch (Exception ex)
        {
            errors.Add(ex.ToString());
        }
        finally
        {
            if (sessionWin != null)
            {
                try
                {
                    sessionWin.BypassCloseConfirmation = true;
                    foreach (var tab in sessionWin.Sessions.ToList())
                        sessionWin.CloseTabImmediate(tab);
                    sessionWin.Close();
                }
                catch { }
            }

            StopProcessSafe(ref responderProc);
            StopProcessSafe(ref xvncProc);
            StopProcessSafe(ref sshdProc);

            if (xvncDisplay > 0)
            {
                TryDeleteFile($"/tmp/.X{xvncDisplay}-lock");
                TryDeleteFile($"/tmp/.X11-unix/X{xvncDisplay}");
            }

            if (Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        return metrics;
    }

    private static string BuildTkResponderScript(string readyFlagPath) =>
        $$"""
        import pathlib
        import tkinter as tk

        root = tk.Tk()
        root.overrideredirect(True)
        root.geometry("800x600+0+0")
        root.configure(bg="#0F172A")

        canvas = tk.Canvas(root, width=800, height=600, bg="#102A43", highlightthickness=0)
        canvas.pack(fill="both", expand=True)

        canvas.create_rectangle(0, 0, 800, 58, fill="#0B1114", outline="")
        title_id = canvas.create_text(
            26, 29, anchor="w",
            text="RdpSync Linux M2  |  Live TigerVNC X11 Desktop (800x600)",
            fill="#7DDBC9", font=("DejaVu Sans", 15, "bold")
        )

        swatches = [("#3B82F6", "RFB Stream"), ("#8B5CF6", "ZRLE / Tight"), ("#EC4899", "KeySym Input"), ("#10B981", "BGRA8888")]
        for idx, (col, label) in enumerate(swatches):
            x0 = 36 + idx * 186
            canvas.create_rectangle(x0, 82, x0 + 168, 142, fill=col, outline="#E2E8F0", width=1)
            canvas.create_text(x0 + 84, 112, text=label, fill="#FFFFFF", font=("DejaVu Sans", 11, "bold"))

        center_box = canvas.create_rectangle(180, 175, 620, 445, fill="#14B8A6", outline="#A7F3D0", width=3)
        state_text = canvas.create_text(
            400, 295,
            text="WAITING FOR RFB KEY EVENT",
            fill="#042F2E", font=("DejaVu Sans", 17, "bold")
        )
        sub_text = canvas.create_text(
            400, 338,
            text="Center Pixel (400, 300) = #14B8A6",
            fill="#0F172A", font=("DejaVu Sans Mono", 12)
        )
        canvas.create_text(
            400, 540,
            text="Managed C# RFB 3.8 Client <-> Xvnc Live Verification",
            fill="#94A3B8", font=("DejaVu Sans", 11)
        )

        def on_key(event):
            ks = getattr(event, "keysym", "key")
            canvas.configure(bg="#1E1B4B")
            canvas.itemconfigure(center_box, fill="#F59E0B", outline="#FEF3C7")
            canvas.itemconfigure(state_text, text=f"KEYPRESS VERIFIED ({ks})", fill="#451A03")
            canvas.itemconfigure(sub_text, text="Center Pixel (400, 300) -> #F59E0B", fill="#78350F")
            root.update_idletasks()

        root.bind_all("<KeyPress>", on_key)
        canvas.bind("<KeyPress>", on_key)

        def keep_focus():
            try:
                root.focus_force()
                canvas.focus_set()
            except Exception:
                pass
            root.after(150, keep_focus)

        def mark_ready():
            root.update_idletasks()
            root.update()
            root.focus_force()
            canvas.focus_set()
            pathlib.Path({{JsonSerializer.Serialize(readyFlagPath)}}).write_text("ready", encoding="utf-8")
            keep_focus()

        root.after(80, mark_ready)
        root.mainloop()
        """;

    private static void WriteSshdConfig(string configPath, int port, string hostKeyPath, string authKeysPath, string pidFile, string allowUser)
    {
        File.WriteAllText(configPath, string.Join("\n", [
            $"Port {port}",
            "ListenAddress 127.0.0.1",
            $"HostKey {hostKeyPath}",
            $"PidFile {pidFile}",
            $"AuthorizedKeysFile {authKeysPath}",
            "PubkeyAuthentication yes",
            "PasswordAuthentication no",
            "KbdInteractiveAuthentication no",
            "UsePAM no",
            "StrictModes no",
            $"AllowUsers {allowUser}",
            "Subsystem sftp internal-sftp",
            ""
        ]), new UTF8Encoding(false));
    }

    private static Process StartSshd(string configPath) =>
        Process.Start(new ProcessStartInfo("/usr/sbin/sshd", $"-D -e -f \"{configPath}\"")
        {
            UseShellExecute = false,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        }) ?? throw new InvalidOperationException("Failed to start sshd.");

    private static void StopProcessSafe(ref Process? proc)
    {
        var p = proc;
        proc = null;
        if (p == null) return;
        try
        {
            if (!p.HasExited)
            {
                p.Kill(entireProcessTree: true);
                p.WaitForExit(2500);
            }
        }
        catch { }
        finally
        {
            p.Dispose();
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch { }
    }

    private static int AllocateFreeXDisplay()
    {
        for (int d = 41; d <= 89; d++)
        {
            if (!File.Exists($"/tmp/.X{d}-lock") && !File.Exists($"/tmp/.X11-unix/X{d}"))
                return d;
        }
        throw new InvalidOperationException("No free X11 display number found in :41..:89.");
    }

    private static int AllocateFreeTcpPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static void RunCommandChecked(string fileName, string args)
    {
        using var proc = Process.Start(new ProcessStartInfo(fileName, args)
        {
            UseShellExecute = false,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        })!;
        proc.WaitForExit(6000);
        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"{fileName} failed ({proc.ExitCode}): {proc.StandardError.ReadToEnd()}");
    }

    private static async Task WaitTcpOpenAsync(int port, TimeSpan timeout)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            try
            {
                using var tcp = new TcpClient();
                await tcp.ConnectAsync(IPAddress.Loopback, port);
                return;
            }
            catch
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(60);
            }
        }
        throw new TimeoutException($"Timed out waiting for 127.0.0.1:{port}.");
    }

    private static async Task WaitConditionAsync(Func<bool> predicate, TimeSpan timeout, string label)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            Dispatcher.UIThread.RunJobs();
            if (predicate()) return;
            await Task.Delay(60);
        }
        Dispatcher.UIThread.RunJobs();
        if (predicate()) return;
        throw new TimeoutException($"Timed out waiting for condition: {label}");
    }

    private static async Task SettleWindowAsync(Window win, Border surface, int delayMs)
    {
        Dispatcher.UIThread.RunJobs();
        await Task.Delay(delayMs);
        var w = Math.Max(460, win.ClientSize.Width > 0 ? win.ClientSize.Width : win.Width);
        var h = Math.Max(380, win.ClientSize.Height > 0 ? win.ClientSize.Height : win.Height);
        surface.Measure(new Size(w, h));
        surface.Arrange(new Rect(0, 0, w, h));
        win.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        await Task.Delay(60);
        Dispatcher.UIThread.RunJobs();
    }

    private static Task<LinuxUiSelfTestRunner.StepArtifact> CaptureSurfaceAsync(
        Window win,
        Border surface,
        string reportDir,
        string fileName,
        string description)
    {
        var width = Math.Max(460, (int)Math.Round(surface.Bounds.Width > 0 ? surface.Bounds.Width : win.Width));
        var height = Math.Max(380, (int)Math.Round(surface.Bounds.Height > 0 ? surface.Bounds.Height : win.Height));

        var path = Path.Combine(reportDir, fileName);
        using (var bitmap = new RenderTargetBitmap(new PixelSize(width, height), new Vector(96, 96)))
        {
            bitmap.Render(surface);
            bitmap.Save(path);
        }

        var size = new FileInfo(path).Length;
        return Task.FromResult(new LinuxUiSelfTestRunner.StepArtifact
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

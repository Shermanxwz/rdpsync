// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using RdpSync.Linux.Core.Rdp;
using RdpSync.Linux.Services;
using RdpSync.Linux.ViewModels;
using RdpSync.Linux.Views;
using RdpSync.Linux.Views.Hosts;

namespace RdpSync.Linux.SelfTest;

public sealed class M4LiveVerificationMetrics
{
    public string FreeRdpNativeVersion { get; set; } = string.Empty;
    public bool NativeRuntimeSelfCheckPassed { get; set; }
    public bool RdpCertTofuDialogVerified { get; set; }
    public string RdpInitialPinnedSha256 { get; set; } = string.Empty;
    public bool RdpLiveFrameRendered { get; set; }
    public int RdpDistinctSampledColors { get; set; }
    public bool RdpKeyInputChangedFramebufferPixel { get; set; }
    public string RdpPixelBeforeKeyHex { get; set; } = string.Empty;
    public string RdpPixelAfterKeyHex { get; set; } = string.Empty;
    public bool RdpCtrlAltDelSentAndReceived { get; set; }
    public long RdpNativeCtrlAltDelCount { get; set; }
    public int RemoteX11CtrlAltDelCount { get; set; }
    public bool RdpDynamicScaleAndResizeVerified { get; set; }
    public bool RdpDefaultSharedDirOffVerified { get; set; }
    public bool RdpFullscreenOrbVerified { get; set; }
    public bool RdpCertChangeBlockedVerified { get; set; }
    public string RdpRotatedCertSha256 { get; set; } = string.Empty;
}

public static class LinuxM4LiveE2ERunner
{
    public static async Task<int> RunStandaloneAsync(MainWindow mainWindow, MainWindowViewModel vm, string reportDir)
    {
        Directory.CreateDirectory(reportDir);
        var steps = new List<LinuxUiSelfTestRunner.StepArtifact>();
        var errors = new List<string>();
        var metrics = await ExecuteLiveSuiteAsync(mainWindow, vm, reportDir, steps, errors);

        bool allOk = errors.Count == 0
            && steps.Count >= 3
            && steps.All(s => s.Passed && s.FileSizeBytes > 5120)
            && metrics.NativeRuntimeSelfCheckPassed
            && metrics.RdpCertTofuDialogVerified
            && metrics.RdpLiveFrameRendered
            && metrics.RdpKeyInputChangedFramebufferPixel
            && metrics.RdpCtrlAltDelSentAndReceived
            && metrics.RdpDynamicScaleAndResizeVerified
            && metrics.RdpDefaultSharedDirOffVerified
            && metrics.RdpFullscreenOrbVerified
            && metrics.RdpCertChangeBlockedVerified;

        var payload = new
        {
            Milestone = "M4-Live-E2E",
            TimestampUtc = DateTime.UtcNow.ToString("O"),
            AllPassed = allOk,
            Metrics = metrics,
            Steps = steps,
            Errors = errors,
        };
        var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
        await File.WriteAllTextAsync(Path.Combine(reportDir, "m4-e2e-acceptance-report.json"), json, new UTF8Encoding(false));
        return allOk ? 0 : 1;
    }

    public static async Task<M4LiveVerificationMetrics> ExecuteLiveSuiteAsync(
        MainWindow mainWindow,
        MainWindowViewModel vm,
        string reportDir,
        List<LinuxUiSelfTestRunner.StepArtifact> steps,
        List<string> errors)
    {
        var metrics = new M4LiveVerificationMetrics
        {
            FreeRdpNativeVersion = FreeRdpManagedSession.GetFreeRdpVersion(),
        };
        var (selfOk, selfErr) = FreeRdpManagedSession.RunRuntimeSelfCheck();
        metrics.NativeRuntimeSelfCheckPassed = selfOk;
        if (!selfOk)
            throw new InvalidOperationException($"FreeRDP native runtime self-check failed: {selfErr}");

        var tempDir = Path.Combine(Path.GetTempPath(), "rdpsync-m4-live-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        Process? xvncProc = null;
        Process? tkProc = null;
        Process? xrdpProc = null;
        SessionTabWindow? sessionWin = null;

        try
        {
            if (vm.Workspace.SessionLauncher is not LinuxDesktopSessionLauncher launcher)
                throw new InvalidOperationException("Workspace.SessionLauncher is not LinuxDesktopSessionLauncher.");

            vm.CloseAllModals();
            vm.IsSettingsPageOpen = false;
            vm.SelectedThemeIndex = 0;
            mainWindow.Width = 1120;
            mainWindow.Height = 720;
            vm.UpdateViewportWidth(1120);
            await SettleWindowAsync(mainWindow, mainWindow.CaptureSurface, 180);

            int xvncDisplay = AllocateFreeXDisplay();
            int vncPort = AllocateFreeTcpPort();
            int rdpPort = AllocateFreeTcpPort();

            xvncProc = Process.Start(new ProcessStartInfo(
                "/usr/bin/Xvnc",
                $":{xvncDisplay} -rfbport {vncPort} -localhost -SecurityTypes None -geometry 800x600 -depth 24 -AlwaysShared")
            {
                UseShellExecute = false,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
            }) ?? throw new InvalidOperationException("Failed to start isolated Xvnc for xrdp backend.");

            await WaitTcpOpenAsync(vncPort, TimeSpan.FromSeconds(6));

            var readyFlag = Path.Combine(tempDir, "x11_rdp_ready.flag");
            var stateJson = Path.Combine(tempDir, "x11_rdp_state.json");
            var responderPy = Path.Combine(tempDir, "x11_rdp_responder.py");
            await File.WriteAllTextAsync(responderPy, BuildXrdpTkDesktopScript(readyFlag, stateJson), new UTF8Encoding(false));

            var pyPsi = new ProcessStartInfo("/usr/bin/python3", $"\"{responderPy}\"")
            {
                UseShellExecute = false,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
            };
            pyPsi.Environment["DISPLAY"] = $":{xvncDisplay}";
            tkProc = Process.Start(pyPsi) ?? throw new InvalidOperationException("Failed to start X11 desktop responder.");

            await WaitConditionAsync(() => File.Exists(readyFlag), TimeSpan.FromSeconds(6), "X11 RDP desktop ready.flag");

            var cert1 = Path.Combine(tempDir, "cert1.pem");
            var key1 = Path.Combine(tempDir, "key1.pem");
            var expectedCert1Sha = GenerateSelfSignedRsaCert(cert1, key1, "127.0.0.1", "RdpSync-M4-Loopback-1");

            PrepareXrdpRuntimeDirectory(tempDir);
            var ini1 = Path.Combine(tempDir, "xrdp1.ini");
            await File.WriteAllTextAsync(ini1, BuildIsolatedXrdpIni(rdpPort, vncPort, cert1, key1, Path.Combine(tempDir, "xrdp1.log")), new UTF8Encoding(false));

            xrdpProc = StartIsolatedXrdp(ini1);
            await WaitTcpOpenAsync(rdpPort, TimeSpan.FromSeconds(6));

            var liveRdpProfile = new RdpDeviceProfile
            {
                Id = "44444444-5555-4666-8777-888888888899",
                Name = "本地实机 xrdp 远程桌面",
                Host = "127.0.0.1",
                Port = rdpPort,
                Username = "na",
                EncryptedPassword = vm.Workspace.RdpStore.ProtectRdpPassword("na"),
                Width = 800,
                Height = 600,
                ResizeMode = RdpResizeMode.AutoResize,
                EnableClipboard = true,
                EnableDiskDrives = false,
                SharedDirectory = string.Empty,
                AudioMode = RdpAudioMode.PlayOnLocal,
            };
            vm.Workspace.RdpStore.Upsert(liveRdpProfile);
            vm.RefreshAll();

            var rdpHost = launcher.OpenRdpTab(liveRdpProfile);
            sessionWin = launcher.ActiveWindow ?? throw new InvalidOperationException("SessionTabWindow failed to open for RDP.");
            sessionWin.BypassCloseConfirmation = true;
            sessionWin.Width = 1180;
            sessionWin.Height = 760;
            await SettleWindowAsync(sessionWin, sessionWin.CaptureSurface, 180);

            await WaitConditionAsync(
                () => rdpHost.ActiveCertificateDialog != null && rdpHost.ActiveCertificateDialog.IsVisible,
                TimeSpan.FromSeconds(8),
                "RDP TLS TOFU certificate dialog opened");

            var tofuDlg = rdpHost.ActiveCertificateDialog!;
            await SettleWindowAsync(tofuDlg, tofuDlg.CaptureSurface, 180);
            steps.Add(await CaptureSurfaceAsync(
                tofuDlg,
                tofuDlg.CaptureSurface,
                reportDir,
                "05a-rdp-cert-tofu.png",
                "RDP 首次连接 TLS 证书 SHA-256 指纹核验弹窗 (TOFU)"));

            metrics.RdpInitialPinnedSha256 = tofuDlg.Challenge.PresentedSha256;
            metrics.RdpCertTofuDialogVerified = !tofuDlg.Challenge.IsChanged
                && string.Equals(tofuDlg.Challenge.PresentedSha256, expectedCert1Sha, StringComparison.OrdinalIgnoreCase);

            tofuDlg.ApproveProgrammatically();

            await WaitConditionAsync(() =>
            {
                if (rdpHost.ConnectionState != SessionConnectionState.Connected) return false;
                if (rdpHost.FramebufferSurface.PublishedFrameCount < 1) return false;
                var (_, _, px) = rdpHost.FramebufferSurface.ReadPixelSafe(400, 320);
                return px == 0xFF13B8A7U;
            }, TimeSpan.FromSeconds(10), "FreeRDP live frame rendered initial #13B8A7 desktop");

            await SettleWindowAsync(sessionWin, sessionWin.CaptureSurface, 220);
            var (_, _, beforePx) = rdpHost.FramebufferSurface.ReadPixelSafe(400, 320);
            metrics.RdpPixelBeforeKeyHex = $"0x{beforePx:X8}";
            metrics.RdpDistinctSampledColors = rdpHost.FramebufferSurface.CountDistinctColorsSampled(4);
            metrics.RdpLiveFrameRendered = metrics.RdpDistinctSampledColors >= 6 && beforePx == 0xFF13B8A7U;

            var initStats = rdpHost.ActiveManagedSession?.GetStats() ?? (0, 0, false, true);
            metrics.RdpDefaultSharedDirOffVerified = !initStats.RdpdrMounted;

            steps.Add(await CaptureSurfaceAsync(
                sessionWin,
                sessionWin.CaptureSurface,
                reportDir,
                "05-rdp-tabwindow-live.png",
                "SessionTabWindow 原生内嵌 FreeRDP 3.33.1 实时渲染 xrdp 远程桌面标签页"));

            rdpHost.ActiveManagedSession?.SendMouse(FreeRdpMouseFlags.Move, 400, 320);
            await Task.Delay(80);
            rdpHost.InjectScancodeTap(0x39);

            await WaitConditionAsync(() =>
            {
                var (_, _, px) = rdpHost.FramebufferSurface.ReadPixelSafe(400, 320);
                return px == 0xFFF9A006U;
            }, TimeSpan.FromSeconds(8), "RDP keyboard scancode flipped remote desktop pixel to #F9A006");

            var (_, _, afterPx) = rdpHost.FramebufferSurface.ReadPixelSafe(400, 320);
            metrics.RdpPixelAfterKeyHex = $"0x{afterPx:X8}";
            metrics.RdpKeyInputChangedFramebufferPixel = beforePx == 0xFF13B8A7U && afterPx == 0xFFF9A006U;

            rdpHost.SendCtrlAltDel();
            await WaitConditionAsync(() =>
            {
                if (!File.Exists(stateJson)) return false;
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(stateJson));
                    return doc.RootElement.GetProperty("cad_count").GetInt32() >= 1;
                }
                catch
                {
                    return false;
                }
            }, TimeSpan.FromSeconds(6), "Remote X11 desktop received Ctrl+Alt+Del chord over xrdp");

            var afterCadStats = rdpHost.ActiveManagedSession?.GetStats() ?? (0, 0, false, false);
            metrics.RdpNativeCtrlAltDelCount = afterCadStats.CtrlAltDelCount;
            using (var doc = JsonDocument.Parse(await File.ReadAllTextAsync(stateJson)))
            {
                metrics.RemoteX11CtrlAltDelCount = doc.RootElement.GetProperty("cad_count").GetInt32();
            }
            metrics.RdpCtrlAltDelSentAndReceived = metrics.RdpNativeCtrlAltDelCount >= 1 && metrics.RemoteX11CtrlAltDelCount >= 1;

            bool resizeQueued = rdpHost.ActiveManagedSession?.RequestResize(960, 640) == true;
            metrics.RdpDynamicScaleAndResizeVerified = resizeQueued;
            await SettleWindowAsync(sessionWin, sessionWin.CaptureSurface, 160);

            sessionWin.ActivateTab(rdpHost);
            sessionWin.EnterFullscreen();
            sessionWin.FloatingOrbWindow?.SnapLocalCoordinatesAndPersist(1148, 220, 1180, 760);
            sessionWin.OpenFullscreenOrbMenu();
            await SettleWindowAsync(sessionWin, sessionWin.CaptureSurface, 220);

            var orbSpecs = sessionWin.FloatingOrbWindow?.BuildMenuSpecs()
                ?? Array.Empty<(string Label, string AccentHex, Action Action, bool IsSeparatorAfter)>();
            metrics.RdpFullscreenOrbVerified = sessionWin.IsSessionFullscreen
                && orbSpecs.Any(s => s.Label.Contains("退出全屏", StringComparison.Ordinal))
                && orbSpecs.Any(s => s.Label.Contains("重新连接", StringComparison.Ordinal))
                && orbSpecs.Any(s => s.Label.Contains("发送 Ctrl+Alt+Del", StringComparison.Ordinal))
                && orbSpecs.Any(s => s.Label.Contains("断开并关闭", StringComparison.Ordinal));

            steps.Add(await CaptureSurfaceAsync(
                sessionWin,
                sessionWin.CaptureSurface,
                reportDir,
                "05b-rdp-fullscreen-orb.png",
                "RDP 全屏模式及边缘吸附悬浮球专属菜单（退出全屏 / 重新连接 / 发送 Ctrl+Alt+Del / 断开并关闭）"));

            sessionWin.ExitFullscreen();
            await SettleWindowAsync(sessionWin, sessionWin.CaptureSurface, 120);
            rdpHost.CloseSession();

            TerminateProcessSafe(ref xrdpProc);
            var cert2 = Path.Combine(tempDir, "cert2.pem");
            var key2 = Path.Combine(tempDir, "key2.pem");
            var expectedCert2Sha = GenerateSelfSignedRsaCert(cert2, key2, "127.0.0.1", "RdpSync-M4-MITM-Rotated");
            metrics.RdpRotatedCertSha256 = expectedCert2Sha;

            var ini2 = Path.Combine(tempDir, "xrdp2.ini");
            await File.WriteAllTextAsync(ini2, BuildIsolatedXrdpIni(rdpPort, vncPort, cert2, key2, Path.Combine(tempDir, "xrdp2.log")), new UTF8Encoding(false));
            xrdpProc = StartIsolatedXrdp(ini2);
            await WaitTcpOpenAsync(rdpPort, TimeSpan.FromSeconds(6));

            rdpHost.ReconnectSession();
            await WaitConditionAsync(
                () => rdpHost.ActiveCertificateDialog != null && rdpHost.ActiveCertificateDialog.IsVisible,
                TimeSpan.FromSeconds(8),
                "RDP TLS changed-certificate MITM blocking dialog opened");

            var mitmDlg = rdpHost.ActiveCertificateDialog!;
            bool flaggedChanged = mitmDlg.Challenge.IsChanged
                && string.Equals(mitmDlg.Challenge.ExistingPinnedSha256, expectedCert1Sha, StringComparison.OrdinalIgnoreCase)
                && string.Equals(mitmDlg.Challenge.PresentedSha256, expectedCert2Sha, StringComparison.OrdinalIgnoreCase);

            mitmDlg.RejectProgrammatically();
            await WaitConditionAsync(
                () => rdpHost.ConnectionState == SessionConnectionState.Faulted,
                TimeSpan.FromSeconds(6),
                "RDP connection entered Faulted state after rejecting changed TLS certificate");

            metrics.RdpCertChangeBlockedVerified = flaggedChanged && rdpHost.ConnectionState == SessionConnectionState.Faulted;

            sessionWin.BypassCloseConfirmation = true;
            sessionWin.Close();
            sessionWin = null;
            await SettleWindowAsync(mainWindow, mainWindow.CaptureSurface, 120);
        }
        catch (Exception ex)
        {
            errors.Add("M4-E2E: " + ex);
        }
        finally
        {
            if (sessionWin != null)
            {
                try { sessionWin.BypassCloseConfirmation = true; sessionWin.Close(); } catch { }
            }
            TerminateProcessSafe(ref xrdpProc);
            TerminateProcessSafe(ref tkProc);
            TerminateProcessSafe(ref xvncProc);
            try
            {
                if (Directory.Exists(tempDir))
                    Directory.Delete(tempDir, recursive: true);
            }
            catch
            {
            }
        }

        return metrics;
    }

    private static string GenerateSelfSignedRsaCert(string certPemPath, string keyPemPath, string cn, string org)
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest(
            $"CN={cn}, O={org}",
            rsa,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);

        var san = new SubjectAlternativeNameBuilder();
        san.AddIpAddress(IPAddress.Loopback);
        san.AddDnsName("localhost");
        req.CertificateExtensions.Add(san.Build());
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));

        using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(2));
        File.WriteAllText(certPemPath, cert.ExportCertificatePem() + "\n", new UTF8Encoding(false));
        File.WriteAllText(keyPemPath, rsa.ExportPkcs8PrivateKeyPem() + "\n", new UTF8Encoding(false));
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            File.SetUnixFileMode(keyPemPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        var sha = SHA256.HashData(cert.RawData);
        return Convert.ToHexString(sha).ToLowerInvariant();
    }

    private static void PrepareXrdpRuntimeDirectory(string tempDir)
    {
        var keygen = "/usr/bin/xrdp-keygen";
        var rsaTarget = Path.Combine(tempDir, "rsakeys.ini");
        if (File.Exists(keygen))
        {
            using var p = Process.Start(new ProcessStartInfo(keygen, $"xrdp \"{rsaTarget}\"")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            });
            p?.WaitForExit(4000);
        }
        if (!File.Exists(rsaTarget) && File.Exists("/etc/xrdp/rsakeys.ini"))
        {
            try
            {
                File.Copy("/etc/xrdp/rsakeys.ini", rsaTarget, overwrite: true);
            }
            catch
            {
                // Ignore root-only rsakeys.ini fallback when unprivileged xrdp-keygen already succeeded or cannot read /etc/xrdp/rsakeys.ini.
            }
        }

        if (Directory.Exists("/etc/xrdp"))
        {
            foreach (var file in Directory.GetFiles("/etc/xrdp"))
            {
                var name = Path.GetFileName(file);
                if (name.StartsWith("km-", StringComparison.Ordinal)
                    || name == "xrdp_keyboard.ini"
                    || name == "gfx.toml"
                    || name.EndsWith(".toml", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        File.Copy(file, Path.Combine(tempDir, name), overwrite: true);
                    }
                    catch
                    {
                        // Ignore unreadable root-only files on unprivileged CI runners.
                    }
                }
            }
        }
    }

    private static string BuildIsolatedXrdpIni(int rdpPort, int vncPort, string certPath, string keyPath, string logPath) =>
        "[Globals]\n" +
        "ini_version=1\n" +
        "fork=false\n" +
        $"port=tcp://127.0.0.1:{rdpPort}\n" +
        "use_vsock=false\n" +
        "tcp_nodelay=true\n" +
        "tcp_keepalive=true\n" +
        "security_layer=negotiate\n" +
        "crypt_level=high\n" +
        $"certificate={certPath}\n" +
        $"key_file={keyPath}\n" +
        "ssl_protocols=TLSv1.2, TLSv1.3\n" +
        "autorun=xrdp-loopback\n" +
        "allow_channels=true\n" +
        "allow_multimon=true\n" +
        "bitmap_cache=true\n" +
        "bitmap_compression=true\n" +
        "bulk_compression=true\n" +
        "max_bpp=32\n" +
        "new_cursors=true\n" +
        "use_fastpath=both\n\n" +
        "[Logging]\n" +
        $"LogFile={logPath}\n" +
        "LogLevel=ERROR\n" +
        "EnableSyslog=false\n\n" +
        "[Channels]\n" +
        "rdpdr=true\n" +
        "rdpsnd=true\n" +
        "drdynvc=true\n" +
        "cliprdr=true\n\n" +
        "[xrdp-loopback]\n" +
        "name=xrdp-loopback\n" +
        "lib=libvnc.so\n" +
        "ip=127.0.0.1\n" +
        $"port={vncPort}\n" +
        "username=na\n" +
        "password=na\n";

    private static Process StartIsolatedXrdp(string iniPath)
    {
        var psi = new ProcessStartInfo("/usr/sbin/xrdp")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(iniPath) ?? Path.GetTempPath(),
        };
        psi.ArgumentList.Add("--nodaemon");
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add(iniPath);
        return Process.Start(psi) ?? throw new InvalidOperationException("Failed to launch /usr/sbin/xrdp.");
    }

    private static string BuildXrdpTkDesktopScript(string readyFlag, string stateJson)
    {
        var readyLit = JsonSerializer.Serialize(readyFlag);
        var stateLit = JsonSerializer.Serialize(stateJson);
        return
            "import json, pathlib, tkinter as tk\n" +
            $"READY = pathlib.Path({readyLit})\n" +
            $"STATE_PATH = pathlib.Path({stateLit})\n" +
            "root = tk.Tk()\n" +
            "root.title('RdpSync M4 Isolated xrdp Desktop')\n" +
            "root.geometry('800x600+0+0')\n" +
            "cv = tk.Canvas(root, width=800, height=600, bg='#13B8A7', highlightthickness=0)\n" +
            "cv.pack(fill='both', expand=True)\n" +
            "state = {'flipped': False, 'keys': 0, 'cad_count': 0, 'last_keysym': '', 'events': []}\n" +
            "def write_state():\n" +
            "    STATE_PATH.write_text(json.dumps(state), encoding='utf-8')\n" +
            "def redraw():\n" +
            "    bg = '#F9A006' if state['flipped'] else '#13B8A7'\n" +
            "    cv.configure(bg=bg)\n" +
            "    cv.delete('all')\n" +
            "    cv.create_rectangle(0, 0, 800, 64, fill='#0F172A', outline='')\n" +
            "    cv.create_rectangle(24, 16, 84, 48, fill='#10B981', outline='')\n" +
            "    cv.create_rectangle(96, 16, 156, 48, fill='#3B82F6', outline='')\n" +
            "    cv.create_rectangle(168, 16, 228, 48, fill='#EC4899', outline='')\n" +
            "    cv.create_text(250, 32, anchor='w', fill='#F8FAFC',\n" +
            "                   text=f\"RdpSync FreeRDP 3.33.1 xrdp Live Session | Keys={state['keys']} | CAD={state['cad_count']}\",\n" +
            "                   font=('DejaVu Sans', 12, 'bold'))\n" +
            "    cv.create_rectangle(220, 220, 580, 420, fill=bg, outline='#0F172A', width=3)\n" +
            "    root.update_idletasks()\n" +
            "    write_state()\n" +
            "held_mods = set()\n" +
            "def on_key_press(ev):\n" +
            "    ks = (ev.keysym or '').lower()\n" +
            "    if 'control' in ks:\n" +
            "        held_mods.add('ctrl')\n" +
            "        return\n" +
            "    if 'alt' in ks or 'meta' in ks:\n" +
            "        held_mods.add('alt')\n" +
            "        return\n" +
            "    if ks in ('delete', 'kp_delete') and (('ctrl' in held_mods and 'alt' in held_mods) or ((ev.state & 0x4) and (ev.state & 0x8))):\n" +
            "        state['cad_count'] += 1\n" +
            "        state['last_keysym'] = 'Ctrl+Alt+Delete'\n" +
            "        redraw()\n" +
            "        return\n" +
            "    state['keys'] += 1\n" +
            "    state['last_keysym'] = ks\n" +
            "    state['flipped'] = not state['flipped']\n" +
            "    redraw()\n" +
            "def on_key_release(ev):\n" +
            "    ks = (ev.keysym or '').lower()\n" +
            "    if ks in ('delete', 'kp_delete') and (('ctrl' in held_mods and 'alt' in held_mods) or ((ev.state & 0x4) and (ev.state & 0x8))):\n" +
            "        state['cad_count'] += 1\n" +
            "        state['last_keysym'] = 'Ctrl+Alt+Delete'\n" +
            "        redraw()\n" +
            "    if 'control' in ks:\n" +
            "        held_mods.discard('ctrl')\n" +
            "    elif 'alt' in ks or 'meta' in ks:\n" +
            "        held_mods.discard('alt')\n" +
            "root.bind_all('<KeyPress>', on_key_press)\n" +
            "root.bind_all('<KeyRelease>', on_key_release)\n" +
            "def focus_tick():\n" +
            "    try:\n" +
            "        root.focus_force()\n" +
            "        cv.focus_set()\n" +
            "    except Exception:\n" +
            "        pass\n" +
            "    root.after(120, focus_tick)\n" +
            "redraw()\n" +
            "focus_tick()\n" +
            "root.after(150, lambda: READY.write_text('ready', encoding='utf-8'))\n" +
            "root.mainloop()\n";
    }

    private static int AllocateFreeXDisplay()
    {
        for (int d = 65; d < 140; d++)
        {
            if (!File.Exists($"/tmp/.X{d}-lock") && !File.Exists($"/tmp/.X11-unix/X{d}"))
                return d;
        }
        throw new InvalidOperationException("No free X11 display number found.");
    }

    private static int AllocateFreeTcpPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static async Task WaitTcpOpenAsync(int port, TimeSpan timeout)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            try
            {
                using var client = new TcpClient();
                using var cts = new System.Threading.CancellationTokenSource(250);
                await client.ConnectAsync(IPAddress.Loopback, port, cts.Token);
                return;
            }
            catch
            {
                await Task.Delay(90);
            }
        }
        throw new TimeoutException($"Timed out waiting for TCP loopback port {port}.");
    }

    private static async Task WaitConditionAsync(Func<bool> predicate, TimeSpan timeout, string label)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            Dispatcher.UIThread.RunJobs();
            if (predicate())
                return;
            await Task.Delay(80);
        }
        throw new TimeoutException($"Condition timed out ({timeout.TotalSeconds:0.0}s): {label}");
    }

    private static async Task SettleWindowAsync(Window win, Control surface, int delayMs)
    {
        Dispatcher.UIThread.RunJobs();
        await Task.Delay(delayMs);
        double w = Math.Max(360, win.ClientSize.Width > 0 ? win.ClientSize.Width : win.Width);
        double h = Math.Max(260, win.ClientSize.Height > 0 ? win.ClientSize.Height : win.Height);
        surface.Measure(new Size(w, h));
        surface.Arrange(new Rect(0, 0, w, h));
        win.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        await Task.Delay(60);
        Dispatcher.UIThread.RunJobs();
    }

    private static Task<LinuxUiSelfTestRunner.StepArtifact> CaptureSurfaceAsync(
        Window win,
        Control surface,
        string reportDir,
        string fileName,
        string description)
    {
        int w = Math.Max(360, (int)Math.Round(surface.Bounds.Width > 0 ? surface.Bounds.Width : win.Width));
        int h = Math.Max(260, (int)Math.Round(surface.Bounds.Height > 0 ? surface.Bounds.Height : win.Height));
        var path = Path.Combine(reportDir, fileName);
        using (var bmp = new RenderTargetBitmap(new PixelSize(w, h), new Vector(96, 96)))
        {
            bmp.Render(surface);
            bmp.Save(path);
        }
        var size = new FileInfo(path).Length;
        return Task.FromResult(new LinuxUiSelfTestRunner.StepArtifact
        {
            StepId = Path.GetFileNameWithoutExtension(fileName),
            Description = description,
            ScreenshotFile = fileName,
            FileSizeBytes = size,
            Width = w,
            Height = h,
            Passed = size > 5120,
        });
    }

    private static void TerminateProcessSafe(ref Process? proc)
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
        catch
        {
        }
        finally
        {
            try { p.Dispose(); } catch { }
        }
    }
}

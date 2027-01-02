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
using RdpSync.Linux.Core.Scrcpy;
using RdpSync.Linux.Services;
using RdpSync.Linux.ViewModels;
using RdpSync.Linux.Views;
using RdpSync.Linux.Views.Hosts;
using RdpSync.Linux.Views.Scrcpy;

namespace RdpSync.Linux.SelfTest;

public sealed class M3LiveVerificationMetrics
{
    public bool LiveH264PortraitDecoded { get; set; }
    public bool LiveH264LandscapeRotationVerified { get; set; }
    public List<string> ObservedVideoResolutions { get; set; } = new();
    public int PortraitDistinctColors { get; set; }
    public int LandscapeDistinctColors { get; set; }
    public long TotalRenderedFrames { get; set; }
    public int PhoneReceivedTouchDowns { get; set; }
    public int PhoneReceivedTouchMoves { get; set; }
    public int PhoneReceivedTouchUps { get; set; }
    public int PhoneReceivedKeyEvents { get; set; }
    public int PhoneReceivedBackEvents { get; set; }
    public List<string> PhoneReceivedStartApps { get; set; } = new();
    public int PhoneTotalControlReceipts { get; set; }
    public bool LosslessPngScreenshotVerified { get; set; }
    public long LosslessPngBytes { get; set; }
    public string LosslessPngDimensions { get; set; } = string.Empty;
    public bool RemoteFileListAndPullSha256Verified { get; set; }
    public string PulledFileSha256 { get; set; } = string.Empty;
    public bool AppLauncherLoadedAndDispatched { get; set; }
    public bool ScrcpyFullscreenOrbVerified { get; set; }
}

public static class LinuxM3LiveE2ERunner
{
    public static async Task<int> RunStandaloneAsync(MainWindow mainWindow, MainWindowViewModel vm, string reportDir)
    {
        Directory.CreateDirectory(reportDir);
        var steps = new List<LinuxUiSelfTestRunner.StepArtifact>();
        var errors = new List<string>();
        var metrics = await ExecuteLiveSuiteAsync(mainWindow, vm, reportDir, steps, errors);

        bool allOk = errors.Count == 0
            && steps.Count >= 7
            && steps.All(s => s.Passed && s.FileSizeBytes > 5120)
            && metrics.LiveH264PortraitDecoded
            && metrics.LiveH264LandscapeRotationVerified
            && metrics.PhoneTotalControlReceipts > 0
            && metrics.LosslessPngScreenshotVerified
            && metrics.RemoteFileListAndPullSha256Verified
            && metrics.AppLauncherLoadedAndDispatched
            && metrics.ScrcpyFullscreenOrbVerified;

        var payload = new
        {
            Milestone = "M3-Live-E2E",
            TimestampUtc = DateTime.UtcNow.ToString("O"),
            AllPassed = allOk,
            Metrics = metrics,
            Steps = steps,
            Errors = errors,
        };
        var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
        await File.WriteAllTextAsync(Path.Combine(reportDir, "m3-e2e-acceptance-report.json"), json, new UTF8Encoding(false));
        return allOk ? 0 : 1;
    }

    public static async Task<M3LiveVerificationMetrics> ExecuteLiveSuiteAsync(
        MainWindow mainWindow,
        MainWindowViewModel vm,
        string reportDir,
        List<LinuxUiSelfTestRunner.StepArtifact> steps,
        List<string> errors)
    {
        var metrics = new M3LiveVerificationMetrics();
        var tempDir = Path.Combine(Path.GetTempPath(), "rdpsync-m3-live-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        Process? phoneProc = null;
        SessionTabWindow? sessionWin = null;
        ScrcpyFileExplorerWindow? explorerWin = null;
        ScrcpyAppLauncherWindow? appWin = null;

        try
        {
            if (vm.Workspace.SessionLauncher is not LinuxDesktopSessionLauncher launcher)
                throw new InvalidOperationException("Workspace.SessionLauncher is not LinuxDesktopSessionLauncher.");

            var fixturesDir = ResolveRepoFixturesScrcpyDir();
            if (!File.Exists(Path.Combine(fixturesDir, "make_video.py"))
                || !File.Exists(Path.Combine(fixturesDir, "desktop_phone.py")))
            {
                throw new FileNotFoundException($"Could not locate windows/fixtures/scrcpy in '{fixturesDir}'.");
            }

            // Prepare phone remote sync sandbox (/sdcard/Download) with deterministic binary file
            var phoneSyncRoot = Path.Combine(tempDir, "phone_fs");
            var phoneDownloadDir = Path.Combine(phoneSyncRoot, "sdcard", "Download");
            Directory.CreateDirectory(Path.Combine(phoneDownloadDir, "Screenshots"));

            var photoPayload = new byte[24 * 1024];
            RandomNumberGenerator.Fill(photoPayload);
            var expectedPhotoSha256 = Convert.ToHexString(SHA256.HashData(photoPayload));
            await File.WriteAllBytesAsync(Path.Combine(phoneDownloadDir, "Camera_Capture_2027.jpg"), photoPayload);
            await File.WriteAllTextAsync(
                Path.Combine(phoneDownloadDir, "Android_System_Report.json"),
                "{\n  \"device\": \"Pixel 9 Pro\",\n  \"codec\": \"h264\",\n  \"scrcpy\": \"5.1\"\n}\n",
                new UTF8Encoding(false));

            int phonePort = AllocateFreeTcpPort();
            var readyFlag = Path.Combine(tempDir, "phone_ready.flag");
            var rotateGateFlag = Path.Combine(tempDir, "allow_rotate.flag");
            var receiptsJsonPath = Path.Combine(tempDir, "phone_receipts.json");
            var peerScriptPath = Path.Combine(tempDir, "linux_phone_peer.py");

            await File.WriteAllTextAsync(
                peerScriptPath,
                BuildLinuxPhonePeerScript(fixturesDir, phonePort, phoneSyncRoot, readyFlag, rotateGateFlag, receiptsJsonPath),
                new UTF8Encoding(false));

            phoneProc = Process.Start(new ProcessStartInfo("/usr/bin/python3", $"-u \"{peerScriptPath}\"")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            }) ?? throw new InvalidOperationException("Failed to launch loopback phone server.");

            await WaitConditionAsync(() => File.Exists(readyFlag), TimeSpan.FromSeconds(15), "Real H.264 phone fixture server ready");

            // Seed Scrcpy cards so MainWindow displays realistic Scrcpy device cards
            var livePhoneProfile = new ScrcpyProfile
            {
                Id = "33333333-4444-4555-8666-777777777799",
                Name = "Pixel 9 Pro 实机投屏",
                Group = "实机验证",
                SortOrder = 0,
                ConnectionMode = ScrcpyConnectionMode.Tcp,
                AdbHost = "127.0.0.1",
                AdbPort = phonePort,
                QualityPreset = ScrcpyQualityPreset.Auto,
                VideoCodec = ScrcpyVideoCodec.H264,
                AudioEnabled = false,
                ClipboardAutosync = true,
            };
            var existingScrcpy = vm.Workspace.ScrcpyStore.LoadAll().Where(p => p.Id != livePhoneProfile.Id).ToList();
            var nextScrcpy = new List<ScrcpyProfile> { livePhoneProfile };
            if (existingScrcpy.Count == 0)
            {
                nextScrcpy.Add(new ScrcpyProfile
                {
                    Id = "33333333-4444-4555-8666-777777777771",
                    Name = "云端 Android 13 容器",
                    Group = "云手机",
                    SortOrder = 1,
                    ConnectionMode = ScrcpyConnectionMode.SshTunnel,
                    SshHost = "10.20.0.15",
                    SshPort = 22,
                    SshUsername = "ubuntu",
                    RemoteAdbHost = "127.0.0.1",
                    RemoteAdbPort = 5555,
                    QualityPreset = ScrcpyQualityPreset.Balanced1080p,
                    VideoCodec = ScrcpyVideoCodec.H264,
                });
            }
            else
            {
                int order = 1;
                foreach (var item in existingScrcpy)
                    nextScrcpy.Add(item with { SortOrder = order++ });
            }
            vm.Workspace.ScrcpyStore.SaveAll(nextScrcpy);
            vm.RefreshAll();

            // 1. 22-home-scrcpy-cards-dark.png & 23-home-scrcpy-cards-light.png & 24-scrcpy-edit-modal-dark.png
            vm.CloseAllModals();
            vm.IsSettingsPageOpen = false;
            vm.SelectedThemeIndex = 0;
            mainWindow.Width = 1120;
            mainWindow.Height = 720;
            vm.UpdateViewportWidth(1120);
            vm.SelectedTab = ProtocolTabKind.Scrcpy;
            await SettleWindowAsync(mainWindow, mainWindow.CaptureSurface, 200);
            steps.Add(await CaptureSurfaceAsync(mainWindow, mainWindow.CaptureSurface, reportDir, "22-home-scrcpy-cards-dark.png",
                "主界面远程手机 (Scrcpy) 卡片视图（深色主题：无线配对 / 扫描 USB 快捷栏）"));

            vm.SelectedThemeIndex = 1;
            await SettleWindowAsync(mainWindow, mainWindow.CaptureSurface, 200);
            steps.Add(await CaptureSurfaceAsync(mainWindow, mainWindow.CaptureSurface, reportDir, "23-home-scrcpy-cards-light.png",
                "主界面远程手机 (Scrcpy) 卡片视图（浅色主题 1:1 调色板）"));

            vm.SelectedThemeIndex = 0;
            await SettleWindowAsync(mainWindow, mainWindow.CaptureSurface, 160);
            var phoneCard = vm.VisibleCards.First(c => c.Id == livePhoneProfile.Id);
            vm.OpenEditModal(phoneCard);
            await SettleWindowAsync(mainWindow, mainWindow.CaptureSurface, 200);
            steps.Add(await CaptureSurfaceAsync(mainWindow, mainWindow.CaptureSurface, reportDir, "24-scrcpy-edit-modal-dark.png",
                "远程手机 (Scrcpy) 参数编辑弹窗（直连/SSH 隧道/USB/编解码/Smart Auto）"));
            vm.CloseAllModals();

            // 2. Connect ScrcpyTabHost -> Decode Live Portrait H.264 (480x968) -> Capture 25-scrcpy-session-live-dark.png
            var scrcpyHost = launcher.OpenScrcpyTab(livePhoneProfile);
            sessionWin = launcher.ActiveWindow ?? throw new InvalidOperationException("SessionTabWindow failed to open.");
            sessionWin.BypassCloseConfirmation = true;
            sessionWin.Width = 1180;
            sessionWin.Height = 760;
            await SettleWindowAsync(sessionWin, sessionWin.CaptureSurface, 200);

            await WaitConditionAsync(() =>
                scrcpyHost.ConnectionState == SessionConnectionState.Connected
                && scrcpyHost.RenderedFrameCount >= 3
                && scrcpyHost.VideoWidth == 480
                && scrcpyHost.VideoHeight == 968
                && scrcpyHost.CountDistinctSampledFrameColors(6) >= 60,
                TimeSpan.FromSeconds(10),
                "Live H.264 portrait (480x968) non-solid video frame rendered in ScrcpyTabHost");

            metrics.LiveH264PortraitDecoded = true;
            metrics.PortraitDistinctColors = scrcpyHost.CountDistinctSampledFrameColors(6);

            await SettleWindowAsync(sessionWin, sessionWin.CaptureSurface, 220);
            steps.Add(await CaptureSurfaceAsync(sessionWin, sessionWin.CaptureSurface, reportDir, "25-scrcpy-session-live-dark.png",
                $"原生内嵌 Scrcpy 竖屏 480x968 真实 H.264 实时解码画面 (采样色数={metrics.PortraitDistinctColors})"));

            // 3. Inject Touch Drag + Tap + Enter Key + Back + App Launcher StartApp, then signal rotation to Landscape (816x544)
            await scrcpyHost.SimulateTouchDragAsync(0.5, 0.76, 0.5, 0.28, steps: 8, stepDelayMs: 14);
            scrcpyHost.SimulateTap(0.5, 0.5);
            scrcpyHost.SendAndroidKeyTap(66); // KEYCODE_ENTER
            scrcpyHost.SendRightClickBack();  // TYPE_BACK_OR_SCREEN_ON

            appWin = scrcpyHost.OpenAppLauncher();
            await SettleWindowAsync(appWin, appWin.CaptureSurface, 120);
            await appWin.ReloadAppsAsync();
            if (appWin.AllLoadedApps.Count >= 2)
            {
                appWin.LaunchPackage("com.sherman.rdpsync");
                metrics.AppLauncherLoadedAndDispatched = true;
            }
            appWin.Close();
            appWin = null;

            // Unblock landscape 816x544 H.264 segment on phone server & wait for live rotation
            await File.WriteAllTextAsync(rotateGateFlag, "rotate", new UTF8Encoding(false));

            await WaitConditionAsync(() =>
                scrcpyHost.VideoWidth == 816
                && scrcpyHost.VideoHeight == 544
                && scrcpyHost.CountDistinctSampledFrameColors(6) >= 60,
                TimeSpan.FromSeconds(10),
                "Live H.264 rotation from 480x968 portrait to 816x544 landscape");

            metrics.LiveH264LandscapeRotationVerified = true;
            metrics.LandscapeDistinctColors = scrcpyHost.CountDistinctSampledFrameColors(6);
            metrics.ObservedVideoResolutions = scrcpyHost.ObservedFrameSizes.Select(s => $"{s.Width}x{s.Height}").ToList();
            metrics.TotalRenderedFrames = scrcpyHost.RenderedFrameCount;

            await SettleWindowAsync(sessionWin, sessionWin.CaptureSurface, 220);
            steps.Add(await CaptureSurfaceAsync(sessionWin, sessionWin.CaptureSurface, reportDir, "25a-scrcpy-playback-dark.png",
                $"原生内嵌 Scrcpy 横屏旋转 816x544 真实 H.264 回放与交互闭环 (采样色数={metrics.LandscapeDistinctColors})"));

            // 4. Lossless PNG Screenshot verification
            var losslessPath = Path.Combine(tempDir, "scrcpy_lossless_capture.png");
            var savedShot = scrcpyHost.CaptureLosslessScreenshot(losslessPath);
            if (!string.IsNullOrEmpty(savedShot) && File.Exists(savedShot))
            {
                var fi = new FileInfo(savedShot);
                using var bmp = new Bitmap(savedShot);
                metrics.LosslessPngBytes = fi.Length;
                metrics.LosslessPngDimensions = $"{bmp.PixelSize.Width}x{bmp.PixelSize.Height}";
                metrics.LosslessPngScreenshotVerified = fi.Length > 5120
                    && bmp.PixelSize.Width == 816
                    && bmp.PixelSize.Height == 544;
            }

            // 5. Remote Phone File Explorer (26-scrcpy-file-explorer-dark.png) + Pull SHA-256 verification
            explorerWin = scrcpyHost.OpenFileExplorer("/sdcard/Download");
            explorerWin.Width = 980;
            explorerWin.Height = 640;
            await SettleWindowAsync(explorerWin, explorerWin.CaptureSurface, 180);
            await explorerWin.LoadDirectoryAsync("/sdcard/Download");
            await SettleWindowAsync(explorerWin, explorerWin.CaptureSurface, 200);

            steps.Add(await CaptureSurfaceAsync(explorerWin, explorerWin.CaptureSurface, reportDir, "26-scrcpy-file-explorer-dark.png",
                "远程手机 ADB Sync 文件管理器（面包屑导航 / 快捷目录 / 照片与系统报告列表）"));

            var pulledPhotoPath = Path.Combine(tempDir, "pulled_Camera_Capture_2027.jpg");
            await explorerWin.PullEntryToLocalAsync("Camera_Capture_2027.jpg", pulledPhotoPath);
            var actualPhotoSha256 = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(pulledPhotoPath)));
            metrics.PulledFileSha256 = actualPhotoSha256;
            metrics.RemoteFileListAndPullSha256Verified =
                explorerWin.CurrentRows.Any(r => r.Name == "Camera_Capture_2027.jpg")
                && explorerWin.CurrentRows.Any(r => r.Name == "Screenshots" && r.IsDirectory)
                && string.Equals(expectedPhotoSha256, actualPhotoSha256, StringComparison.Ordinal);

            explorerWin.Close();
            explorerWin = null;

            // 6. Fullscreen Scrcpy Floating Orb Menu (27-scrcpy-fullscreen-orb-dark.png)
            sessionWin.ActivateTab(scrcpyHost);
            sessionWin.EnterFullscreen();
            sessionWin.FloatingOrbWindow?.SnapLocalCoordinatesAndPersist(1148, 200, 1180, 760);
            sessionWin.OpenFullscreenOrbMenu();
            await SettleWindowAsync(sessionWin, sessionWin.CaptureSurface, 220);

            var orbSpecs = sessionWin.FloatingOrbWindow?.BuildMenuSpecs() ?? Array.Empty<(string Label, string AccentHex, Action Action, bool IsSeparatorAfter)>();
            metrics.ScrcpyFullscreenOrbVerified = sessionWin.IsSessionFullscreen
                && orbSpecs.Any(s => s.Label.Contains("电源 / 息屏", StringComparison.Ordinal))
                && orbSpecs.Any(s => s.Label.Contains("无损 PNG 截图", StringComparison.Ordinal))
                && orbSpecs.Any(s => s.Label.Contains("远程文件管理", StringComparison.Ordinal));

            steps.Add(await CaptureSurfaceAsync(sessionWin, sessionWin.CaptureSurface, reportDir, "27-scrcpy-fullscreen-orb-dark.png",
                "Scrcpy 全屏悬浮球及专属控制菜单（退出全屏 / 重连 / 电源息屏 / 无损 PNG 截图 / 远程文件管理 / 断开关闭）"));

            sessionWin.ExitFullscreen();
            await SettleWindowAsync(sessionWin, sessionWin.CaptureSurface, 120);

            // 7. Verify phone-side control receipts JSON
            scrcpyHost.Controller.FlushPendingControls(1500);
            await WaitConditionAsync(() =>
            {
                if (!File.Exists(receiptsJsonPath)) return false;
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(receiptsJsonPath));
                    return doc.RootElement.GetProperty("total_events").GetInt32() >= 8;
                }
                catch
                {
                    return false;
                }
            }, TimeSpan.FromSeconds(5), "Phone server recorded touch/key/back/start_app receipts");

            using (var doc = JsonDocument.Parse(await File.ReadAllTextAsync(receiptsJsonPath)))
            {
                var root = doc.RootElement;
                metrics.PhoneReceivedTouchDowns = root.GetProperty("touch_downs").GetInt32();
                metrics.PhoneReceivedTouchMoves = root.GetProperty("touch_moves").GetInt32();
                metrics.PhoneReceivedTouchUps = root.GetProperty("touch_ups").GetInt32();
                metrics.PhoneReceivedKeyEvents = root.GetProperty("key_events").GetInt32();
                metrics.PhoneReceivedBackEvents = root.GetProperty("back_events").GetInt32();
                metrics.PhoneTotalControlReceipts = root.GetProperty("total_events").GetInt32();
                foreach (var el in root.GetProperty("started_apps").EnumerateArray())
                {
                    var s = el.GetString();
                    if (!string.IsNullOrEmpty(s))
                        metrics.PhoneReceivedStartApps.Add(s);
                }
            }
        }
        catch (Exception ex)
        {
            errors.Add(ex.ToString());
        }
        finally
        {
            try { appWin?.Close(); } catch { }
            try { explorerWin?.Close(); } catch { }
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

            if (phoneProc != null)
            {
                try
                {
                    if (!phoneProc.HasExited)
                    {
                        phoneProc.Kill(entireProcessTree: true);
                        phoneProc.WaitForExit(2500);
                    }
                }
                catch { }
                finally
                {
                    phoneProc.Dispose();
                }
            }

            if (Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        return metrics;
    }

    private static string ResolveRepoFixturesScrcpyDir()
    {
        var candidates = new List<string>();
        var cwd = Directory.GetCurrentDirectory();
        candidates.Add(Path.Combine(cwd, "windows", "fixtures", "scrcpy"));

        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (int i = 0; i < 8 && dir != null; i++, dir = dir.Parent)
            candidates.Add(Path.Combine(dir.FullName, "windows", "fixtures", "scrcpy"));

        foreach (var c in candidates)
        {
            if (Directory.Exists(c))
                return Path.GetFullPath(c);
        }
        return Path.Combine(cwd, "windows", "fixtures", "scrcpy");
    }

    private static string BuildLinuxPhonePeerScript(
        string fixturesDir,
        int listenPort,
        string syncRootDir,
        string readyFlagPath,
        string rotateGateFlagPath,
        string receiptsJsonPath) =>
        $$"""
        import json
        import os
        from pathlib import Path
        import socket
        import struct
        import sys
        import threading
        import time

        sys.path.insert(0, {{JsonSerializer.Serialize(fixturesDir)}})
        import make_video
        import desktop_phone

        PORT = {{listenPort}}
        SYNC_ROOT = Path({{JsonSerializer.Serialize(syncRootDir)}})
        READY_FLAG = Path({{JsonSerializer.Serialize(readyFlagPath)}})
        ROTATE_GATE = Path({{JsonSerializer.Serialize(rotateGateFlagPath)}})
        RECEIPTS_PATH = Path({{JsonSerializer.Serialize(receiptsJsonPath)}})

        # Reuse windows/fixtures/scrcpy/make_video.py + desktop_phone.py verbatim to generate real H.264 portrait & landscape bursts
        portrait_blob = make_video.encode("/usr/bin/ffmpeg", 480, 968)
        landscape_blob = make_video.encode("/usr/bin/ffmpeg", 816, 544)
        video_groups = list(desktop_phone.segments(portrait_blob + landscape_blob))
        assert len(video_groups) == 2

        def read_exact(f, size):
            data = f.read(size)
            if len(data) != size:
                raise EOFError()
            return data

        def map_sync_path(remote_path: str) -> Path:
            clean = "/" + remote_path.strip().lstrip("/")
            if clean == "/data/local/tmp/rdpsync-video-5.1-v1.jar":
                return None
            rel = clean.lstrip("/")
            return SYNC_ROOT / rel

        def handle_peer(peer):
            with peer, peer.makefile("rb") as inp:
                peer.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
                write_lock = threading.Lock()
                streams = {}
                sync_buffers = {}
                video_cid = None
                control_cid = None
                ctrl_buf = bytearray()
                receipts = {
                    "touch_downs": 0,
                    "touch_moves": 0,
                    "touch_ups": 0,
                    "scroll_events": 0,
                    "key_events": 0,
                    "back_events": 0,
                    "power_events": 0,
                    "clipboard_events": 0,
                    "video_tunes": 0,
                    "started_apps": [],
                    "total_events": 0,
                }

                def save_receipts():
                    tmp = RECEIPTS_PATH.with_suffix(".tmp")
                    tmp.write_text(json.dumps(receipts), encoding="utf-8")
                    os.replace(tmp, RECEIPTS_PATH)

                def send(code, client=0, buf=b""):
                    n = int.from_bytes(code, "little")
                    a, b = (client + 100, client)
                    if code == b"CNXN":
                        a, b = (0x01000001, 1 << 20)
                    header = struct.pack("<6I", n, a, b, len(buf), sum(buf) & 0xffffffff, n ^ 0xffffffff)
                    with write_lock:
                        peer.sendall(header + buf)

                def stream_real_h264(vcid):
                    try:
                        send(b"WRTE", vcid, b"Pixel 9 Pro (H.264 Live)".ljust(64, b"\0") + b"h264")
                        # Segment 0: Portrait 480x968 (60 frames in 3-frame bursts)
                        batch = bytearray()
                        count = 0
                        for pkt, is_pic in video_groups[0]:
                            batch += pkt
                            if not is_pic:
                                continue
                            count += 1
                            if count % 3 == 0:
                                send(b"WRTE", vcid, bytes(batch))
                                batch.clear()
                                time.sleep(0.015)
                        if batch:
                            send(b"WRTE", vcid, bytes(batch))
                            batch.clear()

                        # Wait for test runner to signal portrait verification complete before rotating to Landscape 816x544
                        deadline = time.monotonic() + 15.0
                        while not ROTATE_GATE.exists() and time.monotonic() < deadline:
                            time.sleep(0.03)

                        # Segment 1: Landscape 816x544 (60 frames in 3-frame bursts)
                        count = 0
                        for pkt, is_pic in video_groups[1]:
                            batch += pkt
                            if not is_pic:
                                continue
                            count += 1
                            if count % 3 == 0:
                                send(b"WRTE", vcid, bytes(batch))
                                batch.clear()
                                time.sleep(0.015)
                        if batch:
                            send(b"WRTE", vcid, bytes(batch))
                    except OSError:
                        pass

                def process_sync_stream(cid, chunk):
                    buf = sync_buffers.setdefault(cid, bytearray())
                    buf.extend(chunk)
                    while len(buf) >= 8:
                        cmd = bytes(buf[:4])
                        arg_len = struct.unpack_from("<I", buf, 4)[0]
                        if cmd == b"QUIT":
                            del buf[:8]
                            send(b"CLSE", cid)
                            return
                        if len(buf) < 8 + arg_len:
                            return
                        path_str = buf[8:8 + arg_len].decode("utf-8", "replace")
                        del buf[:8 + arg_len]

                        if cmd == b"STAT":
                            if path_str == "/data/local/tmp/rdpsync-video-5.1-v1.jar":
                                send(b"WRTE", cid, struct.pack("<4sIII", b"STAT", 0o100644, 221228, 1))
                            else:
                                local_p = map_sync_path(path_str)
                                if local_p and local_p.exists():
                                    st = local_p.stat()
                                    mode = 0o040755 if local_p.is_dir() else 0o100644
                                    send(b"WRTE", cid, struct.pack("<4sIII", b"STAT", mode, st.st_size, int(st.st_mtime)))
                                else:
                                    send(b"WRTE", cid, struct.pack("<4sIII", b"STAT", 0, 0, 0))
                        elif cmd == b"LIST":
                            local_p = map_sync_path(path_str)
                            out = bytearray()
                            if local_p and local_p.is_dir():
                                for child in sorted(local_p.iterdir(), key=lambda x: x.name):
                                    st = child.stat()
                                    mode = 0o040755 if child.is_dir() else 0o100644
                                    nb = child.name.encode("utf-8")
                                    out += struct.pack("<4sIIII", b"DENT", mode, 0 if child.is_dir() else st.st_size, int(st.st_mtime), len(nb)) + nb
                            out += struct.pack("<4sIIII", b"DONE", 0, 0, 0, 0)
                            send(b"WRTE", cid, bytes(out))
                        elif cmd == b"RECV":
                            local_p = map_sync_path(path_str)
                            if local_p and local_p.is_file():
                                raw = local_p.read_bytes()
                                out = bytearray()
                                for off in range(0, len(raw), 32768):
                                    part = raw[off:off + 32768]
                                    out += struct.pack("<4sI", b"DATA", len(part)) + part
                                out += struct.pack("<4sI", b"DONE", 0)
                                send(b"WRTE", cid, bytes(out))
                            else:
                                msg = b"No such file"
                                send(b"WRTE", cid, struct.pack("<4sI", b"FAIL", len(msg)) + msg)

                def parse_control_packets():
                    changed = False
                    while ctrl_buf:
                        t = ctrl_buf[0]
                        if t == 0: # Keycode (14B)
                            if len(ctrl_buf) < 14: break
                            del ctrl_buf[:14]
                            receipts["key_events"] += 1
                        elif t == 1: # InjectText
                            if len(ctrl_buf) < 5: break
                            n = struct.unpack_from(">I", ctrl_buf, 1)[0]
                            if len(ctrl_buf) < 5 + n: break
                            del ctrl_buf[:5 + n]
                        elif t == 2: # Touch (32B)
                            if len(ctrl_buf) < 32: break
                            action = ctrl_buf[1]
                            del ctrl_buf[:32]
                            if action == 0: receipts["touch_downs"] += 1
                            elif action == 2: receipts["touch_moves"] += 1
                            elif action == 1: receipts["touch_ups"] += 1
                        elif t == 3: # Scroll (21B)
                            if len(ctrl_buf) < 21: break
                            del ctrl_buf[:21]
                            receipts["scroll_events"] += 1
                        elif t == 4: # BackOrScreenOn (2B)
                            if len(ctrl_buf) < 2: break
                            del ctrl_buf[:2]
                            receipts["back_events"] += 1
                        elif t in (5, 6, 7, 11, 17, 19, 20): # 1B commands
                            del ctrl_buf[:1]
                        elif t in (8, 10, 18): # 2B commands
                            if len(ctrl_buf) < 2: break
                            del ctrl_buf[:2]
                            if t == 10: receipts["power_events"] += 1
                        elif t == 9: # SetClipboard
                            if len(ctrl_buf) < 14: break
                            n = struct.unpack_from(">I", ctrl_buf, 10)[0]
                            if len(ctrl_buf) < 14 + n: break
                            del ctrl_buf[:14 + n]
                            receipts["clipboard_events"] += 1
                        elif t == 16: # StartApp
                            if len(ctrl_buf) < 2: break
                            n = ctrl_buf[1]
                            if len(ctrl_buf) < 2 + n: break
                            pkg = ctrl_buf[2:2 + n].decode("utf-8", "replace")
                            del ctrl_buf[:2 + n]
                            receipts["started_apps"].append(pkg)
                        elif t == 21: # ResizeDisplay (5B)
                            if len(ctrl_buf) < 5: break
                            del ctrl_buf[:5]
                        elif t == 22: # ScanFile
                            if len(ctrl_buf) < 5: break
                            n = struct.unpack_from(">I", ctrl_buf, 1)[0]
                            if len(ctrl_buf) < 5 + n: break
                            del ctrl_buf[:5 + n]
                        elif t == 0x70: # VideoTune (8B)
                            if len(ctrl_buf) < 8: break
                            del ctrl_buf[:8]
                            receipts["video_tunes"] += 1
                        else:
                            del ctrl_buf[:1]
                        receipts["total_events"] += 1
                        changed = True
                    if changed:
                        save_receipts()

                try:
                    while True:
                        code, cid, _, size, _, _ = struct.unpack("<4s5I", read_exact(inp, 24))
                        data = read_exact(inp, size)
                        if code == b"CNXN":
                            send(b"CNXN", buf=b"device::features=shell_v2\0")
                        elif code == b"OPEN":
                            dest = data.rstrip(b"\0")
                            streams[cid] = dest
                            send(b"OKAY", cid)
                            if dest.startswith(b"shell:"):
                                cmd_text = dest[6:].decode("utf-8", "replace")
                                if "list_apps=true" in cmd_text or "pm list packages" in cmd_text:
                                    apps_out = (
                                        " * 系统设置   com.android.settings\n"
                                        " * 文件管理   com.android.documentsui\n"
                                        " - Chrome 浏览器   com.android.chrome\n"
                                        " - RdpSync 移动端   com.sherman.rdpsync\n"
                                    ).encode("utf-8")
                                    send(b"WRTE", cid, apps_out)
                                    send(b"CLSE", cid)
                                elif "app_process" in cmd_text:
                                    continue
                                elif "sha256sum" in cmd_text:
                                    send(b"WRTE", cid, desktop_phone.SHA + b"\n")
                                    send(b"CLSE", cid)
                                elif "getprop ro.hardware" in cmd_text:
                                    probe_resp = (
                                        b"fixture\n__SEP__\n0\n__SEP__\n8\n__SEP__\nc2.test.avc.encoder\n"
                                        b"__SEP__\n1\n__SEP__\nPhysical size: 480x968\n__WM__\nPhysical density: 240\n"
                                    )
                                    send(b"WRTE", cid, probe_resp)
                                    send(b"CLSE", cid)
                                else:
                                    send(b"WRTE", cid, b"\n")
                                    send(b"CLSE", cid)
                            elif dest.startswith(b"localabstract:scrcpy_"):
                                if video_cid is None:
                                    video_cid = cid
                                    send(b"WRTE", cid, b"\0")
                                elif control_cid is None:
                                    control_cid = cid
                                    threading.Thread(target=stream_real_h264, args=(video_cid,), daemon=True).start()
                        elif code == b"WRTE":
                            send(b"OKAY", cid)
                            dest = streams.get(cid, b"")
                            if dest == b"sync:":
                                process_sync_stream(cid, data)
                            elif cid == control_cid:
                                ctrl_buf.extend(data)
                                parse_control_packets()
                        elif code == b"CLSE":
                            if cid == control_cid:
                                break
                except (EOFError, OSError):
                    pass
                finally:
                    save_receipts()

        with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as srv:
            srv.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
            srv.bind(("127.0.0.1", PORT))
            srv.listen(4)
            READY_FLAG.write_text("ready", encoding="utf-8")
            while True:
                conn, _ = srv.accept()
                threading.Thread(target=handle_peer, args=(conn,), daemon=True).start()
        """;

    private static int AllocateFreeTcpPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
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

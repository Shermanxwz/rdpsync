using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Button = System.Windows.Controls.Button;
using Border = System.Windows.Controls.Border;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using _1RM.Model;
using _1RM.Model.Protocol;
using _1RM.Service.DataSource;
using _1RM.Service.Locality;
using _1RM.Service.Sync;
using _1RM.Service.Ssh;
using _1RM.Service.Scrcpy;
using _1RM.Service.Scrcpy.Adb;
using _1RM.Service.Scrcpy.Media;
using _1RM.View.Scrcpy;
using _1RM.View;
using _1RM.View.Host;
using _1RM.View.Host.ProtocolHosts;
using _1RM.View.ServerView;
using _1RM.View.Ssh;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace _1RM.Service.SelfTest
{
    /// <summary>
    /// Disposable GUI, WebDAV, RDP and SSH acceptance runner.
    /// Activated strictly when --ui-self-test &lt;report_dir&gt; is passed on the CLI.
    /// </summary>
    public static partial class UiSelfTestRunner
    {
        public static async Task RunAsync(string reportDir)
        {
            var fullReportDir = Path.GetFullPath(reportDir);
            Directory.CreateDirectory(fullReportDir);
            var report = new JObject
            {
                ["startedAtUtc"] = DateTime.UtcNow.ToString("O"),
                ["appName"] = Assert.APP_NAME,
                ["version"] = AppVersion.Version
            };
            var steps = new JArray();
            report["steps"] = steps;

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
            var testLogin = Guid.NewGuid().ToString("N");
            // The terminal test consumes the same short-lived fixture login from the environment.
            var phoneLogin = Environment.GetEnvironmentVariable("RDPSYNC_FIXTURE_LOGIN");
            using var webDavServer = new LocalWebDavTestServer("devuser", testLogin);
            const int rdpFixturePort = 33939;

            try
            {
                Ensure(Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") == "github-hosted"
                    && Environment.GetEnvironmentVariable("RUNNER_OS") == "Windows",
                    "The UI fixture requires a hosted Windows runner.");
                if (Environment.GetEnvironmentVariable("RDPSYNC_TEST_WINDOWS_ONLY") == "1")
                {
                    report["stage"] = "per-device-sizes";
                    await WaitUiSettledAsync(300);
                    var profile = new ScrcpyProfile
                    {
                        Id = Guid.NewGuid().ToString("D"), Name = "Test A",
                        ConnectionMode = ScrcpyConnectionMode.Tcp, AdbHost = "127.0.0.1", AdbPort = 5555
                    };
                    foreach (var recent in new[] { false, true })
                    {
                        using var tray = IoC.Get<TaskTrayService>().BuildMenu(recent);
                        Ensure(tray.Items.Count == 2 &&
                            tray.Items[0] is System.Windows.Forms.ToolStripMenuItem toggle &&
                            toggle.Text == IoC.Translate("Show recently used here") && toggle.Checked == recent &&
                            tray.Items[1].Text == IoC.Translate("Exit"), "Unexpected tray commands.");
                    }
                    using (var tray = IoC.Get<TaskTrayService>().BuildMenu(true))
                    {
                        var opened = "";
                        var stamp = new DateTime(2025, 1, 1);
                        var sessions = new[]
                        {
                            new RecentSession("Desktop", stamp, () => opened = "RDP"),
                            new RecentSession("SSH · A&B", stamp.AddMinutes(2), () => opened = "SSH"),
                            new RecentSession("SCRCPY · Phone", stamp.AddMinutes(1), () => opened = "Phone")
                        };
                        TaskTrayService.PopulateRecent(tray, sessions);
                        Ensure(tray.Items.Count == 6 && tray.Items[0].Text == "SSH · A&&B" &&
                            tray.Items[1].Text == "SCRCPY · Phone" && tray.Items[2].Text == "Desktop" &&
                            tray.Items[3] is System.Windows.Forms.ToolStripSeparator, "Recent sessions out of order.");
                        tray.Items[1].PerformClick();
                        Ensure(opened == "Phone", "Wrong recent shortcut action.");
                        TaskTrayService.PopulateRecent(tray, Array.Empty<RecentSession>());
                        Ensure(tray.Items.Count == 2 && tray.Items[1].Text == IoC.Translate("Exit"),
                            "Deleted items or a dangling separator remained in tray.");
                    }
                    report["minimalTray"] = true;
                    await VerifySessionWindowsAsync(profile,
                        profile with { Id = Guid.NewGuid().ToString("D"), Name = "Test B" }, fullReportDir, report);
                    report["perDeviceWindowSizes"] = true;
                    report["ok"] = true;
                    File.WriteAllText(Path.Combine(fullReportDir, "windows-report.json"), report.ToString(), Encoding.UTF8);
                    App.Close(0);
                    return;
                }
                Ensure(Guid.TryParseExact(Environment.GetEnvironmentVariable("RDPSYNC_TEST_RDP_PASSWORD"), "N", out _),
                    "A disposable Windows desktop fixture is required.");
                webDavServer.Start();

                // Seed WebDAV server with authentic Android RdpSync profiles payload
                var androidSeed = new JObject
                {
                    ["schema"] = 1,
                    ["app"] = "RdpSync",
                    ["updatedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    ["devices"] = new JArray
                    {
                        new JObject
                        {
                            ["id"] = 1,
                            ["name"] = "Ubuntu GNOME Workstation",
                            ["host"] = "10.20.0.15",
                            ["port"] = 3389,
                            ["username"] = "devuser",
                            ["domain"] = "",
                            ["rdpServerName"] = "",
                            ["width"] = 1920,
                            ["height"] = 1080,
                            ["sortOrder"] = 0
                        },
                        new JObject
                        {
                            ["id"] = 2,
                            ["name"] = "Cloud Edge Node",
                            ["host"] = "sg-edge.internal",
                            ["port"] = 3390,
                            ["username"] = "admin",
                            ["domain"] = "CORP",
                            ["rdpServerName"] = "",
                            ["width"] = 2560,
                            ["height"] = 1440,
                            ["sortOrder"] = 1
                        },
                        new JObject
                        {
                            ["id"] = 3,
                            ["name"] = "Windows Build Box",
                            ["host"] = "10.20.0.88",
                            ["port"] = 3389,
                            ["username"] = "builder",
                            ["domain"] = "",
                            ["rdpServerName"] = "",
                            ["width"] = 1920,
                            ["height"] = 1080,
                            ["sortOrder"] = 2
                        }
                    }
                };
                webDavServer.SeedFile("/dav/rdpsync/rdpsync_profiles.json", androidSeed.ToString(Formatting.Indented));

                await WaitUiSettledAsync(900);

                var mvm = IoC.Get<MainWindowViewModel>();
                var listVm = IoC.Get<ServerListPageViewModel>();
                var mainWin = mvm.View as MainWindowView
                    ?? throw new InvalidOperationException("MainWindowView was not instantiated.");

                mainWin.Width = 1160;
                mainWin.Height = 740;
                mainWin.WindowState = WindowState.Normal;
                await WaitUiSettledAsync(500);

                // Step 1: Verify Empty State in Dark Mode
                Ensure(mvm.IsDarkTheme, "Default theme must be Dark.");
                Ensure(listVm.IsEmptyState, "Initial launch must present clean Empty State.");
                CaptureWindowPng(mainWin, Path.Combine(fullReportDir, "00-empty-state-dark.png"));
                steps.Add(new JObject { ["step"] = "00-empty-state-dark", ["ok"] = true, ["width"] = mainWin.ActualWidth, ["height"] = mainWin.ActualHeight });

                // Step 2: Open WebDAV Settings Dialog, Test Live Connection (PROPFIND + MKCOL + PUT/GET/DELETE), Capture & Save DPAPI Config
                mvm.OpenWebDavDialog();
                mvm.WebDavEditUrl = webDavServer.BaseUrl + "dav/rdpsync/";
                mvm.WebDavEditUserName = "devuser";
                mvm.WebDavEditPassword = testLogin;
                await WaitUiSettledAsync(250);

                bool testOk = await mvm.TestWebDavSettingsAsync(mvm.WebDavEditUrl, mvm.WebDavEditUserName, mvm.WebDavEditPassword);
                Ensure(testOk && !mvm.IsWebDavDialogError, $"Live WebDAV connection test failed: {mvm.WebDavDialogMessage}");
                await WaitUiSettledAsync(350);
                CaptureWindowPng(mainWin, Path.Combine(fullReportDir, "01-webdav-dialog-dark.png"));

                string testMessage = mvm.WebDavDialogMessage;
                mvm.SaveWebDavSettings();
                Ensure(!mvm.IsWebDavDialogOpen && mvm.WebDavEditPassword.Length == 0, "Saving must clear the draft.");
                mvm.OpenWebDavDialog();
                Ensure(mainWin.WebDavPasswordBox.Password == testLogin, "Restore WebDAV password for original destination.");
                mvm.WebDavEditIncludePasswords = true;
                mvm.WebDavEditUrl = "https://example.invalid/changed/";
                Ensure(!mvm.WebDavEditIncludePasswords && mvm.WebDavEditPassword.Length == 0 && mainWin.WebDavPasswordBox.Password.Length == 0,
                    "Changing the server must reset both credentials and export consent.");
                mvm.WebDavEditPassword = testLogin;
                mvm.WebDavEditIncludePasswords = true;
                mvm.WebDavEditUserName = "another-user";
                Ensure(!mvm.WebDavEditIncludePasswords && mainWin.WebDavPasswordBox.Password.Length == 0,
                    "Changing the account must reset both credentials and export consent.");
                mvm.WebDavEditIncludePasswords = true;
                mvm.IsWebDavDialogOpen = false;
                mvm.OpenWebDavDialog();
                Ensure(!mvm.WebDavEditIncludePasswords && mvm.WebDavEditPassword == testLogin && mvm.WebDavEditUserName == "devuser",
                    "Cancelled settings must never update saved credentials or password export.");
                mvm.IsWebDavDialogOpen = false;
                var profileDiskJson = File.ReadAllText(AppPathHelper.Instance.ProfileJsonPath, Encoding.UTF8);
                Ensure(profileDiskJson.Contains("DPAPI:v1:", StringComparison.Ordinal), "WebDAV password must be DPAPI encrypted on disk.");
                Ensure(!profileDiskJson.Contains(testLogin, StringComparison.Ordinal), "Plaintext WebDAV password must NEVER appear on disk.");
                steps.Add(new JObject { ["step"] = "01-webdav-dialog-and-dpapi", ["ok"] = true, ["testMessage"] = testMessage, ["destinationResetAndCancel"] = true });

                // Step 3: Add 1 Local RDP Server pointing to Live X.224 Listener + Execute Bidirectional WebDAV Merge
                var localSource = IoC.Get<DataSourceService>().LocalDataSource!;
                var localRdp = new RDP
                {
                    DisplayName = "Local Windows VM (Live Test)",
                    Address = "127.0.0.1",
                    Port = rdpFixturePort.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    UserName = "devuser",
                    Password = Environment.GetEnvironmentVariable("RDPSYNC_TEST_RDP_PASSWORD")
                        ?? throw new InvalidOperationException("Missing desktop fixture."),
                    RdpWindowResizeMode = ERdpWindowResizeMode.AutoResize,
                    RdpFullScreenFlag = ERdpFullScreenFlag.Disable,
                    Tags = new List<string> { "local", "win11" },
                    DataSource = localSource
                };
                var addRes = IoC.Get<GlobalData>().AddServer(localRdp, localSource);
                Ensure(addRes.IsSuccess, $"Failed to insert local RDP server into SQLite: {addRes.ErrorInfo}");

                var mergeResult = await mvm.RunWebDavSyncAsync(SyncDirection.Merge);
                Ensure(mergeResult != null && mergeResult.TotalCount == 4, $"Expected 4 merged devices, got {mergeResult?.TotalCount}");
                await WaitUiSettledAsync(600);

                Ensure(listVm.RealServerCount == 4, $"Expected 4 rendered server cards, got {listVm.RealServerCount}");
                CaptureWindowPng(mainWin, Path.Combine(fullReportDir, "02-home-cards-dark.png"));
                steps.Add(new JObject
                {
                    ["step"] = "02-home-cards-dark",
                    ["ok"] = true,
                    ["mergedCount"] = listVm.RealServerCount,
                    ["syncBanner"] = mvm.SyncBannerText
                });

                // Step 4: Activate Reorder Mode, Capture UI, Pin "Windows Build Box" to Top & Move Card, Upload to WebDAV & Verify sortOrder
                mvm.CmdToggleReorderMode.Execute();
                await WaitUiSettledAsync(350);
                Ensure(listVm.IsReorderMode && mvm.IsReorderMode, "Reorder mode did not activate.");
                CaptureWindowPng(mainWin, Path.Combine(fullReportDir, "03-reorder-mode-dark.png"));

                var buildBoxVm = listVm.GetOrderedRealServers().First(x => x.DisplayName == "Windows Build Box");
                listVm.PinServerTop(buildBoxVm);
                var ubuntuVm = listVm.GetOrderedRealServers().First(x => x.DisplayName == "Ubuntu GNOME Workstation");
                listVm.MoveServer(ubuntuVm, 1);
                await WaitUiSettledAsync(350);

                var orderedNames = listVm.GetOrderedRealServers().Select(x => x.DisplayName).ToList();
                Ensure(orderedNames[0] == "Windows Build Box", $"PinServerTop failed, top was {orderedNames[0]}");

                mvm.CmdToggleReorderMode.Execute();
                var uploadRes = await mvm.RunWebDavSyncAsync(SyncDirection.Upload);
                Ensure(uploadRes != null && uploadRes.TotalCount == 4, "WebDAV upload after reorder failed.");

                var uploadedCloudJson = webDavServer.ReadFile("/dav/rdpsync/rdpsync_profiles.json");
                var uploadedDevices = WebDavSyncService.ParseDevicesArray(uploadedCloudJson);
                Ensure(uploadedDevices[0]?["name"]?.Value<string>() == "Windows Build Box", "Cloud sortOrder[0] did not match reordered top card.");
                Ensure(uploadedDevices[0]?["sortOrder"]?.Value<int>() == 0, "Cloud sortOrder[0] must equal 0.");
                Ensure(uploadedDevices[3]?["sortOrder"]?.Value<int>() == 3, "Cloud sortOrder[3] must equal 3.");
                steps.Add(new JObject
                {
                    ["step"] = "03-custom-reorder-and-webdav-sync",
                    ["ok"] = true,
                    ["orderedCards"] = new JArray(orderedNames)
                });

                // Step 5: Toggle to RdpSync Light Theme & Capture Screenshot
                mvm.CmdToggleTheme.Execute();
                await WaitUiSettledAsync(450);
                Ensure(!mvm.IsDarkTheme, "Theme failed to switch to Light.");
                CaptureWindowPng(mainWin, Path.Combine(fullReportDir, "04-home-cards-light.png"));
                steps.Add(new JObject { ["step"] = "04-home-cards-light", ["ok"] = true });

                // Switch back to Dark Theme before opening RDP TabWindow
                mvm.CmdToggleTheme.Execute();
                await WaitUiSettledAsync(300);

                // The peer validates the unmodified connection request before accepting TLS and CredSSP.
                var liveTargetVm = listVm.GetOrderedRealServers().First(x => x.DisplayName == "Local Windows VM (Live Test)");
                liveTargetVm.CmdConnServer?.Execute();

                report["stage"] = "rdp-open-tab";
                TabWindowView? tabWin = null;
                AxMsRdpClient09Host? rdpHost = null;
                for (int attempt = 0; attempt < 80 && rdpHost == null; attempt++)
                {
                    await WaitUiSettledAsync(150);
                    tabWin = Application.Current.Windows.OfType<TabWindowView>().FirstOrDefault();
                    rdpHost = tabWin?.GetViewModel().SelectedItem?.Content as AxMsRdpClient09Host;
                }
                if (tabWin == null || rdpHost?.ProtocolServer is not RDP activeRdp ||
                    activeRdp.Address != "127.0.0.1" || activeRdp.GetPort() != rdpFixturePort)
                    throw new InvalidOperationException("Expected the loopback ActiveX tab.");
                steps.Add(new JObject
                {
                    ["step"] = "05-live-rdp-tab",
                    ["ok"] = true,
                    ["expectedLoopbackTarget"] = true,
                    ["webDavRequestsHandled"] = webDavServer.RequestCount
                });
                bool wasTopmost = tabWin.Topmost;
                tabWin.Topmost = true;
                tabWin.Activate();
                try
                {
                    await RdpDesktopAcceptance.VerifyAsync(rdpHost, report, cts.Token);
                    await RdpDesktopAcceptance.CaptureTabAsync(tabWin, rdpHost,
                        Path.Combine(fullReportDir, "05-rdp-tabwindow-live.png"), report, cts.Token);
                }
                finally
                {
                    tabWin.Topmost = wasTopmost;
                }
                steps.Add(new JObject
                {
                    ["step"] = "05b-authenticated-rdp-pixels-and-input",
                    ["ok"] = true,
                    ["syntheticDesktop"] = true,
                    ["matchingFrames"] = 2
                });

                report["stage"] = "ssh-profiles";
                Ensure(mainWin.BtnFilterSsh.IsVisible && mainWin.BtnFilterSsh.IsEnabled,
                    "SSH profiles must be reachable from the home toolbar.");
                var catalog = Path.Combine(Path.GetTempPath(), "rdpsync-acceptance-" + Guid.NewGuid().ToString("N"));
                var profiles = new SshProfilesWindow(() => new WebDavConfig(), catalog);
                try
                {
                    profiles.Show();
                    await WaitUiSettledAsync(300);
                    Ensure(profiles.SyncButton.IsVisible && profiles.SyncButton.IsEnabled &&
                        profiles.SyncMode.Items.Count == 3 && profiles.IncludePasswords.IsVisible &&
                        profiles.IncludePasswords.IsChecked != true && !profiles.CopyButton.IsVisible &&
                        !profiles.ScopeLabel.Text.Contains("://"), "Local hosts must sync directly from a compact toolbar.");
                    profiles.HostName.Text = "Loopback 终端";
                    profiles.Address.Text = "shell.invalid";
                    profiles.Username.Text = "fixture";
                    profiles.Tags.Text = "local, test";
                    var temporaryPassword = Guid.NewGuid().ToString("D");
                    profiles.LoginPassword.Password = temporaryPassword;
                    profiles.SaveCurrent();
                    var localSsh = SshProfileSyncCoordinator.LocalOnly(catalog);
                    var savedRow = localSsh.ReadLocalMetadata().Single();
                    var savedLogin = new SshDeviceCredentials(catalog, localSsh.Scope, savedRow);
                    using (var unlocked = savedLogin.ReadForTransfer(savedLogin.Capture()!, null))
                        Ensure(unlocked.Password == temporaryPassword && profiles.LoginPassword.Password.Length == 0,
                            "Saving a password must persist it separately and clear the editor.");
                    Ensure(profiles.Hosts.Items.Count == 1 && profiles.TerminalButton.IsEnabled &&
                        profiles.SftpButton.IsEnabled && profiles.Address.IsReadOnly,
                        "SSH profile creation must enable the native actions and freeze the identity.");
                    void CheckEditorActions()
                    {
                        var viewport = (FrameworkElement)profiles.Content;
                        var actions = profiles.EditorActions;
                        var bounds = actions.TransformToAncestor(viewport).TransformBounds(new Rect(actions.RenderSize));
                        Ensure(actions.IsVisible && profiles.LocalActions.IsVisible && bounds.Height > 0 &&
                            bounds.Left >= -1 && bounds.Top >= -1 && bounds.Right <= viewport.ActualWidth + 1 &&
                            bounds.Bottom <= viewport.ActualHeight + 1 && profiles.EditorFields.ViewportHeight > 0,
                            "SSH actions must stay visible below the scrollable fields.");
                    }
                    await WaitUiSettledAsync(150);
                    CheckEditorActions();
                    CaptureWindowPng(profiles, Path.Combine(fullReportDir, "07-ssh-profile-editor.png"));
                    profiles.Width = profiles.MinWidth;
                    profiles.Height = profiles.MinHeight;
                    await WaitUiSettledAsync(150);
                    CheckEditorActions();
                    profiles.HostName.Text = "Uncommitted draft";
                    Ensure(!profiles.SyncButton.IsEnabled && !profiles.IncludePasswords.IsEnabled &&
                        !profiles.Search.IsEnabled && !profiles.Hosts.IsEnabled && !profiles.ScopeButton.IsEnabled &&
                        profiles.DiscardButton.IsVisible, "A draft must not be lost on navigation or sync.");
                    profiles.DiscardChanges();
                    Ensure(profiles.HostName.Text == "Loopback 终端" && profiles.Search.IsEnabled &&
                        profiles.Hosts.IsEnabled && profiles.ScopeButton.IsEnabled,
                        "Discard must restore the saved record and enable navigation.");
                    profiles.Search.Text = "no results";
                    Ensure(profiles.Hosts.Items.Count == 0, "SSH filter must remove non-matches.");
                    profiles.Search.Text = "test";
                    Ensure(profiles.Hosts.Items.Count == 1, "SSH tag search must restore the fixture.");
                    steps.Add(new JObject { ["step"] = "07-ssh-profile-editor", ["ok"] = true,
                        ["actionsFitDefaultAndMinimumSize"] = true });
                }
                finally
                {
                    profiles.DiscardChanges();
                    profiles.Close();
                    if (Directory.Exists(catalog)) Directory.Delete(catalog, recursive: true);
                }
                report["stage"] = "offline-terminal";
                using (var renderer = new WebView2SshTerminalRenderer())
                {
                    var terminal = new Window
                    {
                        Title = "RdpSync terminal acceptance", Width = 820, Height = 520,
                        ShowInTaskbar = false, Content = renderer.View
                    };
                    try
                    {
                        terminal.Show();
                        await WaitUiSettledAsync(300);
                        await renderer.InitializeAsync(cts.Token);
                        // The JS bridge only acknowledges an output frame inside xterm.write's callback.
                        await renderer.RenderBytesAsync(Encoding.UTF8.GetBytes("\u001b[32mRDPsync 终端\u001b[0m\r\n"), cts.Token);
                        await renderer.RenderBytesAsync(Encoding.UTF8.GetBytes("offline renderer ready\r\n"), cts.Token);
                        steps.Add(new JObject { ["step"] = "06-offline-terminal", ["ok"] = true,
                            ["acknowledgedFrames"] = 2, ["columns"] = renderer.Columns, ["rows"] = renderer.Rows });
                        if (Environment.GetEnvironmentVariable("RDPSYNC_FIXTURE_PORT") != null)
                        {
                            report["stage"] = "live-ssh-terminal";
                            steps.Add(await SshDesktopAcceptance.RunAsync(terminal, renderer,
                                (dialog, changed) => CaptureWindowPng(dialog, Path.Combine(fullReportDir,
                                    changed ? "09-ssh-key-change.png" : "08-ssh-first-use.png")), cts.Token));
                        }
                    }
                    finally { terminal.Close(); }
                }
                // Wave 2B: SSH cards (Dark/Light), Unified Device Modal (Dark/Light), Dynamic Protocol Tab Add/Delete, Dual-Theme SFTP Explorer, Settings Page
                report["stage"] = "wave2b-ui-acceptance";
                mainWin.Activate();
                if (!mvm.IsDarkTheme) { mvm.CmdToggleTheme.Execute(); await WaitUiSettledAsync(300); }

                // Seed 3 SSH hosts for 3-column card layout verification
                var sshStore = SshProfileSyncCoordinator.LocalOnly(SshSessionWindows.Root);
                var prevSsh = sshStore.ReadLocalMetadata();
                var seededSsh = new[]
                {
                    new SshProfileWire(Guid.NewGuid().ToString("D"), "SG Production Gateway", "10.20.1.10", 22, "root", "prod", new[] { "sg" }, "terminal", "teal", 0),
                    new SshProfileWire(Guid.NewGuid().ToString("D"), "JP Backup Relay Node", "10.20.2.20", 2222, "ops", "backup", new[] { "jp" }, "terminal", "teal", 1),
                    new SshProfileWire(Guid.NewGuid().ToString("D"), "HK Edge Ingress", "hk-edge.internal", 22, "admin", "edge", new[] { "hk" }, "terminal", "teal", 2)
                };
                sshStore.ReplaceLocalMetadata(seededSsh, prevSsh);
                mvm.RefreshSshHosts();
                mvm.SelectedProtocolTab = "SSH";
                await WaitUiSettledAsync(400);
                Ensure(mvm.FilteredSshHosts.Count == 3, $"Expected 3 SSH cards, got {mvm.FilteredSshHosts.Count}");
                CaptureWindowPng(mainWin, Path.Combine(fullReportDir, "10-home-ssh-cards-dark.png"));

                report["stage"] = "ssh-home-reorder";
                steps.Add(await VerifySshOrderAsync(mainWin, listVm, seededSsh, fullReportDir));
                report["stage"] = "vnc-home";
                steps.Add(await VerifyVncCardsAsync(mainWin, webDavServer, seededSsh[0], fullReportDir));
                report["stage"] = "wave2b-ui-acceptance";

                mvm.CmdToggleTheme.Execute();
                await WaitUiSettledAsync(400);
                Ensure(!mvm.IsDarkTheme, "Expected Light theme for 11-home-ssh-cards-light.");
                CaptureWindowPng(mainWin, Path.Combine(fullReportDir, "11-home-ssh-cards-light.png"));

                // Unified Device Modal Dark & Light
                mvm.CmdToggleTheme.Execute();
                await WaitUiSettledAsync(350);
                mvm.OpenUnifiedDeviceDialog(null, "RDP");
                await WaitUiSettledAsync(350);
                Ensure(mvm.IsSshDialogOpen && mvm.EditorViewModel == null, "Unified modal must open without legacy ServerEditorPageView.");
                CaptureWindowPng(mainWin, Path.Combine(fullReportDir, "12-device-modal-dark.png"));

                mvm.CmdToggleTheme.Execute();
                await WaitUiSettledAsync(350);
                CaptureWindowPng(mainWin, Path.Combine(fullReportDir, "13-device-modal-light.png"));
                mvm.IsSshDialogOpen = false;
                mvm.CmdToggleTheme.Execute();
                await WaitUiSettledAsync(300);

                // Verify editing existing RDP routes to Unified Modal (never ServerEditorPageView)
                GlobalEventHelper.OnRequestGoToServerEditPage?.Invoke(localRdp, false);
                await WaitUiSettledAsync(250);
                Ensure(mvm.IsSshDialogOpen && mvm.IsEditExisting && mvm.EditorViewModel == null, "Editing RDP must open unified modal.");
                mvm.IsSshDialogOpen = false;
                await WaitUiSettledAsync(200);

                // Dynamic Protocol Tab Add -> Verify -> Capture -> Delete Last -> Verify Auto-Removal & Fallback to RDP
                var sftpCard = new SFTP
                {
                    DisplayName = "SG Asset Vault (SFTP)",
                    Address = "10.20.1.30",
                    Port = "22",
                    UserName = "deploy",
                    DataSource = localSource
                };
                var addSftp = IoC.Get<GlobalData>().AddServer(sftpCard, localSource);
                Ensure(addSftp.IsSuccess, "Failed to add SFTP card.");
                mvm.RebuildExtraProtocolTabs();
                mvm.SelectedProtocolTab = "SFTP";
                await WaitUiSettledAsync(400);
                Ensure(mvm.ExtraProtocolTabs.Any(t => string.Equals(t.Protocol, "SFTP", StringComparison.OrdinalIgnoreCase) && t.Count == 1),
                    "Dynamic SFTP tab did not appear after adding SFTP device.");
                CaptureWindowPng(mainWin, Path.Combine(fullReportDir, "14-dynamic-protocol-tab-dark.png"));

                var delSftp = IoC.Get<GlobalData>().DeleteServer(new[] { sftpCard });
                Ensure(delSftp.IsSuccess, "Failed to delete SFTP card.");
                await WaitUiSettledAsync(400);
                Ensure(!mvm.ExtraProtocolTabs.Any(t => string.Equals(t.Protocol, "SFTP", StringComparison.OrdinalIgnoreCase)),
                    "Dynamic SFTP tab must disappear immediately after deleting its last device.");
                Ensure(string.Equals(mvm.SelectedProtocolTab, "RDP", StringComparison.OrdinalIgnoreCase),
                    $"Expected auto-fallback to RDP tab, got {mvm.SelectedProtocolTab}");

                // Dual-Theme SFTP Explorer (Dark & Light)
                var sftpWin = SshSftpExplorer.CreatePreviewWindow("SFTP  ·  root @ sg-prod.internal:22", "/srv/rdpsync");
                try
                {
                    sftpWin.Show();
                    await WaitUiSettledAsync(400);
                    CaptureWindowPng(sftpWin, Path.Combine(fullReportDir, "15-sftp-explorer-dark.png"));
                    mvm.CmdToggleTheme.Execute();
                    await WaitUiSettledAsync(400);
                    CaptureWindowPng(sftpWin, Path.Combine(fullReportDir, "16-sftp-explorer-light.png"));
                }
                finally
                {
                    sftpWin.Close();
                    if (!mvm.IsDarkTheme) { mvm.CmdToggleTheme.Execute(); await WaitUiSettledAsync(300); }
                }

                // Settings Page Dark
                mvm.ShowSetting = true;
                await WaitUiSettledAsync(400);
                CaptureWindowPng(mainWin, Path.Combine(fullReportDir, "17-settings-page-dark.png"));
                mvm.ShowSetting = false;
                await WaitUiSettledAsync(200);
                steps.Add(new JObject { ["step"] = "10-17-wave2b-ui-acceptance", ["ok"] = true, ["dynamicTabCleanup"] = true, ["unifiedEditModal"] = true });

                // 18 & 19: RDP Unified Modal with Expanded Sharing/Display Options (Dark & Light)
                mvm.OpenUnifiedDeviceDialog(null, "RDP");
                mvm.SshEditName = "Prod-WinServer-01";
                mvm.SshEditHost = "192.168.10.25";
                mvm.SshEditPort = "3389";
                mvm.SshEditUsername = "Administrator";
                mvm.RdpOptEnableClipboard = true;
                mvm.RdpOptEnableDiskDrives = true;
                mvm.RdpOptDomain = "CORP";
                mvm.IsDeviceAdvancedExpanded = true;
                await WaitUiSettledAsync(350);
                CaptureWindowPng(mainWin, Path.Combine(fullReportDir, "18-rdp-modal-options-dark.png"));

                if (mvm.IsDarkTheme) { mvm.CmdToggleTheme.Execute(); await WaitUiSettledAsync(350); }
                CaptureWindowPng(mainWin, Path.Combine(fullReportDir, "19-rdp-modal-options-light.png"));
                mvm.IsSshDialogOpen = false;
                if (!mvm.IsDarkTheme) { mvm.CmdToggleTheme.Execute(); await WaitUiSettledAsync(300); }

                // 20: Fullscreen Floating Orb & 4-Item Menu (Dark) + live orb lifecycle verification
                var orbHostWin = new Window
                {
                    Title = "RdpSync Fullscreen Preview",
                    Width = 1040,
                    Height = 640,
                    WindowStyle = WindowStyle.None,
                    WindowStartupLocation = WindowStartupLocation.CenterScreen,
                    Content = _1RM.View.Host.FullscreenFloatingOrbWindow.BuildPreviewCanvas()
                };
                orbHostWin.Show();
                var liveOrb = new _1RM.View.Host.FullscreenFloatingOrbWindow(
                    orbHostWin, () => { }, () => { }, () => { }, () => { });
                try
                {
                    liveOrb.AttachAndShow();
                    await WaitUiSettledAsync(300);
                    CaptureWindowPng(orbHostWin, Path.Combine(fullReportDir, "20-fullscreen-orb-menu-dark.png"));
                }
                finally
                {
                    liveOrb.DetachAndClose();
                    orbHostWin.Close();
                }

                // 21: SSH Terminal Dark Top Toolbar (SFTP / Copy / Paste / Clear / A- / A+ / Fullscreen)
                var sshToolbarWin = new Window
                {
                    Title = "SSH · root @ 10.0.0.12:22",
                    Width = 960,
                    Height = 580,
                    WindowStartupLocation = WindowStartupLocation.CenterScreen
                };
                sshToolbarWin.SetResourceReference(System.Windows.Controls.Control.BackgroundProperty, "RsBackgroundBrush");
                var termRenderer = new _1RM.View.Host.ProtocolHosts.WebView2SshTerminalRenderer("SSH TERMINAL");
                termRenderer.OnOpenSftp = () => { };
                termRenderer.OnToggleFullscreen = () => { };
                termRenderer.ShowStatus("已连接 · root@10.0.0.12:22");
                sshToolbarWin.Content = termRenderer.View;
                sshToolbarWin.Show();
                try
                {
                    await WaitUiSettledAsync(350);
                    CaptureWindowPng(sshToolbarWin, Path.Combine(fullReportDir, "21-ssh-terminal-toolbar-dark.png"));
                }
                finally
                {
                    termRenderer.Dispose();
                    sshToolbarWin.Close();
                }

                steps.Add(new JObject { ["step"] = "18-21-wave4a-windows-full-experience", ["ok"] = true });

                // Wave 3B: Scrcpy Remote Phone Cards (Dark/Light), Edit Modal, Live Session Host, File Explorer, Fullscreen Orb
                report["stage"] = "wave3b-scrcpy-ui-acceptance";
                if (!mvm.IsDarkTheme) { mvm.CmdToggleTheme.Execute(); await WaitUiSettledAsync(300); }

                var seededScrcpy = new[]
                {
                    new ScrcpyProfile
                    {
                        Id = "11111111-2222-3333-4444-555555555551",
                        Name = "SG Cloud Android (Redroid 13)",
                        Group = "云手机",
                        SortOrder = 0,
                        ConnectionMode = ScrcpyConnectionMode.SshTunnel,
                        LinkedSshProfileId = seededSsh[0].Id,
                        AdbHost = "127.0.0.1",
                        AdbPort = 5555,
                        RemoteAdbHost = "127.0.0.1",
                        RemoteAdbPort = 5555,
                        QualityPreset = ScrcpyQualityPreset.Auto,
                        VideoCodec = ScrcpyVideoCodec.H264,
                        MaxSize = 1920,
                        MaxFps = 60,
                        VideoBitRate = 8_000_000,
                        AudioEnabled = true,
                        TurnScreenOff = true,
                    },
                    new ScrcpyProfile
                    {
                        Id = "11111111-2222-3333-4444-555555555552",
                        Name = "Pixel 9 Pro · 局域网无线",
                        Group = "主力机",
                        SortOrder = 1,
                        ConnectionMode = ScrcpyConnectionMode.Tcp,
                        AdbHost = "192.168.10.88",
                        AdbPort = 5555,
                        RemoteAdbHost = "192.168.10.88",
                        RemoteAdbPort = 5555,
                        QualityPreset = ScrcpyQualityPreset.Original,
                        VideoCodec = ScrcpyVideoCodec.H265,
                        MaxSize = 0,
                        MaxFps = 60,
                        VideoBitRate = 16_000_000,
                        NewDisplayEnabled = true,
                        NewDisplaySpec = "1920x1080/320",
                        AudioEnabled = true,
                    },
                    new ScrcpyProfile
                    {
                        Id = "11111111-2222-3333-4444-555555555553",
                        Name = "Galaxy S24 Ultra · USB",
                        Group = "测试机",
                        SortOrder = 2,
                        ConnectionMode = ScrcpyConnectionMode.Usb,
                        UsbSerial = "R3CX40ABCD",
                        AdbHost = "127.0.0.1",
                        AdbPort = 5555,
                        QualityPreset = ScrcpyQualityPreset.Fast720p,
                        MaxSize = 1280,
                        MaxFps = 60,
                        VideoBitRate = 4_000_000,
                        AudioEnabled = false,
                    }
                };
                // Exercise the real tab menu with a stale adapter. Work only in
                // this disposable runner's phone store, using synthetic metadata.
                var phoneStore = ScrcpySessionLauncher.ProfilesStore;
                var phoneBefore = seededScrcpy[0] with { Id = Guid.NewGuid().ToString("D") };
                var editedHost = new ScrcpyTabHost(phoneBefore, previewMode: true, profiles: phoneStore);
                var phoneTab = editedHost.ProtocolServer;
                try
                {
                    phoneStore.Upsert(phoneBefore with { Name = "Synced before edit" });
                    var edit = phoneTab.GetActions(forTabHeader: true)
                        .Single(a => a.ActionName == IoC.Translate("Edit"));
                    foreach (var save in new[] { true, false })
                    {
                        string? shownName = null;
                        _ = mainWin.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
                        {
                            var dialog = Application.Current.Windows.OfType<ScrcpyEditWindow>().SingleOrDefault();
                            if (dialog == null) return;
                            shownName = dialog.TxtName.Text;
                            Ensure(dialog.ChkClipboard.IsChecked == (save ? phoneBefore.ClipboardAutosync : !phoneBefore.ClipboardAutosync),
                                "Editor must load the saved phone clipboard preference.");
                            dialog.ChkClipboard.IsChecked = save ? !phoneBefore.ClipboardAutosync : phoneBefore.ClipboardAutosync;
                            dialog.TxtName.Text = save ? "Saved via tab" : "Discarded via tab";
                            if (save) dialog.BtnSave.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                            if (dialog.IsVisible) dialog.Close();
                        }));
                        edit.Run();
                        Ensure(shownName == (save ? "Synced before edit" : "Saved via tab"),
                            "Phone tab must open the latest saved profile.");
                        var after = phoneStore.LoadAll().Single(p => p.Id == phoneBefore.Id);
                        Ensure(after.Name == "Saved via tab" && after.ClipboardAutosync != phoneBefore.ClipboardAutosync && after.LinkedSshProfileId == phoneBefore.LinkedSshProfileId,
                            "Tab edit must persist once, retain the SSH link and respect Cancel.");
                    }
                    Ensure(editedHost.Profile.Name == phoneBefore.Name, "Editing must not mutate the current transport.");
                    editedHost.ReloadSavedProfile();
                    Ensure(editedHost.Profile.Name == "Saved via tab" && editedHost.Profile.ClipboardAutosync != phoneBefore.ClipboardAutosync && phoneTab.DisplayName == "Saved via tab",
                        "Reconnecting must load the latest profile into the same tab.");
                    phoneStore.Delete(phoneBefore.Id);
                    Ensure(phoneStore.Find(phoneBefore.Id) == null, "Deleted phone must not resolve from stale tab metadata.");
                    steps.Add(new JObject { ["step"] = "phone-tab-edit", ["ok"] = true, ["saveAndCancel"] = true });
                }
                finally
                {
                    editedHost.Close();
                    if (phoneStore.Find(phoneBefore.Id) != null) phoneStore.Delete(phoneBefore.Id);
                }

                mvm.SetScrcpyPreviewDevices(seededScrcpy);
                mvm.SelectedProtocolTab = "SCRCPY";
                await WaitUiSettledAsync(400);
                Ensure(mvm.FilteredScrcpyDevices.Count == 3, $"Expected 3 Scrcpy cards, got {mvm.FilteredScrcpyDevices.Count}");
                CaptureWindowPng(mainWin, Path.Combine(fullReportDir, "22-home-scrcpy-cards-dark.png"));

                mvm.CmdToggleTheme.Execute();
                await WaitUiSettledAsync(400);
                Ensure(!mvm.IsDarkTheme, "Expected Light theme for 23-home-scrcpy-cards-light.");
                CaptureWindowPng(mainWin, Path.Combine(fullReportDir, "23-home-scrcpy-cards-light.png"));
                mvm.CmdToggleTheme.Execute();
                await WaitUiSettledAsync(300);

                // 24: Scrcpy Edit Modal (Dark)
                var scrcpyEditWin = new ScrcpyEditWindow(seededScrcpy[0], seededSsh, hasSavedPassword: true)
                {
                    WindowStartupLocation = WindowStartupLocation.CenterScreen,
                    ShowInTaskbar = false,
                };
                try
                {
                    scrcpyEditWin.Show();
                    await WaitUiSettledAsync(400);
                    CaptureWindowPng(scrcpyEditWin, Path.Combine(fullReportDir, "24-scrcpy-edit-modal-dark.png"));
                }
                finally
                {
                    scrcpyEditWin.Close();
                }

                var scrcpyAddWin = new ScrcpyEditWindow(null, seededSsh)
                {
                    WindowStartupLocation = WindowStartupLocation.CenterScreen,
                    ShowInTaskbar = false,
                };
                try
                {
                    scrcpyAddWin.Show();
                    await WaitUiSettledAsync(300);
                    Ensure(scrcpyAddWin.PanelVideoAdvanced.Visibility == Visibility.Collapsed &&
                           scrcpyAddWin.PanelManualSsh.Visibility == Visibility.Collapsed,
                           "New phone should start with a compact SSH selector and collapsed advanced options.");
                    CaptureWindowPng(scrcpyAddWin, Path.Combine(fullReportDir, "24a-scrcpy-add-modal-dark.png"));
                    scrcpyAddWin.CmbLinkedSsh.SelectedIndex = 1;
                    Ensure(scrcpyAddWin.TxtName.Text == seededSsh[0].Name, "Missing suggested name.");
                    scrcpyAddWin.CmbLinkedSsh.SelectedIndex = 2;
                    Ensure(scrcpyAddWin.TxtName.Text == seededSsh[1].Name, "Stale suggested name.");
                    scrcpyAddWin.TxtName.Text = "My phone";
                    scrcpyAddWin.CmbLinkedSsh.SelectedIndex = 3;
                    Ensure(scrcpyAddWin.TxtName.Text == "My phone", "Manually entered name changed.");
                    scrcpyAddWin.CmbDisplayMode.SelectedIndex = 2;
                    Ensure(scrcpyAddWin.PanelDisplaySpec.IsVisible && !scrcpyAddWin.PanelVideoAdvanced.IsVisible,
                           "Custom virtual display must reveal only its dimensions.");
                    scrcpyAddWin.CmbDisplayMode.SelectedIndex = 1;
                    Ensure(!scrcpyAddWin.PanelDisplaySpec.IsVisible, "Fit mode must hide the fixed display size.");
                    scrcpyAddWin.CmbLinkedSsh.SelectedIndex = 0;
                    Ensure(scrcpyAddWin.PanelManualSsh.IsVisible, "Manual SSH must remain accessible.");
                }
                finally
                {
                    scrcpyAddWin.Close();
                }

                // 25: Scrcpy Live Session Host (Obsidian canvas + WriteableBitmap phone frame + auto-hide toolbar + recording pill)
                var scrcpySessionHost = new ScrcpyTabHost(seededScrcpy[0], previewMode: true);
                var scrcpySessionWin = new Window
                {
                    Title = $"远程手机 · {seededScrcpy[0].Name}",
                    Width = 1080,
                    Height = 720,
                    WindowStartupLocation = WindowStartupLocation.CenterScreen,
                    ShowInTaskbar = false,
                    Content = scrcpySessionHost,
                };
                try
                {
                    scrcpySessionWin.Show();
                    scrcpySessionHost.RenderSyntheticPhoneFrameForPreview();
                    scrcpySessionHost.SetToolbarVisibleForPreview(true);
                    scrcpySessionHost.SetRecordingPreview("00:42");
                    await WaitUiSettledAsync(400);
                    CaptureWindowPng(scrcpySessionWin, Path.Combine(fullReportDir, "25-scrcpy-session-live-dark.png"));
                }
                finally
                {
                    scrcpySessionHost.Close();
                    scrcpySessionWin.Close();
                }

                // The hosted peer sends bursty H.264 and checks mouse packets from this exact executable.
                Ensure(int.TryParse(Environment.GetEnvironmentVariable("RDPSYNC_TEST_PHONE_PORT"), out int phonePort)
                       && phonePort > 0 && phonePort <= 65535, "Missing disposable video peer.");
                if (Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted" ||
                    !int.TryParse(Environment.GetEnvironmentVariable("RDPSYNC_FIXTURE_PORT"), out var sshPort) ||
                    !Guid.TryParseExact(phoneLogin, "D", out _) ||
                    Environment.GetEnvironmentVariable("RDPSYNC_FIXTURE_PIN") is not { Length: > 0 } phonePin)
                    throw new InvalidDataException("Missing loopback phone tunnel.");
                var livePhone = seededScrcpy[1] with
                {
                    Name = "Loopback screen",
                    ConnectionMode = ScrcpyConnectionMode.SshTunnel,
                    SshHost = "127.0.0.1",
                    SshPort = sshPort,
                    SshUsername = "phone",
                    AdbHost = "127.0.0.1",
                    AdbPort = phonePort,
                    RemoteAdbHost = "127.0.0.1",
                    RemoteAdbPort = phonePort,
                    QualityPreset = ScrcpyQualityPreset.Auto,
                    VideoCodec = ScrcpyVideoCodec.H264,
                    NewDisplayEnabled = false,
                    NewDisplaySpec = null,
                    ClipboardAutosync = false,
                    AudioEnabled = false,
                    AdaptiveResolution = false,
                };
                steps.Add(await ExercisePhoneAsync(livePhone, fullReportDir, phoneLogin, phonePin));
                phoneLogin = null;

                // 26: Scrcpy Remote File Explorer (Dark)
                using var previewController = new ScrcpySessionController();
                var nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                var fixtureFiles = new IReadOnlyList<AdbDirEntry>[]
                {
                    new[]
                    {
                        new AdbDirEntry("DCIM", 0x41ED, 0, nowUnix),
                        new AdbDirEntry("Download", 0x41ED, 0, nowUnix),
                        new AdbDirEntry("Documents", 0x41ED, 0, nowUnix),
                        new AdbDirEntry("Pictures", 0x41ED, 0, nowUnix),
                        new AdbDirEntry("RdpSync-v1.6.0-release.apk", 0x81A4, 14_820_412, nowUnix - 1800),
                        new AdbDirEntry("scrcpy_session_20261214.mp4", 0x81A4, 42_510_880, nowUnix - 3600),
                        new AdbDirEntry("device-diagnostics.json", 0x81A4, 8_420, nowUnix - 7200),
                    }
                }[0];
                var scrcpyFilesWin = new ScrcpyFileExplorerWindow(
                    previewController,
                    seededScrcpy[0].Name,
                    initialPath: "/sdcard",
                    listOverride: (_, _) => Task.FromResult(fixtureFiles))
                {
                    WindowStartupLocation = WindowStartupLocation.CenterScreen,
                    ShowInTaskbar = false,
                };
                try
                {
                    scrcpyFilesWin.Show();
                    await WaitUiSettledAsync(450);
                    CaptureWindowPng(scrcpyFilesWin, Path.Combine(fullReportDir, "26-scrcpy-file-explorer-dark.png"));
                }
                finally
                {
                    scrcpyFilesWin.Close();
                }

                // 27: Scrcpy Fullscreen Borderless + Curated Floating Orb Menu (Dark)
                var scrcpyFsHost = new ScrcpyTabHost(seededScrcpy[0], previewMode: true);
                scrcpyFsHost.RenderSyntheticPhoneFrameForPreview();
                scrcpyFsHost.SetToolbarVisibleForPreview(false);
                var scrcpyFsWin = new Window
                {
                    Title = "RdpSync Scrcpy Fullscreen Preview",
                    Width = 1040,
                    Height = 640,
                    WindowStyle = WindowStyle.None,
                    WindowStartupLocation = WindowStartupLocation.CenterScreen,
                    ShowInTaskbar = false,
                    Content = _1RM.View.Host.FullscreenFloatingOrbWindow.BuildScrcpyPreviewCanvas(scrcpyFsHost),
                };
                scrcpyFsWin.Show();
                var scrcpyLiveOrb = new _1RM.View.Host.FullscreenFloatingOrbWindow(
                    scrcpyFsWin,
                    onExitFullscreen: () => { },
                    onReconnect: () => { },
                    onSendCtrlAltDel: null,
                    onDisconnectAndClose: () => { },
                    extraActions: new (string, Action)[]
                    {
                        ("电源 / 息屏", () => { }),
                        ("无损 PNG 截图", () => { }),
                        ("远程文件管理", () => { }),
                    });
                try
                {
                    scrcpyLiveOrb.AttachAndShow();
                    await WaitUiSettledAsync(350);
                    CaptureWindowPng(scrcpyFsWin, Path.Combine(fullReportDir, "27-scrcpy-fullscreen-orb-dark.png"));
                }
                finally
                {
                    scrcpyLiveOrb.DetachAndClose();
                    scrcpyFsHost.Close();
                    scrcpyFsWin.Close();
                }

                steps.Add(new JObject { ["step"] = "22-27-wave3b-scrcpy-windows-ui", ["ok"] = true });

                report.Remove("stage");
                report["ok"] = true;
                report["completedAtUtc"] = DateTime.UtcNow.ToString("O");
                File.WriteAllText(Path.Combine(fullReportDir, "ui-acceptance-report.json"), report.ToString(Formatting.Indented), Encoding.UTF8);
                App.Close(0);
            }
            catch (Exception ex)
            {
                report["ok"] = false;
                report["error"] = ex.GetType().Name;
                report["location"] = ex.TargetSite?.Name;
                report["inner"] = ex.GetBaseException().GetType().Name;
                if ((string?)report["stage"] == "per-device-sizes")
                {
                    // This fixture uses synthetic profiles and never opens the network.
                    report["windowFailure"] = ex.GetBaseException().Message;
                    report["methods"] = new JArray(new System.Diagnostics.StackTrace(ex.GetBaseException(), true)
                        .GetFrames().Take(12).Select(f => f.GetMethod()?.DeclaringType?.Name + "." +
                            f.GetMethod()?.Name + "@" + f.GetFileLineNumber()));
                }
                report["completedSteps"] = steps.Count;
                report["completedAtUtc"] = DateTime.UtcNow.ToString("O");
                File.WriteAllText(Path.Combine(fullReportDir, "ui-acceptance-report.json"), report.ToString(Formatting.Indented), Encoding.UTF8);
                App.Close(2);
            }
        }

        private static async Task<JObject> VerifySshOrderAsync(MainWindowView window, ServerListPageViewModel rdp,
            SshProfileWire[] seed, string reportDir)
        {
            var vm = window.Vm;
            var cards = vm.FilteredSshHosts;
            var rdpOrder = rdp.GetOrderedRealServers().Select(r => r.Id).ToArray();
            Button ActionButton(int index, RelayCommand command) => Visuals.FindVisualChilds<Button>(window.SshCards)
                .Single(b => b.IsVisible && b.Command == command && b.CommandParameter == cards[index]);
            async Task Click(Button button)
            {
                Ensure(button.IsVisible && button.IsEnabled, "SSH order button missing or disabled.");
                var peer = new System.Windows.Automation.Peers.ButtonAutomationPeer(button);
                ((System.Windows.Automation.Provider.IInvokeProvider)peer).Invoke();
                await WaitUiSettledAsync(150);
            }
            void CheckOrder(params int[] expected)
            {
                var ids = expected.Select(i => seed[i].Id).ToArray();
                var saved = SshProfileSyncCoordinator.LocalOnly(SshSessionWindows.Root).ReadLocalMetadata();
                Ensure(saved.Select(row => row.Id).SequenceEqual(ids), "SSH order did not persist.");
                Ensure(cards.Select(card => card.Profile.Id).SequenceEqual(ids), "SSH card order differs from disk.");
            }
            await Click(window.BtnToggleReorder);
            Ensure(vm.IsReorderMode && window.ReorderBanner.IsVisible && !rdp.IsReorderMode,
                "SSH sorting must work without enabling RDP sorting.");
            Ensure(!ActionButton(0, vm.CmdMoveSshPrev).IsEnabled && !ActionButton(2, vm.CmdMoveSshNext).IsEnabled,
                "SSH boundary moves must be disabled.");
            Ensure(!Visuals.FindVisualChilds<Button>(window.SshCards).Any(b => b.IsVisible &&
                (b.Command == vm.CmdOpenSshTerminal || b.Command == vm.CmdDeleteSshHost)),
                "SSH actions must be hidden while sorting.");
            CaptureWindowPng(window, Path.Combine(reportDir, "10a-ssh-reorder-dark.png"));
            await Click(ActionButton(2, vm.CmdPinSshTop));
            CheckOrder(2, 0, 1);
            await Click(ActionButton(0, vm.CmdMoveSshNext));
            CheckOrder(0, 2, 1);
            await Click(ActionButton(1, vm.CmdMoveSshPrev));
            CheckOrder(2, 0, 1);

            Border Card(int i) => Visuals.FindVisualChilds<Border>(window.SshCards)
                .Single(b => b.Name == "SshCard" && b.DataContext == cards[i]);
            Ensure(Card(0).AllowDrop && Card(1).AllowDrop, "SSH cards do not accept drops.");
            bool nativeDrag = await TryCardPointerDragAsync(window, Card(0), Card(1));
            if (!nativeDrag) vm.DropSshHost(cards[0], cards[1], false);
            await WaitUiSettledAsync(150);
            CheckOrder(0, 2, 1);
            vm.MainFilterString = "10.20.";
            await WaitUiSettledAsync(350);
            Ensure(cards.Count == 2, "SSH search must show only two fixture hosts.");
            await Click(ActionButton(1, vm.CmdPinSshTop));
            await Click(window.BtnFinishReorder);
            vm.MainFilterString = "";
            await WaitUiSettledAsync(350);
            vm.RefreshSshHosts();
            await WaitUiSettledAsync(100);
            CheckOrder(1, 2, 0);
            Ensure(!vm.IsReorderMode && !Card(0).AllowDrop && ActionButton(0, vm.CmdOpenSshTerminal).IsEnabled,
                "Finish must restore SSH actions.");
            await Click(window.BtnToggleReorder);
            vm.SelectedProtocolTab = "RDP";
            Ensure(!vm.IsReorderMode && rdp.GetOrderedRealServers().Select(r => r.Id).SequenceEqual(rdpOrder),
                "SSH sorting changed the RDP list.");
            vm.SelectedProtocolTab = "SSH";
            Ensure(!vm.IsReorderMode, "Switching tabs must finish sorting.");
            var store = SshProfileSyncCoordinator.LocalOnly(SshSessionWindows.Root);
            store.ReplaceLocalMetadata(seed, store.ReadLocalMetadata());
            vm.RefreshSshHosts();
            return new JObject { ["step"] = "10a-ssh-reorder", ["ok"] = true,
                ["pointerDrag"] = nativeDrag ? "moved" : "drop-handler-only", ["filteredPin"] = true };
        }

        private static async Task<bool> TryCardPointerDragAsync(Window window, Border source, Border target)
        {
            if (!Environment.UserInteractive || Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true")
                return false;
            static System.Drawing.Point Center(Border card)
            {
                var point = card.PointToScreen(new Point(card.ActualWidth / 2, card.ActualHeight / 2));
                return new System.Drawing.Point((int)point.X, (int)point.Y);
            }
            var start = Center(source);
            var end = Center(target);
            var handle = new System.Windows.Interop.WindowInteropHelper(window).Handle;
            var previous = System.Windows.Forms.Cursor.Position;
            if (WindowFromPoint(start) != handle || WindowFromPoint(end) != handle) return false;
            try
            {
                System.Windows.Forms.Cursor.Position = start;
                await WaitUiSettledAsync(100);
                if (System.Windows.Forms.Cursor.Position != start || WindowFromPoint(start) != handle) return false;
                await Task.Run(() =>
                {
                    mouse_event(2, 0, 0, 0, UIntPtr.Zero);
                    try
                    {
                        for (int i = 1; i <= 12; ++i)
                        {
                            Thread.Sleep(35);
                            System.Windows.Forms.Cursor.Position = new System.Drawing.Point(
                                start.X + (end.X - start.X) * i / 12, start.Y + (end.Y - start.Y) * i / 12);
                        }
                        Thread.Sleep(100);
                    }
                    finally { mouse_event(4, 0, 0, 0, UIntPtr.Zero); }
                });
                return true;
            }
            finally { System.Windows.Forms.Cursor.Position = previous; }
        }

        private static void Ensure(bool condition, string message)
        {
            if (!condition)
                throw new InvalidOperationException("UI Self-Test Assertion Failed: " + message);
        }

        [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "SendMessageW")]
        private static extern IntPtr SendSizingMessage(IntPtr handle, int message, IntPtr wParam, IntPtr lParam);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern IntPtr WindowFromPoint(System.Drawing.Point point);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern void mouse_event(uint flags, uint x, uint y, uint data, UIntPtr extra);

        private static Point CheckNativeCaption(TabWindowView win)
        {
            var handle = new System.Windows.Interop.WindowInteropHelper(win).Handle;
            int Hit(Point p)
            {
                var xy = win.PointToScreen(p);
                var packed = ((int)xy.X & 0xffff) | ((int)xy.Y << 16);
                return SendSizingMessage(handle, 0x84, IntPtr.Zero, new IntPtr(packed)).ToInt32(); // WM_NCHITTEST
            }
            var commands = win.CaptionCommands;
            var left = commands.TranslatePoint(new Point(), win).X;
            var right = left + commands.ActualWidth;
            var x = left > 20 ? left - 17 : right + 17;
            var gutter = new Point(x, 16);
            Ensure(Hit(gutter) == 2, $"Missing HTCAPTION at {gutter} ({Hit(gutter)}).");
            Ensure(Hit(new Point(right - 16, 16)) == 1, "Caption steals window button clicks.");
            Ensure(Hit(new Point(80, 80)) == 1, "Caption steals remote input.");
            var headers = (System.Windows.Controls.ItemsControl)win.TabablzControl.Template
                .FindName("PART_HeaderItemsControl", win.TabablzControl);
            var item = (FrameworkElement)headers.ItemContainerGenerator.ContainerFromItem(win.GetViewModel().SelectedItem);
            Ensure(Hit(item.TranslatePoint(new Point(12, 16), win)) == 1, "Tab dragging masked by caption.");
            // Verify the unused area *inside* the Dragablz viewport, before the plus button.
            var end = item.TranslatePoint(new Point(item.ActualWidth, 16), headers).X;
            if (headers.ActualWidth > end + 24)
            {
                gutter = headers.TranslatePoint(new Point(end + 12, 16), win);
                Ensure(Hit(gutter) == 2, "Unused header width cannot move the window.");
            }
            return win.PointToScreen(gutter);
        }

        private static async Task VerifyNativeDragAsync(TabWindowView win, JObject report)
        {
            win.Left = 32;
            win.Top = 32;
            win.Activate();
            await WaitUiSettledAsync(160);
            var target = CheckNativeCaption(win);
            report["nativeCaption"] = true;
            // Service desktops do not always expose an interactive cursor. Never send
            // pointer events to another window or use these outside the hosted UI run.
            var pos = new System.Drawing.Point((int)target.X, (int)target.Y);
            var handle = new System.Windows.Interop.WindowInteropHelper(win).Handle;
            var previous = System.Windows.Forms.Cursor.Position;
            var before = new Point(win.Left, win.Top);
            report["pointerDrag"] = "no-interactive-desktop";
            if (!Environment.UserInteractive || WindowFromPoint(pos) != handle) return;
            try
            {
                System.Windows.Forms.Cursor.Position = pos;
                await WaitUiSettledAsync(80);
                if (System.Windows.Forms.Cursor.Position != pos || WindowFromPoint(pos) != handle) return;
                await Task.Run(() =>
                {
                    mouse_event(2, 0, 0, 0, UIntPtr.Zero);
                    try
                    {
                        for (int n = 1; n <= 8; ++n)
                        {
                            Thread.Sleep(35);
                            System.Windows.Forms.Cursor.Position = new System.Drawing.Point(pos.X + n * 7, pos.Y + n * 5);
                        }
                    }
                    finally { mouse_event(4, 0, 0, 0, UIntPtr.Zero); }
                });
                await WaitUiSettledAsync(180);
                Ensure(win.Left > before.X + 8 && win.Top > before.Y + 8, "Native caption drag did not move the window.");
                report["pointerDrag"] = "moved";
            }
            finally { System.Windows.Forms.Cursor.Position = previous; }
        }

        private static async Task VerifySessionWindowsAsync(ScrcpyProfile a, ScrcpyProfile b, string output, JObject report)
        {
            var first = a with { Name = "Office · Long device title for a narrow portrait window" };
            var second = b with { Name = "Workstation · 远程会话窗口自适应" };
            static async Task Resize(TabWindowView win, int width, int height)
            {
                var handle = new System.Windows.Interop.WindowInteropHelper(win).Handle;
                SendSizingMessage(handle, 0x0231, IntPtr.Zero, IntPtr.Zero);
                win.Width = width;
                win.Height = height;
                await WaitUiSettledAsync(100);
                SendSizingMessage(handle, 0x0232, IntPtr.Zero, IntPtr.Zero);
            }

            static void Check(TabWindowView win, double width, double height)
            {
                Ensure(Math.Abs(win.ActualWidth - width) <= 1 && Math.Abs(win.ActualHeight - height) <= 1,
                    $"Unexpected window bounds {win.ActualWidth} x {win.ActualHeight}, expected {width} x {height}");
            }

            static void CheckHeader(TabWindowView win)
            {
                var tabs = win.TabablzControl;
                var headers = (System.Windows.Controls.ItemsControl)tabs.Template.FindName("PART_HeaderItemsControl", tabs);
                var buttons = win.CaptionCommands;
                var x = headers.TranslatePoint(new Point(0, 0), win).X;
                var b = buttons.TranslatePoint(new Point(0, 0), win).X;
                Ensure(headers.ActualWidth > 0 && headers.ActualWidth <= win.HeaderViewportLimit + 1 &&
                    (x + headers.ActualWidth <= b + 1 || b + buttons.ActualWidth <= x + 1),
                    $"Tab strip {x} + {headers.ActualWidth} overlaps caption {b} + {buttons.ActualWidth}.");
                var selected = headers.ItemContainerGenerator.ContainerFromItem(win.GetViewModel().SelectedItem) as FrameworkElement;
                Ensure(selected != null && selected.ActualWidth > 0, "Missing selected tab header.");
                var left = selected!.TranslatePoint(new Point(), headers).X;
                Ensure(left >= -1 && left + selected.ActualWidth <= headers.ActualWidth + 1,
                    $"Selected title clipped at {left} + {selected.ActualWidth} of {headers.ActualWidth}.");
            }

            static async Task<(TabWindowView view, ScrcpyTabHost host)> Open(ScrcpyProfile p)
            {
                var host = new ScrcpyTabHost(p, previewMode: true);
                var view = new TabWindowView(host.ProtocolServer);
                view.Show();
                view.GetViewModel().AddItem(new TabItemViewModel(host, p.Name));
                host.RenderSyntheticPhoneFrameForPreview();
                await WaitUiSettledAsync(160);
                return (view, host);
            }

            static void Release(TabWindowView window, params ScrcpyTabHost[] hosts)
            {
                window.GetViewModel().Items.Clear();
                window.Close();
                foreach (var h in hosts) h.Close();
            }

            // A first-ever maximize has no prior manual size record. Recreate
            // the independent SSH-style window from disk, then restore its size.
            var standaloneId = Guid.NewGuid().ToString("N");
            System.Windows.Window Standalone(string protocol)
            {
                var win = new System.Windows.Window { Width = 540, Height = 420, ShowInTaskbar = false };
                SessionWindowSizes.AttachStandalone(win, protocol, standaloneId);
                win.Show();
                return win;
            }
            var terminal = Standalone("SSH");
            await WaitUiSettledAsync(150);
            terminal.WindowState = WindowState.Maximized;
            await WaitUiSettledAsync(150);
            terminal.Close();
            Ensure(new LocalityService().SessionMaximized(SessionWindowSizes.Key("SSH", standaloneId)),
                "First maximize of standalone session was not saved.");
            var listing = Standalone("SFTP");
            Ensure(listing.WindowState == WindowState.Normal, "Standalone SSH state leaked to SFTP.");
            listing.Close();
            terminal = Standalone("SSH");
            await WaitUiSettledAsync(150);
            Ensure(terminal.WindowState == WindowState.Maximized, "Standalone SSH did not reopen maximized.");
            terminal.WindowState = WindowState.Normal;
            await WaitUiSettledAsync(150);
            Ensure(Math.Abs(terminal.ActualWidth - 540) <= 1 && Math.Abs(terminal.ActualHeight - 420) <= 1,
                "Standalone restore lost its original size.");
            terminal.Close();

            var (one, firstHost) = await Open(first);
            await Resize(one, 388, 572);
            var (two, secondHost) = await Open(second);
            await Resize(two, 688, 464);
            Check(one, 388, 572);
            one.GetViewModel().CmdGoMaximize.Execute(null);
            await WaitUiSettledAsync(160);
            var firstKey = SessionWindowSizes.Key(firstHost.ProtocolServer);
            Ensure(one.WindowState == WindowState.Maximized && new LocalityService().SessionMaximized(firstKey),
                "Title bar maximize did not persist to disk.");
            one.GetViewModel().CmdGoMaximizeF11.Execute(null);
            await WaitUiSettledAsync(120);
            Ensure(one.WindowStyle == WindowStyle.None && one.WindowState == WindowState.Maximized,
                "F11 from maximized must enter borderless mode.");
            one.GetViewModel().CmdGoMaximizeF11.Execute(null);
            await WaitUiSettledAsync(120);
            Ensure(one.WindowStyle == WindowStyle.SingleBorderWindow && one.WindowState == WindowState.Maximized &&
                new LocalityService().SessionMaximized(firstKey), "F11 changed the saved maximized state.");
            one.WindowState = WindowState.Minimized;
            await WaitUiSettledAsync(100);
            Ensure(new LocalityService().SessionMaximized(firstKey), "Minimizing lost the saved maximized state.");
            one.RestoreIfMinimized();
            await WaitUiSettledAsync(100);
            Ensure(one.WindowState == WindowState.Maximized, "Reactivation lost maximized state.");
            Check(two, 688, 464);
            Release(two, secondHost);
            Release(one, firstHost);

            var (restored, hostA) = await Open(first with { Name = first.Name + " · renamed" });
            var hostB = new ScrcpyTabHost(second, previewMode: true);
            try
            {
                Ensure(restored.WindowState == WindowState.Maximized, "Reopen did not restore maximized state.");
                var probeModel = restored.GetViewModel();
                var maxTab = probeModel.SelectedItem!;
                probeModel.AddItem(new TabItemViewModel(hostB, second.Name));
                hostB.RenderSyntheticPhoneFrameForPreview();
                await WaitUiSettledAsync(200);
                Ensure(restored.WindowState == WindowState.Normal, "Maximized state leaked across tabs.");
                Check(restored, 688, 464);
                probeModel.SelectedItem = maxTab;
                await WaitUiSettledAsync(200);
                Ensure(restored.WindowState == WindowState.Maximized, "Tab switch lost maximized state.");
                restored.GetViewModel().CmdGoMaximize.Execute(null);
                await WaitUiSettledAsync(200);
                Ensure(!new LocalityService().SessionMaximized(firstKey), "Restore did not clear the saved state.");
                probeModel.CmdGoMaximizeF11.Execute(null);
                await WaitUiSettledAsync(120);
                Ensure(!new LocalityService().SessionMaximized(firstKey), "F11 persisted a temporary maximization.");
                probeModel.CmdGoMaximizeF11.Execute(null);
                await WaitUiSettledAsync(120);
                Ensure(restored.WindowState == WindowState.Normal, "F11 failed to restore a normal window.");
                report["perDeviceMaximize"] = true;
                Check(restored, 388, 572);
                CheckHeader(restored);
                await VerifyNativeDragAsync(restored, report);
                Check(restored, 388, 572);
                CaptureWindowPng(restored, Path.Combine(output, "25b-narrow-window.png"));
                var model = restored.GetViewModel();
                var tabA = model.SelectedItem!;
                model.SelectedItem = model.Items.Single(item => item.Content == hostB);
                await WaitUiSettledAsync(200);
                Check(restored, 688, 464);
                CheckHeader(restored);
                model.SelectedItem = tabA;
                await WaitUiSettledAsync(200);
                Check(restored, 388, 572);
                CheckHeader(restored);
                CheckNativeCaption(restored);
                CaptureWindowPng(restored, Path.Combine(output, "25c-narrow-tabs.png"));
                var disk = new LocalityService();
                var work = new Size(1920, 1080);
                Ensure(disk.SessionWindowSize(SessionWindowSizes.Key(hostA.ProtocolServer), work, true) == new Size(388, 572) &&
                       disk.SessionWindowSize(SessionWindowSizes.Key(hostB.ProtocolServer), work, true) == new Size(688, 464),
                    "Window sizes did not persist independently.");
            }
            finally
            {
                Release(restored, hostA, hostB);
            }
            report["stage"] = "vnc-native-window";
            await VerifyVncWindowAsync(output, report, Resize, Check, CheckHeader);
        }

        private static async Task<JObject> ExercisePhoneAsync(ScrcpyProfile phone, string output,
            string? login, string pin)
        {
            var host = new ScrcpyTabHost(phone, async token =>
                await SshTunneledAdbTransport.ConnectAsync(
                    "127.0.0.1", phone.SshPort, phone.SshUsername, login, null, null, pin,
                    "127.0.0.1", phone.EffectiveAdbPort, ct: token).ConfigureAwait(false));
            var window = new Window
            {
                Title = "RdpSync - hosted mobile display",
                Width = 800,
                Height = 580,
                WindowStartupLocation = WindowStartupLocation.CenterScreen,
                ShowInTaskbar = false,
                Content = host
            };
            var rendered = new HashSet<int>();
            var segments = new List<HashSet<int>>();
            var sizes = new List<int>();
            long first = 0;
            string? failure = null;
            host.Controller.StateChanged += (status, detail) =>
            {
                if (status == ScrcpySessionState.Error) Volatile.Write(ref failure, detail ?? "Disconnected");
            };
            try
            {
                window.Show();
                window.Activate();
                await WaitUiSettledAsync(150);
                var grid = (System.Windows.Controls.Grid)host.Content;
                var editor = grid.Children.OfType<System.Windows.Controls.TextBox>().Single();
                void Compose(RoutedEvent routed, string text)
                {
                    var input = new TextComposition(InputManager.Current, editor, text);
                    editor.RaiseEvent(new TextCompositionEventArgs(Keyboard.PrimaryDevice, input)
                        { RoutedEvent = routed });
                }
                var image = grid.Children.OfType<System.Windows.Controls.Image>().Single();
                var until = Environment.TickCount64 + 45_000;
                host.Conn();
                while (Environment.TickCount64 < until)
                {
                    await Task.Delay(45);
                    if (Volatile.Read(ref failure) is { } error) throw new IOException(error);
                    if (image.Source is not WriteableBitmap bmp) continue;
                    if (first == 0) first = Environment.TickCount64;
                    if (sizes.Count == 0 || sizes[^1] != bmp.PixelWidth)
                    {
                        sizes.Add(bmp.PixelWidth);
                        segments.Add(new HashSet<int>());
                    }
                    // Read from the bitmap actually bound to the WPF image, after UI presentation.
                    var rect = new Int32Rect(0, 0, bmp.PixelWidth, 120);
                    var pixels = new byte[rect.Width * rect.Height * 4];
                    bmp.CopyPixels(rect, pixels, rect.Width * 4, 0);
                    int hash = 1;
                    for (int i = 0; i < pixels.Length; i += 101)
                        hash = unchecked(hash * 31 + pixels[i]);
                    rendered.Add(hash);
                    segments[^1].Add(hash);
                    if (Environment.TickCount64 - first > 25_500) break;
                }
                // Exercise explicit desktop input on the same session as the drag test.
                // The peer rejects every keyboard policy, shell probe and extra commit.
                host.FocusOnMe();
                Ensure(editor.IsKeyboardFocused, "Phone editor missing keyboard focus");
                Compose(TextCompositionManager.PreviewTextInputStartEvent, "pin");
                Compose(TextCompositionManager.PreviewTextInputUpdateEvent, "pinyin");
                Compose(TextCompositionManager.PreviewTextInputEvent, "拼音🙂");
                await Task.Delay(200);
                Keyboard.ClearFocus();
                Ensure(!editor.IsKeyboardFocused, "Editor retained focus after a focus switch");
                Compose(TextCompositionManager.PreviewTextInputEvent, "stale");
                host.FocusOnMe();
                Ensure(editor.IsKeyboardFocused, "Desktop typing did not resume");
                Compose(TextCompositionManager.PreviewTextInputEvent, "A4!");
                await Task.Delay(300);
                CaptureWindowPng(window, Path.Combine(output, "25a-scrcpy-playback-dark.png"));
                Ensure(sizes.SequenceEqual(new[] { 480, 816, 480, 816, 480, 816, 480 }), "Missing display change: " + string.Join(",", sizes));
                Ensure(segments.All(x => x.Count >= 6), "Missing WPF motion after a display change.");
                var measuredAckMs = host.Controller.ControlRttMs;
                Ensure(measuredAckMs >= 70 && measuredAckMs < 2000, $"Missing or late input receipt ({measuredAckMs} ms).");
                Ensure(rendered.Count >= 32, $"Insufficient WPF motion ({rendered.Count} distinct images).");
                return new JObject
                {
                    ["step"] = "25a-remote-phone-playback", ["ok"] = true, ["manualPhoneInput"] = true,
                    ["transport"] = "SSH", ["widths"] = new JArray(sizes), ["distinctImages"] = rendered.Count,
                    ["controlRttMs"] = measuredAckMs, ["imagesPerOrientation"] = new JArray(segments.Select(x => x.Count)),
                };
            }
            finally
            {
                host.Close();
                window.Close();
            }
        }

        private static async Task WaitUiSettledAsync(int delayMs)
        {
            await Task.Delay(delayMs);
            await Application.Current.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
        }

        private static void CaptureWindowPng(Window window, string outputPath)
        {
            Application.Current.Dispatcher.Invoke(() =>
            {
                window.UpdateLayout();
                int width = Math.Max(320, (int)Math.Ceiling(window.ActualWidth > 10 ? window.ActualWidth : window.Width));
                int height = Math.Max(240, (int)Math.Ceiling(window.ActualHeight > 10 ? window.ActualHeight : window.Height));

                var rtb = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
                var dv = new DrawingVisual();
                using (var ctx = dv.RenderOpen())
                {
                    var vb = new VisualBrush(window) { Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top };
                    ctx.DrawRectangle(vb, null, new Rect(0, 0, width, height));
                }
                rtb.Render(dv);

                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(rtb));
                using var fs = new FileStream(outputPath, FileMode.Create, FileAccess.Write);
                encoder.Save(fs);
            });
        }

        private sealed class LocalWebDavTestServer : IDisposable
        {
            private readonly HttpListener _listener = new();
            private readonly string _expectedAuthHeader;
            private readonly ConcurrentDictionary<string, string> _files = new(StringComparer.OrdinalIgnoreCase);
            private readonly ConcurrentDictionary<string, bool> _dirs = new(StringComparer.OrdinalIgnoreCase);
            private CancellationTokenSource? _cts;
            public int Port { get; }
            public string BaseUrl => $"http://127.0.0.1:{Port}/";
            public int RequestCount => _requestCount;
            private int _requestCount;

            public LocalWebDavTestServer(string user, string pass)
            {
                using var sock = new TcpListener(IPAddress.Loopback, 0);
                sock.Start();
                Port = ((IPEndPoint)sock.LocalEndpoint).Port;
                sock.Stop();

                _expectedAuthHeader = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{pass}"));
                _dirs["/"] = true;
                _listener.Prefixes.Add(BaseUrl);
            }

            public void SeedFile(string path, string content)
            {
                var norm = "/" + path.Trim('/');
                var segments = norm.Split('/', StringSplitOptions.RemoveEmptyEntries);
                var dir = "/";
                for (int i = 0; i < segments.Length - 1; i++)
                {
                    dir = dir.TrimEnd('/') + "/" + segments[i] + "/";
                    _dirs[dir] = true;
                }
                _files[norm] = content;
            }

            public string ReadFile(string path)
            {
                var norm = "/" + path.Trim('/');
                return _files.TryGetValue(norm, out var val) ? val : string.Empty;
            }

            public void Start()
            {
                _cts = new CancellationTokenSource();
                _listener.Start();
                _ = Task.Run(() => LoopAsync(_cts.Token));
            }

            private async Task LoopAsync(CancellationToken ct)
            {
                while (!ct.IsCancellationRequested && _listener.IsListening)
                {
                    HttpListenerContext ctx;
                    try
                    {
                        ctx = await _listener.GetContextAsync();
                    }
                    catch
                    {
                        break;
                    }

                    Interlocked.Increment(ref _requestCount);
                    var req = ctx.Request;
                    var resp = ctx.Response;
                    try
                    {
                        var auth = req.Headers["Authorization"];
                        if (!string.Equals(auth, _expectedAuthHeader, StringComparison.Ordinal))
                        {
                            resp.StatusCode = 401;
                            resp.AddHeader("WWW-Authenticate", "Basic realm=\"RdpSyncTest\"");
                            resp.Close();
                            continue;
                        }

                        var rawPath = req.Url?.AbsolutePath ?? "/";
                        var dirKey = rawPath.TrimEnd('/') + "/";
                        var fileKey = "/" + rawPath.Trim('/');

                        switch (req.HttpMethod.ToUpperInvariant())
                        {
                            case "PROPFIND":
                                if (_dirs.ContainsKey(dirKey) || _files.ContainsKey(fileKey))
                                {
                                    var xml = Encoding.UTF8.GetBytes("<?xml version=\"1.0\" encoding=\"utf-8\"?><d:multistatus xmlns:d=\"DAV:\"><d:response><d:href>" + rawPath + "</d:href></d:response></d:multistatus>");
                                    resp.StatusCode = 207;
                                    resp.ContentType = "application/xml; charset=utf-8";
                                    await resp.OutputStream.WriteAsync(xml, ct);
                                }
                                else
                                {
                                    resp.StatusCode = 404;
                                }
                                break;

                            case "MKCOL":
                                _dirs[dirKey] = true;
                                resp.StatusCode = 201;
                                break;

                            case "PUT":
                                {
                                    using var sr = new StreamReader(req.InputStream, Encoding.UTF8);
                                    var body = await sr.ReadToEndAsync(ct);
                                    _files[fileKey] = body;
                                    resp.StatusCode = 201;
                                    break;
                                }

                            case "GET":
                                if (_files.TryGetValue(fileKey, out var content))
                                {
                                    var bytes = Encoding.UTF8.GetBytes(content);
                                    resp.StatusCode = 200;
                                    resp.ContentType = "application/json; charset=utf-8";
                                    await resp.OutputStream.WriteAsync(bytes, ct);
                                }
                                else
                                {
                                    resp.StatusCode = 404;
                                }
                                break;

                            case "DELETE":
                                _files.TryRemove(fileKey, out _);
                                resp.StatusCode = 204;
                                break;

                            default:
                                resp.StatusCode = 405;
                                break;
                        }
                    }
                    finally
                    {
                        try { resp.Close(); } catch { }
                    }
                }
            }

            public void Dispose()
            {
                try { _cts?.Cancel(); } catch { }
                try { _listener.Stop(); _listener.Close(); } catch { }
            }
        }
    }
}

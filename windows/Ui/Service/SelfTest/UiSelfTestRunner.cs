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
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using _1RM.Model;
using _1RM.Model.Protocol;
using _1RM.Service.DataSource;
using _1RM.Service.Locality;
using _1RM.Service.Sync;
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
    public static class UiSelfTestRunner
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
            using var webDavServer = new LocalWebDavTestServer("devuser", testLogin);
            using var rdpListener = new LocalX224RdpListener();

            try
            {
                Ensure(Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") == "github-hosted"
                    && Environment.GetEnvironmentVariable("RUNNER_OS") == "Windows"
                    && Guid.TryParseExact(Environment.GetEnvironmentVariable("RDPSYNC_TEST_RDP_PASSWORD"), "N", out _),
                    "A disposable Windows desktop fixture is required.");
                webDavServer.Start();
                rdpListener.Start();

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
                    Port = rdpListener.Port.ToString(),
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

                // Step 6: Launch Live RDP Session to Local X.224 Listener & Verify Real Wire Handshake + TabWindowView Screenshot
                var liveTargetVm = listVm.GetOrderedRealServers().First(x => x.DisplayName == "Local Windows VM (Live Test)");
                liveTargetVm.CmdConnServer?.Execute();

                bool handshakeReceived = await rdpListener.WaitForX224HandshakeAsync(TimeSpan.FromSeconds(20));
                await WaitUiSettledAsync(800);

                var tabWin = Application.Current.Windows.OfType<TabWindowView>().FirstOrDefault();
                Ensure(tabWin != null, "TabWindowView did not open for RDP session.");

                var selectedHost = tabWin!.GetViewModel().SelectedItem?.Content;
                var rdpHost = selectedHost as AxMsRdpClient09Host;
                bool expectedTarget = selectedHost?.ProtocolServer is RDP activeRdp
                    && activeRdp.Address == "127.0.0.1" && activeRdp.GetPort() == rdpListener.Port;
                report["rdpDiagnostic"] = new JObject
                {
                    ["expectedLoopbackTarget"] = expectedTarget,
                    ["hostStatus"] = selectedHost?.Status.ToString(),
                    ["activeX"] = rdpHost?.ConnectionDiagnostic,
                    ["tcpAccepted"] = rdpListener.TcpAccepted,
                    ["tcpConnections"] = rdpListener.ConnectionsAccepted,
                    ["emptyOrClosedConnections"] = rdpListener.EmptyOrClosedConnections,
                    ["bytes"] = rdpListener.ReceivedByteCount
                };
                Ensure(expectedTarget && handshakeReceived && rdpListener.ReceivedByteCount >= 11
                        && rdpListener.SawTpktHeader && rdpListener.SawX224Cr,
                    "The selected ActiveX tab did not complete the expected loopback TPKT/X.224 request.");

                steps.Add(new JObject
                {
                    ["step"] = "05-live-rdp-x224-handshake",
                    ["ok"] = true,
                    ["rdpWireBytesReceived"] = rdpListener.ReceivedByteCount,
                    ["sawTpkt0300"] = rdpListener.SawTpktHeader,
                    ["sawX224ConnectionRequestE0"] = rdpListener.SawX224Cr,
                    ["webDavRequestsHandled"] = webDavServer.RequestCount
                });

                bool wasTopmost = tabWin.Topmost;
                tabWin.Topmost = true;
                tabWin.Activate();
                try
                {
                    await RdpDesktopAcceptance.VerifyAsync(rdpHost ?? throw new InvalidOperationException(), report, cts.Token);
                }
                finally
                {
                    CaptureWindowPng(tabWin, Path.Combine(fullReportDir, "05-rdp-tabwindow-live.png"));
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
                Ensure(mainWin.OpenSshProfilesButton.IsVisible && mainWin.OpenSshProfilesButton.IsEnabled,
                    "SSH profiles must be reachable from the home toolbar.");
                var catalog = Path.Combine(Path.GetTempPath(), "rdpsync-acceptance-" + Guid.NewGuid().ToString("N"));
                var profiles = new SshProfilesWindow(() => new WebDavConfig(), catalog);
                try
                {
                    profiles.Show();
                    await WaitUiSettledAsync(300);
                    profiles.HostName.Text = "Loopback 终端";
                    profiles.Address.Text = "shell.invalid";
                    profiles.Username.Text = "fixture";
                    profiles.Tags.Text = "local, test";
                    profiles.SaveCurrent();
                    Ensure(profiles.Hosts.Items.Count == 1 && profiles.TerminalButton.IsEnabled &&
                        profiles.SftpButton.IsEnabled && profiles.Address.IsReadOnly,
                        "SSH profile creation must enable the native actions and freeze the identity.");
                    profiles.Search.Text = "no results";
                    Ensure(profiles.Hosts.Items.Count == 0, "SSH filter must remove non-matches.");
                    profiles.Search.Text = "test";
                    Ensure(profiles.Hosts.Items.Count == 1, "SSH tag search must restore the fixture.");
                    steps.Add(new JObject { ["step"] = "07-ssh-profile-editor", ["ok"] = true });
                }
                finally
                {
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
                            steps.Add(await SshDesktopAcceptance.RunAsync(terminal, renderer, cts.Token));
                        }
                    }
                    finally { terminal.Close(); }
                }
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
                report["completedSteps"] = steps.Count;
                report["completedAtUtc"] = DateTime.UtcNow.ToString("O");
                File.WriteAllText(Path.Combine(fullReportDir, "ui-acceptance-report.json"), report.ToString(Formatting.Indented), Encoding.UTF8);
                App.Close(2);
            }
        }

        private static void Ensure(bool condition, string message)
        {
            if (!condition)
                throw new InvalidOperationException("UI Self-Test Assertion Failed: " + message);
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

        private sealed class LocalX224RdpListener : IDisposable
        {
            private readonly TcpListener _tcp;
            private readonly TaskCompletionSource<bool> _handshakeTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private CancellationTokenSource? _cts;
            public int Port { get; }
            public int ReceivedByteCount { get; private set; }
            public bool SawTpktHeader { get; private set; }
            public bool SawX224Cr { get; private set; }
            private int _connectionsAccepted;
            private int _emptyOrClosedConnections;
            public bool TcpAccepted => ConnectionsAccepted > 0;
            public int ConnectionsAccepted => Volatile.Read(ref _connectionsAccepted);
            public int EmptyOrClosedConnections => Volatile.Read(ref _emptyOrClosedConnections);

            public LocalX224RdpListener()
            {
                _tcp = new TcpListener(IPAddress.Loopback, 0);
                _tcp.Start();
                Port = ((IPEndPoint)_tcp.LocalEndpoint).Port;
            }

            public void Start()
            {
                _cts = new CancellationTokenSource();
                _ = Task.Run(() => AcceptLoopAsync(_cts.Token));
            }

            public async Task<bool> WaitForX224HandshakeAsync(TimeSpan timeout)
            {
                var completed = await Task.WhenAny(_handshakeTcs.Task, Task.Delay(timeout));
                return completed == _handshakeTcs.Task && await _handshakeTcs.Task;
            }

            private async Task AcceptLoopAsync(CancellationToken ct)
            {
                // A connect-only or closed socket must not consume the one chance
                // to see the real ActiveX request. Bound this fixture to eight sockets.
                try
                {
                    for (int attempt = 0; attempt < 8 && !_handshakeTcs.Task.IsCompleted; attempt++)
                    {
                        var client = await _tcp.AcceptTcpClientAsync(ct);
                        Interlocked.Increment(ref _connectionsAccepted);
                        _ = ObserveRequestAsync(client, ct);
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
                catch (SocketException) when (ct.IsCancellationRequested) { }
            }

            private async Task ObserveRequestAsync(TcpClient client, CancellationToken ct)
            {
                using (client)
                using (var readDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    readDeadline.CancelAfter(TimeSpan.FromSeconds(10));
                    try
                    {
                        using var stream = client.GetStream();
                        var buf = new byte[1024];
                        await stream.ReadExactlyAsync(buf.AsMemory(0, 4), readDeadline.Token);
                        int length = (buf[2] << 8) | buf[3];
                        if (length < 11 || length > buf.Length || buf[0] != 0x03 || buf[1] != 0x00)
                            return;
                        await stream.ReadExactlyAsync(buf.AsMemory(4, length - 4), readDeadline.Token);
                        if ((buf[5] & 0xF0) != 0xE0)
                            return;

                        // Preserve the real handshake. Only this disposable loopback
                        // peer can receive the bytes. It handles TLS and CredSSP itself.
                        using var peer = new TcpClient(AddressFamily.InterNetwork);
                        await peer.ConnectAsync(IPAddress.Loopback, 33939, readDeadline.Token);
                        using var remote = peer.GetStream();
                        await remote.WriteAsync(buf.AsMemory(0, length), readDeadline.Token);
                        ReceivedByteCount = length;
                        SawTpktHeader = true;
                        SawX224Cr = true;
                        _handshakeTcs.TrySetResult(true);
                        var forward = stream.CopyToAsync(remote, ct);
                        var backward = remote.CopyToAsync(stream, ct);
                        await Task.WhenAny(forward, backward);
                        client.Close();
                        peer.Close();
                        await Task.WhenAll(forward, backward);
                    }
                    catch (OperationCanceledException) when (readDeadline.IsCancellationRequested)
                    {
                        if (!ct.IsCancellationRequested && !_handshakeTcs.Task.IsCompleted)
                            Interlocked.Increment(ref _emptyOrClosedConnections);
                    }
                    catch (ObjectDisposedException) { }
                    catch (IOException)
                    {
                        if (!_handshakeTcs.Task.IsCompleted)
                            Interlocked.Increment(ref _emptyOrClosedConnections);
                    }
                    catch (SocketException)
                    {
                        if (!_handshakeTcs.Task.IsCompleted)
                            Interlocked.Increment(ref _emptyOrClosedConnections);
                    }
                }
            }

            public void Dispose()
            {
                try { _cts?.Cancel(); } catch { }
                try { _tcp.Stop(); } catch { }
            }
        }
    }
}

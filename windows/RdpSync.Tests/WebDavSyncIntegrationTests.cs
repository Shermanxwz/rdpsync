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
using _1RM.Model;
using _1RM.Model.Protocol;
using _1RM.Service;
using _1RM.Service.DataSource;
using _1RM.Service.DataSource.DAO;
using _1RM.Service.DataSource.Model;
using _1RM.Service.Locality;
using _1RM.Service.Sync;
using _1RM.Utils;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;

namespace RdpSync.Tests
{
    [TestClass]
    public class WebDavSyncIntegrationTests
    {
        [TestMethod]
        public void LoadBalancingCookiesNeverBecomeTheAndroidCredSspIdentity()
        {
            var local = new RDP
            {
                Address = "desktop.invalid", UserName = "reader", Password = "only-here",
                LoadBalanceInfo = "routing-cookie-local", RdpWidth = null, RdpHeight = null
            };
            var original = RdpSyncWebDavManager.ServerToRecord(local, 0)!;
            Assert.AreEqual("", original.RdpServerName);
            Assert.AreEqual(1280, original.Width);
            Assert.AreEqual(720, original.Height);
            Assert.AreEqual("", original.Password);
            Assert.IsFalse(original.PasswordProvided);
            original.RdpServerName = "android-identity";
            var updated = (RDP)RdpSyncWebDavManager.CreateOrUpdateServerFromRecord(original, local);
            Assert.AreEqual("routing-cookie-local", updated.LoadBalanceInfo);
            foreach (bool include in new[] { false, true })
            {
                var record = RdpSyncWebDavManager.ServerToRecord(updated, 0, include)!;
                Assert.AreEqual("android-identity", record.RdpServerName);
                var wire = RdpSyncWebDavManager.RecordsToJsonArray(new[] { record }, include).ToString();
                Assert.IsFalse(wire.Contains("routing-cookie-local", StringComparison.Ordinal));
                Assert.AreEqual(include, wire.Contains("only-here", StringComparison.Ordinal));
            }
            var added = (RDP)RdpSyncWebDavManager.CreateOrUpdateServerFromRecord(original, null);
            Assert.AreEqual("", added.LoadBalanceInfo);
            Assert.IsTrue(added.EnableClipboard == true, "New synced RDP devices should default to clipboard enabled.");
            Assert.IsFalse(added.EnableDiskDrives == true, "New synced RDP devices must not auto-grant local disk drives.");
            Assert.IsTrue(added.AskPasswordWhenConnect == true);
            Assert.ThrowsException<WebDavSyncException>(() => RdpSyncWebDavManager.ServerToRecord(added, 0, true));
            added.Password = "typed-locally";
            Assert.AreEqual("typed-locally", RdpSyncWebDavManager.ServerToRecord(added, 0, true)!.Password);
        }

        [TestMethod]
        public void UnreadablePasswordsCannotBeSilentlyReplacedWithAnEmptyExport()
        {
            const string broken = "RDPSYNC-DPAPI:v1:invalid!";
            var local = new RDP { Address = "desktop.invalid", Password = broken, GatewayPassword = broken };
            var row = RdpSyncWebDavManager.ServerToRecord(local, 0)!;
            Assert.IsFalse(row.PasswordProvided);
            var clone = (RDP)RdpSyncWebDavManager.CreateOrUpdateServerFromRecord(row, local);
            Assert.AreEqual(broken, clone.Password);
            Assert.AreEqual(broken, clone.GatewayPassword);
            Assert.ThrowsException<WebDavSyncException>(() => RdpSyncWebDavManager.ServerToRecord(local, 0, true));
            Assert.ThrowsException<WebDavSyncException>(() => RdpSyncWebDavManager.RecordsToJsonArray(new[] { row }, true));

            row.PasswordProvided = true;
            row.Password = "";
            var explicitlyEmpty = (RDP)RdpSyncWebDavManager.CreateOrUpdateServerFromRecord(row, null);
            var restored = RdpSyncWebDavManager.ServerToRecord(explicitlyEmpty, 0, true)!;
            Assert.IsTrue(restored.PasswordProvided);
            Assert.AreEqual("", restored.Password);
        }

        [TestMethod]
        public void LegacyExportsCannotIncludeSshEvenWhenPasswordSyncIsRequested()
        {
            var ssh = new SSH { Address = "fixture.invalid", UserName = "tester", Password = "local-only" };
            Assert.IsNull(RdpSyncWebDavManager.ServerToRecord(ssh, 0));
            Assert.IsNull(RdpSyncWebDavManager.ServerToRecord(new VNC(), 0));
            var mixed = new JObject
            {
                ["host"] = "fixture.invalid", ["username"] = "tester", ["password"] = "local-only",
                ["windowsMeta"] = new JObject { ["protocol"] = "SSH" }
            };
            foreach (var secrets in new[] { false, true })
                Assert.ThrowsException<WebDavSyncException>(() =>
                    RdpSyncWebDavManager.ParseRemoteRecords(new[] { mixed }, secrets));
        }

        [TestMethod]
        public void PrivateExtensionsAndLocalSharingGrantsCannotCrossTheRdpBoundary()
        {
            var local = new RDP { Address = "fixture.invalid", UserName = "tester", Note = "local-only",
                EnableDiskDrives = false, EnableClipboard = false };
            var row = RdpSyncWebDavManager.ServerToRecord(local, 0)!;
            Assert.IsFalse(row.WindowsMeta!.ContainsKey("note"));
            row.WindowsMeta["note"] = "local-only";
            row.WindowsMeta["extra"] = new JObject { ["password"] = "local-only" };
            row.WindowsMeta["enableDiskDrives"] = true;
            row.WindowsMeta["enableClipboard"] = true;
            row.Password = "local-only";
            var wire = RdpSyncWebDavManager.RecordsToJsonArray(new[] { row }, false).ToString();
            Assert.IsFalse(wire.Contains("local-only", StringComparison.Ordinal));
            Assert.IsFalse(wire.Contains("enableDiskDrives", StringComparison.Ordinal));
            var restored = (RDP)RdpSyncWebDavManager.CreateOrUpdateServerFromRecord(row, local);
            Assert.IsFalse(restored.EnableDiskDrives == true || restored.EnableClipboard == true);
            Assert.AreEqual("local-only", restored.Note);
        }

        [TestMethod]
        public void NormalizeCollectionUrl_StripsKnownFileNamesAndEnsuresTrailingSlash()
        {
            Assert.AreEqual(
                "https://dav.example.com/rdpsync/",
                WebDavSyncService.NormalizeCollectionUrl(" https://dav.example.com/rdpsync/rdpsync_profiles.json "));
            Assert.AreEqual(
                "https://dav.example.com/rdpsync/",
                WebDavSyncService.NormalizeCollectionUrl("https://dav.example.com/rdpsync/rdpsync_devices.json"));
            Assert.AreEqual(
                "https://dav.example.com/rdpsync/rdpsync_profiles.json",
                WebDavSyncService.BuildFileUrl("https://dav.example.com/rdpsync", SyncFile.Profiles));
        }

        [TestMethod]
        public void NormalizeCollectionUrl_RequiresHttpsExceptForLoopback()
        {
            Assert.ThrowsException<WebDavSyncException>(() =>
                WebDavSyncService.NormalizeCollectionUrl("http://dav.example.com/rdpsync/"));
            Assert.ThrowsException<WebDavSyncException>(() =>
                WebDavSyncService.NormalizeCollectionUrl("https://example:example@dav.example.com/rdpsync/"));
            Assert.AreEqual("http://127.0.0.1:8080/rdpsync/",
                WebDavSyncService.NormalizeCollectionUrl("http://127.0.0.1:8080/rdpsync/"));
        }

        [TestMethod]
        public void MergeRecords_LocalEditsWinAndSortOrderNormalizes()
        {
            var remote = new List<WebDavDeviceRecord>
            {
                new() { Name = "Old Name On Cloud", Host = "10.0.0.1", Port = 3389, Username = "devuser", SortOrder = 5 },
                new() { Name = "Android Only Box", Host = "10.0.0.2", Port = 3389, Username = "ubuntu", SortOrder = 0 }
            };
            var local = new List<WebDavDeviceRecord>
            {
                new() { Name = "Edited Locally", Host = "10.0.0.1", Port = 3389, Username = "devuser", SortOrder = 2 },
                new() { Name = "Windows Local Box", Host = "10.0.0.3", Port = 3389, Username = "admin", SortOrder = 1 }
            };

            var merged = RdpSyncWebDavManager.MergeRecords(local, remote);
            Assert.AreEqual(3, merged.Count);
            Assert.AreEqual("Android Only Box", merged[0].Name);
            Assert.AreEqual(0, merged[0].SortOrder);
            Assert.AreEqual("Windows Local Box", merged[1].Name);
            Assert.AreEqual(1, merged[1].SortOrder);
            Assert.AreEqual("Edited Locally", merged[2].Name);
            Assert.AreEqual(2, merged[2].SortOrder);
        }

        [TestMethod]
        public void ServerToRecord_EmptyUsernameExportsNonEmptyForAndroidAndRoundTripsCleanly()
        {
            var rdp = new RDP
            {
                DisplayName = "Passwordless Host",
                Address = "192.168.1.50",
                Port = "3389",
                UserName = "",
                Password = ""
            };

            var rec = RdpSyncWebDavManager.ServerToRecord(rdp, 0);
            Assert.IsNotNull(rec);
            Assert.AreEqual("Administrator", rec!.Username, "Android parseDevices requires non-empty username.");

            var arr = RdpSyncWebDavManager.RecordsToJsonArray(new[] { rec }, includePasswords: false);
            var parsed = RdpSyncWebDavManager.ParseRemoteRecords(arr.OfType<JObject>().ToList(), includePasswords: false);
            Assert.AreEqual(1, parsed.Count);

            var restored = (RDP)RdpSyncWebDavManager.CreateOrUpdateServerFromRecord(parsed[0], null);
            Assert.AreEqual(string.Empty, restored.UserName, "Windows metadata should restore original empty username.");
        }

        [TestMethod]
        public async Task LiveWebDavServer_EndToEnd_Mkcol_Auth_Upload_Download_Merge_And_PasswordPreservation()
        {
            var tempDir = Path.Combine(Path.GetTempPath(), "RdpSyncTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);

            using var server = new MiniDavServer("testuser", "Pass#1234");
            server.Start();

            try
            {
                AppPathHelper.Instance = new AppPathHelper(tempDir, tempDir);
                var svc = new WebDavSyncService();
                var baseUrl = $"{server.BaseUrl}deep/nested/rdpsync/";

                // 1. Wrong password must fail with HTTP 401
                var authEx = await Assert.ThrowsExceptionAsync<WebDavSyncException>(
                    () => svc.TestConnectionAsync(baseUrl, "testuser", "wrong-pass"));
                Assert.AreEqual(401, authEx.StatusCode);

                // 2. Valid credentials auto-create /deep/nested/rdpsync/ via MKCOL and pass .rdpsync_webdav_test
                var okMsg = await svc.TestConnectionAsync(baseUrl, "testuser", "Pass#1234");
                StringAssert.Contains(okMsg, "可读写");

                // 3. Setup isolated SQLite source + GlobalData
                var km = new KeywordMatchService();
                var cfg = new Configuration { SqliteDatabasePath = Path.Combine(tempDir, "RdpSync.db") };
                var cfgSvc = new ConfigurationService(km, cfg);
                cfgSvc.WebDav.Url = baseUrl;
                cfgSvc.WebDav.UserName = "testuser";
                cfgSvc.WebDav.SetPlainPassword("Pass#1234");

                var dsSvc = new DataSourceService();
                var dbStatus = dsSvc.InitLocalDataSource(cfgSvc.LocalDataSource);
                Assert.AreEqual(EnumDatabaseStatus.OK, dbStatus.Status);

                var globalData = new GlobalData(cfgSvc);
                globalData.SetDataSourceService(dsSvc);

                var rdpA = new RDP
                {
                    DisplayName = "Alpha Box",
                    Address = "10.10.0.1",
                    Port = "3389",
                    UserName = "devuser",
                    Password = "KeepMyLocalPassword!",
                    RdpWidth = 1920,
                    RdpHeight = 1080,
                    DataSource = cfgSvc.LocalDataSource
                };
                var rdpB = new RDP
                {
                    DisplayName = "Beta Box",
                    Address = "10.10.0.2",
                    Port = "3390",
                    UserName = "ubuntu",
                    Password = "BetaPassword!",
                    RdpWidth = 1600,
                    RdpHeight = 900,
                    DataSource = cfgSvc.LocalDataSource
                };

                Assert.IsTrue(cfgSvc.LocalDataSource.Database_InsertServer(rdpA).IsSuccess);
                Assert.IsTrue(cfgSvc.LocalDataSource.Database_InsertServer(rdpB).IsSuccess);

                // Put Beta Box before Alpha Box in custom ordering
                LocalityListViewService.Settings.ServerOrderBy = EnumServerOrderBy.Custom;
                LocalityListViewService.Settings.ServerCustomOrder.Clear();
                LocalityListViewService.Settings.ServerCustomOrder[rdpB.Id] = 0;
                LocalityListViewService.Settings.ServerCustomOrder[rdpA.Id] = 1;
                LocalityListViewService.Save();

                // Read servers without UI thread dependency by populating VmItemList directly from Database_GetServers
                var dbServers = cfgSvc.LocalDataSource.Database_GetServers().Items;
                globalData.VmItemList = dbServers.Select(s => new _1RM.View.ProtocolBaseViewModel(s)).ToList();

                var unrelated = new RDP
                {
                    DisplayName = "Other database", Address = "separate.invalid", UserName = "separate",
                    Password = "other-source-secret", DataSource = new SqliteSource("second-source")
                };
                globalData.VmItemList.Add(new _1RM.View.ProtocolBaseViewModel(unrelated));
                var manager = new RdpSyncWebDavManager(svc);
                var legacyUpload = await manager.ExecuteSyncAsync(SyncDirection.Upload, true, cfgSvc.WebDav, globalData, dsSvc);
                Assert.AreEqual(2, legacyUpload.TotalCount);
                var legacyBody = server.GetStored("/deep/nested/rdpsync/rdpsync_devices.json");
                Assert.IsFalse(legacyBody.Contains("separate.invalid") || legacyBody.Contains("other-source-secret"));
                Assert.IsTrue(legacyBody.Contains("KeepMyLocalPassword!"));

                // Another client won the first-create race. A retry must not discard its data.
                server.RejectMerge = true;
                var createdElsewhere = await Assert.ThrowsExceptionAsync<WebDavSyncException>(() =>
                    manager.ExecuteSyncAsync(SyncDirection.Merge, false, cfgSvc.WebDav, globalData, dsSvc));
                Assert.AreEqual(412, createdElsewhere.StatusCode);
                Assert.AreEqual(1, server.RejectedPutCount);
                Assert.AreEqual("*", server.LastIfNoneMatch);
                Assert.IsNull(server.LastIfMatch);
                server.RejectMerge = false;

                // 4. Upload passwordless profiles (rdpsync_profiles.json)
                var upRes = await manager.ExecuteSyncAsync(SyncDirection.Upload, includePasswords: false, cfgSvc.WebDav, globalData, dsSvc);
                Assert.AreEqual(2, upRes.TotalCount);
                Assert.IsNull(server.LastIfMatch);
                Assert.IsNull(server.LastIfNoneMatch);

                var cloudProfilesRaw = server.GetStored("/deep/nested/rdpsync/rdpsync_profiles.json");
                Assert.IsFalse(cloudProfilesRaw.Contains("KeepMyLocalPassword!", StringComparison.Ordinal));
                var cloudRoot = JObject.Parse(cloudProfilesRaw);
                Assert.AreEqual(1, cloudRoot["schema"]?.Value<int>());
                Assert.AreEqual("RdpSync", cloudRoot["app"]?.Value<string>());
                var cloudArr = (JArray)cloudRoot["devices"]!;
                Assert.AreEqual("Beta Box", cloudArr[0]?["name"]?.Value<string>(), "Custom sortOrder must place Beta Box at index 0.");
                Assert.AreEqual(0, cloudArr[0]?["sortOrder"]?.Value<int>());
                Assert.AreEqual("Alpha Box", cloudArr[1]?["name"]?.Value<string>());
                Assert.AreEqual(1, cloudArr[1]?["sortOrder"]?.Value<int>());

                // 5. Simulate Android editing Alpha Box's name & sortOrder=0 on WebDAV (without password) + adding Gamma Box
                cloudArr[1]!["name"] = "Alpha Box (Renamed on Android)";
                cloudArr[1]!["sortOrder"] = 0;
                cloudArr[0]!["sortOrder"] = 1;
                cloudArr.Add(new JObject
                {
                    ["id"] = 99,
                    ["name"] = "Gamma Android Phone Added",
                    ["host"] = "10.10.0.3",
                    ["port"] = 3389,
                    ["username"] = "android",
                    ["domain"] = "",
                    ["rdpServerName"] = "",
                    ["width"] = 1280,
                    ["height"] = 720,
                    ["sortOrder"] = 2
                });
                server.SetStored("/deep/nested/rdpsync/rdpsync_profiles.json", cloudRoot.ToString());

                // A stale revision must not insert Gamma into SQLite or reorder any local card.
                server.RejectMerge = true;
                var stale = await Assert.ThrowsExceptionAsync<WebDavSyncException>(() =>
                    manager.ExecuteSyncAsync(SyncDirection.Merge, false, cfgSvc.WebDav, globalData, dsSvc));
                Assert.AreEqual(412, stale.StatusCode);
                Assert.AreEqual(2, server.RejectedPutCount);
                Assert.AreEqual("\"server-version\"", server.LastIfMatch);
                Assert.IsNull(server.LastIfNoneMatch);
                Assert.AreEqual(2, cfgSvc.LocalDataSource.Database_GetServers().Items.Count);
                Assert.AreEqual(0, LocalityListViewService.Settings.ServerCustomOrder[rdpB.Id]);
                Assert.AreEqual(cloudRoot.ToString(), server.GetStored("/deep/nested/rdpsync/rdpsync_profiles.json"));
                server.RejectMerge = false;

                // 6. Download passwordless profiles -> must apply remote rename & new Gamma device WITHOUT wiping Alpha's local password!
                var downRes = await manager.ExecuteSyncAsync(SyncDirection.Download, includePasswords: false, cfgSvc.WebDav, globalData, dsSvc);
                Assert.AreEqual(3, downRes.TotalCount);

                var afterServers = cfgSvc.LocalDataSource.Database_GetServers().Items;
                Assert.AreEqual(3, afterServers.Count);

                var alphaAfter = (RDP)afterServers.First(x => ((RDP)x).Address == "10.10.0.1");
                alphaAfter.DecryptToConnectLevel();
                Assert.AreEqual("Alpha Box (Renamed on Android)", alphaAfter.DisplayName);
                Assert.AreEqual("KeepMyLocalPassword!", alphaAfter.Password, "Passwordless download must NEVER overwrite local password!");
                Assert.AreEqual(0, LocalityListViewService.Settings.ServerCustomOrder[alphaAfter.Id]);

                globalData.VmItemList = afterServers.Select(s => new _1RM.View.ProtocolBaseViewModel(s)).ToList();
                var merged = await manager.ExecuteSyncAsync(SyncDirection.Merge, false, cfgSvc.WebDav, globalData, dsSvc);
                Assert.AreEqual(3, merged.TotalCount);
                Assert.AreEqual("\"server-version\"", server.LastIfMatch);
                Assert.IsNull(server.LastIfNoneMatch);
                Assert.AreEqual(3, cfgSvc.LocalDataSource.Database_GetServers().Items.Count);
                Assert.IsFalse(server.SawCookie, "WebDAV sessions must not inherit a server cookie.");
            }
            finally
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }


        [TestMethod]
        public void RdpDefaultsPersistAndApplyToNewAndSyncedDevicesWithoutAllowingRemoteGrants()
        {
            var defaults = new RdpDefaultsConfig();
            Assert.IsTrue(defaults.EnableClipboard);
            Assert.IsFalse(defaults.EnableDiskDrives);
            Assert.AreEqual(ERdpFullScreenFlag.EnableFullScreen, defaults.RdpFullScreenFlag);

            var edited = new RDP
            {
                EnableClipboard = true,
                EnableDiskDrives = true,
                EnablePrinters = true,
                AudioRedirectionMode = EAudioRedirectionMode.LeaveOnRemote,
                RdpFullScreenFlag = ERdpFullScreenFlag.EnableFullAllScreens,
                IsConnWithFullScreen = true
            };
            defaults.CaptureFrom(edited);

            var nextDevice = new RDP();
            defaults.ApplyTo(nextDevice);
            Assert.IsTrue(nextDevice.EnableClipboard == true);
            Assert.IsTrue(nextDevice.EnableDiskDrives == true);
            Assert.IsTrue(nextDevice.EnablePrinters == true);
            Assert.AreEqual(EAudioRedirectionMode.LeaveOnRemote, nextDevice.AudioRedirectionMode);
            Assert.AreEqual(ERdpFullScreenFlag.EnableFullAllScreens, nextDevice.RdpFullScreenFlag);
            Assert.IsTrue(nextDevice.IsConnWithFullScreen == true);
            Assert.IsFalse(nextDevice.IsFullScreenWithConnectionBar == true);
        }

        [TestMethod]
        public async Task NonTruncatingWebDavServer_PadsShorterUploads_VerifiesReadBack_And_RecoversDamagedFilesOnUpload()
        {
            using var server = new MiniDavServer("testuser", "Pass#1234") { NonTruncatingPut = true };
            server.Start();
            var svc = new WebDavSyncService();
            var baseUrl = $"{server.BaseUrl}rdpsync/";

            var twoArr = RdpSyncWebDavManager.RecordsToJsonArray(new[]
            {
                new WebDavDeviceRecord
                {
                    Id = 1, Name = "Primary Desktop", Host = "10.0.0.10", Port = 3389,
                    Username = "admin", Password = "keep-active-password", PasswordProvided = true
                },
                new WebDavDeviceRecord
                {
                    Id = 2, Name = "Secondary Desktop With Extra Length", Host = "10.0.0.11", Port = 3389,
                    Username = "admin", Password = "retired-password-must-be-wiped", PasswordProvided = true
                }
            }, includePasswords: true);
            await svc.SyncToCloudAsync(twoArr, baseUrl, "testuser", "Pass#1234", SyncFile.LegacyWithPasswords);
            const string filePath = "/rdpsync/rdpsync_devices.json";
            var initialBytes = Encoding.UTF8.GetByteCount(server.GetStored(filePath));

            var oneArr = RdpSyncWebDavManager.RecordsToJsonArray(new[]
            {
                new WebDavDeviceRecord
                {
                    Id = 1, Name = "Primary Desktop", Host = "10.0.0.10", Port = 3389,
                    Username = "admin", Password = "keep-active-password", PasswordProvided = true
                }
            }, includePasswords: true);
            await svc.SyncToCloudAsync(oneArr, baseUrl, "testuser", "Pass#1234", SyncFile.LegacyWithPasswords);
            var padded = server.GetStored(filePath);
            Assert.AreEqual(initialBytes, Encoding.UTF8.GetByteCount(padded));
            Assert.AreEqual(' ', padded[^1]);
            Assert.IsFalse(padded.Contains("retired-password-must-be-wiped", StringComparison.Ordinal));
            Assert.AreEqual(1, (await svc.SyncFromCloudAsync(baseUrl, "testuser", "Pass#1234", SyncFile.LegacyWithPasswords)).Count);

            var clean = padded.TrimEnd(' ');
            server.SetStored(filePath, clean + clean[^8..]);
            Assert.AreEqual(1, (await svc.SyncFromCloudAsync(baseUrl, "testuser", "Pass#1234", SyncFile.LegacyWithPasswords)).Count);

            server.SetStored(filePath, padded + "}damaged-tail");
            await Assert.ThrowsExceptionAsync<WebDavSyncException>(() =>
                svc.SyncFromCloudAsync(baseUrl, "testuser", "Pass#1234", SyncFile.LegacyWithPasswords));
            await svc.SyncToCloudAsync(oneArr, baseUrl, "testuser", "Pass#1234", SyncFile.LegacyWithPasswords);
            Assert.AreEqual(initialBytes + 13, Encoding.UTF8.GetByteCount(server.GetStored(filePath)));
            Assert.AreEqual(1, (await svc.SyncFromCloudAsync(baseUrl, "testuser", "Pass#1234", SyncFile.LegacyWithPasswords)).Count);

            server.TamperReadBack = true;
            var mismatch = await Assert.ThrowsExceptionAsync<WebDavSyncException>(() =>
                svc.SyncToCloudAsync(oneArr, baseUrl, "testuser", "Pass#1234", SyncFile.Profiles));
            StringAssert.Contains(mismatch.Message, "回读校验");
        }

        private sealed class MiniDavServer : IDisposable
        {
            private readonly HttpListener _listener = new();
            private readonly string _expectedAuth;
            public volatile bool SawCookie;
            public volatile bool RejectMerge;
            public volatile bool NonTruncatingPut;
            public volatile bool TamperReadBack;
            public int RejectedPutCount { get; private set; }
            public string? LastIfMatch { get; private set; }
            public string? LastIfNoneMatch { get; private set; }
            private readonly ConcurrentDictionary<string, string> _files = new(StringComparer.OrdinalIgnoreCase);
            private readonly ConcurrentDictionary<string, bool> _dirs = new(StringComparer.OrdinalIgnoreCase);
            private CancellationTokenSource? _cts;
            public int Port { get; }
            public string BaseUrl => $"http://127.0.0.1:{Port}/";

            public MiniDavServer(string user, string pass)
            {
                using var tcp = new TcpListener(IPAddress.Loopback, 0);
                tcp.Start();
                Port = ((IPEndPoint)tcp.LocalEndpoint).Port;
                tcp.Stop();
                _expectedAuth = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{pass}"));
                _dirs["/"] = true;
                _listener.Prefixes.Add(BaseUrl);
            }

            public string GetStored(string path) => _files.TryGetValue("/" + path.Trim('/'), out var v) ? v : string.Empty;
            public void SetStored(string path, string content) => _files["/" + path.Trim('/')] = content;

            public void Start()
            {
                _cts = new CancellationTokenSource();
                _listener.Start();
                _ = Task.Run(async () =>
                {
                    while (!_cts.IsCancellationRequested && _listener.IsListening)
                    {
                        HttpListenerContext ctx;
                        try { ctx = await _listener.GetContextAsync(); } catch { break; }
                        var req = ctx.Request;
                        var resp = ctx.Response;
                        try
                        {
                            if (req.Headers["Authorization"] != _expectedAuth)
                            {
                                resp.StatusCode = 401;
                                resp.Close();
                                continue;
                            }
                            if (!string.IsNullOrEmpty(req.Headers["Cookie"])) SawCookie = true;
                            resp.AppendHeader("Set-Cookie", "dav=unrelated; Path=/");
                            var p = req.Url?.AbsolutePath ?? "/";
                            var dk = p.TrimEnd('/') + "/";
                            var fk = "/" + p.Trim('/');
                            switch (req.HttpMethod.ToUpperInvariant())
                            {
                                case "PROPFIND":
                                    resp.StatusCode = (_dirs.ContainsKey(dk) || _files.ContainsKey(fk)) ? 207 : 404;
                                    break;
                                case "MKCOL":
                                    _dirs[dk] = true;
                                    resp.StatusCode = 201;
                                    break;
                                case "PUT":
                                    LastIfMatch = req.Headers["If-Match"];
                                    LastIfNoneMatch = req.Headers["If-None-Match"];
                                    if (RejectMerge)
                                    {
                                        RejectedPutCount++;
                                        resp.StatusCode = 412;
                                        break;
                                    }
                                    using (var ms = new MemoryStream())
                                    {
                                        await req.InputStream.CopyToAsync(ms);
                                        var incoming = ms.ToArray();
                                        if (NonTruncatingPut && _files.TryGetValue(fk, out var prevStr))
                                        {
                                            var prevBytes = Encoding.UTF8.GetBytes(prevStr);
                                            if (prevBytes.Length > incoming.Length)
                                            {
                                                Buffer.BlockCopy(incoming, 0, prevBytes, 0, incoming.Length);
                                                _files[fk] = Encoding.UTF8.GetString(prevBytes);
                                            }
                                            else _files[fk] = Encoding.UTF8.GetString(incoming);
                                        }
                                        else _files[fk] = Encoding.UTF8.GetString(incoming);
                                    }
                                    resp.StatusCode = 201;
                                    break;
                                case "GET":
                                    if (_files.TryGetValue(fk, out var body))
                                    {
                                        resp.Headers["ETag"] = "\"server-version\"";
                                        var b = Encoding.UTF8.GetBytes(TamperReadBack ? body + "!" : body);
                                        resp.StatusCode = 200;
                                        await resp.OutputStream.WriteAsync(b);
                                    }
                                    else resp.StatusCode = 404;
                                    break;
                                case "DELETE":
                                    _files.TryRemove(fk, out _);
                                    resp.StatusCode = 204;
                                    break;
                                default:
                                    resp.StatusCode = 405;
                                    break;
                            }
                        }
                        finally { try { resp.Close(); } catch { } }
                    }
                });
            }

            public void Dispose()
            {
                try { _cts?.Cancel(); } catch { }
                try { _listener.Stop(); _listener.Close(); } catch { }
            }
        }
    }
}

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using _1RM.Model;
using _1RM.Model.Protocol;
using _1RM.Model.Protocol.Base;
using _1RM.Service.DataSource;
using _1RM.Service.Locality;
using Newtonsoft.Json.Linq;

namespace _1RM.Service.Sync
{
    public sealed class WebDavDeviceRecord
    {
        public long Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public string Host { get; set; } = string.Empty;
        public int Port { get; set; } = 3389;
        public string Username { get; set; } = "Administrator";
        public string Password { get; set; } = string.Empty;
        public bool PasswordProvided { get; set; }
        public string Domain { get; set; } = string.Empty;
        public string RdpServerName { get; set; } = string.Empty;
        public int Width { get; set; } = 1280;
        public int Height { get; set; } = 720;
        public int SortOrder { get; set; }
        public JObject? WindowsMeta { get; set; }

        public string StableIdentity =>
            DeviceIdentity.BuildStableIdentity(Host, Port, Username, Domain, RdpServerName);
    }

    public sealed class DeviceSyncResult
    {
        public string Message { get; }
        public int TotalCount { get; }

        public DeviceSyncResult(string message, int totalCount)
        {
            Message = message;
            TotalCount = totalCount;
        }
    }

    /// <summary>
    /// Bidirectional sync coordinator matching rdpsync-android SyncManager.kt &amp; SyncPolicy.kt.
    /// Synchronizes device profiles, passwords (optional), custom card ordering (sortOrder),
    /// and lossless Windows-specific metadata (windowsMeta).
    /// </summary>
    public sealed class RdpSyncWebDavManager
    {
        private readonly WebDavSyncService _webDav;

        public RdpSyncWebDavManager(WebDavSyncService? webDav = null)
        {
            _webDav = webDav ?? new WebDavSyncService();
        }

        public static List<WebDavDeviceRecord> MergeRecords(
            IReadOnlyList<WebDavDeviceRecord> local,
            IReadOnlyList<WebDavDeviceRecord> remote)
        {
            // Exact SyncPolicy.kt rule: remote inserted first, then local overwrites matching stableIdentity (local edits win).
            var map = new Dictionary<string, WebDavDeviceRecord>(StringComparer.Ordinal);
            var insertionOrder = new List<string>();

            void Put(WebDavDeviceRecord rec)
            {
                var key = rec.StableIdentity;
                if (!map.ContainsKey(key))
                    insertionOrder.Add(key);
                map[key] = rec;
            }

            foreach (var r in remote) Put(r);
            foreach (var l in local) Put(l);

            return insertionOrder
                .Select(k => map[k])
                .OrderBy(d => d.SortOrder)
                .ThenBy(d => (d.Name ?? string.Empty).ToLowerInvariant(), StringComparer.Ordinal)
                .ThenBy(d => d.Host ?? string.Empty, StringComparer.Ordinal)
                .ThenBy(d => d.Port)
                .Select((d, idx) =>
                {
                    d.SortOrder = idx;
                    return d;
                })
                .ToList();
        }

        public static JArray RecordsToJsonArray(IEnumerable<WebDavDeviceRecord> records, bool includePasswords)
        {
            var sorted = records
                .OrderBy(d => d.SortOrder)
                .ThenBy(d => (d.Name ?? string.Empty).ToLowerInvariant(), StringComparer.Ordinal)
                .ThenBy(d => d.Host ?? string.Empty, StringComparer.Ordinal)
                .ThenBy(d => d.Port)
                .ToList();

            var arr = new JArray();
            for (int i = 0; i < sorted.Count; i++)
            {
                var d = sorted[i];
                var username = string.IsNullOrWhiteSpace(d.Username) ? "Administrator" : d.Username.Trim();
                var obj = new JObject
                {
                    ["id"] = d.Id > 0 ? d.Id : i + 1,
                    ["name"] = string.IsNullOrWhiteSpace(d.Name) ? d.Host : d.Name,
                    ["host"] = d.Host.Trim(),
                    ["port"] = Math.Clamp(d.Port, 1, 65535),
                    ["username"] = username,
                    ["domain"] = d.Domain ?? string.Empty,
                    ["rdpServerName"] = d.RdpServerName ?? string.Empty,
                    ["width"] = Math.Max(320, d.Width),
                    ["height"] = Math.Max(240, d.Height),
                    ["sortOrder"] = d.SortOrder >= 0 ? d.SortOrder : i
                };
                if (includePasswords)
                {
                    obj["password"] = d.Password ?? string.Empty;
                }
                if (d.WindowsMeta != null && d.WindowsMeta.HasValues)
                {
                    obj["windowsMeta"] = d.WindowsMeta.DeepClone();
                }
                arr.Add(obj);
            }
            return arr;
        }

        public static List<WebDavDeviceRecord> ParseRemoteRecords(IReadOnlyList<JObject> objects, bool includePasswords)
        {
            var list = new List<WebDavDeviceRecord>(objects.Count);
            for (int index = 0; index < objects.Count; index++)
            {
                var obj = objects[index];
                var host = ReadStringField(obj, "host", required: true).Trim();
                var username = ReadStringField(obj, "username", required: true).Trim();
                if (string.IsNullOrEmpty(host) || string.IsNullOrEmpty(username))
                    throw WebDavSyncException.InvalidFormat();

                bool hasPassword = includePasswords && obj.TryGetValue("password", out var pwTok) && pwTok.Type != JTokenType.Null;
                string password = hasPassword ? ReadStringField(obj, "password", required: true) : string.Empty;

                int port = ReadIntField(obj, "port", 3389);
                port = Math.Clamp(port, 1, 65535);
                int width = Math.Max(320, ReadIntField(obj, "width", 1280));
                int height = Math.Max(240, ReadIntField(obj, "height", 720));
                int sortOrder = Math.Max(0, ReadIntField(obj, "sortOrder", index));

                var name = ReadStringField(obj, "name", required: false);
                if (string.IsNullOrWhiteSpace(name))
                    name = host;

                JObject? winMeta = obj["windowsMeta"] as JObject;

                list.Add(new WebDavDeviceRecord
                {
                    Id = 0,
                    Name = name,
                    Host = host,
                    Port = port,
                    Username = username,
                    Password = password,
                    PasswordProvided = hasPassword,
                    Domain = ReadStringField(obj, "domain", required: false),
                    RdpServerName = ReadStringField(obj, "rdpServerName", required: false),
                    Width = width,
                    Height = height,
                    SortOrder = sortOrder,
                    WindowsMeta = winMeta != null ? (JObject)winMeta.DeepClone() : null
                });
            }
            return list;
        }

        public static WebDavDeviceRecord? ServerToRecord(ProtocolBase server, int sortOrder)
        {
            if (server is not ProtocolBaseWithAddressPort addrServer)
                return null;

            var clone = (ProtocolBaseWithAddressPort)addrServer.Clone();
            clone.DecryptToConnectLevel();

            var host = (clone.Address ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(host))
                return null;

            int port = clone.GetPort();
            if (port <= 0 || port > 65535) port = 3389;

            string rawUser = (clone as ProtocolBaseWithAddressPortUserPwd)?.UserName?.Trim() ?? string.Empty;
            bool emptyUser = string.IsNullOrEmpty(rawUser);
            string username = emptyUser ? "Administrator" : rawUser;
            string password = (clone as ProtocolBaseWithAddressPortUserPwd)?.Password ?? string.Empty;

            string domain = string.Empty;
            string rdpServerName = string.Empty;
            int width = 1280;
            int height = 720;

            var meta = new JObject
            {
                ["protocol"] = clone.Protocol,
                ["ulid"] = clone.Id,
                ["emptyUser"] = emptyUser
            };

            if (clone.Tags != null && clone.Tags.Count > 0)
                meta["tags"] = new JArray(clone.Tags);
            if (!string.IsNullOrEmpty(clone.Note))
                meta["note"] = clone.Note;
            if (!string.IsNullOrEmpty(clone.ColorHex))
                meta["colorHex"] = clone.ColorHex;

            if (clone is RDP rdp)
            {
                domain = rdp.Domain ?? string.Empty;
                rdpServerName = rdp.LoadBalanceInfo ?? string.Empty;
                width = (rdp.RdpWidth ?? 1280) >= 320 ? rdp.RdpWidth!.Value : 1280;
                height = (rdp.RdpHeight ?? 720) >= 240 ? rdp.RdpHeight!.Value : 720;
                meta["rdpResizeMode"] = (int)(rdp.RdpWindowResizeMode ?? ERdpWindowResizeMode.AutoResize);
                meta["rdpFullScreenFlag"] = (int)(rdp.RdpFullScreenFlag ?? ERdpFullScreenFlag.EnableFullScreen);
                meta["enableClipboard"] = rdp.EnableClipboard ?? true;
                meta["enableDiskDrives"] = rdp.EnableDiskDrives ?? false;
            }

            return new WebDavDeviceRecord
            {
                Id = Math.Abs((long)clone.Id.GetHashCode()) + 1,
                Name = string.IsNullOrWhiteSpace(clone.DisplayName) ? host : clone.DisplayName,
                Host = host,
                Port = port,
                Username = username,
                Password = password,
                PasswordProvided = true,
                Domain = domain,
                RdpServerName = rdpServerName,
                Width = width,
                Height = height,
                SortOrder = sortOrder,
                WindowsMeta = meta
            };
        }

        public static ProtocolBase CreateOrUpdateServerFromRecord(WebDavDeviceRecord rec, ProtocolBase? existing)
        {
            string requestedProtocol = rec.WindowsMeta?["protocol"]?.Value<string>() ?? RDP.ProtocolName;
            bool emptyUser = rec.WindowsMeta?["emptyUser"]?.Value<bool>() == true;
            string effectiveUser = emptyUser ? string.Empty : rec.Username;

            ProtocolBase target;
            if (existing != null)
            {
                target = (ProtocolBase)existing.Clone();
                target.DecryptToConnectLevel();
            }
            else
            {
                target = string.Equals(requestedProtocol, SSH.ProtocolName, StringComparison.OrdinalIgnoreCase)
                    ? new SSH()
                    : string.Equals(requestedProtocol, VNC.ProtocolName, StringComparison.OrdinalIgnoreCase)
                        ? new VNC()
                        : new RDP();
                target.Id = string.Empty; // Let SQLite assign a fresh ULID on insert
            }

            target.DisplayName = string.IsNullOrWhiteSpace(rec.Name) ? rec.Host : rec.Name;

            if (target is ProtocolBaseWithAddressPort addr)
            {
                addr.Address = rec.Host;
                addr.Port = rec.Port.ToString(CultureInfo.InvariantCulture);
            }

            if (target is ProtocolBaseWithAddressPortUserPwd cred)
            {
                cred.UserName = effectiveUser;
                // Never overwrite an existing local password when importing a passwordless profile!
                if (rec.PasswordProvided)
                {
                    cred.Password = rec.Password;
                }
                else if (existing == null)
                {
                    cred.Password = string.Empty;
                }
            }

            if (target is RDP rdp)
            {
                rdp.Domain = rec.Domain ?? string.Empty;
                rdp.LoadBalanceInfo = rec.RdpServerName ?? string.Empty;
                rdp.RdpWidth = Math.Max(320, rec.Width);
                rdp.RdpHeight = Math.Max(240, rec.Height);

                if (existing == null)
                {
                    // Sensible desktop default when importing from Android: auto-resize window unless specified
                    rdp.RdpWindowResizeMode = ERdpWindowResizeMode.AutoResize;
                    rdp.RdpFullScreenFlag = ERdpFullScreenFlag.Disable;
                }

                if (rec.WindowsMeta != null)
                {
                    if (rec.WindowsMeta["rdpResizeMode"] != null)
                        rdp.RdpWindowResizeMode = (ERdpWindowResizeMode)rec.WindowsMeta["rdpResizeMode"]!.Value<int>();
                    if (rec.WindowsMeta["rdpFullScreenFlag"] != null)
                        rdp.RdpFullScreenFlag = (ERdpFullScreenFlag)rec.WindowsMeta["rdpFullScreenFlag"]!.Value<int>();
                    if (rec.WindowsMeta["enableClipboard"] != null)
                        rdp.EnableClipboard = rec.WindowsMeta["enableClipboard"]!.Value<bool>();
                    if (rec.WindowsMeta["enableDiskDrives"] != null)
                        rdp.EnableDiskDrives = rec.WindowsMeta["enableDiskDrives"]!.Value<bool>();
                }
            }

            if (rec.WindowsMeta != null)
            {
                if (rec.WindowsMeta["tags"] is JArray tagsArr)
                    target.Tags = tagsArr.Values<string>().Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t!).ToList();
                if (rec.WindowsMeta["note"] != null)
                    target.Note = rec.WindowsMeta["note"]!.Value<string>() ?? string.Empty;
                if (rec.WindowsMeta["colorHex"] != null)
                    target.ColorHex = rec.WindowsMeta["colorHex"]!.Value<string>() ?? string.Empty;
            }

            return target;
        }

        public async Task<DeviceSyncResult> ExecuteSyncAsync(
            SyncDirection direction,
            bool includePasswords,
            WebDavConfig config,
            GlobalData appData,
            DataSourceService sourceService,
            CancellationToken ct = default)
        {
            var password = config.GetPlainPassword(out var unavailable);
            if (unavailable || string.IsNullOrWhiteSpace(config.Url) || string.IsNullOrWhiteSpace(config.UserName) || string.IsNullOrEmpty(password))
                throw WebDavSyncException.ConfigurationRequired();

            var localSource = sourceService.LocalDataSource
                ?? throw new WebDavSyncException("本地 SQLite 数据源未就绪。");

            var syncFile = includePasswords ? SyncFile.LegacyWithPasswords : SyncFile.Profiles;

            var currentVms = appData.VmItemList
                .OrderBy(v => LocalityListViewService.Settings.ServerCustomOrder.TryGetValue(v.Id, out var ord) ? ord : v.CustomOrder)
                .ThenBy(v => v.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var localRecords = new List<WebDavDeviceRecord>();
            var identityToExistingServer = new Dictionary<string, ProtocolBase>(StringComparer.Ordinal);
            for (int i = 0; i < currentVms.Count; i++)
            {
                var rec = ServerToRecord(currentVms[i].Server, i);
                if (rec != null)
                {
                    localRecords.Add(rec);
                    identityToExistingServer[rec.StableIdentity] = currentVms[i].Server;
                }
            }

            if (direction == SyncDirection.Upload)
            {
                var payload = RecordsToJsonArray(localRecords, includePasswords);
                await _webDav.SyncToCloudAsync(payload, config.Url, config.UserName, password, syncFile, ct).ConfigureAwait(false);
                var msg = $"已上传 {localRecords.Count} 台设备至 {syncFile.FileName()}（{(includePasswords ? "含密码" : "仅配置不含密码")}）";
                RecordSyncSuccess(config, msg);
                return new DeviceSyncResult(msg, localRecords.Count);
            }

            if (direction == SyncDirection.Download)
            {
                var rawRemote = await _webDav.SyncFromCloudAsync(config.Url, config.UserName, password, syncFile, missingIsEmpty: false, ct).ConfigureAwait(false);
                var remoteRecords = ParseRemoteRecords(rawRemote, includePasswords)
                    .OrderBy(r => r.SortOrder)
                    .ThenBy(r => r.Name.ToLowerInvariant(), StringComparer.Ordinal)
                    .ThenBy(r => r.Host, StringComparer.Ordinal)
                    .ToList();

                var orderedIds = new List<string>();
                var touchedIdentities = new HashSet<string>(StringComparer.Ordinal);

                foreach (var remoteRec in remoteRecords)
                {
                    touchedIdentities.Add(remoteRec.StableIdentity);
                    if (identityToExistingServer.TryGetValue(remoteRec.StableIdentity, out var existing))
                    {
                        var updated = CreateOrUpdateServerFromRecord(remoteRec, existing);
                        updated.DataSource = localSource;
                        localSource.Database_UpdateServer(new[] { updated });
                        orderedIds.Add(existing.Id);
                    }
                    else
                    {
                        var created = CreateOrUpdateServerFromRecord(remoteRec, null);
                        created.DataSource = localSource;
                        localSource.Database_InsertServer(created);
                        orderedIds.Add(created.Id);
                    }
                }

                // Retain unmatched local servers after imported ones (exact Android download behavior)
                foreach (var vm in currentVms)
                {
                    var rec = ServerToRecord(vm.Server, 0);
                    if (rec == null || !touchedIdentities.Contains(rec.StableIdentity))
                    {
                        orderedIds.Add(vm.Id);
                    }
                }

                PersistCustomOrderAndReload(orderedIds, appData);
                var msg = $"已从 {syncFile.FileName()} 导入 {remoteRecords.Count} 台设备（本机未匹配设备保留，缺失密码不覆盖本机密码）";
                RecordSyncSuccess(config, msg);
                return new DeviceSyncResult(msg, remoteRecords.Count);
            }

            // Merge: bidirectional merge (local edits win on conflict, new remote devices imported, merged list pushed to cloud)
            {
                var rawRemote = await _webDav.SyncFromCloudAsync(config.Url, config.UserName, password, syncFile, missingIsEmpty: true, ct).ConfigureAwait(false);
                var remoteRecords = ParseRemoteRecords(rawRemote, includePasswords);
                var merged = MergeRecords(localRecords, remoteRecords);

                var orderedIds = new List<string>(merged.Count);
                foreach (var rec in merged)
                {
                    if (identityToExistingServer.TryGetValue(rec.StableIdentity, out var existing))
                    {
                        orderedIds.Add(existing.Id);
                    }
                    else
                    {
                        var created = CreateOrUpdateServerFromRecord(rec, null);
                        created.DataSource = localSource;
                        localSource.Database_InsertServer(created);
                        orderedIds.Add(created.Id);
                    }
                }

                var payload = RecordsToJsonArray(merged, includePasswords);
                await _webDav.SyncToCloudAsync(payload, config.Url, config.UserName, password, syncFile, ct).ConfigureAwait(false);

                PersistCustomOrderAndReload(orderedIds, appData);
                var msg = $"已双向合并 {merged.Count} 台设备并同步排序至 {syncFile.FileName()}";
                RecordSyncSuccess(config, msg);
                return new DeviceSyncResult(msg, merged.Count);
            }
        }

        private static void PersistCustomOrderAndReload(IReadOnlyList<string> orderedServerIds, GlobalData appData)
        {
            LocalityListViewService.Settings.ServerOrderBy = EnumServerOrderBy.Custom;
            LocalityListViewService.Settings.ServerCustomOrder.Clear();
            for (int i = 0; i < orderedServerIds.Count; i++)
            {
                var id = orderedServerIds[i];
                if (!string.IsNullOrEmpty(id))
                    LocalityListViewService.Settings.ServerCustomOrder[id] = i;
            }
            LocalityListViewService.Save();
            appData.ReloadAll(force: true);
        }

        private static void RecordSyncSuccess(WebDavConfig config, string summary)
        {
            config.LastSyncSummary = summary;
            config.LastSyncTime = DateTime.Now;
            IoC.TryGet<ConfigurationService>()?.Save();
        }

        private static string ReadStringField(JObject obj, string name, bool required)
        {
            if (!obj.TryGetValue(name, out var token) || token.Type == JTokenType.Null)
            {
                if (required) throw WebDavSyncException.InvalidFormat();
                return string.Empty;
            }
            if (token.Type != JTokenType.String)
                throw WebDavSyncException.InvalidFormat();
            return token.Value<string>() ?? string.Empty;
        }

        private static int ReadIntField(JObject obj, string name, int defaultValue)
        {
            if (!obj.TryGetValue(name, out var token) || token.Type == JTokenType.Null)
                return defaultValue;
            if (token.Type == JTokenType.Integer)
                return token.Value<int>();
            throw WebDavSyncException.InvalidFormat();
        }
    }
}

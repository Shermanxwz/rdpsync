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
using _1RM.Utils;
using Newtonsoft.Json.Linq;

namespace _1RM.Service.Sync
{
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
    /// and an explicit subset of Windows display preferences (windowsMeta).
    /// </summary>
    public sealed partial class RdpSyncWebDavManager
    {
        private readonly WebDavSyncService _webDav;

        public RdpSyncWebDavManager(WebDavSyncService? webDav = null)
        {
            _webDav = webDav ?? new WebDavSyncService();
        }

        public static WebDavDeviceRecord? ServerToRecord(ProtocolBase server, int sortOrder, bool includePasswords = false)
        {
            if (server is not RDP rdp) return null;
            var host = (rdp.Address ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(host)) return null;
            int port = rdp.GetPort();
            if (port <= 0 || port > 65535) port = 3389;

            string rawUser = rdp.UserName?.Trim() ?? string.Empty;
            string password = string.Empty;
            if (includePasswords)
            {
                if (rdp.MissingProfilePassword && string.IsNullOrEmpty(rdp.Password))
                    throw new WebDavSyncException("本机有尚未填写密码的 RDP 资料，已停止含密码同步。");
                password = UnSafeStringEncipher.IsProtected(rdp.Password)
                    ? UnSafeStringEncipher.SimpleDecrypt(rdp.Password)
                        ?? throw new WebDavSyncException("无法解密本机 RDP 密码，已停止含密码同步。")
                    : rdp.Password ?? string.Empty;
            }

            var meta = new JObject
            {
                ["protocol"] = rdp.Protocol,
                ["emptyUser"] = rawUser.Length == 0,
                ["rdpResizeMode"] = (int)(rdp.RdpWindowResizeMode ?? ERdpWindowResizeMode.AutoResize),
                ["rdpFullScreenFlag"] = (int)(rdp.RdpFullScreenFlag ?? ERdpFullScreenFlag.EnableFullScreen)
            };
            if (!string.IsNullOrEmpty(rdp.ColorHex)) meta["colorHex"] = rdp.ColorHex;

            return new WebDavDeviceRecord
            {
                Id = (long)sortOrder + 1,
                Name = string.IsNullOrWhiteSpace(rdp.DisplayName) ? host : rdp.DisplayName,
                Host = host,
                Port = port,
                Username = rawUser.Length == 0 ? "Administrator" : rawUser,
                Password = password,
                PasswordProvided = includePasswords,
                Domain = rdp.Domain ?? string.Empty,
                RdpServerName = rdp.SyncedServerName ?? string.Empty,
                Width = rdp.RdpWidth is >= 320 ? rdp.RdpWidth.Value : 1280,
                Height = rdp.RdpHeight is >= 240 ? rdp.RdpHeight.Value : 720,
                SortOrder = sortOrder,
                WindowsMeta = meta
            };
        }

        public static ProtocolBase CreateOrUpdateServerFromRecord(WebDavDeviceRecord rec, ProtocolBase? existing)
        {
            if (existing is not null and not RDP) throw WebDavSyncException.InvalidFormat();
            RequireRdp(rec.WindowsMeta?["protocol"]);
            bool emptyUser = rec.WindowsMeta?["emptyUser"]?.Value<bool>() == true;
            string effectiveUser = emptyUser ? string.Empty : rec.Username;

            ProtocolBase target;
            if (existing != null)
            {
                target = (ProtocolBase)existing.Clone();
                // Keep untouched DPAPI fields byte-for-byte, including unreadable
                // credentials, gateway secrets and alternate logins.
            }
            else
            {
                var freshRdp = new RDP();
                var rdpDefaults = IoC.TryGet<ConfigurationService>()?.RdpDefaults ?? new RdpDefaultsConfig();
                rdpDefaults.ApplyTo(freshRdp);
                target = freshRdp;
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
                rdp.SyncedServerName = rec.RdpServerName ?? string.Empty;
                if (rec.PasswordProvided)
                {
                    if (rdp.MissingProfilePassword) rdp.AskPasswordWhenConnect = false;
                    rdp.MissingProfilePassword = false;
                }
                else if (existing == null)
                {
                    rdp.MissingProfilePassword = true;
                    rdp.AskPasswordWhenConnect = true;
                }
                rdp.RdpWidth = Math.Max(320, rec.Width);
                rdp.RdpHeight = Math.Max(240, rec.Height);

                if (existing == null)
                {
                    // Sensible desktop default when importing from Android: auto-resize window unless specified
                    rdp.RdpWindowResizeMode = ERdpWindowResizeMode.AutoResize;
                    // Keep RdpFullScreenFlag from saved global RdpDefaultsConfig (default: EnableFullScreen).
                }

                if (rec.WindowsMeta != null)
                {
                    if (rec.WindowsMeta["rdpResizeMode"] != null)
                        rdp.RdpWindowResizeMode = (ERdpWindowResizeMode)rec.WindowsMeta["rdpResizeMode"]!.Value<int>();
                    if (rec.WindowsMeta["rdpFullScreenFlag"] != null)
                        rdp.RdpFullScreenFlag = (ERdpFullScreenFlag)rec.WindowsMeta["rdpFullScreenFlag"]!.Value<int>();
                }
            }

            if (rec.WindowsMeta != null)
            {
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
            // Keep one destination for both legs of a merge, and resume on the
            // caller's UI context before modifying bound collections.
            string url = config.Url;
            string userName = config.UserName;
            var password = config.GetPlainPassword(out var unavailable);
            if (unavailable || string.IsNullOrWhiteSpace(config.Url) || string.IsNullOrWhiteSpace(config.UserName) || string.IsNullOrEmpty(password))
                throw WebDavSyncException.ConfigurationRequired();

            var localSource = sourceService.LocalDataSource
                ?? throw new WebDavSyncException("本地 SQLite 数据源未就绪。");

            if (direction != SyncDirection.Upload && !localSource.IsWritable)
                throw new WebDavSyncException("本机数据库为只读，无法导入或合并。");

            var syncFile = includePasswords ? SyncFile.LegacyWithPasswords : SyncFile.Profiles;

            // Other databases can be mounted in the same window. They are never
            // part of the local SQLite user's DAV collection, even in legacy mode.
            var currentVms = appData.VmItemList
                .OrderBy(v => LocalityListViewService.Settings.ServerCustomOrder.TryGetValue(v.Id, out var ord) ? ord : v.CustomOrder)
                .ThenBy(v => v.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var localRecords = new List<WebDavDeviceRecord>();
            var identityToExistingServer = new Dictionary<string, ProtocolBase>(StringComparer.Ordinal);
            for (int i = 0; i < currentVms.Count; i++)
            {
                var server = currentVms[i].Server;
                if (!ReferenceEquals(server.DataSource, localSource)) continue;
                var rec = ServerToRecord(server, localRecords.Count, includePasswords && direction != SyncDirection.Download);
                if (rec != null)
                {
                    localRecords.Add(rec);
                    identityToExistingServer[rec.StableIdentity] = currentVms[i].Server;
                }
            }

            if (direction == SyncDirection.Upload)
            {
                var payload = RecordsToJsonArray(localRecords, includePasswords);
                await _webDav.SyncToCloudAsync(payload, url, userName, password, syncFile, ct);
                var msg = $"已上传 {localRecords.Count} 台设备至 {syncFile.FileName()}（{(includePasswords ? "含密码" : "仅配置不含密码")}）";
                RecordSyncSuccess(config, msg);
                return new DeviceSyncResult(msg, localRecords.Count);
            }

            if (direction == SyncDirection.Download)
            {
                var rawRemote = await _webDav.SyncFromCloudAsync(url, userName, password, syncFile, missingIsEmpty: false, ct);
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
                        if (!localSource.IsWritable || !localSource.Database_UpdateServer(new[] { updated }).IsSuccess)
                            throw new WebDavSyncException("本机数据库更新失败，导入未完成。");
                        orderedIds.Add(existing.Id);
                    }
                    else
                    {
                        var created = CreateOrUpdateServerFromRecord(remoteRec, null);
                        created.DataSource = localSource;
                        if (!localSource.IsWritable || !localSource.Database_InsertServer(created).IsSuccess)
                            throw new WebDavSyncException("本机数据库写入失败，导入未完成。");
                        orderedIds.Add(created.Id);
                    }
                }

                // Retain unmatched local servers after imported ones (exact Android download behavior)
                foreach (var vm in currentVms)
                {
                    var rec = ReferenceEquals(vm.Server.DataSource, localSource) ? ServerToRecord(vm.Server, 0) : null;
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
                // A failed or stale PUT must leave the database and the displayed order unchanged.
                var merged = await _webDav.MergeCloudAsync(url, userName, password, syncFile, rows =>
                {
                    var next = MergeRecords(localRecords, ParseRemoteRecords(rows, includePasswords));
                    return (RecordsToJsonArray(next, includePasswords), next);
                }, ct);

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
                        if (!localSource.IsWritable || !localSource.Database_InsertServer(created).IsSuccess)
                            throw new WebDavSyncException("本机数据库写入失败，导入未完成。");
                        orderedIds.Add(created.Id);
                    }
                }

                orderedIds.AddRange(currentVms.Where(vm => vm.Server is not RDP || !ReferenceEquals(vm.Server.DataSource, localSource)).Select(vm => vm.Id));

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
    }
}

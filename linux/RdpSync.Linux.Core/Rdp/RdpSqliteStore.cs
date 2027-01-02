// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RdpSync.Linux.Core.Platform;
using RdpSync.Linux.Core.Security;
using RdpSync.Linux.Core.Sync;

namespace RdpSync.Linux.Core.Rdp;

public sealed record DeviceSyncResult(string Message, int TotalCount);

public sealed class RdpSqliteStore
{
    private static readonly byte[] RdpPasswordEntropy = Encoding.UTF8.GetBytes("RdpSync.Linux.Rdp.Password.v1");
    private readonly string _dbPath;
    private readonly LinuxSecretProtector _protector;
    private readonly object _gate = new();

    public RdpSqliteStore(RdpSyncPaths paths, LinuxSecretProtector protector)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(protector);
        _dbPath = paths.SqliteDbPath;
        _protector = protector;
        InitializeSchema();
    }

    public string DatabasePath => _dbPath;

    private SqliteConnection OpenConnection()
    {
        var dir = Path.GetDirectoryName(_dbPath);
        if (!string.IsNullOrEmpty(dir))
            RdpSyncPaths.CreatePrivateDirectory(dir);

        var cs = new SqliteConnectionStringBuilder
        {
            DataSource = _dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        }.ToString();

        var conn = new SqliteConnection(cs);
        conn.Open();
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            try
            {
                if (File.Exists(_dbPath))
                    LinuxSecretProtector.EnforceOwnerOnlyFileMode(_dbPath);
            }
            catch
            {
            }
        }
        return conn;
    }

    private void InitializeSchema()
    {
        lock (_gate)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
CREATE TABLE IF NOT EXISTS RdpServers (
    Id TEXT PRIMARY KEY NOT NULL,
    Name TEXT NOT NULL,
    Host TEXT NOT NULL,
    Port INTEGER NOT NULL,
    Username TEXT NOT NULL,
    EncryptedPassword TEXT NOT NULL,
    MissingProfilePassword INTEGER NOT NULL DEFAULT 0,
    Domain TEXT NOT NULL DEFAULT '',
    RdpServerName TEXT NOT NULL DEFAULT '',
    Width INTEGER NOT NULL DEFAULT 1920,
    Height INTEGER NOT NULL DEFAULT 1080,
    ResizeMode INTEGER NOT NULL DEFAULT 0,
    FullScreenFlag INTEGER NOT NULL DEFAULT 1,
    ColorHex TEXT NOT NULL DEFAULT '',
    EnableClipboard INTEGER NOT NULL DEFAULT 1,
    EnableDiskDrives INTEGER NOT NULL DEFAULT 0,
    EnableDrivesPlugIn INTEGER NOT NULL DEFAULT 0,
    EnableAudioCapture INTEGER NOT NULL DEFAULT 0,
    EnablePrinters INTEGER NOT NULL DEFAULT 0,
    EnableCameras INTEGER NOT NULL DEFAULT 0,
    EnableSmartCards INTEGER NOT NULL DEFAULT 0,
    EnablePorts INTEGER NOT NULL DEFAULT 0,
    AudioMode INTEGER NOT NULL DEFAULT 0,
    SharedDirectory TEXT NOT NULL DEFAULT '',
    TagsJson TEXT NOT NULL DEFAULT '[]',
    SortOrder INTEGER NOT NULL DEFAULT 0
);";
            cmd.ExecuteNonQuery();
        }
    }

    public string ProtectRdpPassword(string? plainPassword) =>
        _protector.ProtectString(plainPassword, RdpPasswordEntropy);

    public string UnprotectRdpPassword(RdpDeviceProfile profile, out bool unavailable) =>
        _protector.UnprotectString(profile.EncryptedPassword, out unavailable, RdpPasswordEntropy);

    public IReadOnlyList<RdpDeviceProfile> LoadAll()
    {
        lock (_gate)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
SELECT Id, Name, Host, Port, Username, EncryptedPassword, MissingProfilePassword,
       Domain, RdpServerName, Width, Height, ResizeMode, FullScreenFlag, ColorHex,
       EnableClipboard, EnableDiskDrives, EnableDrivesPlugIn, EnableAudioCapture,
       EnablePrinters, EnableCameras, EnableSmartCards, EnablePorts, AudioMode,
       SharedDirectory, TagsJson, SortOrder
FROM RdpServers
ORDER BY SortOrder ASC, LOWER(Name) ASC, Host ASC, Port ASC;";

            using var reader = cmd.ExecuteReader();
            var list = new List<RdpDeviceProfile>();
            while (reader.Read())
            {
                var tagsRaw = reader.GetString(24);
                string[] tags;
                try
                {
                    tags = JsonConvert.DeserializeObject<string[]>(tagsRaw) ?? Array.Empty<string>();
                }
                catch
                {
                    tags = Array.Empty<string>();
                }

                list.Add(new RdpDeviceProfile
                {
                    Id = reader.GetString(0),
                    Name = reader.GetString(1),
                    Host = reader.GetString(2),
                    Port = reader.GetInt32(3),
                    Username = reader.GetString(4),
                    EncryptedPassword = reader.GetString(5),
                    MissingProfilePassword = reader.GetInt32(6) != 0,
                    Domain = reader.GetString(7),
                    RdpServerName = reader.GetString(8),
                    Width = reader.GetInt32(9),
                    Height = reader.GetInt32(10),
                    ResizeMode = (RdpResizeMode)reader.GetInt32(11),
                    FullScreenFlag = (RdpFullScreenFlag)reader.GetInt32(12),
                    ColorHex = reader.GetString(13),
                    EnableClipboard = reader.GetInt32(14) != 0,
                    EnableDiskDrives = reader.GetInt32(15) != 0,
                    EnableDrivesPlugIn = reader.GetInt32(16) != 0,
                    EnableAudioCapture = reader.GetInt32(17) != 0,
                    EnablePrinters = reader.GetInt32(18) != 0,
                    EnableCameras = reader.GetInt32(19) != 0,
                    EnableSmartCards = reader.GetInt32(20) != 0,
                    EnablePorts = reader.GetInt32(21) != 0,
                    AudioMode = (RdpAudioMode)reader.GetInt32(22),
                    SharedDirectory = reader.GetString(23),
                    Tags = tags,
                    SortOrder = reader.GetInt32(25),
                });
            }
            return list;
        }
    }

    public void Upsert(RdpDeviceProfile profile, string? newPlainPassword = null, bool clearPassword = false)
    {
        if (string.IsNullOrWhiteSpace(profile.Host))
            throw new ArgumentException("RDP 主机地址不能为空。");

        lock (_gate)
        {
            var encryptedPw = profile.EncryptedPassword;
            var missingPw = profile.MissingProfilePassword;
            if (clearPassword)
            {
                encryptedPw = string.Empty;
                missingPw = false;
            }
            else if (newPlainPassword != null)
            {
                encryptedPw = newPlainPassword.Length > 0 ? ProtectRdpPassword(newPlainPassword) : string.Empty;
                missingPw = false;
            }

            var updated = profile with
            {
                Id = string.IsNullOrWhiteSpace(profile.Id) ? Guid.NewGuid().ToString("D") : profile.Id,
                Name = string.IsNullOrWhiteSpace(profile.Name) ? profile.Host.Trim() : profile.Name.Trim(),
                Host = profile.Host.Trim(),
                Port = Math.Clamp(profile.Port, 1, 65535),
                Username = (profile.Username ?? string.Empty).Trim(),
                EncryptedPassword = encryptedPw,
                MissingProfilePassword = missingPw,
                Width = Math.Max(320, profile.Width),
                Height = Math.Max(240, profile.Height),
            };

            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();
            WriteRow(conn, tx, updated);
            tx.Commit();
        }
    }

    public void ReplaceAll(IReadOnlyList<RdpDeviceProfile> profiles)
    {
        lock (_gate)
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();
            using (var clearCmd = conn.CreateCommand())
            {
                clearCmd.Transaction = tx;
                clearCmd.CommandText = "DELETE FROM RdpServers;";
                clearCmd.ExecuteNonQuery();
            }
            for (int i = 0; i < profiles.Count; i++)
            {
                WriteRow(conn, tx, profiles[i] with { SortOrder = profiles[i].SortOrder >= 0 ? profiles[i].SortOrder : i });
            }
            tx.Commit();
        }
    }

    public void Delete(string id)
    {
        lock (_gate)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM RdpServers WHERE Id = $id;";
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
        }
    }

    private static void WriteRow(SqliteConnection conn, SqliteTransaction tx, RdpDeviceProfile p)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = @"
INSERT INTO RdpServers (
    Id, Name, Host, Port, Username, EncryptedPassword, MissingProfilePassword,
    Domain, RdpServerName, Width, Height, ResizeMode, FullScreenFlag, ColorHex,
    EnableClipboard, EnableDiskDrives, EnableDrivesPlugIn, EnableAudioCapture,
    EnablePrinters, EnableCameras, EnableSmartCards, EnablePorts, AudioMode,
    SharedDirectory, TagsJson, SortOrder
) VALUES (
    $Id, $Name, $Host, $Port, $Username, $EncryptedPassword, $MissingProfilePassword,
    $Domain, $RdpServerName, $Width, $Height, $ResizeMode, $FullScreenFlag, $ColorHex,
    $EnableClipboard, $EnableDiskDrives, $EnableDrivesPlugIn, $EnableAudioCapture,
    $EnablePrinters, $EnableCameras, $EnableSmartCards, $EnablePorts, $AudioMode,
    $SharedDirectory, $TagsJson, $SortOrder
)
ON CONFLICT(Id) DO UPDATE SET
    Name = excluded.Name,
    Host = excluded.Host,
    Port = excluded.Port,
    Username = excluded.Username,
    EncryptedPassword = excluded.EncryptedPassword,
    MissingProfilePassword = excluded.MissingProfilePassword,
    Domain = excluded.Domain,
    RdpServerName = excluded.RdpServerName,
    Width = excluded.Width,
    Height = excluded.Height,
    ResizeMode = excluded.ResizeMode,
    FullScreenFlag = excluded.FullScreenFlag,
    ColorHex = excluded.ColorHex,
    EnableClipboard = excluded.EnableClipboard,
    EnableDiskDrives = excluded.EnableDiskDrives,
    EnableDrivesPlugIn = excluded.EnableDrivesPlugIn,
    EnableAudioCapture = excluded.EnableAudioCapture,
    EnablePrinters = excluded.EnablePrinters,
    EnableCameras = excluded.EnableCameras,
    EnableSmartCards = excluded.EnableSmartCards,
    EnablePorts = excluded.EnablePorts,
    AudioMode = excluded.AudioMode,
    SharedDirectory = excluded.SharedDirectory,
    TagsJson = excluded.TagsJson,
    SortOrder = excluded.SortOrder;";

        cmd.Parameters.AddWithValue("$Id", p.Id);
        cmd.Parameters.AddWithValue("$Name", p.EffectiveDisplayName);
        cmd.Parameters.AddWithValue("$Host", p.Host.Trim());
        cmd.Parameters.AddWithValue("$Port", Math.Clamp(p.Port, 1, 65535));
        cmd.Parameters.AddWithValue("$Username", p.Username ?? string.Empty);
        cmd.Parameters.AddWithValue("$EncryptedPassword", p.EncryptedPassword ?? string.Empty);
        cmd.Parameters.AddWithValue("$MissingProfilePassword", p.MissingProfilePassword ? 1 : 0);
        cmd.Parameters.AddWithValue("$Domain", p.Domain ?? string.Empty);
        cmd.Parameters.AddWithValue("$RdpServerName", p.RdpServerName ?? string.Empty);
        cmd.Parameters.AddWithValue("$Width", Math.Max(320, p.Width));
        cmd.Parameters.AddWithValue("$Height", Math.Max(240, p.Height));
        cmd.Parameters.AddWithValue("$ResizeMode", (int)p.ResizeMode);
        cmd.Parameters.AddWithValue("$FullScreenFlag", (int)p.FullScreenFlag);
        cmd.Parameters.AddWithValue("$ColorHex", p.ColorHex ?? string.Empty);
        cmd.Parameters.AddWithValue("$EnableClipboard", p.EnableClipboard ? 1 : 0);
        cmd.Parameters.AddWithValue("$EnableDiskDrives", p.EnableDiskDrives ? 1 : 0);
        cmd.Parameters.AddWithValue("$EnableDrivesPlugIn", p.EnableDrivesPlugIn ? 1 : 0);
        cmd.Parameters.AddWithValue("$EnableAudioCapture", p.EnableAudioCapture ? 1 : 0);
        cmd.Parameters.AddWithValue("$EnablePrinters", p.EnablePrinters ? 1 : 0);
        cmd.Parameters.AddWithValue("$EnableCameras", p.EnableCameras ? 1 : 0);
        cmd.Parameters.AddWithValue("$EnableSmartCards", p.EnableSmartCards ? 1 : 0);
        cmd.Parameters.AddWithValue("$EnablePorts", p.EnablePorts ? 1 : 0);
        cmd.Parameters.AddWithValue("$AudioMode", (int)p.AudioMode);
        cmd.Parameters.AddWithValue("$SharedDirectory", p.SharedDirectory ?? string.Empty);
        cmd.Parameters.AddWithValue("$TagsJson", JsonConvert.SerializeObject(p.Tags ?? Array.Empty<string>()));
        cmd.Parameters.AddWithValue("$SortOrder", p.SortOrder);
        cmd.ExecuteNonQuery();
    }
}

public sealed class RdpWebDavManager
{
    private readonly WebDavSyncService _webDav;
    private readonly RdpSqliteStore _store;
    private readonly LinuxSecretProtector _protector;

    public RdpWebDavManager(RdpSqliteStore store, LinuxSecretProtector protector, WebDavSyncService? webDav = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _protector = protector ?? throw new ArgumentNullException(nameof(protector));
        _webDav = webDav ?? new WebDavSyncService();
    }

    public WebDavDeviceRecord ProfileToRecord(RdpDeviceProfile rdp, int sortOrder, bool includePasswords = false)
    {
        var host = (rdp.Host ?? string.Empty).Trim();
        var rawUser = (rdp.Username ?? string.Empty).Trim();
        var password = string.Empty;
        if (includePasswords)
        {
            if (rdp.MissingProfilePassword && string.IsNullOrEmpty(rdp.EncryptedPassword))
                throw new WebDavSyncException("本机有尚未填写密码的 RDP 资料，已停止含密码同步。");
            if (!string.IsNullOrEmpty(rdp.EncryptedPassword))
            {
                password = _store.UnprotectRdpPassword(rdp, out var unavailable);
                if (unavailable)
                    throw new WebDavSyncException("无法解密本机 RDP 密码，已停止含密码同步。");
            }
        }

        var meta = new JObject
        {
            ["protocol"] = "RDP",
            ["emptyUser"] = rawUser.Length == 0,
            ["rdpResizeMode"] = (int)rdp.ResizeMode,
            ["rdpFullScreenFlag"] = (int)rdp.FullScreenFlag,
        };
        if (!string.IsNullOrEmpty(rdp.ColorHex))
            meta["colorHex"] = rdp.ColorHex;

        return new WebDavDeviceRecord
        {
            Id = (long)sortOrder + 1,
            Name = rdp.EffectiveDisplayName,
            Host = host,
            Port = Math.Clamp(rdp.Port, 1, 65535),
            Username = rawUser.Length == 0 ? "Administrator" : rawUser,
            Password = password,
            PasswordProvided = includePasswords,
            Domain = rdp.Domain ?? string.Empty,
            RdpServerName = rdp.RdpServerName ?? string.Empty,
            Width = Math.Max(320, rdp.Width),
            Height = Math.Max(240, rdp.Height),
            SortOrder = sortOrder,
            WindowsMeta = meta
        };
    }

    public RdpDeviceProfile CreateOrUpdateProfileFromRecord(WebDavDeviceRecord rec, RdpDeviceProfile? existing, int sortOrder)
    {
        RdpProfileWireCodec.RequireRdp(rec.WindowsMeta?["protocol"]);
        bool emptyUser = rec.WindowsMeta?["emptyUser"]?.Value<bool>() == true;
        string effectiveUser = emptyUser ? string.Empty : rec.Username;

        var baseProfile = existing ?? new RdpDeviceProfile { Id = Guid.NewGuid().ToString("D") };
        var encryptedPassword = baseProfile.EncryptedPassword;
        var missingPassword = baseProfile.MissingProfilePassword;

        // Never overwrite an existing local password when importing a passwordless profile!
        if (rec.PasswordProvided)
        {
            encryptedPassword = string.IsNullOrEmpty(rec.Password) ? string.Empty : _store.ProtectRdpPassword(rec.Password);
            missingPassword = false;
        }
        else if (existing == null)
        {
            encryptedPassword = string.Empty;
            missingPassword = true;
        }

        var resizeMode = existing?.ResizeMode ?? RdpResizeMode.AutoResize;
        var fullScreenFlag = existing?.FullScreenFlag ?? RdpFullScreenFlag.EnableFullScreen;
        var colorHex = existing?.ColorHex ?? string.Empty;

        if (rec.WindowsMeta != null)
        {
            if (rec.WindowsMeta["rdpResizeMode"] != null)
                resizeMode = (RdpResizeMode)rec.WindowsMeta["rdpResizeMode"]!.Value<int>();
            if (rec.WindowsMeta["rdpFullScreenFlag"] != null)
                fullScreenFlag = (RdpFullScreenFlag)rec.WindowsMeta["rdpFullScreenFlag"]!.Value<int>();
            if (rec.WindowsMeta["colorHex"] != null)
                colorHex = rec.WindowsMeta["colorHex"]!.Value<string>() ?? string.Empty;
        }

        return baseProfile with
        {
            Name = string.IsNullOrWhiteSpace(rec.Name) ? rec.Host : rec.Name,
            Host = rec.Host,
            Port = Math.Clamp(rec.Port, 1, 65535),
            Username = effectiveUser,
            EncryptedPassword = encryptedPassword,
            MissingProfilePassword = missingPassword,
            Domain = rec.Domain ?? string.Empty,
            RdpServerName = rec.RdpServerName ?? string.Empty,
            Width = Math.Max(320, rec.Width),
            Height = Math.Max(240, rec.Height),
            ResizeMode = resizeMode,
            FullScreenFlag = fullScreenFlag,
            ColorHex = colorHex,
            SortOrder = sortOrder
        };
    }

    public async Task<DeviceSyncResult> ExecuteSyncAsync(
        SyncDirection direction,
        bool includePasswords,
        WebDavConfig config,
        CancellationToken ct = default)
    {
        var url = config.Url;
        var userName = config.UserName;
        var password = config.GetPlainPassword(_protector, out var unavailable);
        if (unavailable || string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(userName) || string.IsNullOrEmpty(password))
            throw WebDavSyncException.ConfigurationRequired();

        var syncFile = includePasswords ? SyncFile.LegacyWithPasswords : SyncFile.Profiles;
        var currentProfiles = _store.LoadAll();

        var localRecords = new List<WebDavDeviceRecord>();
        var identityToExisting = new Dictionary<string, RdpDeviceProfile>(StringComparer.Ordinal);
        for (int i = 0; i < currentProfiles.Count; i++)
        {
            var rec = ProfileToRecord(currentProfiles[i], localRecords.Count, includePasswords && direction != SyncDirection.Download);
            localRecords.Add(rec);
            identityToExisting[rec.StableIdentity] = currentProfiles[i];
        }

        if (direction == SyncDirection.Upload)
        {
            var payload = RdpProfileWireCodec.RecordsToJsonArray(localRecords, includePasswords);
            await _webDav.SyncToCloudAsync(payload, url, userName, password, syncFile, ct).ConfigureAwait(false);
            var msg = $"已上传 {localRecords.Count} 台 RDP 设备至 {syncFile.FileName()}（{(includePasswords ? "含密码" : "仅配置不含密码")}）";
            config.LastSyncSummary = msg;
            config.LastSyncTime = DateTime.Now;
            return new DeviceSyncResult(msg, localRecords.Count);
        }

        if (direction == SyncDirection.Download)
        {
            var rawRemote = await _webDav.SyncFromCloudAsync(url, userName, password, syncFile, missingIsEmpty: false, ct).ConfigureAwait(false);
            var remoteRecords = RdpProfileWireCodec.ParseRemoteRecords(rawRemote, includePasswords)
                .OrderBy(r => r.SortOrder)
                .ThenBy(r => r.Name.ToLowerInvariant(), StringComparer.Ordinal)
                .ThenBy(r => r.Host, StringComparer.Ordinal)
                .ToList();

            var finalList = new List<RdpDeviceProfile>();
            var touched = new HashSet<string>(StringComparer.Ordinal);

            foreach (var remoteRec in remoteRecords)
            {
                touched.Add(remoteRec.StableIdentity);
                identityToExisting.TryGetValue(remoteRec.StableIdentity, out var existing);
                finalList.Add(CreateOrUpdateProfileFromRecord(remoteRec, existing, finalList.Count));
            }

            // Retain unmatched local servers after imported ones (exact Android & Windows behavior)
            foreach (var local in currentProfiles)
            {
                if (!touched.Contains(local.StableIdentity))
                {
                    finalList.Add(local with { SortOrder = finalList.Count });
                }
            }

            _store.ReplaceAll(finalList);
            var msg = $"已从 {syncFile.FileName()} 导入 {remoteRecords.Count} 台 RDP 设备";
            config.LastSyncSummary = msg;
            config.LastSyncTime = DateTime.Now;
            return new DeviceSyncResult(msg, remoteRecords.Count);
        }

        // Merge: bidirectional merge (local edits win on conflict, new remote devices imported, merged list pushed to cloud)
        var merged = await _webDav.MergeCloudAsync(url, userName, password, syncFile, rows =>
        {
            var next = RdpProfileWireCodec.MergeRecords(localRecords, RdpProfileWireCodec.ParseRemoteRecords(rows, includePasswords));
            return (RdpProfileWireCodec.RecordsToJsonArray(next, includePasswords), next);
        }, ct).ConfigureAwait(false);

        var mergedProfiles = new List<RdpDeviceProfile>(merged.Count);
        for (int i = 0; i < merged.Count; i++)
        {
            var rec = merged[i];
            if (identityToExisting.TryGetValue(rec.StableIdentity, out var existing))
            {
                mergedProfiles.Add(existing with { SortOrder = i });
            }
            else
            {
                mergedProfiles.Add(CreateOrUpdateProfileFromRecord(rec, null, i));
            }
        }

        _store.ReplaceAll(mergedProfiles);
        var mergeMsg = $"已双向合并 {merged.Count} 台 RDP 设备至 {syncFile.FileName()}";
        config.LastSyncSummary = mergeMsg;
        config.LastSyncTime = DateTime.Now;
        return new DeviceSyncResult(mergeMsg, merged.Count);
    }
}

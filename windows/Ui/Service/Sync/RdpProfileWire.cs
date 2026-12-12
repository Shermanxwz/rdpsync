// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;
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

    public sealed partial class RdpSyncWebDavManager
    {
        // Device-specific sharing grants, notes, local record IDs, credentials and arbitrary
        // extension objects must never hitch a ride in a password-free profile.
        private static JObject? PublicRdpMetadata(JObject? source)
        {
            if (source == null) return null;
            RequireRdp(source["protocol"]);
            var result = new JObject { ["protocol"] = "RDP" };
            if (source["emptyUser"]?.Type == JTokenType.Boolean)
                result["emptyUser"] = source["emptyUser"]!.Value<bool>();
            foreach (var field in new[] { "rdpResizeMode", "rdpFullScreenFlag" })
                if (source[field]?.Type == JTokenType.Integer)
                    result[field] = source[field]!.Value<int>();
            if (source["colorHex"]?.Type == JTokenType.String &&
                System.Text.RegularExpressions.Regex.IsMatch(source["colorHex"]!.Value<string>()!,
                    @"\A#?(?:[0-9a-fA-F]{6}|[0-9a-fA-F]{8})\z"))
                result["colorHex"] = source["colorHex"]!.Value<string>();
            return result;
        }

        private static void RequireRdp(JToken? protocol)
        {
            if (protocol != null && (protocol.Type != JTokenType.String ||
                !string.Equals(protocol.Value<string>(), "RDP", StringComparison.OrdinalIgnoreCase)))
                throw WebDavSyncException.InvalidFormat();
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
                    if (!d.PasswordProvided)
                        throw new WebDavSyncException("含密码文件缺少登录信息，已取消上传。");
                    obj["password"] = d.Password ?? string.Empty;
                }
                if (d.WindowsMeta != null && d.WindowsMeta.HasValues)
                {
                    obj["windowsMeta"] = PublicRdpMetadata(d.WindowsMeta);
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

                RequireRdp(obj["protocol"]);
                if (obj["windowsMeta"] is { Type: not (JTokenType.Null or JTokenType.Object) })
                    throw WebDavSyncException.InvalidFormat();
                var winMeta = PublicRdpMetadata(obj["windowsMeta"] as JObject);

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
                    WindowsMeta = winMeta
                });
            }
            return list;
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
            var value = token.Value<string>() ?? string.Empty;
            if (name != "password" && value.Any(char.IsControl))
                throw WebDavSyncException.InvalidFormat();
            return value;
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

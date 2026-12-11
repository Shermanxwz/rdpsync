// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace _1RM.Service.Sync;

/// <summary>Shared SSH metadata only. This type cannot carry auth secrets or key trust.</summary>
public sealed record SshProfileWire(
    string Id, string Name, string Host, int Port, string Username,
    string Group, IReadOnlyList<string> Tags, string Icon, string Color, int SortOrder);

public static class SshProfileCodec
{
    public const string FileName = "rdpsync_ssh_profiles.json";
    private const string Protocol = "rdpsync-ssh-profiles";
    private static readonly string[] Fields = { "id", "name", "host", "port", "username", "group", "tags", "icon", "color", "sortOrder" };
    private static readonly Regex HostPattern = new(@"\A[A-Za-z0-9:.\-]{1,253}\z", RegexOptions.CultureInvariant);

    public static string Encode(IReadOnlyList<SshProfileWire> rows)
    {
        Check(rows);
        var entries = new JArray(rows.Select(p => new JObject
        {
            ["id"] = p.Id, ["name"] = p.Name, ["host"] = p.Host, ["port"] = p.Port,
            ["username"] = p.Username, ["group"] = p.Group, ["tags"] = new JArray(p.Tags),
            ["icon"] = p.Icon, ["color"] = p.Color, ["sortOrder"] = p.SortOrder,
        }));
        var payload = new JObject { ["schema"] = 1, ["format"] = Protocol, ["profiles"] = entries }.ToString(Formatting.None);
        Need(Encoding.UTF8.GetByteCount(payload) <= 1_048_576);
        return payload;
    }

    public static IReadOnlyList<SshProfileWire> Decode(string payload)
    {
        try
        {
            Need(Encoding.UTF8.GetByteCount(payload) <= 1_048_576);
            using var raw = new StringReader(payload);
            using var reader = new JsonTextReader(raw) { DateParseHandling = DateParseHandling.None, MaxDepth = 8 };
            var root = JObject.Load(reader, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
            Need(!reader.Read() && Exact(root, new[] { "schema", "format", "profiles" }));
            Need(Number(root["schema"]) == 1 && Value(root["format"]) == Protocol);
            var entries = (JArray)root["profiles"]!;
            Need(entries.Count <= 500);
            var rows = entries.Select(token =>
            {
                var o = (JObject)token;
                Need(Exact(o, Fields));
                var t = (JArray)o["tags"]!;
                Need(t.Count <= 32);
                return new SshProfileWire(Value(o["id"]), Value(o["name"]), Value(o["host"]), Number(o["port"]),
                    Value(o["username"]), Value(o["group"]), t.Select(Value).ToArray(),
                    Value(o["icon"]), Value(o["color"]), Number(o["sortOrder"]));
            }).ToArray();
            Check(rows);
            return rows;
        }
        catch (Exception e) when (e is JsonException or InvalidCastException or ArgumentException
                                    or FormatException or OverflowException or NullReferenceException)
        {
            throw new FormatException("Invalid SSH profile file");
        }
    }

    private static bool Exact(JObject o, IEnumerable<string> fields)
        => new HashSet<string>(fields, StringComparer.Ordinal).SetEquals(o.Properties().Select(p => p.Name));
    private static string Value(JToken? t) => t?.Type == JTokenType.String ? (string)t! : throw Bad();
    private static int Number(JToken? t) => t?.Type == JTokenType.Integer ? (int)t! : throw Bad();
    private static bool Text(string s, int max) => s.Length <= max && !s.Any(char.IsControl);
    private static FormatException Bad() => new("Invalid SSH profile file");
    private static void Need(bool valid) { if (!valid) throw Bad(); }

    private static void Check(IReadOnlyList<SshProfileWire> rows)
    {
        Need(rows.Count <= 500 && rows.Select(r => r.Id).Distinct(StringComparer.Ordinal).Count() == rows.Count);
        foreach (var p in rows)
        {
            Need(Guid.TryParseExact(p.Id, "D", out var id) && id.ToString("D") == p.Id);
            Need(HostPattern.IsMatch(p.Host) && p.Port is >= 1 and <= 65535 && p.SortOrder is >= 0 and <= 1_000_000);
            Need(!string.IsNullOrWhiteSpace(p.Name) && !string.IsNullOrWhiteSpace(p.Username));
            Need(Text(p.Name, 128) && Text(p.Username, 128) && Text(p.Group, 128));
            Need(Text(p.Icon, 64) && Text(p.Color, 32) && p.Tags.Count <= 32 && p.Tags.All(tag => Text(tag, 64)));
        }
    }
}

// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace _1RM.Service.Vnc;

internal sealed class VncDeviceDocument(IReadOnlyList<VncProfile> profiles, IReadOnlyDictionary<string, string> passwords)
{
    internal const string FileName = "rdpsync_vnc_devices.json";
    internal const int MaxBytes = 4 * 1024 * 1024;
    internal IReadOnlyList<VncProfile> Profiles { get; } = profiles;
    internal IReadOnlyDictionary<string, string> Passwords { get; } = passwords;
    internal string Encode() => VncProfileCodec.Write(Profiles, Passwords);
    internal static VncDeviceDocument Decode(string payload) => VncProfileCodec.Read(payload, true);
}

internal static class VncProfileCodec
{
    internal const string FileName = "rdpsync_vnc_profiles.json";
    internal const int MaxBytes = 2 * 1024 * 1024;
    private const string Metadata = "rdpsync-vnc-profiles", Devices = "rdpsync-vnc-devices";
    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
    internal static string Encode(IReadOnlyList<VncProfile> rows) => Write(rows, null);
    internal static IReadOnlyList<VncProfile> Decode(string payload) => Read(payload, false).Profiles;
    private static void Require(bool value)
    {
        if (!value) throw new FormatException("VNC 文件无效。");
    }

    // Match the mobile encoder byte-for-byte. Only controls, quotes and backslashes need escaping.
    private static string Quote(string s)
    {
        var b = new StringBuilder("\"");
        foreach (var c in s)
        {
            if (c is '"' or '\\') b.Append('\\').Append(c);
            else if (c < 32) b.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
            else b.Append(c);
        }
        return b.Append('"').ToString();
    }

    internal static string Row(VncProfile p)
    {
        p.Validate();
        return new StringBuilder("{\"id\":").Append(Quote(p.Id)).Append(",\"name\":").Append(Quote(p.Name))
            .Append(",\"connectionMode\":").Append(Quote(p.ConnectionMode)).Append(",\"host\":").Append(Quote(p.Host))
            .Append(",\"port\":").Append(p.Port.ToString(CultureInfo.InvariantCulture))
            .Append(",\"sshProfileId\":").Append(p.SshProfileId == null ? "null" : Quote(p.SshProfileId))
            .Append(",\"username\":").Append(Quote(p.Username)).Append(",\"targetOs\":").Append(Quote(p.TargetOs))
            .Append(",\"viewOnly\":").Append(p.ViewOnly ? "true" : "false").Append(",\"scaleMode\":").Append(Quote(p.ScaleMode))
            .Append(",\"qualityPreset\":").Append(Quote(p.QualityPreset)).Append(",\"clipboardSync\":").Append(p.ClipboardSync ? "true" : "false")
            .Append(",\"inputMode\":").Append(Quote(p.InputMode)).Append(",\"group\":").Append(Quote(p.Group))
            .Append(",\"tags\":[").AppendJoin(',', p.Tags.Select(Quote)).Append("],\"sortOrder\":")
            .Append(p.SortOrder.ToString(CultureInfo.InvariantCulture)).Append('}').ToString();
    }

    internal static string Write(IReadOnlyList<VncProfile> rows, IReadOnlyDictionary<string, string>? passwords)
    {
        Require(rows.Count <= 500);
        var ids = rows.Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
        Require(ids.Count == rows.Count);
        var body = ",\"schema\":1,\"profiles\":[" + string.Join(",", VncProfile.Sort(rows).Select(Row)) + "]";
        var metadata = "{\"format\":" + Quote(Metadata) + body + "}";
        Require(Utf8.GetByteCount(metadata) <= MaxBytes);
        if (passwords == null) return metadata;
        var entries = passwords.OrderBy(p => p.Key, StringComparer.Ordinal).Select(pair =>
        {
            Require(ids.Contains(pair.Key) && Utf8.GetByteCount(pair.Value) is >= 1 and <= 4096);
            return Quote(pair.Key) + ":" + Quote(pair.Value);
        });
        var wire = "{\"format\":" + Quote(Devices) + body + ",\"passwords\":{" + string.Join(",", entries) + "}}";
        Require(Utf8.GetByteCount(wire) <= VncDeviceDocument.MaxBytes);
        return wire;
    }

    private static void Fields(JsonElement obj, int count)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in obj.EnumerateObject()) Require(names.Add(property.Name) && names.Count <= count);
        Require(names.Count == count);
    }

    private static string Text(JsonElement e) => e.GetString() ?? throw new FormatException();
    private static VncProfile Profile(JsonElement obj)
    {
        Fields(obj, 16);
        string S(string k) => Text(obj.GetProperty(k));
        var tags = obj.GetProperty("tags");
        Require(tags.GetArrayLength() <= 32);
        return new VncProfile
        {
            Id = S("id"), Name = S("name"), ConnectionMode = S("connectionMode"), Host = S("host"),
            Port = obj.GetProperty("port").GetInt32(), SshProfileId = obj.GetProperty("sshProfileId").GetString(),
            Username = S("username"), TargetOs = S("targetOs"), ViewOnly = obj.GetProperty("viewOnly").GetBoolean(),
            ScaleMode = S("scaleMode"), QualityPreset = S("qualityPreset"), ClipboardSync = obj.GetProperty("clipboardSync").GetBoolean(),
            InputMode = S("inputMode"), Group = S("group"), Tags = tags.EnumerateArray().Select(Text).ToArray(),
            SortOrder = obj.GetProperty("sortOrder").GetInt32()
        };
    }

    internal static VncDeviceDocument Read(string payload, bool devices)
    {
        try
        {
            Require(Utf8.GetByteCount(payload) <= (devices ? VncDeviceDocument.MaxBytes : MaxBytes));
            using var json = JsonDocument.Parse(payload, new JsonDocumentOptions { MaxDepth = 6 });
            var root = json.RootElement;
            Fields(root, devices ? 4 : 3);
            Require(root.GetProperty("schema").GetInt32() == 1 && Text(root.GetProperty("format")) == (devices ? Devices : Metadata));
            var array = root.GetProperty("profiles");
            Require(array.GetArrayLength() <= 500);
            var rows = VncProfile.Sort(array.EnumerateArray().Select(Profile));
            var passwords = new Dictionary<string, string>();
            if (devices)
                foreach (var p in root.GetProperty("passwords").EnumerateObject())
                    Require(passwords.TryAdd(p.Name, Text(p.Value)) && passwords.Count <= 500);
            Write(rows, devices ? passwords : null);
            return new VncDeviceDocument(rows, passwords);
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or FormatException or InvalidOperationException or ArgumentException or OverflowException)
        {
            // Parser exceptions can contain untrusted text or credentials.
            throw new FormatException("VNC 文件无效。");
        }
    }
}

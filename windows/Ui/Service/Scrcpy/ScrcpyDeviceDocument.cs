// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace _1RM.Service.Scrcpy;

public enum ScrcpySyncMode
{
    Upload,
    Download,
    Merge,
}

/// <summary>
/// Opt-in password-bearing WebDAV document (<c>rdpsync_scrcpy_devices.json</c>, format="rdpsync-scrcpy-devices", schema=1).
/// Byte-compatible with Android Wave 1 <c>ScrcpyDeviceDocument.kt</c>.
/// Contains ONLY inline SSH passwords keyed by profile UUID — NEVER private keys or ADB RSA keys.
/// </summary>
public sealed class ScrcpyDeviceDocument
{
    public const string FileName = "rdpsync_scrcpy_devices.json";
    public const string FormatName = "rdpsync-scrcpy-devices";
    public const int SchemaVersion = 1;
    public const int MaxDocumentBytes = 4 * 1024 * 1024;
    public const int MaxPasswordUtf8Bytes = 4096;

    private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);

    public IReadOnlyList<ScrcpyProfile> Profiles { get; }
    public IReadOnlyDictionary<string, string> Passwords { get; }

    public ScrcpyDeviceDocument(IEnumerable<ScrcpyProfile> profiles, IReadOnlyDictionary<string, string>? passwords = null)
    {
        Profiles = ScrcpyProfileCodec.ValidateUniqueAndSort(profiles);
        var validIds = new HashSet<string>(Profiles.Select(p => p.Id), StringComparer.Ordinal);
        var cleaned = new SortedDictionary<string, string>(StringComparer.Ordinal);
        if (passwords != null)
        {
            foreach (var kv in passwords)
            {
                if (!validIds.Contains(kv.Key))
                    throw new FormatException($"Password entry references unknown scrcpy profile id: {kv.Key}");
                ValidatePassword(kv.Key, kv.Value);
                cleaned[kv.Key] = kv.Value;
            }
        }
        Passwords = cleaned;
    }

    public string Encode()
    {
        using var sw = new StringWriter();
        using var writer = new JsonTextWriter(sw) { Formatting = Formatting.None };
        writer.WriteStartObject();
        writer.WritePropertyName("format");
        writer.WriteValue(FormatName);
        writer.WritePropertyName("schema");
        writer.WriteValue(SchemaVersion);
        writer.WritePropertyName("profiles");
        ScrcpyProfileCodec.WriteProfilesArray(writer, Profiles);
        writer.WritePropertyName("passwords");
        writer.WriteStartObject();
        foreach (var kv in Passwords.OrderBy(k => k.Key, StringComparer.Ordinal))
        {
            writer.WritePropertyName(kv.Key);
            writer.WriteValue(kv.Value);
        }
        writer.WriteEndObject();
        writer.WriteEndObject();
        writer.Flush();

        var json = sw.ToString();
        if (StrictUtf8.GetByteCount(json) > MaxDocumentBytes)
            throw new FormatException("Encoded scrcpy device document exceeds maximum allowed size (4 MiB).");
        return json;
    }

    public static ScrcpyDeviceDocument Decode(string json)
    {
        if (json is null) throw new ArgumentNullException(nameof(json));
        if (StrictUtf8.GetByteCount(json) > MaxDocumentBytes)
            throw new FormatException("Scrcpy device document exceeds maximum allowed size (4 MiB).");

        var root = ScrcpyProfileCodec.ParseStrictObject(json);
        var format = ScrcpyProfileCodec.ReadRequiredString(root, "format");
        if (!string.Equals(format, FormatName, StringComparison.Ordinal))
            throw new FormatException($"Unsupported scrcpy device document format: {format}");
        var schema = ScrcpyProfileCodec.ReadRequiredInt(root, "schema");
        if (schema != SchemaVersion)
            throw new FormatException($"Unsupported scrcpy device document schema: {schema}");

        if (!root.TryGetValue("profiles", out var profilesTok) || profilesTok is not JArray profilesArr)
            throw new FormatException("Missing or invalid 'profiles' array.");
        var profiles = ScrcpyProfileCodec.DecodeProfilesArray(profilesArr);

        var passwords = new Dictionary<string, string>(StringComparer.Ordinal);
        if (root.TryGetValue("passwords", out var pwTok))
        {
            if (pwTok is not JObject pwObj)
                throw new FormatException("'passwords' must be a JSON object.");
            foreach (var prop in pwObj.Properties())
            {
                if (prop.Value.Type != JTokenType.String)
                    throw new FormatException($"Password for '{prop.Name}' must be a string.");
                var value = prop.Value.Value<string>()!;
                ValidatePassword(prop.Name, value);
                passwords[prop.Name] = value;
            }
        }
        return new ScrcpyDeviceDocument(profiles, passwords);
    }

    /// <summary>
    /// Combines local and remote documents under Upload / Download / Merge semantics:
    /// - Upload: local profiles + local passwords overwrite remote.
    /// - Download: remote profiles + remote passwords overwrite local.
    /// - Merge: union of profiles (local wins on same ID); local password wins on same ID,
    ///   and missing remote passwords NEVER erase existing local passwords.
    /// </summary>
    public ScrcpyDeviceDocument Combine(ScrcpyDeviceDocument remote, ScrcpySyncMode mode)
    {
        if (remote is null) throw new ArgumentNullException(nameof(remote));
        switch (mode)
        {
            case ScrcpySyncMode.Upload:
                return this;
            case ScrcpySyncMode.Download:
                return remote;
            case ScrcpySyncMode.Merge:
            {
                var mergedProfiles = new Dictionary<string, ScrcpyProfile>(StringComparer.Ordinal);
                foreach (var p in remote.Profiles) mergedProfiles[p.Id] = p;
                foreach (var p in Profiles) mergedProfiles[p.Id] = p;

                var mergedPasswords = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var kv in remote.Passwords)
                {
                    if (mergedProfiles.ContainsKey(kv.Key))
                        mergedPasswords[kv.Key] = kv.Value;
                }
                foreach (var kv in Passwords)
                {
                    if (mergedProfiles.ContainsKey(kv.Key))
                        mergedPasswords[kv.Key] = kv.Value;
                }
                return new ScrcpyDeviceDocument(mergedProfiles.Values, mergedPasswords);
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unknown ScrcpySyncMode");
        }
    }

    private static void ValidatePassword(string id, string value)
    {
        if (!Guid.TryParseExact(id, "D", out _))
            throw new FormatException($"Invalid scrcpy password profile id: {id}");
        var byteLen = StrictUtf8.GetByteCount(value);
        if (byteLen is < 1 or > MaxPasswordUtf8Bytes)
            throw new FormatException($"Password for '{id}' must be 1..{MaxPasswordUtf8Bytes} UTF-8 bytes.");
    }
}

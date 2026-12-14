// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace _1RM.Service.Scrcpy;

/// <summary>
/// Canonical JSON codec for <c>rdpsync_scrcpy_profiles.json</c> (format="rdpsync-scrcpy-profiles", schema=1).
/// Strictly 100% wire-compatible with Android Wave 1 <c>ScrcpyProfileWire.kt</c>.
/// </summary>
public static class ScrcpyProfileCodec
{
    public const string FileName = "rdpsync_scrcpy_profiles.json";
    public const string FormatName = "rdpsync-scrcpy-profiles";
    public const int SchemaVersion = 1;
    public const int MaxProfiles = 500;
    public const int MaxDocumentBytes = 2 * 1024 * 1024;

    private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);

    public static string Encode(IEnumerable<ScrcpyProfile> profiles)
    {
        var ordered = ValidateUniqueAndSort(profiles);
        using var sw = new StringWriter();
        using var writer = new JsonTextWriter(sw) { Formatting = Formatting.None };
        writer.WriteStartObject();
        writer.WritePropertyName("format");
        writer.WriteValue(FormatName);
        writer.WritePropertyName("schema");
        writer.WriteValue(SchemaVersion);
        writer.WritePropertyName("profiles");
        WriteProfilesArray(writer, ordered);
        writer.WriteEndObject();
        writer.Flush();
        var json = sw.ToString();
        if (StrictUtf8.GetByteCount(json) > MaxDocumentBytes)
            throw new FormatException("Encoded scrcpy profiles document exceeds maximum allowed size.");
        return json;
    }

    public static IReadOnlyList<ScrcpyProfile> Decode(string json)
    {
        if (json is null) throw new ArgumentNullException(nameof(json));
        if (StrictUtf8.GetByteCount(json) > MaxDocumentBytes)
            throw new FormatException("Scrcpy profiles document exceeds maximum allowed size (2 MiB).");

        var root = ParseStrictObject(json);
        var format = ReadRequiredString(root, "format");
        if (!string.Equals(format, FormatName, StringComparison.Ordinal))
            throw new FormatException($"Unsupported scrcpy profiles format: {format}");
        var schema = ReadRequiredInt(root, "schema");
        if (schema != SchemaVersion)
            throw new FormatException($"Unsupported scrcpy profiles schema: {schema}");

        if (!root.TryGetValue("profiles", out var profilesToken) || profilesToken is not JArray arr)
            throw new FormatException("Missing or invalid 'profiles' array.");

        return DecodeProfilesArray(arr);
    }

    internal static IReadOnlyList<ScrcpyProfile> ValidateUniqueAndSort(IEnumerable<ScrcpyProfile> profiles)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var list = new List<ScrcpyProfile>();
        foreach (var p in profiles)
        {
            p.Validate();
            if (!seen.Add(p.Id))
                throw new FormatException($"Duplicate scrcpy profile id: {p.Id}");
            list.Add(p);
        }
        if (list.Count > MaxProfiles)
            throw new FormatException($"Scrcpy profile count {list.Count} exceeds maximum {MaxProfiles}.");
        return ScrcpyProfile.CanonicalSort(list);
    }

    internal static void WriteProfilesArray(JsonWriter writer, IReadOnlyList<ScrcpyProfile> ordered)
    {
        writer.WriteStartArray();
        foreach (var p in ordered)
        {
            WriteProfile(writer, p);
        }
        writer.WriteEndArray();
    }

    internal static void WriteProfile(JsonWriter writer, ScrcpyProfile p)
    {
        var authoritativeAdbHost = p.EffectiveAdbHost;
        var authoritativeAdbPort = p.EffectiveAdbPort;

        writer.WriteStartObject();
        WriteString(writer, "id", p.Id);
        WriteString(writer, "name", p.Name);
        WriteOptionalString(writer, "group", p.Group);
        WriteInt(writer, "sortOrder", p.SortOrder);

        WriteString(writer, "connectionMode", p.ConnectionMode.ToWire());
        WriteString(writer, "adbHost", authoritativeAdbHost);
        WriteInt(writer, "adbPort", authoritativeAdbPort);
        WriteOptionalString(writer, "usbSerial", p.UsbSerial);

        WriteOptionalString(writer, "linkedSshProfileId", p.LinkedSshProfileId);
        WriteOptionalString(writer, "sshHost", p.SshHost);
        WriteInt(writer, "sshPort", p.SshPort);
        WriteOptionalString(writer, "sshUsername", p.SshUsername);
        WriteString(writer, "sshAuthMethod", p.SshAuthMethod.ToWire());

        WriteString(writer, "videoSource", p.VideoSource.ToWire());
        WriteString(writer, "qualityPreset", p.QualityPreset.ToWire());
        WriteString(writer, "videoCodec", p.VideoCodec.ToWire());
        WriteInt(writer, "maxSize", p.MaxSize);
        WriteInt(writer, "videoBitRate", p.VideoBitRate);
        WriteInt(writer, "maxFps", p.MaxFps);

        WriteInt(writer, "displayId", p.DisplayId);
        WriteBool(writer, "newDisplayEnabled", p.NewDisplayEnabled);
        WriteOptionalString(writer, "newDisplaySpec", p.NewDisplaySpec);
        WriteBool(writer, "adaptiveResolution", p.AdaptiveResolution);

        WriteString(writer, "cameraFacing", p.CameraFacing.ToWire());
        WriteOptionalString(writer, "cameraId", p.CameraId);
        WriteOptionalString(writer, "cameraSize", p.CameraSize);
        WriteOptionalInt(writer, "cameraFps", p.CameraFps);
        WriteBool(writer, "cameraHighSpeed", p.CameraHighSpeed);

        WriteBool(writer, "audioEnabled", p.AudioEnabled);
        WriteString(writer, "audioCodec", p.AudioCodec.ToWire());
        WriteString(writer, "audioSource", p.AudioSource.ToWire());
        WriteBool(writer, "audioDup", p.AudioDup);
        WriteInt(writer, "audioBitRate", p.AudioBitRate);

        WriteBool(writer, "clipboardAutosync", p.ClipboardAutosync);
        WriteBool(writer, "stayAwake", p.StayAwake);
        WriteBool(writer, "turnScreenOff", p.TurnScreenOff);
        WriteBool(writer, "powerOffOnClose", p.PowerOffOnClose);
        WriteBool(writer, "showTouches", p.ShowTouches);
        WriteString(writer, "inputMode", p.InputMode.ToWire());
        WriteBool(writer, "localImeTakeover", p.LocalImeTakeover);
        WriteString(writer, "displayScaleMode", p.DisplayScaleMode.ToWire());
        WriteBool(writer, "remembered", p.Remembered);
        writer.WriteEndObject();
    }

    internal static IReadOnlyList<ScrcpyProfile> DecodeProfilesArray(JArray arr)
    {
        if (arr.Count > MaxProfiles)
            throw new FormatException($"Scrcpy profile count {arr.Count} exceeds maximum {MaxProfiles}.");

        var list = new List<ScrcpyProfile>(arr.Count);
        foreach (var token in arr)
        {
            if (token is not JObject obj)
                throw new FormatException("Every entry in 'profiles' must be a JSON object.");
            list.Add(DecodeProfile(obj));
        }
        return ValidateUniqueAndSort(list);
    }

    internal static ScrcpyProfile DecodeProfile(JObject obj)
    {
        var rawAdbHost = ReadOptionalString(obj, "adbHost");
        var rawRemoteAdbHost = ReadOptionalString(obj, "remoteAdbHost");
        var resolvedAdbHost = !string.IsNullOrWhiteSpace(rawAdbHost)
            ? rawAdbHost.Trim()
            : (!string.IsNullOrWhiteSpace(rawRemoteAdbHost) ? rawRemoteAdbHost.Trim() : "127.0.0.1");

        var rawAdbPort = ReadOptionalInt(obj, "adbPort");
        var rawRemoteAdbPort = ReadOptionalInt(obj, "remoteAdbPort");
        var resolvedAdbPort = rawAdbPort ?? rawRemoteAdbPort ?? 5555;

        var profile = new ScrcpyProfile
        {
            Id = ReadRequiredString(obj, "id"),
            Name = ReadRequiredString(obj, "name"),
            Group = ReadOptionalString(obj, "group") ?? string.Empty,
            SortOrder = ReadOptionalInt(obj, "sortOrder") ?? 0,

            ConnectionMode = ScrcpyWireEnums.ParseConnectionMode(ReadOptionalString(obj, "connectionMode") ?? "ssh_tunnel"),
            AdbHost = resolvedAdbHost,
            AdbPort = resolvedAdbPort,
            UsbSerial = ReadOptionalString(obj, "usbSerial") ?? string.Empty,

            LinkedSshProfileId = ReadNullableString(obj, "linkedSshProfileId"),
            SshHost = ReadOptionalString(obj, "sshHost") ?? string.Empty,
            SshPort = ReadOptionalInt(obj, "sshPort") ?? 22,
            SshUsername = ReadOptionalString(obj, "sshUsername") ?? string.Empty,
            SshAuthMethod = ScrcpyWireEnums.ParseSshAuthMethod(ReadOptionalString(obj, "sshAuthMethod") ?? "password"),
            RemoteAdbHost = resolvedAdbHost,
            RemoteAdbPort = resolvedAdbPort,

            VideoSource = ScrcpyWireEnums.ParseVideoSource(ReadOptionalString(obj, "videoSource") ?? "display"),
            QualityPreset = ScrcpyWireEnums.ParseQualityPreset(ReadOptionalString(obj, "qualityPreset") ?? "balanced_1080p"),
            VideoCodec = ScrcpyWireEnums.ParseVideoCodec(ReadOptionalString(obj, "videoCodec") ?? "h264"),
            MaxSize = ReadOptionalInt(obj, "maxSize") ?? 1920,
            MaxFps = ReadOptionalInt(obj, "maxFps") ?? 60,
            VideoBitRate = ReadOptionalInt(obj, "videoBitRate") ?? 8_000_000,

            DisplayId = ReadOptionalInt(obj, "displayId") ?? 0,
            NewDisplayEnabled = ReadOptionalBool(obj, "newDisplayEnabled") ?? false,
            NewDisplaySpec = ReadNullableString(obj, "newDisplaySpec"),
            AdaptiveResolution = ReadOptionalBool(obj, "adaptiveResolution") ?? false,

            CameraFacing = ScrcpyWireEnums.ParseCameraFacing(ReadOptionalString(obj, "cameraFacing") ?? "back"),
            CameraId = ReadNullableString(obj, "cameraId"),
            CameraSize = ReadNullableString(obj, "cameraSize"),
            CameraFps = ReadNullableInt(obj, "cameraFps"),
            CameraHighSpeed = ReadOptionalBool(obj, "cameraHighSpeed") ?? false,

            AudioEnabled = ReadOptionalBool(obj, "audioEnabled") ?? true,
            AudioCodec = ScrcpyWireEnums.ParseAudioCodec(ReadOptionalString(obj, "audioCodec") ?? "opus"),
            AudioSource = ScrcpyWireEnums.ParseAudioSource(ReadOptionalString(obj, "audioSource") ?? "output"),
            AudioBitRate = ReadOptionalInt(obj, "audioBitRate") ?? 128_000,
            AudioDup = ReadOptionalBool(obj, "audioDup") ?? false,

            InputMode = ScrcpyWireEnums.ParseInputMode(ReadOptionalString(obj, "inputMode") ?? "inject"),
            LocalImeTakeover = ReadOptionalBool(obj, "localImeTakeover") ?? true,
            ClipboardAutosync = ReadOptionalBool(obj, "clipboardAutosync") ?? true,
            StayAwake = ReadOptionalBool(obj, "stayAwake") ?? true,
            TurnScreenOff = ReadOptionalBool(obj, "turnScreenOff") ?? false,
            PowerOffOnClose = ReadOptionalBool(obj, "powerOffOnClose") ?? false,
            ShowTouches = ReadOptionalBool(obj, "showTouches") ?? false,
            DisplayScaleMode = ScrcpyWireEnums.ParseDisplayScaleMode(ReadOptionalString(obj, "displayScaleMode") ?? "fit"),
            Remembered = ReadOptionalBool(obj, "remembered") ?? false,
        };
        profile.Validate();
        return profile;
    }

    internal static JObject ParseStrictObject(string json)
    {
        try
        {
            using var sr = new StringReader(json);
            using var reader = new JsonTextReader(sr) { DateParseHandling = DateParseHandling.None };
            var settings = new JsonLoadSettings
            {
                DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error,
                CommentHandling = CommentHandling.Ignore,
            };
            var token = JToken.Load(reader, settings);
            if (reader.Read())
                throw new FormatException("Trailing non-whitespace tokens after JSON document.");
            if (token is not JObject obj)
                throw new FormatException("Expected top-level JSON object.");
            return obj;
        }
        catch (JsonException ex)
        {
            throw new FormatException($"Invalid scrcpy JSON document: {ex.Message}", ex);
        }
    }

    internal static string ReadRequiredString(JObject obj, string name)
    {
        if (!obj.TryGetValue(name, out var tok) || tok.Type != JTokenType.String)
            throw new FormatException($"Missing or non-string property '{name}'.");
        return tok.Value<string>()!;
    }

    internal static int ReadRequiredInt(JObject obj, string name)
    {
        if (!obj.TryGetValue(name, out var tok) || tok.Type != JTokenType.Integer)
            throw new FormatException($"Missing or non-integer property '{name}'.");
        return tok.Value<int>();
    }

    private static string? ReadOptionalString(JObject obj, string name)
    {
        if (!obj.TryGetValue(name, out var tok) || tok.Type == JTokenType.Null) return null;
        if (tok.Type != JTokenType.String)
            throw new FormatException($"Property '{name}' must be a string.");
        return tok.Value<string>();
    }

    private static string? ReadNullableString(JObject obj, string name)
    {
        var v = ReadOptionalString(obj, name);
        return string.IsNullOrEmpty(v) ? null : v;
    }

    private static int? ReadOptionalInt(JObject obj, string name)
    {
        if (!obj.TryGetValue(name, out var tok) || tok.Type == JTokenType.Null) return null;
        if (tok.Type != JTokenType.Integer)
            throw new FormatException($"Property '{name}' must be an integer.");
        return tok.Value<int>();
    }

    private static int? ReadNullableInt(JObject obj, string name) => ReadOptionalInt(obj, name);

    private static bool? ReadOptionalBool(JObject obj, string name)
    {
        if (!obj.TryGetValue(name, out var tok) || tok.Type == JTokenType.Null) return null;
        if (tok.Type != JTokenType.Boolean)
            throw new FormatException($"Property '{name}' must be a boolean.");
        return tok.Value<bool>();
    }

    private static void WriteString(JsonWriter w, string name, string value)
    {
        w.WritePropertyName(name);
        w.WriteValue(value);
    }

    private static void WriteOptionalString(JsonWriter w, string name, string? value)
    {
        if (string.IsNullOrEmpty(value)) return;
        w.WritePropertyName(name);
        w.WriteValue(value);
    }

    private static void WriteInt(JsonWriter w, string name, int value)
    {
        w.WritePropertyName(name);
        w.WriteValue(value);
    }

    private static void WriteOptionalInt(JsonWriter w, string name, int? value)
    {
        if (!value.HasValue) return;
        w.WritePropertyName(name);
        w.WriteValue(value.Value);
    }

    private static void WriteBool(JsonWriter w, string name, bool value)
    {
        w.WritePropertyName(name);
        w.WriteValue(value);
    }
}

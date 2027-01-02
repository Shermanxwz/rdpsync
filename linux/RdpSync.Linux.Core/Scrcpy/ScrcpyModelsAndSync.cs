// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RdpSync.Linux.Core.Platform;
using RdpSync.Linux.Core.Security;
using RdpSync.Linux.Core.Ssh;
using RdpSync.Linux.Core.Sync;

namespace RdpSync.Linux.Core.Scrcpy;

public enum ScrcpyConnectionMode
{
    SshTunnel,
    Tcp,
    Usb,
}

public enum ScrcpySshAuthMethod
{
    Password,
    PrivateKey,
}

public enum ScrcpyVideoSource
{
    Display,
    Camera,
}

public enum ScrcpyQualityPreset
{
    Auto,
    Fast720p,
    Balanced1080p,
    Original,
    Custom,
}

public enum ScrcpyVideoCodec
{
    H264,
    H265,
    Av1,
}

public enum ScrcpyCameraFacing
{
    Back,
    Front,
    External,
}

public enum ScrcpyAudioCodec
{
    Opus,
    Aac,
    Raw,
}

public enum ScrcpyAudioSource
{
    Output,
    Playback,
    Mic,
    MicUnprocessed,
    MicVoiceCommunication,
    VoiceCall,
}

public enum ScrcpyInputMode
{
    Inject,
    Uhid,
}

public enum ScrcpyDisplayScaleMode
{
    Fit,
    Fill,
}

public enum ScrcpySyncMode
{
    Upload,
    Download,
    Merge,
}

public static class ScrcpyWireEnums
{
    public static string ToWire(this ScrcpyConnectionMode value) => value switch
    {
        ScrcpyConnectionMode.SshTunnel => "ssh_tunnel",
        ScrcpyConnectionMode.Tcp => "tcp",
        ScrcpyConnectionMode.Usb => "usb",
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, "Unknown ScrcpyConnectionMode"),
    };

    public static ScrcpyConnectionMode ParseConnectionMode(string wire) => wire switch
    {
        "ssh_tunnel" => ScrcpyConnectionMode.SshTunnel,
        "tcp" => ScrcpyConnectionMode.Tcp,
        "usb" => ScrcpyConnectionMode.Usb,
        _ => throw new FormatException($"Unknown scrcpy connectionMode: {wire}"),
    };

    public static string ToWire(this ScrcpySshAuthMethod value) => value switch
    {
        ScrcpySshAuthMethod.Password => "password",
        ScrcpySshAuthMethod.PrivateKey => "private_key",
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, "Unknown ScrcpySshAuthMethod"),
    };

    public static ScrcpySshAuthMethod ParseSshAuthMethod(string wire) => wire switch
    {
        "password" => ScrcpySshAuthMethod.Password,
        "private_key" => ScrcpySshAuthMethod.PrivateKey,
        _ => throw new FormatException($"Unknown scrcpy sshAuthMethod: {wire}"),
    };

    public static string ToWire(this ScrcpyVideoSource value) => value switch
    {
        ScrcpyVideoSource.Display => "display",
        ScrcpyVideoSource.Camera => "camera",
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, "Unknown ScrcpyVideoSource"),
    };

    public static ScrcpyVideoSource ParseVideoSource(string wire) => wire switch
    {
        "display" => ScrcpyVideoSource.Display,
        "camera" => ScrcpyVideoSource.Camera,
        _ => throw new FormatException($"Unknown scrcpy videoSource: {wire}"),
    };

    public static string ToWire(this ScrcpyQualityPreset value) => value switch
    {
        ScrcpyQualityPreset.Auto => "auto",
        ScrcpyQualityPreset.Fast720p => "fast_720p",
        ScrcpyQualityPreset.Balanced1080p => "balanced_1080p",
        ScrcpyQualityPreset.Original => "original",
        ScrcpyQualityPreset.Custom => "custom",
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, "Unknown ScrcpyQualityPreset"),
    };

    public static ScrcpyQualityPreset ParseQualityPreset(string wire) => wire switch
    {
        "auto" => ScrcpyQualityPreset.Auto,
        "fast_720p" => ScrcpyQualityPreset.Fast720p,
        "balanced_1080p" => ScrcpyQualityPreset.Balanced1080p,
        "original" => ScrcpyQualityPreset.Original,
        "custom" => ScrcpyQualityPreset.Custom,
        _ => throw new FormatException($"Unknown scrcpy qualityPreset: {wire}"),
    };

    public static string ToWire(this ScrcpyVideoCodec value) => value switch
    {
        ScrcpyVideoCodec.H264 => "h264",
        ScrcpyVideoCodec.H265 => "h265",
        ScrcpyVideoCodec.Av1 => "av1",
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, "Unknown ScrcpyVideoCodec"),
    };

    public static ScrcpyVideoCodec ParseVideoCodec(string wire) => wire switch
    {
        "h264" => ScrcpyVideoCodec.H264,
        "h265" => ScrcpyVideoCodec.H265,
        "av1" => ScrcpyVideoCodec.Av1,
        _ => throw new FormatException($"Unknown scrcpy videoCodec: {wire}"),
    };

    public static string ToWire(this ScrcpyCameraFacing value) => value switch
    {
        ScrcpyCameraFacing.Back => "back",
        ScrcpyCameraFacing.Front => "front",
        ScrcpyCameraFacing.External => "external",
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, "Unknown ScrcpyCameraFacing"),
    };

    public static ScrcpyCameraFacing ParseCameraFacing(string wire) => wire switch
    {
        "back" => ScrcpyCameraFacing.Back,
        "front" => ScrcpyCameraFacing.Front,
        "external" => ScrcpyCameraFacing.External,
        _ => throw new FormatException($"Unknown scrcpy cameraFacing: {wire}"),
    };

    public static string ToWire(this ScrcpyAudioCodec value) => value switch
    {
        ScrcpyAudioCodec.Opus => "opus",
        ScrcpyAudioCodec.Aac => "aac",
        ScrcpyAudioCodec.Raw => "raw",
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, "Unknown ScrcpyAudioCodec"),
    };

    public static ScrcpyAudioCodec ParseAudioCodec(string wire) => wire switch
    {
        "opus" => ScrcpyAudioCodec.Opus,
        "aac" => ScrcpyAudioCodec.Aac,
        "raw" => ScrcpyAudioCodec.Raw,
        _ => throw new FormatException($"Unknown scrcpy audioCodec: {wire}"),
    };

    public static string ToWire(this ScrcpyAudioSource value) => value switch
    {
        ScrcpyAudioSource.Output => "output",
        ScrcpyAudioSource.Playback => "playback",
        ScrcpyAudioSource.Mic => "mic",
        ScrcpyAudioSource.MicUnprocessed => "mic_unprocessed",
        ScrcpyAudioSource.MicVoiceCommunication => "mic_voice_communication",
        ScrcpyAudioSource.VoiceCall => "voice_call",
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, "Unknown ScrcpyAudioSource"),
    };

    public static ScrcpyAudioSource ParseAudioSource(string wire) => wire switch
    {
        "output" => ScrcpyAudioSource.Output,
        "playback" => ScrcpyAudioSource.Playback,
        "mic" => ScrcpyAudioSource.Mic,
        "mic_unprocessed" => ScrcpyAudioSource.MicUnprocessed,
        "mic_voice_communication" => ScrcpyAudioSource.MicVoiceCommunication,
        "voice_call" => ScrcpyAudioSource.VoiceCall,
        _ => throw new FormatException($"Unknown scrcpy audioSource: {wire}"),
    };

    public static string ToWire(this ScrcpyInputMode value) => value switch
    {
        ScrcpyInputMode.Inject => "inject",
        ScrcpyInputMode.Uhid => "uhid",
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, "Unknown ScrcpyInputMode"),
    };

    public static ScrcpyInputMode ParseInputMode(string wire) => wire switch
    {
        "inject" => ScrcpyInputMode.Inject,
        "uhid" => ScrcpyInputMode.Uhid,
        _ => throw new FormatException($"Unknown scrcpy inputMode: {wire}"),
    };

    public static string ToWire(this ScrcpyDisplayScaleMode value) => value switch
    {
        ScrcpyDisplayScaleMode.Fit => "fit",
        ScrcpyDisplayScaleMode.Fill => "fill",
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, "Unknown ScrcpyDisplayScaleMode"),
    };

    public static ScrcpyDisplayScaleMode ParseDisplayScaleMode(string wire) => wire switch
    {
        "fit" => ScrcpyDisplayScaleMode.Fit,
        "fill" => ScrcpyDisplayScaleMode.Fill,
        _ => throw new FormatException($"Unknown scrcpy displayScaleMode: {wire}"),
    };
}

public sealed record ScrcpyProfile
{
    public static readonly Regex UuidRegex = new(@"^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$", RegexOptions.Compiled);
    public static readonly Regex HostRegex = new(@"^[A-Za-z0-9:.\-]{1,253}$", RegexOptions.Compiled);
    public static readonly Regex DisplaySpecRegex = new(@"^[0-9]{2,4}x[0-9]{2,4}(?:/[0-9]{2,4})?$", RegexOptions.Compiled);
    public static readonly Regex CameraSizeRegex = new(@"^[0-9]{2,5}x[0-9]{2,5}$", RegexOptions.Compiled);

    public string Id { get; init; } = Guid.NewGuid().ToString("D");
    public string Name { get; init; } = string.Empty;
    public string Group { get; init; } = string.Empty;
    public int SortOrder { get; init; } = 0;

    public ScrcpyConnectionMode ConnectionMode { get; init; } = ScrcpyConnectionMode.SshTunnel;
    public string AdbHost { get; init; } = "127.0.0.1";
    public int AdbPort { get; init; } = 5555;
    public string UsbSerial { get; init; } = string.Empty;

    public string? LinkedSshProfileId { get; init; } = null;
    public string SshHost { get; init; } = string.Empty;
    public int SshPort { get; init; } = 22;
    public string SshUsername { get; init; } = string.Empty;
    public ScrcpySshAuthMethod SshAuthMethod { get; init; } = ScrcpySshAuthMethod.Password;
    public string RemoteAdbHost { get; init; } = "127.0.0.1";
    public int RemoteAdbPort { get; init; } = 5555;

    public ScrcpyVideoSource VideoSource { get; init; } = ScrcpyVideoSource.Display;
    public ScrcpyQualityPreset QualityPreset { get; init; } = ScrcpyQualityPreset.Auto;
    public ScrcpyVideoCodec VideoCodec { get; init; } = ScrcpyVideoCodec.H264;
    public int MaxSize { get; init; } = 1920;
    public int MaxFps { get; init; } = 60;
    public int VideoBitRate { get; init; } = 8_000_000;

    public int DisplayId { get; init; } = 0;
    public bool NewDisplayEnabled { get; init; } = false;
    public string? NewDisplaySpec { get; init; } = null;
    public bool AdaptiveResolution { get; init; } = false;

    public ScrcpyCameraFacing CameraFacing { get; init; } = ScrcpyCameraFacing.Back;
    public string? CameraId { get; init; } = null;
    public string? CameraSize { get; init; } = null;
    public int? CameraFps { get; init; } = null;
    public bool CameraHighSpeed { get; init; } = false;

    public bool AudioEnabled { get; init; } = true;
    public ScrcpyAudioCodec AudioCodec { get; init; } = ScrcpyAudioCodec.Opus;
    public ScrcpyAudioSource AudioSource { get; init; } = ScrcpyAudioSource.Output;
    public int AudioBitRate { get; init; } = 128_000;
    public bool AudioDup { get; init; } = false;

    public ScrcpyInputMode InputMode { get; init; } = ScrcpyInputMode.Inject;
    public bool ClipboardAutosync { get; init; } = true;
    public bool StayAwake { get; init; } = true;
    public bool TurnScreenOff { get; init; } = false;
    public bool PowerOffOnClose { get; init; } = false;
    public bool ShowTouches { get; init; } = false;
    public ScrcpyDisplayScaleMode DisplayScaleMode { get; init; } = ScrcpyDisplayScaleMode.Fit;
    public bool Remembered { get; init; } = false;

    public string EffectiveAdbHost =>
        !string.IsNullOrWhiteSpace(AdbHost)
            ? AdbHost.Trim()
            : (!string.IsNullOrWhiteSpace(RemoteAdbHost) ? RemoteAdbHost.Trim() : "127.0.0.1");

    public int EffectiveAdbPort =>
        AdbPort is >= 1 and <= 65535
            ? AdbPort
            : (RemoteAdbPort is >= 1 and <= 65535 ? RemoteAdbPort : 5555);

    public string EndpointSummary() => ConnectionMode switch
    {
        ScrcpyConnectionMode.SshTunnel =>
            string.IsNullOrWhiteSpace(SshHost)
                ? $"SSH (已关联) → {EffectiveAdbHost}:{EffectiveAdbPort}"
                : $"{(string.IsNullOrWhiteSpace(SshUsername) ? "" : SshUsername + "@")}{SshHost}:{SshPort} → {EffectiveAdbHost}:{EffectiveAdbPort}",
        ScrcpyConnectionMode.Tcp => $"{EffectiveAdbHost}:{EffectiveAdbPort}",
        ScrcpyConnectionMode.Usb => string.IsNullOrWhiteSpace(UsbSerial) ? "USB · 自动选择设备" : $"USB · {UsbSerial}",
        _ => string.Empty,
    };

    public string Validate()
    {
        if (string.IsNullOrEmpty(Id) || !UuidRegex.IsMatch(Id))
            throw new FormatException($"Invalid scrcpy profile id: {Id}");
        if (string.IsNullOrWhiteSpace(Name) || Name.Length > 128 || ContainsControlChars(Name))
            throw new FormatException("Scrcpy profile name must be 1..128 non-control characters.");
        if (Group.Length > 128 || ContainsControlChars(Group))
            throw new FormatException("Scrcpy profile group must be <= 128 non-control characters.");
        if (SortOrder is < 0 or > 1_000_000)
            throw new FormatException($"Invalid sortOrder: {SortOrder}");

        var effectiveHost = EffectiveAdbHost;
        if (!HostRegex.IsMatch(effectiveHost))
            throw new FormatException($"Invalid adbHost: {effectiveHost}");
        if (AdbPort is < 1 or > 65535)
            throw new FormatException($"Invalid adbPort: {AdbPort}");
        if (SshPort is < 1 or > 65535)
            throw new FormatException($"Invalid sshPort: {SshPort}");
        if (RemoteAdbPort is < 1 or > 65535)
            throw new FormatException($"Invalid remoteAdbPort: {RemoteAdbPort}");
        if (MaxSize is < 0 or > 8192)
            throw new FormatException($"Invalid maxSize: {MaxSize}");
        if (MaxFps is < 0 or > 240)
            throw new FormatException($"Invalid maxFps: {MaxFps}");
        if (VideoBitRate is < 100_000 or > 100_000_000)
            throw new FormatException($"Invalid videoBitRate: {VideoBitRate}");
        if (DisplayId is < 0 or > 64)
            throw new FormatException($"Invalid displayId: {DisplayId}");
        if (AudioBitRate is < 16_000 or > 1_536_000)
            throw new FormatException($"Invalid audioBitRate: {AudioBitRate}");
        if (CameraFps is int fps && fps is < 1 or > 480)
            throw new FormatException($"Invalid cameraFps: {fps}");
        if (!string.IsNullOrEmpty(NewDisplaySpec) && !DisplaySpecRegex.IsMatch(NewDisplaySpec))
            throw new FormatException($"Invalid newDisplaySpec: {NewDisplaySpec}");
        if (!string.IsNullOrEmpty(CameraId) && (string.IsNullOrWhiteSpace(CameraId) || CameraId.Length > 64 || ContainsControlChars(CameraId)))
            throw new FormatException($"Invalid cameraId: {CameraId}");
        if (!string.IsNullOrEmpty(CameraSize) && !CameraSizeRegex.IsMatch(CameraSize))
            throw new FormatException($"Invalid cameraSize: {CameraSize}");
        if (!string.IsNullOrEmpty(LinkedSshProfileId) && !UuidRegex.IsMatch(LinkedSshProfileId))
            throw new FormatException($"Invalid linkedSshProfileId: {LinkedSshProfileId}");
        if (!string.IsNullOrEmpty(SshHost) && !HostRegex.IsMatch(SshHost))
            throw new FormatException($"Invalid sshHost: {SshHost}");
        if (!string.IsNullOrEmpty(SshUsername) && (string.IsNullOrWhiteSpace(SshUsername) || SshUsername.Length > 128 || ContainsControlChars(SshUsername)))
            throw new FormatException($"Invalid sshUsername: {SshUsername}");
        if (!string.IsNullOrEmpty(UsbSerial) && (string.IsNullOrWhiteSpace(UsbSerial) || UsbSerial.Length > 128 || ContainsControlChars(UsbSerial)))
            throw new FormatException("Invalid usbSerial.");

        switch (ConnectionMode)
        {
            case ScrcpyConnectionMode.Tcp:
                if (string.IsNullOrWhiteSpace(AdbHost) || !HostRegex.IsMatch(AdbHost))
                    throw new FormatException("TCP mode requires a valid adbHost.");
                break;
            case ScrcpyConnectionMode.SshTunnel:
                if (string.IsNullOrEmpty(LinkedSshProfileId))
                {
                    if (string.IsNullOrWhiteSpace(SshHost) || !HostRegex.IsMatch(SshHost))
                        throw new FormatException("SSH tunnel mode without linkedSshProfileId requires sshHost.");
                    if (string.IsNullOrWhiteSpace(SshUsername) || SshUsername.Length > 128 || ContainsControlChars(SshUsername))
                        throw new FormatException("SSH tunnel mode without linkedSshProfileId requires sshUsername.");
                }
                break;
            case ScrcpyConnectionMode.Usb:
                break;
        }
        return Id;
    }

    internal static bool ContainsControlChars(string value)
    {
        foreach (var ch in value)
            if (char.IsControl(ch)) return true;
        return false;
    }

    public static IReadOnlyList<ScrcpyProfile> CanonicalSort(IEnumerable<ScrcpyProfile> profiles)
    {
        var list = new List<ScrcpyProfile>(profiles);
        list.Sort(static (a, b) =>
        {
            var cmp = a.SortOrder.CompareTo(b.SortOrder);
            return cmp != 0 ? cmp : StringComparer.Ordinal.Compare(a.Id, b.Id);
        });
        return list;
    }
}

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
            WriteProfile(writer, p);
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

public sealed class ScrcpyProfileDav
{
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);
    private static readonly HttpClient SharedClient = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.None,
        UseCookies = false,
        UseProxy = false,
        ConnectTimeout = TimeSpan.FromSeconds(15),
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        MaxResponseHeadersLength = 16,
        MaxResponseDrainSize = 0,
    }) { Timeout = Timeout.InfiniteTimeSpan };

    private readonly Uri _profilesUri;
    private readonly Uri _devicesUri;
    private readonly AuthenticationHeaderValue _authorization;
    private readonly HttpClient _client;

    public string ProfilesDestination => _profilesUri.AbsoluteUri;
    public string DevicesDestination => _devicesUri.AbsoluteUri;

    public sealed class Snapshot
    {
        public bool Exists { get; }
        public IReadOnlyList<ScrcpyProfile> Profiles { get; }
        public IReadOnlyDictionary<string, string> Passwords { get; }
        public string? ETag { get; }
        public byte[]? BodyHash { get; }
        public int OriginalSize { get; }
        public bool NeedsRepair { get; }
        public bool CanUpdate => !Exists || ETag is not null || BodyHash is not null;

        public Snapshot(
            bool exists,
            IReadOnlyList<ScrcpyProfile> profiles,
            string? eTag,
            IReadOnlyDictionary<string, string>? passwords = null,
            byte[]? bodyHash = null,
            int originalSize = 0,
            bool needsRepair = false)
        {
            Exists = exists;
            Profiles = Array.AsReadOnly(profiles.ToArray());
            ETag = eTag;
            Passwords = passwords ?? new Dictionary<string, string>(StringComparer.Ordinal);
            BodyHash = bodyHash;
            OriginalSize = originalSize;
            NeedsRepair = needsRepair;
        }
    }

    public ScrcpyProfileDav(string baseUrl, string username, string password)
        : this(baseUrl, username, password, SharedClient) { }

    public ScrcpyProfileDav(string baseUrl, string username, string password, HttpClient client)
    {
        if (string.IsNullOrWhiteSpace(username) || username.Contains(':') || string.IsNullOrEmpty(password))
            throw WebDavSyncException.ConfigurationRequired();

        var cleanUrl = WebDavSyncService.NormalizeCollectionUrl(baseUrl);
        if (cleanUrl.EndsWith("/" + ScrcpyProfileCodec.FileName + "/", StringComparison.Ordinal))
            cleanUrl = WebDavSyncService.NormalizeCollectionUrl(cleanUrl[..^(ScrcpyProfileCodec.FileName.Length + 1)]);
        else if (cleanUrl.EndsWith("/" + ScrcpyDeviceDocument.FileName + "/", StringComparison.Ordinal))
            cleanUrl = WebDavSyncService.NormalizeCollectionUrl(cleanUrl[..^(ScrcpyDeviceDocument.FileName.Length + 1)]);

        _profilesUri = new Uri(cleanUrl + ScrcpyProfileCodec.FileName, UriKind.Absolute);
        _devicesUri = new Uri(cleanUrl + ScrcpyDeviceDocument.FileName, UriKind.Absolute);
        _client = client ?? throw new ArgumentNullException(nameof(client));

        var cred = Encoding.UTF8.GetBytes($"{username}:{password}");
        try
        {
            _authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(cred));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(cred);
        }
    }

    public Task<Snapshot> DownloadProfilesAsync(CancellationToken ct = default, bool replaceDamaged = false)
        => DownloadAsync(_profilesUri, ScrcpyProfileCodec.MaxDocumentBytes, false, replaceDamaged, ct);

    public Task<Snapshot> DownloadDevicesAsync(CancellationToken ct = default, bool replaceDamaged = false)
        => DownloadAsync(_devicesUri, ScrcpyDeviceDocument.MaxDocumentBytes, true, replaceDamaged, ct);

    private async Task<Snapshot> DownloadAsync(Uri uri, int maxBytes, bool passwords, bool replaceDamaged, CancellationToken ct)
    {
        var (exists, body, etag) = await GetRawAsync(uri, maxBytes, ct).ConfigureAwait(false);
        if (!exists || body == null) return new Snapshot(false, Array.Empty<ScrcpyProfile>(), null);

        try
        {
            var hash = SHA256.HashData(body);
            Snapshot? TryDecode(int length, bool repaired)
            {
                try
                {
                    var json = StrictUtf8.GetString(body, 0, length);
                    var doc = passwords ? ScrcpyDeviceDocument.Decode(json) : null;
                    var rows = doc?.Profiles ?? ScrcpyProfileCodec.Decode(json);
                    return new Snapshot(true, rows, etag, doc?.Passwords, hash, body.Length, repaired);
                }
                catch (Exception ex) when (ex is DecoderFallbackException or FormatException or ArgumentException)
                {
                    return null;
                }
            }

            if (TryDecode(body.Length, false) is { } valid) return valid;

            var trimmedLen = body.Length;
            while (trimmedLen > 0 && body[trimmedLen - 1] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
                trimmedLen--;

            var attempts = 0;
            for (var len = Math.Min(64, trimmedLen / 2); len > 0; len--)
            {
                var end = trimmedLen - len;
                if (body[end - 1] != (byte)'}' || !body.AsSpan(end, len).SequenceEqual(body.AsSpan(end - len, len)))
                    continue;
                if (++attempts > 3) break;
                if (TryDecode(end, true) is { } repaired) return repaired;
            }

            if (replaceDamaged)
                return new Snapshot(true, Array.Empty<ScrcpyProfile>(), etag, null, hash, body.Length, true);

            throw new FormatException("远程手机同步文件损坏。请在本机列表完整的设备上选择上传以恢复。");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(body);
        }
    }

    public async Task UploadProfilesAsync(Snapshot baseSnapshot, IReadOnlyList<ScrcpyProfile> profiles, CancellationToken ct = default)
    {
        var json = ScrcpyProfileCodec.Encode(profiles);
        var raw = StrictUtf8.GetBytes(json);
        try { await PutConditionalAsync(_profilesUri, baseSnapshot, raw, ct).ConfigureAwait(false); }
        finally { CryptographicOperations.ZeroMemory(raw); }
    }

    public async Task UploadDevicesAsync(Snapshot baseSnapshot, ScrcpyDeviceDocument doc, CancellationToken ct = default)
    {
        var json = doc.Encode();
        var raw = StrictUtf8.GetBytes(json);
        try { await PutConditionalAsync(_devicesUri, baseSnapshot, raw, ct).ConfigureAwait(false); }
        finally { CryptographicOperations.ZeroMemory(raw); }
    }

    private async Task<(bool Exists, byte[]? Body, string? ETag)> GetRawAsync(Uri uri, int maxBytes, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(RequestTimeout);
        using var req = new HttpRequestMessage(HttpMethod.Get, uri);
        req.Headers.Authorization = _authorization;
        req.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
        using var resp = await _client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
        if (resp.StatusCode == HttpStatusCode.NotFound)
            return (false, null, null);
        if (resp.StatusCode != HttpStatusCode.OK)
            throw new WebDavSyncException($"WebDAV GET failed ({(int)resp.StatusCode})", (int)resp.StatusCode);

        var bytes = await ReadBoundedAsync(resp.Content, maxBytes, cts.Token).ConfigureAwait(false);
        var etag = resp.Headers.ETag is { IsWeak: false } tag ? tag.ToString() : null;
        return (true, bytes, string.IsNullOrWhiteSpace(etag) ? null : etag);
    }

    private async Task PutConditionalAsync(Uri uri, Snapshot baseSnapshot, byte[] payload, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(RequestTimeout);
        var limit = uri == _devicesUri ? ScrcpyDeviceDocument.MaxDocumentBytes : ScrcpyProfileCodec.MaxDocumentBytes;
        if (baseSnapshot.OriginalSize > limit)
            throw new FormatException("远程手机同步文件过大。");

        var wireBytes = payload;
        var ownsWire = false;
        if (baseSnapshot.Exists && baseSnapshot.OriginalSize > payload.Length)
        {
            wireBytes = new byte[baseSnapshot.OriginalSize];
            ownsWire = true;
            Buffer.BlockCopy(payload, 0, wireBytes, 0, payload.Length);
            Array.Fill(wireBytes, (byte)' ', payload.Length, wireBytes.Length - payload.Length);
        }

        try
        {
            using (var req = new HttpRequestMessage(HttpMethod.Put, uri)
            {
                Content = new ByteArrayContent(wireBytes),
            })
            {
                req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
                req.Headers.Authorization = _authorization;
                if (!baseSnapshot.Exists)
                {
                    req.Headers.TryAddWithoutValidation("If-None-Match", "*");
                }
                else if (!string.IsNullOrWhiteSpace(baseSnapshot.ETag))
                {
                    req.Headers.TryAddWithoutValidation("If-Match", baseSnapshot.ETag);
                }
                else
                {
                    var current = await GetRawAsync(uri, limit, cts.Token).ConfigureAwait(false);
                    if (current.Body == null || baseSnapshot.BodyHash == null ||
                        !CryptographicOperations.FixedTimeEquals(SHA256.HashData(current.Body), baseSnapshot.BodyHash))
                    {
                        throw new WebDavSyncException("云端远程手机配置已变更，请重新同步。", 412);
                    }
                    req.Headers.TryAddWithoutValidation("If-Match", "*");
                }

                using var resp = await _client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
                if (resp.StatusCode is HttpStatusCode.PreconditionFailed or HttpStatusCode.Conflict)
                    throw new WebDavSyncException("云端远程手机配置已变更，请重新同步。", (int)resp.StatusCode);
                if (!resp.IsSuccessStatusCode)
                    throw new WebDavSyncException($"WebDAV PUT failed ({(int)resp.StatusCode})", (int)resp.StatusCode);
            }

            for (var attempt = 0; attempt < 3; attempt++)
            {
                if (attempt > 0) await Task.Delay(attempt * 250, cts.Token).ConfigureAwait(false);
                try
                {
                    var stored = await GetRawAsync(uri, limit, cts.Token).ConfigureAwait(false);
                    if (stored.Body != null)
                    {
                        try
                        {
                            if (stored.Body.AsSpan().SequenceEqual(wireBytes)) return;
                        }
                        finally
                        {
                            CryptographicOperations.ZeroMemory(stored.Body);
                        }
                    }
                }
                catch (Exception ex) when (ex is WebDavSyncException or IOException or HttpRequestException or FormatException)
                {
                }
            }
            throw new WebDavSyncException("远程手机上传后回读校验失败，本机数据已保留，请稍后重新同步。");
        }
        finally
        {
            if (ownsWire)
                CryptographicOperations.ZeroMemory(wireBytes);
        }
    }

    private static async Task<byte[]> ReadBoundedAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream();
        var buf = new byte[16 * 1024];
        while (true)
        {
            var n = await stream.ReadAsync(buf, ct).ConfigureAwait(false);
            if (n == 0) break;
            if (ms.Length + n > maxBytes)
                throw new FormatException($"WebDAV response exceeds {maxBytes} byte limit.");
            ms.Write(buf, 0, n);
        }
        return ms.ToArray();
    }
}

public sealed class LocalScrcpyProfiles
{
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);
    private readonly string _filePath;
    private readonly object _gate = new();

    public LocalScrcpyProfiles(string baseDirectory)
    {
        if (string.IsNullOrWhiteSpace(baseDirectory))
            throw new ArgumentException("baseDirectory is required", nameof(baseDirectory));
        _filePath = Path.Combine(baseDirectory, "scrcpy-profiles.json");
    }

    public string FilePath => _filePath;

    public IReadOnlyList<ScrcpyProfile> LoadAll()
    {
        lock (_gate)
        {
            return LoadAllUnlocked();
        }
    }

    public ScrcpyProfile? Find(string id) =>
        LoadAll().FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.Ordinal));

    public void SaveAll(IEnumerable<ScrcpyProfile> profiles)
    {
        var json = ScrcpyProfileCodec.Encode(profiles);
        lock (_gate)
        {
            AtomicWrite(_filePath, json);
        }
    }

    public IReadOnlyList<ScrcpyProfile> Upsert(ScrcpyProfile profile)
    {
        profile.Validate();
        lock (_gate)
        {
            var existing = LoadAllUnlocked().Where(p => !string.Equals(p.Id, profile.Id, StringComparison.Ordinal)).ToList();
            existing.Add(profile);
            var ordered = ScrcpyProfile.CanonicalSort(existing);
            AtomicWrite(_filePath, ScrcpyProfileCodec.Encode(ordered));
            return ordered;
        }
    }

    public IReadOnlyList<ScrcpyProfile> Delete(string id)
    {
        lock (_gate)
        {
            var remaining = LoadAllUnlocked().Where(p => !string.Equals(p.Id, id, StringComparison.Ordinal)).ToList();
            var ordered = ScrcpyProfile.CanonicalSort(remaining);
            AtomicWrite(_filePath, ScrcpyProfileCodec.Encode(ordered));
            return ordered;
        }
    }

    private IReadOnlyList<ScrcpyProfile> LoadAllUnlocked()
    {
        if (!File.Exists(_filePath))
            return Array.Empty<ScrcpyProfile>();
        var json = File.ReadAllText(_filePath, StrictUtf8);
        return ScrcpyProfileCodec.Decode(json);
    }

    public static void AtomicWrite(string path, string content)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            RdpSyncPaths.CreatePrivateDirectory(dir);
        var tmp = Path.Combine(dir ?? ".", $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(tmp, content, StrictUtf8);
            LinuxSecretProtector.EnforceOwnerOnlyFileMode(tmp);
            File.Move(tmp, path, overwrite: true);
            LinuxSecretProtector.EnforceOwnerOnlyFileMode(path);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }
}

public sealed record ResolvedSshTunnelCredential(
    string Host,
    int Port,
    string Username,
    ScrcpySshAuthMethod AuthMethod,
    string? Password,
    byte[]? PrivateKeyBytes,
    string? KeyPassphrase,
    bool FromLinkedSshProfile);

public sealed class ScrcpyDeviceCredentials
{
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);
    private static readonly byte[] PasswordEntropy = StrictUtf8.GetBytes("RdpSync.Linux.Scrcpy.SshPassword.v1");
    private static readonly byte[] KeyEntropy = StrictUtf8.GetBytes("RdpSync.Linux.Scrcpy.SshPrivateKey.v1");
    private static readonly byte[] PassphraseEntropy = StrictUtf8.GetBytes("RdpSync.Linux.Scrcpy.SshKeyPassphrase.v1");

    private readonly string _directory;
    private readonly LinuxSecretProtector _protector;
    private readonly object _gate = new();

    private sealed class StoredRecord
    {
        public string? PasswordB64 { get; set; }
        public string? PrivateKeyB64 { get; set; }
        public string? PassphraseB64 { get; set; }
    }

    public ScrcpyDeviceCredentials(string baseDirectory, LinuxSecretProtector protector)
    {
        if (string.IsNullOrWhiteSpace(baseDirectory))
            throw new ArgumentException("baseDirectory is required", nameof(baseDirectory));
        _protector = protector ?? throw new ArgumentNullException(nameof(protector));
        _directory = Path.Combine(baseDirectory, "scrcpy-credentials");
    }

    public bool HasAnyCredential(string profileId)
    {
        lock (_gate)
        {
            var rec = ReadRecord(profileId);
            return rec != null && (rec.PasswordB64 != null || rec.PrivateKeyB64 != null);
        }
    }

    public string? ReadSshPassword(string profileId)
    {
        lock (_gate)
        {
            var rec = ReadRecord(profileId);
            return UnprotectString(rec?.PasswordB64, PasswordEntropy);
        }
    }

    public void SaveSshPassword(string profileId, string? password)
    {
        ValidateId(profileId);
        lock (_gate)
        {
            var rec = ReadRecord(profileId) ?? new StoredRecord();
            rec.PasswordB64 = string.IsNullOrEmpty(password) ? null : ProtectString(password, PasswordEntropy);
            WriteOrDeleteRecord(profileId, rec);
        }
    }

    public (byte[]? PrivateKey, string? Passphrase) ReadSshPrivateKey(string profileId)
    {
        lock (_gate)
        {
            var rec = ReadRecord(profileId);
            if (rec == null) return (null, null);
            return (UnprotectBytes(rec.PrivateKeyB64, KeyEntropy), UnprotectString(rec.PassphraseB64, PassphraseEntropy));
        }
    }

    public void SaveSshPrivateKey(string profileId, byte[]? privateKeyBytes, string? passphrase)
    {
        ValidateId(profileId);
        lock (_gate)
        {
            var rec = ReadRecord(profileId) ?? new StoredRecord();
            rec.PrivateKeyB64 = privateKeyBytes is { Length: > 0 } ? ProtectBytes(privateKeyBytes, KeyEntropy) : null;
            rec.PassphraseB64 = string.IsNullOrEmpty(passphrase) ? null : ProtectString(passphrase, PassphraseEntropy);
            WriteOrDeleteRecord(profileId, rec);
        }
    }

    public void Delete(string profileId)
    {
        ValidateId(profileId);
        lock (_gate)
        {
            var path = PathFor(profileId);
            if (File.Exists(path)) File.Delete(path);
        }
    }

    public IReadOnlyDictionary<string, string> ReadAllSshPasswords(IEnumerable<ScrcpyProfile> profiles)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var profile in profiles)
        {
            if (profile.ConnectionMode != ScrcpyConnectionMode.SshTunnel) continue;
            if (!string.IsNullOrEmpty(profile.LinkedSshProfileId)) continue;
            var pw = ReadSshPassword(profile.Id);
            if (!string.IsNullOrEmpty(pw))
                result[profile.Id] = pw;
        }
        return result;
    }

    public ResolvedSshTunnelCredential ResolveTunnelCredential(
        ScrcpyProfile profile,
        Func<string, SshProfileWire?>? findLinkedSshProfile = null,
        Func<SshProfileWire, (string? Password, byte[]? KeyBytes, string? Passphrase)>? readLinkedSshSecret = null)
    {
        if (profile.ConnectionMode != ScrcpyConnectionMode.SshTunnel)
            throw new InvalidOperationException("Profile is not configured for SSH tunnel mode.");

        if (!string.IsNullOrEmpty(profile.LinkedSshProfileId) && findLinkedSshProfile != null)
        {
            var linked = findLinkedSshProfile(profile.LinkedSshProfileId)
                ?? throw new InvalidOperationException($"Linked SSH profile '{profile.LinkedSshProfileId}' was not found.");
            var secret = readLinkedSshSecret?.Invoke(linked) ?? (null, null, null);
            var authMethod = secret.KeyBytes is { Length: > 0 }
                ? ScrcpySshAuthMethod.PrivateKey
                : ScrcpySshAuthMethod.Password;
            return new ResolvedSshTunnelCredential(
                Host: linked.Host,
                Port: linked.Port,
                Username: linked.Username,
                AuthMethod: authMethod,
                Password: secret.Password,
                PrivateKeyBytes: secret.KeyBytes,
                KeyPassphrase: secret.Passphrase,
                FromLinkedSshProfile: true);
        }

        var password = ReadSshPassword(profile.Id);
        var (keyBytes, passphrase) = ReadSshPrivateKey(profile.Id);
        return new ResolvedSshTunnelCredential(
            Host: profile.SshHost,
            Port: profile.SshPort,
            Username: profile.SshUsername,
            AuthMethod: profile.SshAuthMethod,
            Password: password,
            PrivateKeyBytes: keyBytes,
            KeyPassphrase: passphrase,
            FromLinkedSshProfile: false);
    }

    private string PathFor(string profileId) => Path.Combine(_directory, $"{profileId}.json");

    private static void ValidateId(string profileId)
    {
        if (!Guid.TryParseExact(profileId, "D", out _))
            throw new ArgumentException($"Invalid profile id: {profileId}", nameof(profileId));
    }

    private StoredRecord? ReadRecord(string profileId)
    {
        ValidateId(profileId);
        var path = PathFor(profileId);
        if (!File.Exists(path)) return null;
        var json = File.ReadAllText(path, StrictUtf8);
        return JsonConvert.DeserializeObject<StoredRecord>(json);
    }

    private void WriteOrDeleteRecord(string profileId, StoredRecord rec)
    {
        var path = PathFor(profileId);
        if (rec.PasswordB64 == null && rec.PrivateKeyB64 == null && rec.PassphraseB64 == null)
        {
            if (File.Exists(path)) File.Delete(path);
            return;
        }
        RdpSyncPaths.CreatePrivateDirectory(_directory);
        var json = JsonConvert.SerializeObject(rec, Formatting.None);
        LocalScrcpyProfiles.AtomicWrite(path, json);
    }

    private string ProtectString(string plain, byte[] entropy)
    {
        var bytes = StrictUtf8.GetBytes(plain);
        try { return ProtectBytes(bytes, entropy); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private string ProtectBytes(byte[] plain, byte[] entropy)
    {
        var cipher = _protector.ProtectBytes(plain, entropy);
        return Convert.ToBase64String(cipher);
    }

    private string? UnprotectString(string? b64, byte[] entropy)
    {
        var bytes = UnprotectBytes(b64, entropy);
        if (bytes == null) return null;
        try { return StrictUtf8.GetString(bytes); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private byte[]? UnprotectBytes(string? b64, byte[] entropy)
    {
        if (string.IsNullOrEmpty(b64)) return null;
        try
        {
            var cipher = Convert.FromBase64String(b64);
            return _protector.UnprotectBytes(cipher, entropy);
        }
        catch (CryptographicException)
        {
            return null;
        }
        catch (FormatException)
        {
            return null;
        }
    }
}

public sealed record ScrcpyPasswordSyncResult(
    int ProfileCount,
    int PasswordCount,
    int PasswordsUpdatedLocally,
    bool Uploaded);

public sealed class ScrcpyPasswordSync
{
    private readonly LocalScrcpyProfiles _localProfiles;
    private readonly ScrcpyDeviceCredentials _credentials;
    private readonly ScrcpyProfileDav _dav;

    public ScrcpyPasswordSync(LocalScrcpyProfiles localProfiles, ScrcpyDeviceCredentials credentials, ScrcpyProfileDav dav)
    {
        _localProfiles = localProfiles ?? throw new ArgumentNullException(nameof(localProfiles));
        _credentials = credentials ?? throw new ArgumentNullException(nameof(credentials));
        _dav = dav ?? throw new ArgumentNullException(nameof(dav));
    }

    public async Task<ScrcpyPasswordSyncResult> SyncAsync(ScrcpySyncMode mode, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var localList = _localProfiles.LoadAll();
        var localPasswords = mode == ScrcpySyncMode.Download
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : new Dictionary<string, string>(_credentials.ReadAllSshPasswords(localList), StringComparer.Ordinal);

        var snapshot = await _dav.DownloadDevicesAsync(ct, replaceDamaged: mode == ScrcpySyncMode.Upload && localList.Count > 0).ConfigureAwait(false);
        if (!snapshot.Exists && mode == ScrcpySyncMode.Download)
            throw new FileNotFoundException("WebDAV 上还没有 Scrcpy 含密码文件，请先从已有密码的设备上传。");

        var localDoc = new ScrcpyDeviceDocument(localList, localPasswords);
        var remoteDoc = new ScrcpyDeviceDocument(snapshot.Profiles, snapshot.Passwords);
        var combined = localDoc.Combine(remoteDoc, mode);

        var shouldUpload = mode != ScrcpySyncMode.Download
            && (snapshot.NeedsRepair || combined.Encode() != remoteDoc.Encode() || (!snapshot.Exists && (combined.Profiles.Count > 0 || mode == ScrcpySyncMode.Upload)));
        if (shouldUpload)
        {
            await _dav.UploadDevicesAsync(snapshot, combined, ct).ConfigureAwait(false);
        }

        _localProfiles.SaveAll(combined.Profiles);
        var updatedCount = 0;
        if (mode != ScrcpySyncMode.Upload)
        {
            foreach (var profile in combined.Profiles)
            {
                if (!remoteDoc.Passwords.TryGetValue(profile.Id, out var remotePw))
                    continue;
                var existing = _credentials.ReadSshPassword(profile.Id);
                if (mode == ScrcpySyncMode.Download || string.IsNullOrEmpty(existing))
                {
                    if (!string.Equals(existing, remotePw, StringComparison.Ordinal))
                    {
                        _credentials.SaveSshPassword(profile.Id, remotePw);
                        updatedCount++;
                    }
                }
            }
        }

        return new ScrcpyPasswordSyncResult(
            ProfileCount: combined.Profiles.Count,
            PasswordCount: combined.Passwords.Count,
            PasswordsUpdatedLocally: updatedCount,
            Uploaded: shouldUpload);
    }
}

public sealed record ScrcpySyncResult(
    int ProfileCount,
    int PasswordCount,
    bool Uploaded,
    bool IncludedPasswords);

public sealed class ScrcpySyncCoordinator
{
    private readonly LocalScrcpyProfiles _localProfiles;
    private readonly ScrcpyDeviceCredentials _credentials;
    private readonly ScrcpyProfileDav _dav;

    public ScrcpySyncCoordinator(LocalScrcpyProfiles localProfiles, ScrcpyDeviceCredentials credentials, ScrcpyProfileDav dav)
    {
        _localProfiles = localProfiles ?? throw new ArgumentNullException(nameof(localProfiles));
        _credentials = credentials ?? throw new ArgumentNullException(nameof(credentials));
        _dav = dav ?? throw new ArgumentNullException(nameof(dav));
    }

    public async Task<ScrcpySyncResult> SyncAsync(
        ScrcpySyncMode mode,
        bool includePasswords = false,
        CancellationToken ct = default)
    {
        if (includePasswords)
        {
            var pwSync = new ScrcpyPasswordSync(_localProfiles, _credentials, _dav);
            var res = await pwSync.SyncAsync(mode, ct).ConfigureAwait(false);
            return new ScrcpySyncResult(res.ProfileCount, res.PasswordCount, res.Uploaded, IncludedPasswords: true);
        }

        ct.ThrowIfCancellationRequested();
        var localList = _localProfiles.LoadAll();
        var snapshot = await _dav.DownloadProfilesAsync(ct, replaceDamaged: mode == ScrcpySyncMode.Upload && localList.Count > 0).ConfigureAwait(false);
        if (!snapshot.Exists && mode == ScrcpySyncMode.Download)
            throw new FileNotFoundException("WebDAV 上还没有 Scrcpy 配置文件，请先上传。");

        IReadOnlyList<ScrcpyProfile> combined = mode switch
        {
            ScrcpySyncMode.Upload => localList,
            ScrcpySyncMode.Download => snapshot.Profiles,
            ScrcpySyncMode.Merge => MergeMetadataOnly(localList, snapshot.Profiles),
            _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unknown ScrcpySyncMode"),
        };

        var shouldUpload = mode != ScrcpySyncMode.Download
            && (snapshot.NeedsRepair
                || ScrcpyProfileCodec.Encode(combined) != ScrcpyProfileCodec.Encode(snapshot.Profiles)
                || (!snapshot.Exists && (combined.Count > 0 || mode == ScrcpySyncMode.Upload)));
        if (shouldUpload)
        {
            await _dav.UploadProfilesAsync(snapshot, combined, ct).ConfigureAwait(false);
        }

        _localProfiles.SaveAll(combined);
        return new ScrcpySyncResult(combined.Count, 0, shouldUpload, IncludedPasswords: false);
    }

    private static IReadOnlyList<ScrcpyProfile> MergeMetadataOnly(
        IReadOnlyList<ScrcpyProfile> local,
        IReadOnlyList<ScrcpyProfile> remote)
    {
        var map = new Dictionary<string, ScrcpyProfile>(StringComparer.Ordinal);
        foreach (var p in remote) map[p.Id] = p;
        foreach (var p in local) map[p.Id] = p;
        return ScrcpyProfile.CanonicalSort(map.Values);
    }
}

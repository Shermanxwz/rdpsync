// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace _1RM.Service.Scrcpy;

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

/// <summary>
/// Cross-platform Scrcpy profile model, 100% wire-compatible with Android Wave 1 <c>ScrcpyProfileWire.kt</c>.
/// Contains zero secrets (SSH passwords, private keys, and ADB RSA keys are stored locally via DPAPI only).
/// </summary>
public sealed record ScrcpyProfile
{
    internal static readonly Regex UuidRegex = new(@"^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$", RegexOptions.Compiled);
    internal static readonly Regex HostRegex = new(@"^[A-Za-z0-9:.\-]{1,253}$", RegexOptions.Compiled);
    internal static readonly Regex DisplaySpecRegex = new(@"^[0-9]{2,4}x[0-9]{2,4}(?:/[0-9]{2,4})?$", RegexOptions.Compiled);
    internal static readonly Regex CameraSizeRegex = new(@"^[0-9]{2,5}x[0-9]{2,5}$", RegexOptions.Compiled);

    public string Id { get; init; } = Guid.NewGuid().ToString("D");
    public string Name { get; init; } = string.Empty;
    public string Group { get; init; } = string.Empty;
    public int SortOrder { get; init; } = 0;

    // Transport (AdbHost/AdbPort are authoritative for both TCP and SSH tunnel, matching Android ScrcpyProfileWire.kt)
    public ScrcpyConnectionMode ConnectionMode { get; init; } = ScrcpyConnectionMode.SshTunnel;
    public string AdbHost { get; init; } = "127.0.0.1";
    public int AdbPort { get; init; } = 5555;
    public string UsbSerial { get; init; } = string.Empty;

    // SSH Tunnel (active when ConnectionMode == SshTunnel)
    public string? LinkedSshProfileId { get; init; } = null;
    public string SshHost { get; init; } = string.Empty;
    public int SshPort { get; init; } = 22;
    public string SshUsername { get; init; } = string.Empty;
    public ScrcpySshAuthMethod SshAuthMethod { get; init; } = ScrcpySshAuthMethod.Password;
    public string RemoteAdbHost { get; init; } = "127.0.0.1";
    public int RemoteAdbPort { get; init; } = 5555;

    // Video & Quality
    public ScrcpyVideoSource VideoSource { get; init; } = ScrcpyVideoSource.Display;
    public ScrcpyQualityPreset QualityPreset { get; init; } = ScrcpyQualityPreset.Auto;
    public ScrcpyVideoCodec VideoCodec { get; init; } = ScrcpyVideoCodec.H264;
    public int MaxSize { get; init; } = 1920;
    public int MaxFps { get; init; } = 60;
    public int VideoBitRate { get; init; } = 8_000_000;

    // Display / Virtual Display
    public int DisplayId { get; init; } = 0;
    public bool NewDisplayEnabled { get; init; } = false;
    public string? NewDisplaySpec { get; init; } = null;
    public bool AdaptiveResolution { get; init; } = false;

    // Camera (active when VideoSource == Camera)
    public ScrcpyCameraFacing CameraFacing { get; init; } = ScrcpyCameraFacing.Back;
    public string? CameraId { get; init; } = null;
    public string? CameraSize { get; init; } = null;
    public int? CameraFps { get; init; } = null;
    public bool CameraHighSpeed { get; init; } = false;

    // Audio
    public bool AudioEnabled { get; init; } = true;
    public ScrcpyAudioCodec AudioCodec { get; init; } = ScrcpyAudioCodec.Opus;
    public ScrcpyAudioSource AudioSource { get; init; } = ScrcpyAudioSource.Output;
    public int AudioBitRate { get; init; } = 128_000;
    public bool AudioDup { get; init; } = false;

    // Control & Device Behavior
    public ScrcpyInputMode InputMode { get; init; } = ScrcpyInputMode.Inject;
    public bool LocalImeTakeover { get; init; } = true;
    public bool ClipboardAutosync { get; init; } = true;
    public bool StayAwake { get; init; } = true;
    public bool TurnScreenOff { get; init; } = false;
    public bool PowerOffOnClose { get; init; } = false;
    public bool ShowTouches { get; init; } = false;
    public ScrcpyDisplayScaleMode DisplayScaleMode { get; init; } = ScrcpyDisplayScaleMode.Fit;
    public bool Remembered { get; init; } = false;

    /// <summary>
    /// Resolves the authoritative ADB host for wire serialization and transport connection.
    /// Never returns an empty string so Android <c>hostRegex</c> validation always succeeds.
    /// </summary>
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
        {
            if (char.IsControl(ch)) return true;
        }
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

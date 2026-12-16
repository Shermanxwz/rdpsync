// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using _1RM.Service.Scrcpy.Adb;

namespace _1RM.Service.Scrcpy.Protocol;

/// <summary>
/// Builds <c>scrcpy-server v5.1</c> launch and query commands and verifies/deploys
/// the selected, pinned server over <see cref="AdbSyncClient"/>.
/// </summary>
public static class ScrcpyServerOptions
{
    public const string ServerVersion = "5.1";
    public const string ServerSha256 = "7adb82c9634e015df3b34d7eef44a2a0fde4cd2a5d302a886e438e47f15c1739";
    public const long ServerSize = 734514L;
    public const string RemoteServerPath = "/data/local/tmp/scrcpy-server.jar";

    internal sealed record ServerAsset(string FileName, string RemotePath, string Sha256, long Size)
    {
        public string BundledPath => Path.Combine(AppContext.BaseDirectory, "scrcpy", FileName);
    }

    internal static readonly ServerAsset CodecProbe = new("rdpsync-codec-v1.jar",
        "/data/local/tmp/rdpsync-codec-v1.jar", "c39398f787aed76b08a4ad6ca3dc3b21121464d5bc1c42309c70c189d438022f", 5272L);
    private static readonly ServerAsset Stock = new("scrcpy-server.jar", RemoteServerPath, ServerSha256, ServerSize);
    private static readonly ServerAsset Adaptive = new("rdpsync-video-5.1-v1.jar",
        "/data/local/tmp/rdpsync-video-5.1-v1.jar",
        "85edc0315270b7210769a81aa8306a33067492044401a347357497c29fb591f3", 221228L);

    // Use the original preset. A resolved Auto tier is a concrete custom encoder configuration.
    internal static ServerAsset ServerFor(ScrcpyProfile profile) =>
        profile.QualityPreset == ScrcpyQualityPreset.Auto && profile.VideoSource == ScrcpyVideoSource.Display
            ? Adaptive : Stock;

    private static readonly Regex ScidRegex = new(@"^[0-9a-f]{8}$", RegexOptions.Compiled);
    private static readonly HashSet<string> ValidQueryFlags = new(StringComparer.Ordinal)
    {
        "list_cameras", "list_displays", "list_apps", "list_encoders",
    };

    public static string GenerateScid()
    {
        var value = RandomNumberGenerator.GetInt32(0, int.MaxValue);
        return value.ToString("x8");
    }

    public static int EffectiveMaxSize(ScrcpyProfile profile) => profile.QualityPreset switch
    {
        ScrcpyQualityPreset.Auto => 1920,
        ScrcpyQualityPreset.Fast720p => 1280,
        ScrcpyQualityPreset.Balanced1080p => 1920,
        ScrcpyQualityPreset.Original => 0,
        ScrcpyQualityPreset.Custom => profile.MaxSize,
        _ => profile.MaxSize,
    };

    public static int EffectiveVideoBitRate(ScrcpyProfile profile) => profile.QualityPreset switch
    {
        ScrcpyQualityPreset.Auto => 8_000_000,
        ScrcpyQualityPreset.Fast720p => 4_000_000,
        ScrcpyQualityPreset.Balanced1080p => 8_000_000,
        ScrcpyQualityPreset.Original => 16_000_000,
        ScrcpyQualityPreset.Custom => profile.VideoBitRate,
        _ => profile.VideoBitRate,
    };

    public static string BuildLaunchCommand(
        ScrcpyProfile profile,
        string scid,
        bool controlEnabled = true,
        string serverPath = RemoteServerPath)
    {
        if (profile is null) throw new ArgumentNullException(nameof(profile));
        if (string.IsNullOrEmpty(scid) || !ScidRegex.IsMatch(scid))
            throw new ArgumentException("scid must be 8 lowercase hex characters.", nameof(scid));

        var args = new List<string>
        {
            $"CLASSPATH={serverPath}",
            "app_process",
            "/",
            "com.genymobile.scrcpy.Server",
            ServerVersion,
            $"scid={scid}",
            "log_level=info",
            "tunnel_forward=true",
            "cleanup=false",
            "send_dummy_byte=true",
            "send_device_meta=true",
            "send_frame_meta=true",
            "video=true",
            $"video_source={profile.VideoSource.ToWire()}",
            $"video_codec={profile.VideoCodec.ToWire()}",
            $"video_bit_rate={EffectiveVideoBitRate(profile)}",
        };

        var maxSize = EffectiveMaxSize(profile);
        if (maxSize > 0) args.Add($"max_size={maxSize}");
        if (profile.MaxFps > 0) args.Add($"max_fps={profile.MaxFps}");

        if (profile.VideoSource == ScrcpyVideoSource.Display)
        {
            args.Add("downsize_on_error=true");
            args.Add("video_codec_options=i-frame-interval=2");

            if (profile.NewDisplayEnabled)
            {
                args.Add($"new_display={profile.NewDisplaySpec ?? string.Empty}");
                args.Add("flex_display=true");
                args.Add("display_ime_policy=local");
            }
            else if (profile.DisplayId != 0)
            {
                args.Add($"display_id={profile.DisplayId}");
            }
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(profile.CameraId))
                args.Add($"camera_id={profile.CameraId}");
            else
                args.Add($"camera_facing={profile.CameraFacing.ToWire()}");

            if (!string.IsNullOrWhiteSpace(profile.CameraSize))
                args.Add($"camera_size={profile.CameraSize}");
            if (profile.CameraFps.HasValue)
                args.Add($"camera_fps={profile.CameraFps.Value}");
            if (profile.CameraHighSpeed)
                args.Add("camera_high_speed=true");
        }

        args.Add($"audio={(profile.AudioEnabled ? "true" : "false")}");
        if (profile.AudioEnabled)
        {
            args.Add($"audio_codec={profile.AudioCodec.ToWire()}");
            args.Add($"audio_source={profile.AudioSource.ToWire()}");
            args.Add($"audio_bit_rate={profile.AudioBitRate}");
            if (profile.AudioDup) args.Add("audio_dup=true");
        }

        // Control channel MUST remain enabled in BOTH display and camera modes (torch/zoom in camera mode).
        args.Add($"control={(controlEnabled ? "true" : "false")}");
        if (controlEnabled && profile.VideoSource == ScrcpyVideoSource.Display)
        {
            args.Add($"clipboard_autosync={(profile.ClipboardAutosync ? "true" : "false")}");
            args.Add($"stay_awake={(profile.StayAwake ? "true" : "false")}");
            args.Add($"power_off_on_close={(profile.PowerOffOnClose ? "true" : "false")}");
            args.Add($"show_touches={(profile.ShowTouches ? "true" : "false")}");
        }

        return string.Join(" ", args);
    }

    internal static void VerifyServer(byte[] bytes, string sha = ServerSha256, long size = ServerSize)
    {
        if (bytes.LongLength != size || !Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes))
            .Equals(sha, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Unexpected RdpSync server asset.");
    }

    public static string BuildQueryCommand(string queryFlag, string serverPath = RemoteServerPath)
    {
        if (!ValidQueryFlags.Contains(queryFlag))
            throw new ArgumentException($"Unsupported scrcpy query flag: {queryFlag}", nameof(queryFlag));
        return $"CLASSPATH={serverPath} app_process / com.genymobile.scrcpy.Server {ServerVersion} cleanup=false {queryFlag}=true";
    }

    /// <summary>
    /// Verify the selected server by length and SHA-256. Returns true if pushed.
    /// </summary>
    public static bool EnsureServerDeployed(
        AdbClient adbClient,
        AdbSyncClient syncClient,
        Func<byte[]> loadServerBytes,
        string expectedSha256 = ServerSha256,
        long expectedSize = ServerSize,
        string remotePath = RemoteServerPath)
    {
        AdbStatResult? stat = null;
        try { stat = syncClient.Stat(remotePath); } catch { }

        if (stat is { Exists: true } && stat.Size == expectedSize)
        {
            var hashOut = string.Empty;
            try
            {
                hashOut = adbClient.ExecShell(
                    $"sha256sum {remotePath} 2>/dev/null || toybox sha256sum {remotePath} 2>/dev/null");
            }
            catch { }

            if (hashOut.Trim().StartsWith(expectedSha256, StringComparison.OrdinalIgnoreCase))
                return false;
        }

        var bytes = loadServerBytes();
        VerifyServer(bytes, expectedSha256, expectedSize);
        using var ms = new MemoryStream(bytes, writable: false);
        syncClient.Push(remotePath, ms, mode: 0b110_100_100, totalBytes: bytes.Length);
        return true;
    }
}

// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace _1RM.Service.Scrcpy.Protocol;

public sealed record ScrcpyCameraInfo(string Id, string Facing, string Size, IReadOnlyList<int> Fps);
public sealed record ScrcpyDisplayInfo(int Id, int Width, int Height);
public sealed record ScrcpyAppInfo(bool IsSystem, string Name, string PackageName);
public sealed record ScrcpyEncoderInfo(string MediaType, string Codec, string EncoderName, string Attributes);

/// <summary>
/// Parsers for <c>scrcpy-server v5.1</c> query mode outputs
/// (<c>list_cameras</c>, <c>list_displays</c>, <c>list_apps</c>, <c>list_encoders</c>).
/// </summary>
public static class ScrcpyInfoParsers
{
    private static readonly Regex CameraRegex = new(
        @"--camera-id=(\S+)\s+\((\w+),\s*(\d+x\d+),\s*fps=\[([^\]]*)\]\)",
        RegexOptions.Compiled);

    private static readonly Regex DisplayRegex = new(
        @"--display-id=(\d+)\s+\((\d+)x(\d+)\)",
        RegexOptions.Compiled);

    private static readonly Regex AppRegex = new(
        @"^\s*([*-])\s+(.+?)\s{2,}([A-Za-z0-9_.]+)\s*$",
        RegexOptions.Compiled);

    private static readonly Regex EncoderRegex = new(
        @"--(video|audio)-codec=([a-z0-9_]+)\s+--(video|audio)-encoder='?([^'\s]+)'?\s*(?:\(([^)]*)\))?",
        RegexOptions.Compiled);

    public static IReadOnlyList<ScrcpyCameraInfo> ParseCameras(string output)
    {
        var list = new List<ScrcpyCameraInfo>();
        if (string.IsNullOrEmpty(output)) return list;
        using var reader = new StringReader(output);
        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            var m = CameraRegex.Match(line);
            if (!m.Success) continue;
            var fpsList = new List<int>();
            foreach (var part in m.Groups[4].Value.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                if (int.TryParse(part.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var fps))
                    fpsList.Add(fps);
            }
            list.Add(new ScrcpyCameraInfo(m.Groups[1].Value, m.Groups[2].Value, m.Groups[3].Value, fpsList));
        }
        return list;
    }

    public static IReadOnlyList<ScrcpyDisplayInfo> ParseDisplays(string output)
    {
        var list = new List<ScrcpyDisplayInfo>();
        if (string.IsNullOrEmpty(output)) return list;
        using var reader = new StringReader(output);
        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            var m = DisplayRegex.Match(line);
            if (!m.Success) continue;
            list.Add(new ScrcpyDisplayInfo(
                int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture),
                int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture),
                int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture)));
        }
        return list;
    }

    public static IReadOnlyList<ScrcpyAppInfo> ParseApps(string output)
    {
        var list = new List<ScrcpyAppInfo>();
        if (string.IsNullOrEmpty(output)) return list;
        using var reader = new StringReader(output);
        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            var m = AppRegex.Match(line);
            if (!m.Success) continue;
            list.Add(new ScrcpyAppInfo(
                IsSystem: m.Groups[1].Value == "*",
                Name: m.Groups[2].Value.Trim(),
                PackageName: m.Groups[3].Value.Trim()));
        }
        return list;
    }

    public static IReadOnlyList<ScrcpyEncoderInfo> ParseEncoders(string output)
    {
        var list = new List<ScrcpyEncoderInfo>();
        if (string.IsNullOrEmpty(output)) return list;
        using var reader = new StringReader(output);
        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            var m = EncoderRegex.Match(line);
            if (!m.Success) continue;
            list.Add(new ScrcpyEncoderInfo(
                MediaType: m.Groups[1].Value,
                Codec: m.Groups[2].Value,
                EncoderName: m.Groups[4].Value,
                Attributes: m.Groups[5].Value.Trim()));
        }
        return list;
    }
}

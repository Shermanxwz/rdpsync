// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Globalization;
using System.Text.RegularExpressions;

namespace _1RM.Service.Scrcpy.Protocol;

public sealed record ScrcpyDisplayMetrics(
    int PhysicalWidth,
    int PhysicalHeight,
    int PhysicalDpi,
    int? OverrideWidth = null,
    int? OverrideHeight = null,
    int? OverrideDpi = null)
{
    public bool HasValidPhysical => PhysicalWidth > 0 && PhysicalHeight > 0;
    public int EffectiveWidth => OverrideWidth is > 0 ? OverrideWidth.Value : PhysicalWidth;
    public int EffectiveHeight => OverrideHeight is > 0 ? OverrideHeight.Value : PhysicalHeight;
    public int EffectiveDpi => OverrideDpi is > 0 ? OverrideDpi.Value : (PhysicalDpi > 0 ? PhysicalDpi : 320);
}

public sealed record ScrcpyAdaptiveResolutionPlan(
    int Width,
    int Height,
    int Dpi,
    bool UseVirtualDisplay,
    string Spec);

/// <summary>
/// RDP-like adaptive client resolution planner for Android and Windows parity.
/// Computes 16px-aligned target dimensions matching the client viewport aspect ratio
/// (480px floor, 680k pixel budget for constrained software encoders), scales DPI proportionally,
/// and produces native <c>new_display</c> specs for <c>flex_display</c> virtual displays.
/// </summary>
public static class ScrcpyResolutionPlanner
{
    public const int MinDimension = 480;
    public const int MaxDimension = 2560;
    public const int Alignment = 16;
    public const int MinDpi = 200;
    public const int MaxDpi = 480;
    public const int ConstrainedSoftwareMaxPixels = 680_000;
    public const string WmSeparator = "__WM__";

    private static readonly Regex PhysicalSizeRegex = new(@"Physical\s+size:\s*(\d+)\s*x\s*(\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex OverrideSizeRegex = new(@"Override\s+size:\s*(\d+)\s*x\s*(\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex PhysicalDensityRegex = new(@"Physical\s+density:\s*(\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex OverrideDensityRegex = new(@"Override\s+density:\s*(\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static ScrcpyDisplayMetrics? ParseWmOutput(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;

        var physSizeMatch = PhysicalSizeRegex.Match(raw);
        var ovrSizeMatch = OverrideSizeRegex.Match(raw);
        var physDpiMatch = PhysicalDensityRegex.Match(raw);
        var ovrDpiMatch = OverrideDensityRegex.Match(raw);

        var physW = physSizeMatch.Success ? ParsePositive(physSizeMatch.Groups[1].Value) : 0;
        var physH = physSizeMatch.Success ? ParsePositive(physSizeMatch.Groups[2].Value) : 0;
        var ovrW = ovrSizeMatch.Success ? ParsePositiveNullable(ovrSizeMatch.Groups[1].Value) : null;
        var ovrH = ovrSizeMatch.Success ? ParsePositiveNullable(ovrSizeMatch.Groups[2].Value) : null;
        var physDpi = physDpiMatch.Success ? ParsePositive(physDpiMatch.Groups[1].Value) : 0;
        var ovrDpi = ovrDpiMatch.Success ? ParsePositiveNullable(ovrDpiMatch.Groups[1].Value) : null;

        if (physW <= 0 && physH <= 0 && physDpi <= 0 && ovrW is null && ovrDpi is null)
            return null;

        return new ScrcpyDisplayMetrics(physW, physH, physDpi, ovrW, ovrH, ovrDpi);
    }

    public static ScrcpyAdaptiveResolutionPlan? Plan(
        int clientWidthPx,
        int clientHeightPx,
        ScrcpyDeviceProbe probe,
        int tierMaxSize,
        ScrcpyDisplayMetrics? metrics,
        bool useVirtualDisplay)
    {
        if (clientWidthPx <= 0 || clientHeightPx <= 0) return null;
        if (probe is null) throw new ArgumentNullException(nameof(probe));

        var aspect = (double)clientWidthPx / clientHeightPx;
        var isConstrainedSw = probe.IsSoftwareOnly && (probe.CpuCount <= 0 || probe.CpuCount <= 2);

        int maxLongEdge;
        if (isConstrainedSw)
        {
            maxLongEdge = tierMaxSize > 0 ? Math.Min(tierMaxSize, 1280) : 1280;
        }
        else if (probe.IsSoftwareOnly)
        {
            maxLongEdge = tierMaxSize > 0 ? Math.Min(tierMaxSize, 1280) : 1280;
        }
        else
        {
            maxLongEdge = tierMaxSize > 0 ? Math.Min(tierMaxSize, 1920) : 1920;
        }
        maxLongEdge = Math.Clamp(maxLongEdge, MinDimension, MaxDimension);

        double rawW;
        double rawH;
        if (clientWidthPx >= clientHeightPx)
        {
            rawW = Math.Min(clientWidthPx, maxLongEdge);
            rawH = rawW / aspect;
        }
        else
        {
            rawH = Math.Min(clientHeightPx, maxLongEdge);
            rawW = rawH * aspect;
        }

        if (isConstrainedSw && rawW * rawH > ConstrainedSoftwareMaxPixels)
        {
            var scale = Math.Sqrt(ConstrainedSoftwareMaxPixels / (rawW * rawH));
            rawW *= scale;
            rawH *= scale;
        }

        var targetW = Align16Clamped(rawW);
        var targetH = Align16Clamped(rawH);

        // Re-verify pixel budget after rounding up to 16px boundary on constrained SW
        if (isConstrainedSw && targetW * targetH > ConstrainedSoftwareMaxPixels)
        {
            var scale = Math.Sqrt(ConstrainedSoftwareMaxPixels / (double)(targetW * targetH));
            targetW = Align16FloorClamped(targetW * scale);
            targetH = Align16FloorClamped(targetH * scale);
        }

        var physDpi = metrics is { PhysicalDpi: > 0 } ? metrics.PhysicalDpi : 320;
        var physShort = metrics is { HasValidPhysical: true }
            ? Math.Min(metrics.PhysicalWidth, metrics.PhysicalHeight)
            : 1080;
        var targetShort = Math.Min(targetW, targetH);
        var scaledDpi = (int)Math.Round(physDpi * (double)targetShort / Math.Max(1, physShort));
        var dpi = Math.Clamp(scaledDpi, MinDpi, MaxDpi);

        return new ScrcpyAdaptiveResolutionPlan(
            Width: targetW,
            Height: targetH,
            Dpi: dpi,
            UseVirtualDisplay: useVirtualDisplay,
            Spec: $"{targetW}x{targetH}/{dpi}");
    }

    public static string BuildApplyWmCommand(int width, int height, int dpi)
    {
        var w = Math.Clamp(width, MinDimension, MaxDimension);
        var h = Math.Clamp(height, MinDimension, MaxDimension);
        var d = Math.Clamp(dpi, MinDpi, MaxDpi);
        return $"wm size {w}x{h}; wm density {d}";
    }

    public static string BuildRestoreWmCommand(ScrcpyDisplayMetrics? original)
    {
        var sizeCmd = original is { OverrideWidth: > 0, OverrideHeight: > 0 }
            ? $"wm size {original.OverrideWidth.Value}x{original.OverrideHeight.Value}"
            : "wm size reset";
        var dpiCmd = original is { OverrideDpi: > 0 }
            ? $"wm density {original.OverrideDpi.Value}"
            : "wm density reset";
        return $"{sizeCmd}; {dpiCmd}";
    }

    private static int Align16Clamped(double value)
    {
        var rounded = (int)Math.Round(value / Alignment) * Alignment;
        return Math.Clamp(rounded, MinDimension, MaxDimension);
    }

    private static int Align16FloorClamped(double value)
    {
        var floored = (int)Math.Floor(value / Alignment) * Alignment;
        return Math.Clamp(floored, MinDimension, MaxDimension);
    }

    private static int ParsePositive(string text) =>
        int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) && v > 0 ? v : 0;

    private static int? ParsePositiveNullable(string text) =>
        int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) && v > 0 ? v : null;
}

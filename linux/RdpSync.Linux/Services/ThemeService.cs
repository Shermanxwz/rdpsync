// SPDX-License-Identifier: GPL-3.0-only
using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;

namespace RdpSync.Linux.Services;

public static class ThemeService
{
    public const string DarkThemeName = "Dark";
    public const string LightThemeName = "Light";

    public static bool IsLightTheme(string? themeName) =>
        string.Equals(themeName, LightThemeName, StringComparison.OrdinalIgnoreCase);

    public static void ApplyTheme(Application app, string? themeName)
    {
        ArgumentNullException.ThrowIfNull(app);
        var light = IsLightTheme(themeName);
        app.RequestedThemeVariant = light ? ThemeVariant.Light : ThemeVariant.Dark;

        if (light)
            ApplyLightPalette(app.Resources);
        else
            ApplyDarkPalette(app.Resources);
    }

    public static void ApplyDarkPalette(IResourceDictionary res)
    {
        // 1:1 Windows ThemeService Dark Palette
        SetBrush(res, "AppPrimaryBrush", "#FF7DDBC9");
        SetBrush(res, "AppPrimaryLightBrush", "#FFA4F2E2");
        SetBrush(res, "AppPrimaryDarkBrush", "#FF005044");
        SetBrush(res, "AppOnPrimaryBrush", "#FF00382F");
        SetBrush(res, "AppPrimaryContainerBrush", "#FF005044");
        SetBrush(res, "AppOnPrimaryContainerBrush", "#FFA4F2E2");

        SetBrush(res, "AppBackgroundBrush", "#FF0E1518");
        SetBrush(res, "AppTopBarBrush", "#FF121B1F");
        SetBrush(res, "AppCardBrush", "#FF172226");
        SetBrush(res, "AppCardHoverBrush", "#FF1C282D");
        SetBrush(res, "AppSurfaceHighBrush", "#FF263338");

        SetBrush(res, "AppTextBrush", "#FFE1E9EC");
        SetBrush(res, "AppSecondaryTextBrush", "#FFB9C9CE");
        SetBrush(res, "AppBorderBrush", "#8C405359");
        SetBrush(res, "AppReorderBorderBrush", "#A67DDBC9");

        SetBrush(res, "AppErrorContainerBrush", "#FF93000A");
        SetBrush(res, "AppOnErrorContainerBrush", "#FFFFDAD6");
        SetBrush(res, "AppScrimBrush", "#A6060B0D");
    }

    public static void ApplyLightPalette(IResourceDictionary res)
    {
        // 1:1 Windows ThemeService Light Palette
        SetBrush(res, "AppPrimaryBrush", "#FF006B5B");
        SetBrush(res, "AppPrimaryLightBrush", "#FFB0F2E2");
        SetBrush(res, "AppPrimaryDarkBrush", "#FF005044");
        SetBrush(res, "AppOnPrimaryBrush", "#FFFFFFFF");
        SetBrush(res, "AppPrimaryContainerBrush", "#FFB0F2E2");
        SetBrush(res, "AppOnPrimaryContainerBrush", "#FF002F27");

        SetBrush(res, "AppBackgroundBrush", "#FFF3F7F8");
        SetBrush(res, "AppTopBarBrush", "#FFFAFCFD");
        SetBrush(res, "AppCardBrush", "#FFFFFFFF");
        SetBrush(res, "AppCardHoverBrush", "#FFEDF3F5");
        SetBrush(res, "AppSurfaceHighBrush", "#FFE1EAED");

        SetBrush(res, "AppTextBrush", "#FF14252B");
        SetBrush(res, "AppSecondaryTextBrush", "#FF40575F");
        SetBrush(res, "AppBorderBrush", "#99B9CDD2");
        SetBrush(res, "AppReorderBorderBrush", "#A6006B5B");

        SetBrush(res, "AppErrorContainerBrush", "#FFFFDAD6");
        SetBrush(res, "AppOnErrorContainerBrush", "#FF410002");
        SetBrush(res, "AppScrimBrush", "#730A1418");
    }

    private static void SetBrush(IResourceDictionary dict, string key, string argbHex)
    {
        dict[key] = new SolidColorBrush(Color.Parse(argbHex));
    }
}

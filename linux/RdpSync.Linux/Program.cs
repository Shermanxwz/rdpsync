// SPDX-License-Identifier: GPL-3.0-only
using System;
using Avalonia;
using RdpSync.Linux.Core.Platform;

namespace RdpSync.Linux;

public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        App.StartupOptions = CliOptions.Parse(args);
        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}

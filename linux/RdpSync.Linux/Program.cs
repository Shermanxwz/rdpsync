// SPDX-License-Identifier: GPL-3.0-only
using System;
using Avalonia;
using RdpSync.Linux.Core.Platform;
using RdpSync.Linux.Core.Rdp;

namespace RdpSync.Linux;

public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        var opts = CliOptions.Parse(args);
        if (opts.ShowHelp)
        {
            Console.WriteLine("RdpSync Linux Desktop Client v1.8.0 (RDP / SSH / SFTP / VNC / Scrcpy)");
            Console.WriteLine("Usage: rdpsync-linux [options]");
            Console.WriteLine("  --data-dir <dir>       Override XDG config/data/state root directory");
            Console.WriteLine("  --ui-self-test <dir>   Run full 4-protocol live Xvfb E2E acceptance suite");
            Console.WriteLine("  --m2-e2e <dir>         Run M2 VNC + SSH/SFTP live E2E acceptance suite");
            Console.WriteLine("  --m3-e2e <dir>         Run M3 Scrcpy 5.1 H.264 live E2E acceptance suite");
            Console.WriteLine("  --m4-e2e <dir>         Run M4 FreeRDP 3 + xrdp live E2E acceptance suite");
            Console.WriteLine("  -v, --version          Print version and native FreeRDP runtime info");
            Console.WriteLine("  -h, --help             Show this help message");
            return 0;
        }
        if (opts.ShowVersion)
        {
            string freerdpVer = "unavailable";
            try { freerdpVer = FreeRdpManagedSession.GetFreeRdpVersion(); } catch { }
            Console.WriteLine($"RdpSync Linux v1.8.0 (FreeRDP {freerdpVer}, .NET {Environment.Version})");
            return 0;
        }

        App.StartupOptions = opts;
        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}

// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace RdpSync.Linux.Core.Platform;

public sealed class LinuxAutostartService
{
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);
    private readonly string _desktopFilePath;

    public LinuxAutostartService(RdpSyncPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        _desktopFilePath = paths.AutostartDesktopFile;
    }

    public LinuxAutostartService(string desktopFilePath)
    {
        if (string.IsNullOrWhiteSpace(desktopFilePath))
            throw new ArgumentException("Desktop file path is required.", nameof(desktopFilePath));
        _desktopFilePath = Path.GetFullPath(desktopFilePath);
    }

    public string DesktopFilePath => _desktopFilePath;

    public bool IsEnabled()
    {
        if (!File.Exists(_desktopFilePath))
            return false;
        try
        {
            var text = File.ReadAllText(_desktopFilePath, StrictUtf8);
            if (text.Contains("Hidden=true", StringComparison.OrdinalIgnoreCase) ||
                text.Contains("X-GNOME-Autostart-enabled=false", StringComparison.OrdinalIgnoreCase))
                return false;
            return text.Contains("[Desktop Entry]", StringComparison.Ordinal) &&
                   text.Contains("Exec=", StringComparison.Ordinal);
        }
        catch (IOException)
        {
            return false;
        }
    }

    public void SetEnabled(bool enabled, string? executableOverride = null)
    {
        if (!enabled)
        {
            if (File.Exists(_desktopFilePath))
            {
                File.Delete(_desktopFilePath);
            }
            return;
        }

        var execPath = executableOverride;
        if (string.IsNullOrWhiteSpace(execPath))
        {
            execPath = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName ?? "rdpsync-linux";
        }
        if (execPath.IndexOfAny(new[] { '\r', '\n', '\0' }) >= 0)
            throw new ArgumentException("Executable path contains invalid control characters.", nameof(executableOverride));

        var escapedExec = "\"" + execPath.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
        var content = string.Join("\n",
            "[Desktop Entry]",
            "Type=Application",
            "Version=1.0",
            "Name=RdpSync",
            "Comment=RdpSync Remote Desktop, SSH, VNC and Scrcpy Client",
            $"Exec={escapedExec}",
            "Icon=rdpsync",
            "Terminal=false",
            "Categories=Network;RemoteAccess;",
            "StartupNotify=false",
            "X-GNOME-Autostart-enabled=true",
            "");

        var dir = Path.GetDirectoryName(_desktopFilePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var temp = Path.Combine(dir ?? ".", $".rdpsync.desktop.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(temp, content, StrictUtf8);
            File.Move(temp, _desktopFilePath, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
        }
    }
}

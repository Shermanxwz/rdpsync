// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.IO;

namespace RdpSync.Linux.Core.Platform;

public sealed class CliOptions
{
    public bool ShowHelp { get; init; }
    public bool ShowVersion { get; init; }
    public string? DataDirOverride { get; init; }
    public string? UiSelfTestReportDir { get; init; }
    public string? M2E2EReportDir { get; init; }
    public string? M3E2EReportDir { get; init; }
    public string? M4E2EReportDir { get; init; }

    public static CliOptions Parse(string[]? args)
    {
        bool showHelp = false;
        bool showVersion = false;
        string? dataDir = null;
        string? selfTestDir = null;
        string? m2E2EDir = null;
        string? m3E2EDir = null;
        string? m4E2EDir = null;
        if (args != null)
        {
            for (int i = 0; i < args.Length; i++)
            {
                var arg = args[i];
                if (arg is "--help" or "-h")
                {
                    showHelp = true;
                }
                else if (arg is "--version" or "-v")
                {
                    showVersion = true;
                }
                else if (string.Equals(arg, "--data-dir", StringComparison.Ordinal) && i + 1 < args.Length)
                {
                    dataDir = args[++i];
                }
                else if (arg.StartsWith("--data-dir=", StringComparison.Ordinal))
                {
                    dataDir = arg.Substring("--data-dir=".Length);
                }
                else if (string.Equals(arg, "--ui-self-test", StringComparison.Ordinal) && i + 1 < args.Length)
                {
                    selfTestDir = args[++i];
                }
                else if (arg.StartsWith("--ui-self-test=", StringComparison.Ordinal))
                {
                    selfTestDir = arg.Substring("--ui-self-test=".Length);
                }
                else if (string.Equals(arg, "--m2-e2e", StringComparison.Ordinal) && i + 1 < args.Length)
                {
                    m2E2EDir = args[++i];
                }
                else if (arg.StartsWith("--m2-e2e=", StringComparison.Ordinal))
                {
                    m2E2EDir = arg.Substring("--m2-e2e=".Length);
                }
                else if (string.Equals(arg, "--m3-e2e", StringComparison.Ordinal) && i + 1 < args.Length)
                {
                    m3E2EDir = args[++i];
                }
                else if (arg.StartsWith("--m3-e2e=", StringComparison.Ordinal))
                {
                    m3E2EDir = arg.Substring("--m3-e2e=".Length);
                }
                else if (string.Equals(arg, "--m4-e2e", StringComparison.Ordinal) && i + 1 < args.Length)
                {
                    m4E2EDir = args[++i];
                }
                else if (arg.StartsWith("--m4-e2e=", StringComparison.Ordinal))
                {
                    m4E2EDir = arg.Substring("--m4-e2e=".Length);
                }
            }
        }
        return new CliOptions
        {
            ShowHelp = showHelp,
            ShowVersion = showVersion,
            DataDirOverride = string.IsNullOrWhiteSpace(dataDir) ? null : Path.GetFullPath(dataDir),
            UiSelfTestReportDir = string.IsNullOrWhiteSpace(selfTestDir) ? null : Path.GetFullPath(selfTestDir),
            M2E2EReportDir = string.IsNullOrWhiteSpace(m2E2EDir) ? null : Path.GetFullPath(m2E2EDir),
            M3E2EReportDir = string.IsNullOrWhiteSpace(m3E2EDir) ? null : Path.GetFullPath(m3E2EDir),
            M4E2EReportDir = string.IsNullOrWhiteSpace(m4E2EDir) ? null : Path.GetFullPath(m4E2EDir),
        };
    }
}

public sealed class RdpSyncPaths
{
    public bool IsOverridden { get; }
    public string ConfigDir { get; }
    public string DataDir { get; }
    public string StateLogDir { get; }
    public string AutostartDesktopFile { get; }

    public string ConfigFile => Path.Combine(ConfigDir, "RdpSync.json");
    public string SqliteDbPath => Path.Combine(DataDir, "RdpSync.db");
    public string RdpPinsDir => Path.Combine(DataDir, "rdp-pins");
    public string FreeRdpRuntimeDir => Path.Combine(ConfigDir, "freerdp-runtime");
    public string SshDir => Path.Combine(DataDir, "ssh");
    public string SshPinsDir => Path.Combine(DataDir, "SshHostPins");
    public string VncDir => Path.Combine(DataDir, "vnc");
    public string ScrcpyDir => Path.Combine(DataDir, "scrcpy");
    public string MasterKeyFile => Path.Combine(DataDir, ".rdpsync_master_key");
    public string DiagnosticLogFile => Path.Combine(StateLogDir, "rdpsync.log");

    private RdpSyncPaths(bool isOverridden, string configDir, string dataDir, string stateLogDir, string autostartFile)
    {
        IsOverridden = isOverridden;
        ConfigDir = Path.GetFullPath(configDir);
        DataDir = Path.GetFullPath(dataDir);
        StateLogDir = Path.GetFullPath(stateLogDir);
        AutostartDesktopFile = Path.GetFullPath(autostartFile);
        EnsureDirectories();
    }

    public static RdpSyncPaths Create(string? dataDirOverride = null)
    {
        if (!string.IsNullOrWhiteSpace(dataDirOverride))
        {
            var root = Path.GetFullPath(dataDirOverride);
            var cfg = Path.Combine(root, "config", "RdpSync");
            var data = Path.Combine(root, "share", "RdpSync");
            var logs = Path.Combine(root, "state", "RdpSync", "logs");
            var autostart = Path.Combine(root, "config", "autostart", "rdpsync.desktop");
            return new RdpSyncPaths(true, cfg, data, logs, autostart);
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(home))
        {
            home = Environment.GetEnvironmentVariable("HOME") ?? Path.GetTempPath();
        }

        var xdgConfig = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        if (string.IsNullOrWhiteSpace(xdgConfig) || !Path.IsPathRooted(xdgConfig))
            xdgConfig = Path.Combine(home, ".config");

        var xdgData = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        if (string.IsNullOrWhiteSpace(xdgData) || !Path.IsPathRooted(xdgData))
            xdgData = Path.Combine(home, ".local", "share");

        var xdgState = Environment.GetEnvironmentVariable("XDG_STATE_HOME");
        if (string.IsNullOrWhiteSpace(xdgState) || !Path.IsPathRooted(xdgState))
            xdgState = Path.Combine(home, ".local", "state");

        return new RdpSyncPaths(
            isOverridden: false,
            configDir: Path.Combine(xdgConfig, "RdpSync"),
            dataDir: Path.Combine(xdgData, "RdpSync"),
            stateLogDir: Path.Combine(xdgState, "RdpSync", "logs"),
            autostartFile: Path.Combine(xdgConfig, "autostart", "rdpsync.desktop"));
    }

    public void EnsureDirectories()
    {
        CreatePrivateDirectory(ConfigDir);
        CreatePrivateDirectory(DataDir);
        CreatePrivateDirectory(RdpPinsDir);
        CreatePrivateDirectory(FreeRdpRuntimeDir);
        CreatePrivateDirectory(SshDir);
        CreatePrivateDirectory(SshPinsDir);
        CreatePrivateDirectory(VncDir);
        CreatePrivateDirectory(ScrcpyDir);
        CreatePrivateDirectory(StateLogDir);
    }

    public static void CreatePrivateDirectory(string path)
    {
        Directory.CreateDirectory(path);
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            try
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
            }
        }
    }
}

// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.IO;
using System.Text;
using Newtonsoft.Json;
using RdpSync.Linux.Core.Platform;
using RdpSync.Linux.Core.Sync;

namespace RdpSync.Linux.Core.Config;

public sealed class AppConfiguration
{
    public string ThemeName { get; set; } = "Dark";
    public string Language { get; set; } = "zh-CN";
    public int CloseButtonBehavior { get; set; } = 0; // 0 = Exit, 1 = Minimize to Tray
    public bool ConfirmBeforeClosingSession { get; set; } = true;
    public bool CopyPortWhenCopyAddress { get; set; } = true;
    public bool ShowSessionIconInSessionWindow { get; set; } = true;
    public bool ReleaseFocusOnMouseLeaveRdp { get; set; } = true;
    public int SessionWindowWidth { get; set; } = 1180;
    public int SessionWindowHeight { get; set; } = 760;
    public string FullscreenOrbEdge { get; set; } = "Right";
    public double FullscreenOrbRatio { get; set; } = 0.38;
    public WebDavConfig WebDav { get; set; } = new();
}

public sealed class ConfigurationService
{
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);
    private readonly RdpSyncPaths _paths;
    private readonly object _gate = new();

    public AppConfiguration Current { get; private set; }

    public ConfigurationService(RdpSyncPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        _paths = paths;
        Current = LoadOrDefault();
    }

    private AppConfiguration LoadOrDefault()
    {
        if (!File.Exists(_paths.ConfigFile))
            return new AppConfiguration();

        try
        {
            var json = File.ReadAllText(_paths.ConfigFile, StrictUtf8);
            var cfg = JsonConvert.DeserializeObject<AppConfiguration>(json);
            return cfg ?? new AppConfiguration();
        }
        catch
        {
            return new AppConfiguration();
        }
    }

    public void Save()
    {
        lock (_gate)
        {
            _paths.EnsureDirectories();
            var json = JsonConvert.SerializeObject(Current, Formatting.Indented);
            var tmp = Path.Combine(_paths.ConfigDir, $".RdpSync.json.{Guid.NewGuid():N}.tmp");
            try
            {
                var opts = new FileStreamOptions
                {
                    Mode = FileMode.CreateNew,
                    Access = FileAccess.Write,
                    Share = FileShare.None,
                };
                if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
                    opts.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

                using (var fs = new FileStream(tmp, opts))
                using (var sw = new StreamWriter(fs, StrictUtf8))
                {
                    sw.Write(json);
                    sw.Flush();
                    fs.Flush(flushToDisk: true);
                }
                File.Move(tmp, _paths.ConfigFile, overwrite: true);
            }
            finally
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
        }
    }
}

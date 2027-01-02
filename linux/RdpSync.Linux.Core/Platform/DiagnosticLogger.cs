// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.IO;
using System.Text;

namespace RdpSync.Linux.Core.Platform;

public sealed class DiagnosticLogger
{
    private static readonly Encoding Utf8 = new UTF8Encoding(false);
    private readonly string _logFile;
    private readonly object _gate = new();

    public DiagnosticLogger(RdpSyncPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        _logFile = paths.DiagnosticLogFile;
        EnsureLogExists();
    }

    public string LogFilePath => _logFile;

    private void EnsureLogExists()
    {
        try
        {
            var dir = Path.GetDirectoryName(_logFile);
            if (!string.IsNullOrEmpty(dir))
                RdpSyncPaths.CreatePrivateDirectory(dir);
            if (!File.Exists(_logFile))
            {
                File.WriteAllText(_logFile, $"[{DateTimeOffset.UtcNow:O}] [INFO] RdpSync Linux diagnostic log initialized.\n", Utf8);
                if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
                {
                    File.SetUnixFileMode(_logFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }
            }
        }
        catch
        {
        }
    }

    public void Info(string category, string message) => Write("INFO", category, message);
    public void Warn(string category, string message) => Write("WARN", category, message);
    public void Error(string category, string message) => Write("ERROR", category, message);

    private void Write(string level, string category, string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        var clean = message.Replace('\r', ' ').Replace('\n', ' ');
        var line = $"[{DateTimeOffset.UtcNow:O}] [{level}] [{category}] {clean}\n";
        lock (_gate)
        {
            try
            {
                File.AppendAllText(_logFile, line, Utf8);
            }
            catch
            {
            }
        }
    }
}

// SPDX-License-Identifier: GPL-3.0-only
global using LocalDiagnostics = RdpSync.Platform.PrivateDiagnostics;

using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;

namespace RdpSync.Platform;

/// <summary>
/// Only compiler-generated event locations and fixed categories are recorded. Never
/// serialize exception text, connection data, arguments or the local log into a report.
/// </summary>
public static class PrivateDiagnostics
{
    // The first three values are persisted as the settings page's selected index.
    public enum Level { Debug, Info, Warning, Error, Fatal, Disabled }
    private const long MaxBytes = 1024 * 1024;
    private static readonly object Gate = new();
    public static Level Minimum { get; set; } = Level.Disabled;
    public static string FileName { get; set; } = string.Empty;

    private static string Category(Exception? error) => error switch
    {
        null => "event",
        OperationCanceledException => "cancelled",
        TimeoutException => "timeout",
        HttpRequestException or WebException or SocketException => "network",
        UnauthorizedAccessException => "access",
        CryptographicException => "crypto",
        FormatException or InvalidDataException => "format",
        IOException => "io",
        ArgumentException => "argument",
        InvalidOperationException => "state",
        NotSupportedException => "unsupported",
        _ => "exception"
    };

    public static void Record(Level severity, Exception? error = null,
        [CallerMemberName] string member = "", [CallerLineNumber] int line = 0)
    {
        if (severity < Minimum || Minimum == Level.Disabled || !Enum.IsDefined(Minimum)) return;
        try
        {
            // Member and line are supplied by the compiler. No paths, strings from
            // the connection, or exception properties are formatted here.
            lock (Gate)
            {
                string path = FileName;
                if (string.IsNullOrWhiteSpace(path)) return;
                string entry = FormattableString.Invariant(
                    $"{DateTime.UtcNow:O} {severity} {member}:{line} {Category(error)}\n");
                using var file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read);
                if (file.Length + Encoding.UTF8.GetByteCount(entry) > MaxBytes) file.SetLength(0);
                file.Seek(0, SeekOrigin.End);
                file.Write(Encoding.UTF8.GetBytes(entry));
            }
        }
        catch (Exception) { /* Diagnostic output must never break a session or an error handler. */ }
    }

    public static string Report(Exception error)
    {
        var text = new StringBuilder();
        text.AppendLine("RDPsync " + _1RM.AppVersion.Version);
        text.AppendLine("Runtime " + Environment.Version + " / Windows " + Environment.OSVersion.Version);
        for (Exception? current = error; current is not null; current = current.InnerException)
        {
            text.AppendLine("Category: " + Category(current));
            // Metadata tokens plus IL offsets identify product code without source
            // filenames, usernames, arguments or identifiers supplied by plugins.
            try
            {
                int frames = 0;
                foreach (var frame in new StackTrace(current, false).GetFrames())
                {
                    var method = frame.GetMethod();
                    if (method?.Module.Assembly != typeof(PrivateDiagnostics).Assembly) continue;
                    text.AppendLine(FormattableString.Invariant($"  {method.MetadataToken:X8}+{frame.GetILOffset():X}"));
                    if (++frames == 8) break;
                }
            }
            catch (Exception) { /* A missing symbol must not fall back to raw stack text. */ }
            if (current != error) break;
        }
        return text.ToString();
    }
}

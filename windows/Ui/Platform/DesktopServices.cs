// SPDX-License-Identifier: GPL-3.0-only
global using RdpSync.Platform;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Threading;

namespace RdpSync.Platform;

internal static class LocalIdentity
{
    private static readonly byte[] ProcessKey = RandomNumberGenerator.GetBytes(32);

    // Stable names for non-secret local filesystem and pipe identifiers.
    internal static string ShortId(string? input) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input ?? string.Empty)).AsSpan(0, 8));

    // Used only to match credentials in the same process. Never write a password verifier to SQLite.
    internal static string Digest(params string?[] fields)
    {
        using var hash = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, ProcessKey);
        foreach (var field in fields)
        {
            var bytes = Encoding.UTF8.GetBytes(field ?? "");
            try
            {
                hash.AppendData(BitConverter.GetBytes(bytes.Length));
                hash.AppendData(bytes);
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }
}

internal static class TypeHierarchy
{
    internal static Type FindCommonBaseClass(Type first, Type second)
    {
        for (var current = first; current != null; current = current.BaseType)
            if (current.IsAssignableFrom(second)) return current;
        return typeof(object);
    }
}

internal static class BestEffort
{
    internal static void TryCatch(Action action)
    {
        try { action(); }
        catch (Exception error) { LocalDiagnostics.Record(LocalDiagnostics.Level.Warning, error); }
    }
}

internal static class FileRetry
{
    internal static bool Try(Action action, Action<Exception>? actionOnError = null)
    {
        for (int attempt = 0; ; attempt++)
        {
            try { action(); return true; }
            catch (IOException) when (attempt < 2) { Thread.Sleep(35 << attempt); }
            catch (Exception error)
            {
                if (actionOnError == null) throw;
                actionOnError(error);
                return false;
            }
        }
    }
}

internal sealed class UiDebounce
{
    private int _sequence;

    public async void Debounce(int milliseconds, Action<object?> action, object? parameter = null)
    {
        int sequence = Interlocked.Increment(ref _sequence);
        var dispatcher = Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
        await System.Threading.Tasks.Task.Delay(milliseconds).ConfigureAwait(false);
        if (dispatcher.HasShutdownStarted || sequence != Volatile.Read(ref _sequence)) return;
        dispatcher.BeginInvoke(new Action(() =>
        {
            if (sequence == Volatile.Read(ref _sequence)) action(parameter);
        }));
    }
}

internal static class NaturalOrder
{
    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int StrCmpLogicalW(string a, string b);
    public static IComparer<string> Get() => Comparer<string>.Create(StrCmpLogicalW);
}

internal static class ConsoleWindow
{
    [DllImport("kernel32.dll")] private static extern nint GetConsoleWindow();
    [DllImport("kernel32.dll")] private static extern bool FreeConsole();
    public static bool HasConsole => GetConsoleWindow() != 0;
    public static void Hide() => FreeConsole();
}

/// <summary>Explicitly configured local applications. Never run a command through a shell implicitly.</summary>
internal static class LocalCommand
{
    internal static (bool, string) CheckFileExistsAndFullName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return (false, "");
        string path = Environment.ExpandEnvironmentVariables(value.Trim().Trim('"'));
        if (File.Exists(path)) return (true, Path.GetFullPath(path));
        if (Path.GetFileName(path) != path) return (false, path);
        foreach (var folder in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            string root = folder.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(root)) continue;
            string candidate = Path.Combine(root, path);
            if (File.Exists(candidate)) return (true, candidate);
            if (!Path.HasExtension(path) && File.Exists(candidate + ".exe")) return (true, candidate + ".exe");
        }
        return (false, path);
    }

    internal static (string, string, string, bool) DisassembleOneLineScriptCmd(string line)
    {
        var text = line.Trim();
        if (text.Length == 0 || text.IndexOfAny(new[] { '\0', '\r', '\n' }) >= 0)
            throw new ArgumentException("Expected one local command.");
        bool quoted = text[0] == '"';
        int end = quoted ? text.IndexOf('"', 1) : text.IndexOfAny(new[] { ' ', '\t' });
        if (end < 0 && quoted) throw new FormatException("The path is missing a closing quote.");
        if (end < 0) end = text.Length;
        var path = text[(quoted ? 1 : 0)..end];
        string args = text[(end + (quoted ? 1 : 0))..].TrimStart();
        var (found, file) = CheckFileExistsAndFullName(path);
        if (!found) throw new FileNotFoundException("Local application not found.");
        var extension = Path.GetExtension(file);
        bool script = extension.Equals(".cmd", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".bat", StringComparison.OrdinalIgnoreCase);
        return (file, args, Path.GetDirectoryName(file) ?? "", script);
    }

    internal static int RunFile(string path, string arguments, bool isAsync, bool isHideWindow,
        string workingDirectory, bool useShellExcute, Dictionary<string, string> envVariables)
    {
        var options = new ProcessStartInfo(path, arguments)
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = useShellExcute,
            CreateNoWindow = isHideWindow,
            WindowStyle = isHideWindow ? ProcessWindowStyle.Hidden : ProcessWindowStyle.Normal
        };
        if (!useShellExcute)
            foreach (var (key, value) in envVariables) options.Environment[key] = value;
        using var process = Process.Start(options);
        if (process == null) return -1;
        if (isAsync) return 0;
        process.WaitForExit();
        return process.ExitCode;
    }
}

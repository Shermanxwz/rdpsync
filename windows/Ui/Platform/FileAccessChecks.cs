// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.IO;

namespace RdpSync.Platform;

internal static class FileAccessChecks
{
    public static bool HasWritePermissionOnFile(string path)
    {
        try
        {
            if (Directory.Exists(path)) return false;
            if (!File.Exists(path)) return HasWritePermissionOnDir(Path.GetDirectoryName(Path.GetFullPath(path))!);
            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            return !handle.IsInvalid;
        }
        catch (Exception) { return false; }
    }

    public static bool HasWritePermissionOnDir(string path)
    {
        try
        {
            var folder = new DirectoryInfo(path);
            while (!folder.Exists)
            {
                if (File.Exists(folder.FullName) || folder.Parent == null) return false;
                folder = folder.Parent;
            }
            using var probe = new FileStream(Path.Combine(folder.FullName, Path.GetRandomFileName()),
                FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
            return probe.CanWrite;
        }
        catch (Exception) { return false; }
    }

    internal static string RelativeChild(this string fullName, string parent)
    {
        string prefix = parent.TrimEnd('/', '\\') + "/";
        string normalized = fullName.Replace('\\', '/');
        prefix = prefix.Replace('\\', '/');
        if (!normalized.StartsWith(prefix, StringComparison.Ordinal))
            throw new InvalidDataException("File outside the selected directory.");
        var child = normalized[prefix.Length..];
        if (child.Length == 0 || child.Contains(':') || Array.Exists(child.Split('/'), part => part is ".." or "." or ""))
            throw new InvalidDataException("Invalid relative file path.");
        return child;
    }
}

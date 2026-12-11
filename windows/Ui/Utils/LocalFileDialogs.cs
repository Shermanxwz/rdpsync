// SPDX-License-Identifier: GPL-3.0-only
global using SelectFileHelper = RdpSync.Platform.LocalFileDialogs;

using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using Microsoft.Win32;

namespace RdpSync.Platform;

/// <summary>Windows file picker and reveal helpers. No shell command strings or remote defaults.</summary>
public static class LocalFileDialogs
{
    private const string AllFiles = "All files (*.*)|*.*";

    public static string? OpenFile(string? title = null, string? filter = null,
        bool checkFileExists = true, string? initialDirectory = null,
        string? currentDirectoryForShowingRelativePath = null, string? selectedFileName = null)
    {
        var result = OnUi(() =>
        {
            var dialog = new OpenFileDialog { CheckFileExists = checkFileExists, Multiselect = false };
            Configure(dialog, title, filter, initialDirectory, selectedFileName);
            return Show(dialog) == true ? dialog.FileName : null;
        });
        return result is null ? null : ForDisplay(result, currentDirectoryForShowingRelativePath);
    }

    public static string[]? OpenFiles(string? title = null, string? filter = null,
        bool checkFileExists = true, string? initialDirectory = null)
        => OnUi(() =>
        {
            var dialog = new OpenFileDialog { CheckFileExists = checkFileExists, Multiselect = true };
            Configure(dialog, title, filter, initialDirectory, null);
            return Show(dialog) == true ? dialog.FileNames : null;
        });

    public static string? SaveFile(string? title = null, string? filter = null,
        string? selectedFileName = null, string? initialDirectory = null)
        => OnUi(() =>
        {
            var dialog = new SaveFileDialog { OverwritePrompt = true, AddExtension = true };
            Configure(dialog, title, filter, initialDirectory, selectedFileName);
            return Show(dialog) == true ? dialog.FileName : null;
        });

    private static void Configure(FileDialog dialog, string? title, string? filter,
        string? initialDirectory, string? selectedFileName)
    {
        dialog.CheckPathExists = true;
        dialog.ValidateNames = true;
        dialog.Filter = string.IsNullOrEmpty(filter) ? AllFiles : filter;
        if (!string.IsNullOrEmpty(title)) dialog.Title = title;

        // A settings value may come from a profile. Do not initiate a UNC/device namespace
        // lookup by suggesting it; the user can still browse to their desired name themselves.
        var localDirectory = NormalizeFilePath(initialDirectory, allowUnc: false);
        var selectedPath = NormalizeFilePath(selectedFileName, allowUnc: false);
        string? suggestedDirectory = selectedPath is null ? null : Path.GetDirectoryName(selectedPath);
        if (!string.IsNullOrEmpty(localDirectory ?? suggestedDirectory))
            dialog.InitialDirectory = localDirectory ?? suggestedDirectory!;
        var leaf = SuggestedLeaf(selectedFileName);
        if (leaf is not null) dialog.FileName = leaf;
    }

    internal static string? SuggestedLeaf(string? selection)
    {
        if (string.IsNullOrWhiteSpace(selection)) return null;
        var colon = selection.IndexOf(':');
        if (colon >= 0 && (colon != 1 || !Path.IsPathFullyQualified(selection) || selection.IndexOf(':', 2) >= 0))
            return null;
        var leaf = Path.GetFileName(selection);
        return string.IsNullOrWhiteSpace(leaf) || leaf is "." or ".." ||
               leaf.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ? null : leaf;
    }

    internal static string ForDisplay(string selected, string? workingDirectory)
    {
        var item = NormalizeFilePath(selected, allowUnc: false);
        var root = NormalizeFilePath(workingDirectory, allowUnc: false);
        if (item is null || root is null) return selected;
        var result = Path.GetRelativePath(root, item);
        if (result == "." || result == ".." || Path.IsPathRooted(result) ||
            result.StartsWith(@"..\", StringComparison.Ordinal) ||
            result.StartsWith("../", StringComparison.Ordinal))
            return selected;
        return result;
    }

    internal static string? NormalizeFilePath(string? path, bool allowUnc)
    {
        if (string.IsNullOrWhiteSpace(path) || path.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
            return null;
        var normalizedSeparators = path.Replace('/', '\\');
        if (normalizedSeparators.StartsWith(@"\\?\", StringComparison.Ordinal) ||
            normalizedSeparators.StartsWith(@"\\.\", StringComparison.Ordinal) ||
            !Path.IsPathFullyQualified(normalizedSeparators))
            return null;
        bool unc = normalizedSeparators.StartsWith(@"\\", StringComparison.Ordinal);
        if (unc && !allowUnc) return null;
        // Drive-letter colon is allowed. Alternate streams, URLs and shell monikers are not.
        if (normalizedSeparators.IndexOf(':', unc ? 0 : 2) >= 0) return null;

        try
        {
            return Path.GetFullPath(normalizedSeparators);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    public static void OpenInExplorerAndSelect(string path)
    {
        // Existing callers reveal a file already selected/created locally. A portable relative
        // name can be resolved only against the current application directory.
        string? fullPath = NormalizeFilePath(path, allowUnc: true);
        if (fullPath is null && !string.IsNullOrWhiteSpace(path) &&
            !Path.IsPathRooted(path) && path.IndexOf(':') < 0)
            fullPath = NormalizeFilePath(Path.Combine(Environment.CurrentDirectory, path), allowUnc: true);
        if (fullPath is null) throw new ArgumentException("A filesystem path is required.");

        OnUi(() =>
        {
            var init = CoInitializeEx(IntPtr.Zero, 2); // apartment-threaded
            Marshal.ThrowExceptionForHR(init);
            try
            {
                var parse = SHParseDisplayName(fullPath, IntPtr.Zero, out var item, 0, out _);
                try
                {
                    Marshal.ThrowExceptionForHR(parse);
                    if (item == IntPtr.Zero) throw new IOException("The item could not be located.");
                    // cidl=0 opens the item's parent and selects the supplied absolute PIDL.
                    Marshal.ThrowExceptionForHR(SHOpenFolderAndSelectItems(item, 0, IntPtr.Zero, 0));
                }
                finally { if (item != IntPtr.Zero) Marshal.FreeCoTaskMem(item); }
            }
            finally { CoUninitialize(); }
            return true;
        });
    }

    private static T OnUi<T>(Func<T> action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        return dispatcher is not null && !dispatcher.CheckAccess() ? dispatcher.Invoke(action) : action();
    }

    private static bool? Show(CommonDialog dialog)
    {
        if (Application.Current is Application app)
            foreach (Window window in app.Windows)
                if (window.IsActive && window.IsVisible) return dialog.ShowDialog(window);
        return dialog.ShowDialog();
    }

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoInitializeEx(IntPtr reserved, uint flags);

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern void CoUninitialize();

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHParseDisplayName(string name, IntPtr bindContext, out IntPtr absoluteItem,
        uint requestedAttributes, out uint attributes);

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHOpenFolderAndSelectItems(IntPtr folder, uint count, IntPtr items, uint flags);
}

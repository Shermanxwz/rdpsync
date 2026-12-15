// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace _1RM.Service.Scrcpy;

/// <summary>
/// Atomic local JSON persistence for Scrcpy profiles under <c>%APPDATA%\RdpSync\scrcpy-profiles.json</c>
/// (or a custom directory for isolated tests).
/// </summary>
public sealed class LocalScrcpyProfiles
{
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);
    private readonly string _filePath;
    private readonly object _gate = new();

    public LocalScrcpyProfiles(string? baseDirectory = null)
    {
        var dir = string.IsNullOrWhiteSpace(baseDirectory)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RdpSync")
            : baseDirectory;
        _filePath = Path.Combine(dir, "scrcpy-profiles.json");
    }

    public string FilePath => _filePath;

    public IReadOnlyList<ScrcpyProfile> LoadAll()
    {
        lock (_gate)
        {
            if (!File.Exists(_filePath))
                return Array.Empty<ScrcpyProfile>();
            var json = File.ReadAllText(_filePath, StrictUtf8);
            return ScrcpyProfileCodec.Decode(json);
        }
    }

    public ScrcpyProfile? Find(string id) =>
        LoadAll().FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.Ordinal));

    public void SaveAll(IEnumerable<ScrcpyProfile> profiles)
    {
        var json = ScrcpyProfileCodec.Encode(profiles);
        lock (_gate)
        {
            AtomicWrite(_filePath, json);
        }
    }

    public IReadOnlyList<ScrcpyProfile> Upsert(ScrcpyProfile profile)
    {
        profile.Validate();
        lock (_gate)
        {
            var existing = LoadAllUnlocked().Where(p => !string.Equals(p.Id, profile.Id, StringComparison.Ordinal)).ToList();
            existing.Add(profile);
            var ordered = ScrcpyProfile.CanonicalSort(existing);
            AtomicWrite(_filePath, ScrcpyProfileCodec.Encode(ordered));
            return ordered;
        }
    }

    public IReadOnlyList<ScrcpyProfile> Delete(string id)
    {
        lock (_gate)
        {
            var remaining = LoadAllUnlocked().Where(p => !string.Equals(p.Id, id, StringComparison.Ordinal)).ToList();
            var ordered = ScrcpyProfile.CanonicalSort(remaining);
            AtomicWrite(_filePath, ScrcpyProfileCodec.Encode(ordered));
            return ordered;
        }
    }

    private IReadOnlyList<ScrcpyProfile> LoadAllUnlocked()
    {
        if (!File.Exists(_filePath))
            return Array.Empty<ScrcpyProfile>();
        var json = File.ReadAllText(_filePath, StrictUtf8);
        return ScrcpyProfileCodec.Decode(json);
    }

    internal static void AtomicWrite(string path, string content)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        var tmp = Path.Combine(dir ?? ".", $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(tmp, content, StrictUtf8);
            File.Move(tmp, path, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }
}

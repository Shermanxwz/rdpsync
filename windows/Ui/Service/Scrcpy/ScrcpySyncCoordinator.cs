// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using _1RM.Service.Sync;

namespace _1RM.Service.Scrcpy;

public sealed record ScrcpySyncResult(
    int ProfileCount,
    int PasswordCount,
    bool Uploaded,
    bool IncludedPasswords);

/// <summary>
/// High-level WebDAV sync coordinator for Scrcpy profiles (<c>rdpsync_scrcpy_profiles.json</c>
/// metadata-only mode or opt-in <c>rdpsync_scrcpy_devices.json</c> password mode).
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class ScrcpySyncCoordinator
{
    private readonly LocalScrcpyProfiles _localProfiles;
    private readonly ScrcpyDeviceCredentials _credentials;
    private readonly ScrcpyProfileDav _dav;

    public ScrcpySyncCoordinator(LocalScrcpyProfiles localProfiles, ScrcpyDeviceCredentials credentials, ScrcpyProfileDav dav)
    {
        _localProfiles = localProfiles ?? throw new ArgumentNullException(nameof(localProfiles));
        _credentials = credentials ?? throw new ArgumentNullException(nameof(credentials));
        _dav = dav ?? throw new ArgumentNullException(nameof(dav));
    }

    public async Task<ScrcpySyncResult> SyncAsync(
        ScrcpySyncMode mode,
        bool includePasswords = false,
        CancellationToken ct = default)
    {
        if (includePasswords)
        {
            var pwSync = new ScrcpyPasswordSync(_localProfiles, _credentials, _dav);
            var res = await pwSync.SyncAsync(mode, ct).ConfigureAwait(false);
            return new ScrcpySyncResult(res.ProfileCount, res.PasswordCount, res.Uploaded, IncludedPasswords: true);
        }

        ct.ThrowIfCancellationRequested();
        var localList = _localProfiles.LoadAll();
        var snapshot = await _dav.DownloadProfilesAsync(ct, replaceDamaged: mode == ScrcpySyncMode.Upload && localList.Count > 0).ConfigureAwait(false);
        if (!snapshot.Exists && mode == ScrcpySyncMode.Download)
            throw new FileNotFoundException("WebDAV 上还没有 Scrcpy 配置文件，请先上传。");

        IReadOnlyList<ScrcpyProfile> combined = mode switch
        {
            ScrcpySyncMode.Upload => localList,
            ScrcpySyncMode.Download => snapshot.Profiles,
            ScrcpySyncMode.Merge => MergeMetadataOnly(localList, snapshot.Profiles),
            _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unknown ScrcpySyncMode"),
        };

        var shouldUpload = mode != ScrcpySyncMode.Download
            && (snapshot.NeedsRepair || ScrcpyProfileCodec.Encode(combined) != ScrcpyProfileCodec.Encode(snapshot.Profiles)
                || (!snapshot.Exists && combined.Count > 0));
        if (shouldUpload)
        {
            await _dav.UploadProfilesAsync(snapshot, combined, ct).ConfigureAwait(false);
        }

        _localProfiles.SaveAll(combined);
        return new ScrcpySyncResult(combined.Count, 0, shouldUpload, IncludedPasswords: false);
    }

    private static IReadOnlyList<ScrcpyProfile> MergeMetadataOnly(
        IReadOnlyList<ScrcpyProfile> local,
        IReadOnlyList<ScrcpyProfile> remote)
    {
        var map = new Dictionary<string, ScrcpyProfile>(StringComparer.Ordinal);
        foreach (var p in remote) map[p.Id] = p;
        foreach (var p in local) map[p.Id] = p;
        return ScrcpyProfile.CanonicalSort(map.Values);
    }
}

// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using _1RM.Service.Sync;

namespace _1RM.Service.Scrcpy;

public sealed record ScrcpyPasswordSyncResult(
    int ProfileCount,
    int PasswordCount,
    int PasswordsUpdatedLocally,
    bool Uploaded);

/// <summary>
/// Coordinates opt-in password-bearing WebDAV sync (<c>rdpsync_scrcpy_devices.json</c>)
/// between <see cref="LocalScrcpyProfiles"/>, <see cref="ScrcpyDeviceCredentials"/> (DPAPI), and <see cref="ScrcpyProfileDav"/>.
/// Private keys and ADB RSA keys are strictly local and never uploaded.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class ScrcpyPasswordSync
{
    private readonly LocalScrcpyProfiles _localProfiles;
    private readonly ScrcpyDeviceCredentials _credentials;
    private readonly ScrcpyProfileDav _dav;

    public ScrcpyPasswordSync(LocalScrcpyProfiles localProfiles, ScrcpyDeviceCredentials credentials, ScrcpyProfileDav dav)
    {
        _localProfiles = localProfiles ?? throw new ArgumentNullException(nameof(localProfiles));
        _credentials = credentials ?? throw new ArgumentNullException(nameof(credentials));
        _dav = dav ?? throw new ArgumentNullException(nameof(dav));
    }

    public async Task<ScrcpyPasswordSyncResult> SyncAsync(ScrcpySyncMode mode, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var localList = _localProfiles.LoadAll();
        var localPasswords = mode == ScrcpySyncMode.Download
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : new Dictionary<string, string>(_credentials.ReadAllSshPasswords(localList), StringComparer.Ordinal);

        var snapshot = await _dav.DownloadDevicesAsync(ct, replaceDamaged: mode == ScrcpySyncMode.Upload && localList.Count > 0).ConfigureAwait(false);
        if (!snapshot.Exists && mode == ScrcpySyncMode.Download)
            throw new FileNotFoundException("WebDAV 上还没有 Scrcpy 含密码文件，请先从已有密码的设备上传。");

        var localDoc = new ScrcpyDeviceDocument(localList, localPasswords);
        var remoteDoc = new ScrcpyDeviceDocument(snapshot.Profiles, snapshot.Passwords);
        var combined = localDoc.Combine(remoteDoc, mode);

        var shouldUpload = mode != ScrcpySyncMode.Download
            && (snapshot.NeedsRepair || combined.Encode() != remoteDoc.Encode() || (!snapshot.Exists && combined.Profiles.Count > 0));
        if (shouldUpload)
        {
            await _dav.UploadDevicesAsync(snapshot, combined, ct).ConfigureAwait(false);
        }

        // Persist profiles locally and apply remote passwords per merge/download policy:
        // In Merge mode, local passwords win and missing remote passwords NEVER erase local ones.
        _localProfiles.SaveAll(combined.Profiles);
        var updatedCount = 0;
        if (mode != ScrcpySyncMode.Upload)
        {
            foreach (var profile in combined.Profiles)
            {
                if (!remoteDoc.Passwords.TryGetValue(profile.Id, out var remotePw))
                    continue;
                var existing = _credentials.ReadSshPassword(profile.Id);
                if (mode == ScrcpySyncMode.Download || string.IsNullOrEmpty(existing))
                {
                    if (!string.Equals(existing, remotePw, StringComparison.Ordinal))
                    {
                        _credentials.SaveSshPassword(profile.Id, remotePw);
                        updatedCount++;
                    }
                }
            }
        }

        return new ScrcpyPasswordSyncResult(
            ProfileCount: combined.Profiles.Count,
            PasswordCount: combined.Passwords.Count,
            PasswordsUpdatedLocally: updatedCount,
            Uploaded: shouldUpload);
    }
}

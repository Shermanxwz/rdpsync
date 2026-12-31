// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using _1RM.Service.Sync;

namespace _1RM.Service.Ssh;

internal sealed class SshProfileMergeConflict : InvalidOperationException
{
    internal int Count { get; }
    internal SshProfileMergeConflict(int conflicts)
        : base("SSH profiles were changed on both devices. No data was written.")
        => Count = conflicts;
}

internal static class SshProfileMerge
{
    internal static IReadOnlyList<SshProfileWire> Merge(IReadOnlyList<SshProfileWire> ancestor,
        IReadOnlyList<SshProfileWire> local, IReadOnlyList<SshProfileWire> remote)
    {
        foreach (var set in new[] { ancestor, local, remote })
            _ = SshProfileCodec.Encode(set);
        var before = ancestor.ToDictionary(row => row.Id, StringComparer.Ordinal);
        var ours = local.ToDictionary(row => row.Id, StringComparer.Ordinal);
        var theirs = remote.ToDictionary(row => row.Id, StringComparer.Ordinal);
        var result = new List<SshProfileWire>();
        var conflicts = 0;
        foreach (var id in before.Keys.Union(ours.Keys, StringComparer.Ordinal).Union(theirs.Keys, StringComparer.Ordinal))
        {
            before.TryGetValue(id, out var b);
            ours.TryGetValue(id, out var l);
            theirs.TryGetValue(id, out var r);
            SshProfileWire? row;
            if (Same(l, r)) row = l;
            else if (Same(l, b)) row = r;
            else if (Same(r, b)) row = l;
            else { conflicts++; continue; }
            if (row is not null) result.Add(row with { Tags = row.Tags.ToArray() });
        }
        if (conflicts > 0) throw new SshProfileMergeConflict(conflicts);
        var sorted = Ordered(result);
        _ = SshProfileCodec.Encode(sorted);
        return sorted;
    }

    internal static SshProfileWire[] Ordered(IEnumerable<SshProfileWire> rows) =>
        rows.OrderBy(row => row.SortOrder).ThenBy(row => row.Id, StringComparer.Ordinal).ToArray();

    private static bool Same(SshProfileWire? one, SshProfileWire? two)
        => one is null || two is null
            ? one is null && two is null
            : (one with { Tags = Array.Empty<string>() }) == (two with { Tags = Array.Empty<string>() }) &&
              one.Tags.SequenceEqual(two.Tags, StringComparer.Ordinal);
}

internal sealed class SshProfileSync
{
    private readonly SshProfileDav _dav;
    internal SshProfileSync(SshProfileDav dav) => _dav = dav;

    // Only return an ancestor after a successful conditional upload when a change is needed.
    // The caller persists that ancestor atomically together with the reconciled local list.
    internal async Task<IReadOnlyList<SshProfileWire>> ReconcileAsync(IReadOnlyList<SshProfileWire> ancestor,
        IReadOnlyList<SshProfileWire> local, CancellationToken ct = default)
    {
        var remote = await _dav.DownloadAsync(ct).ConfigureAwait(false);
        if (!remote.Exists && ancestor.Count != 0)
            throw new SshProfileMergeConflict(1);
        var merged = SshProfileMerge.Merge(ancestor, local, remote.Profiles);
        if (remote.NeedsRepair || !StringComparer.Ordinal.Equals(SshProfileCodec.Encode(merged),
                SshProfileCodec.Encode(SshProfileMerge.Ordered(remote.Profiles))))
            await _dav.UploadAsync(remote, merged, ct).ConfigureAwait(false);
        return merged;
    }
}

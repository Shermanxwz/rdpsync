// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;
using _1RM.Service.Sync;

namespace _1RM.Service.Ssh;

internal static class SshProfileOrder
{
    // Search is a projection. Move only between its slots, keeping every other host in place.
    internal static SshProfileWire[]? MoveVisible(IReadOnlyList<SshProfileWire> rows,
        IEnumerable<string> visibleIds, int from, int to)
    {
        var visible = visibleIds.ToArray();
        if (from < 0 || to < 0 || from >= visible.Length || to >= visible.Length || from == to)
            return null;

        var ids = visible.ToHashSet(StringComparer.Ordinal);
        var slots = Enumerable.Range(0, rows.Count).Where(i => ids.Contains(rows[i].Id)).ToArray();
        if (!slots.Select(i => rows[i].Id).SequenceEqual(visible, StringComparer.Ordinal))
            throw new SshProfileMergeConflict(1);

        var next = rows.ToArray();
        int step = from < to ? 1 : -1;
        for (int i = from; i != to; i += step)
            next[slots[i]] = rows[slots[i + step]];
        next[slots[to]] = rows[slots[from]];

        // Keep sparse sort keys to avoid unrelated WebDAV changes. Ties need unique keys
        // or the UUID tie-breaker can undo the move on the next read.
        bool normalize = rows.Zip(rows.Skip(1), (a, b) => a.SortOrder >= b.SortOrder).Any(tied => tied);
        for (int i = 0; i < next.Length; i++)
        {
            int order = normalize ? i : rows[i].SortOrder;
            if (next[i].SortOrder != order) next[i] = next[i] with { SortOrder = order };
        }
        return next;
    }
}

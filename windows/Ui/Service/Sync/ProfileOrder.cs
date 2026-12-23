// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;

namespace _1RM.Service.Sync;

internal static class ProfileOrder
{
    // Search is a projection. Move only between its slots, keeping every other host in place.
    internal static T[]? MoveVisible<T>(IReadOnlyList<T> rows,
        IEnumerable<string> visibleIds, int from, int to, Func<T, string> id,
        Func<T, int> orderOf, Func<T, int, T> withOrder, Func<Exception> conflict)
    {
        var visible = visibleIds.ToArray();
        if (from < 0 || to < 0 || from >= visible.Length || to >= visible.Length || from == to)
            return null;

        var ids = visible.ToHashSet(StringComparer.Ordinal);
        var slots = Enumerable.Range(0, rows.Count).Where(i => ids.Contains(id(rows[i]))).ToArray();
        if (!slots.Select(i => id(rows[i])).SequenceEqual(visible, StringComparer.Ordinal))
            throw conflict();

        var next = rows.ToArray();
        int step = from < to ? 1 : -1;
        for (int i = from; i != to; i += step)
            next[slots[i]] = rows[slots[i + step]];
        next[slots[to]] = rows[slots[from]];

        // Keep sparse sort keys to avoid unrelated WebDAV changes. Ties need unique keys
        // or the UUID tie-breaker can undo the move on the next read.
        bool normalize = rows.Zip(rows.Skip(1), (a, b) => orderOf(a) >= orderOf(b)).Any(tied => tied);
        for (int i = 0; i < next.Length; i++)
        {
            int order = normalize ? i : orderOf(rows[i]);
            if (orderOf(next[i]) != order) next[i] = withOrder(next[i], order);
        }
        return next;
    }
}

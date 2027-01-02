// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;

namespace RdpSync.Linux.Core.Sync;

public static class ProfileOrder
{
    public static T[]? MoveVisible<T>(
        IReadOnlyList<T> rows,
        IEnumerable<string> visibleIds,
        int from,
        int to,
        Func<T, string> id,
        Func<T, int> orderOf,
        Func<T, int, T> withOrder,
        Func<Exception> conflict)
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

        bool normalize = rows.Zip(rows.Skip(1), (a, b) => orderOf(a) >= orderOf(b)).Any(tied => tied);
        for (int i = 0; i < next.Length; i++)
        {
            int order = normalize ? i : orderOf(rows[i]);
            if (orderOf(next[i]) != order) next[i] = withOrder(next[i], order);
        }
        return next;
    }

    public static int DropIndex(int from, int target, bool afterHalf)
    {
        if (from < 0 || target < 0) return -1;
        if (Math.Abs(from - target) <= 1) return target;
        return target + (afterHalf ? 1 : 0) - (from < target ? 1 : 0);
    }
}

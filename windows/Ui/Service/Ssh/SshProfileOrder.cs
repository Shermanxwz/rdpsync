// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using _1RM.Service.Sync;

namespace _1RM.Service.Ssh;

internal static class SshProfileOrder
{
    internal static SshProfileWire[]? MoveVisible(IReadOnlyList<SshProfileWire> rows,
        IEnumerable<string> visibleIds, int from, int to) =>
        ProfileOrder.MoveVisible(rows, visibleIds, from, to, p => p.Id, p => p.SortOrder,
            (p, order) => p with { SortOrder = order }, () => new SshProfileMergeConflict(1));
}

// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Linq;
using _1RM.Service.Ssh;
using _1RM.Service.Sync;
using _1RM.View;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace RdpSync.Tests;

[TestClass]
public sealed class SshProfileOrderTests
{
    private static SshProfileWire[] Rows() => Enumerable.Range(1, 5).Select(i =>
        new SshProfileWire($"00000000-0000-4000-8000-{i:D12}", "Same name", "example.invalid", 22,
            "user", "group", new[] { $"tag{i}" }, "terminal", "teal", i * 10)).ToArray();

    [TestMethod]
    public void FilteredPinRotatesOnlyVisibleSlotsAndPreservesSparseKeys()
    {
        var rows = Rows();
        var visible = new[] { rows[0].Id, rows[2].Id, rows[4].Id };
        var next = SshProfileOrder.MoveVisible(rows, visible, 2, 0)!;
        CollectionAssert.AreEqual(rows.Select(x => x.SortOrder).ToArray(), next.Select(x => x.SortOrder).ToArray());
        var expected = new[] { rows[4], rows[1], rows[0], rows[3], rows[2] };
        for (int i = 0; i < expected.Length; i++)
            Assert.AreEqual(expected[i] with { SortOrder = rows[i].SortOrder }, next[i]);
    }

    [TestMethod]
    public void TiedKeysStayReorderedAcrossTheWire()
    {
        var rows = Rows().Select(row => row with { SortOrder = 0 }).ToArray();
        var ids = rows.Select(r => r.Id).ToArray();
        var moved = SshProfileOrder.MoveVisible(rows, ids, 0, 3)!;
        var reopened = SshProfileMerge.Ordered(SshProfileCodec.Decode(SshProfileCodec.Encode(moved)));
        CollectionAssert.AreEqual(new[] { ids[1], ids[2], ids[3], ids[0], ids[4] },
            reopened.Select(r => r.Id).ToArray());
        CollectionAssert.AreEqual(new[] { 0, 1, 2, 3, 4 }, reopened.Select(r => r.SortOrder).ToArray());
    }

    [TestMethod]
    public void MissingSelfAndBoundaryMovesAreNoOpsAndStaleProjectionsFailClosed()
    {
        var rows = Rows();
        var ids = rows.Select(r => r.Id).ToArray();
        foreach (var (from, to) in new[] { (-1, 0), (0, -1), (4, 5), (5, 4), (2, 2) })
            Assert.IsNull(SshProfileOrder.MoveVisible(rows, ids, from, to));
        Assert.ThrowsException<SshProfileMergeConflict>(() => SshProfileOrder.MoveVisible(rows, Enumerable.Reverse(ids), 0, 1));
    }

    [DataTestMethod]
    [DataRow(0, 1, false, 1)]
    [DataRow(1, 0, true, 0)]
    [DataRow(0, 4, false, 3)]
    [DataRow(0, 4, true, 4)]
    [DataRow(4, 1, false, 1)]
    [DataRow(4, 1, true, 2)]
    [DataRow(2, 2, true, 2)]
    [DataRow(0, -1, false, -1)]
    public void SshAndRdpShareDropPlacement(int from, int target, bool after, int expected) =>
        Assert.AreEqual(expected, CardOrder.DropIndex(from, target, after));
}

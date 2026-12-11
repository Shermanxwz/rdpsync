using System;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using _1RM.Service.Ssh;
using _1RM.Service.Sync;

namespace RdpSync.Tests;

[TestClass]
public class SshProfileMergeTests
{
    private readonly SshProfileWire _original = new("300824fd-5358-4b29-9bb7-82d0ffc875de",
        "before", "ssh.example.invalid", 2222, "fixture", "", new[] { "test" }, "", "", 2);

    [TestMethod]
    public void FirstSyncKeepsDistinctRowsAndStableOrder()
    {
        var other = _original with { Id = "8e78ce76-616a-4ba9-b550-2dad4c585810", Name = "other", SortOrder = 1 };
        var result = SshProfileMerge.Merge(Array.Empty<SshProfileWire>(), new[] { _original }, new[] { other });
        CollectionAssert.AreEqual(new[] { other.Id, _original.Id }, result.Select(row => row.Id).ToArray());
    }

    [TestMethod]
    public void TagListsCompareByContentsAndUnchangedSideDoesNotLoseEdit()
    {
        var edited = _original with { Name = "new" };
        var independentlyDecoded = edited with { Tags = new[] { "test" } };
        var b = new[] { _original };
        Assert.AreEqual("new", SshProfileMerge.Merge(b, b, new[] { edited }).Single().Name);
        Assert.AreEqual("new", SshProfileMerge.Merge(b, new[] { edited }, new[] { independentlyDecoded }).Single().Name);
    }

    [TestMethod]
    public void ConcurrentDeleteAndEditIsAConflictButUnchangedCanBeDeleted()
    {
        var b = new[] { _original };
        Assert.ThrowsException<SshProfileMergeConflict>(() => SshProfileMerge.Merge(b,
            Array.Empty<SshProfileWire>(), new[] { _original with { Name = "edited" } }));
        Assert.AreEqual(0, SshProfileMerge.Merge(b, Array.Empty<SshProfileWire>(), b).Count);
    }
}

// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Text;
using _1RM.Service;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace RdpSync.Tests;

[TestClass]
public sealed class RdpSyncReleaseCheckTests
{
    private static byte[] Json(string tag, bool draft = false, bool prerelease = false)
        => Encoding.UTF8.GetBytes(System.Text.Json.JsonSerializer.Serialize(new
        {
            draft, prerelease, tag_name = tag, html_url = "https://example.invalid/untrusted",
            assets = new[] { new { browser_download_url = "https://example.invalid/not-used" } },
        }));

    [TestMethod]
    public void StableTagMustBeNewerAndLinkIsDerivedFromPinnedRepo()
    {
        Assert.IsNull(RdpSyncReleaseCheck.ParseStableRelease(Json("v1.5.0"), new Version(1, 5, 0)));
        Assert.IsNull(RdpSyncReleaseCheck.ParseStableRelease(Json("v1.4.9"), new Version(1, 5, 0)));
        var result = RdpSyncReleaseCheck.ParseStableRelease(Json("v1.5.1"), new Version(1, 5, 0));
        Assert.IsNotNull(result);
        Assert.AreEqual(new Version(1, 5, 1, 0), result!.Version);
        Assert.AreEqual("https://github.com/Shermanxwz/rdpsync/releases/tag/v1.5.1", result.ReleaseUrl);
        Assert.IsFalse(result.IsBreaking);
    }

    [TestMethod]
    public void DraftPrereleaseMalformedAndPathTagsCannotNotify()
    {
        var current = new Version(1, 5, 0);
        Assert.IsNull(RdpSyncReleaseCheck.ParseStableRelease(Json("v1.5.1", draft: true), current));
        Assert.IsNull(RdpSyncReleaseCheck.ParseStableRelease(Json("v1.5.1", prerelease: true), current));
        foreach (var tag in new[] { "v1.5.1-beta.1", "v1.5.1/%2f", "https://example.invalid", "v1.5.2147483648" })
            Assert.IsNull(RdpSyncReleaseCheck.ParseStableRelease(Json(tag), current), tag);
        Assert.IsNull(RdpSyncReleaseCheck.ParseStableRelease(Encoding.UTF8.GetBytes("{"), current));
    }

    [TestMethod]
    public void OlderAcknowledgementAndExplicitBreakingMarkerStillCompareNumerically()
    {
        var marker = RdpSyncReleaseCheck.ParseStableRelease(Json("v1.5.2!"), new Version(1, 5, 1));
        Assert.IsNotNull(marker);
        Assert.IsTrue(marker!.IsBreaking);
        Assert.AreEqual(0, marker.Version.CompareTo(LocalReleaseVersion.ParseAcknowledgement("v1.5.2!")));
        Assert.AreEqual(new Version(1, 5, 2, 3), LocalReleaseVersion.ParseAcknowledgement(" 1.5.2.3 "));
        Assert.AreEqual(new Version(0, 0, 0, 0), LocalReleaseVersion.ParseAcknowledgement(""));
        Assert.IsNotNull(RdpSyncReleaseCheck.ParseStableRelease(Json("v1.5.2"), new Version(1, 5, 2),
            currentIsPrerelease: true));
    }
}

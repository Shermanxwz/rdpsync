// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.IO;
using System.Text;
using _1RM.View.Host.ProtocolHosts;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace RdpSync.Tests;

[TestClass]
public sealed class SshTerminalEmbeddedAssetsTests
{
    private const string AbcSha256 = "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad";

    [TestMethod]
    public void DesktopAssemblyContainsExactOfflineTerminalAndLicense()
    {
        var assets = SshTerminalEmbeddedAssets.LoadPackaged(typeof(SshTerminalEmbeddedAssets).Assembly);
        foreach (var path in new[] { "index.html", "terminal.js", "xterm.css", "xterm.js" })
        {
            Assert.IsTrue(assets.TryOpen("https://rdpsync-terminal.invalid/v1/" + path, "GET", out var body, out var headers));
            using (body) Assert.IsTrue(body!.Length > 0);
            StringAssert.Contains(headers, "connect-src 'none'");
        }
        Assert.IsFalse(assets.TryOpen("https://rdpsync-terminal.invalid/v1/xterm.LICENSE", "GET", out _, out _));
    }

    [TestMethod]
    public void ExactReviewedAssetBytesPassWithoutNormalization()
    {
        using var input = new MemoryStream(Encoding.ASCII.GetBytes("abc"));
        CollectionAssert.AreEqual(Encoding.ASCII.GetBytes("abc"),
            SshTerminalEmbeddedAssets.ReadVerified(input, 3, AbcSha256));
    }

    [TestMethod]
    public void UnknownChangedShortOrOversizedAssetsFailClosed()
    {
        Assert.ThrowsException<IOException>(() => SshTerminalEmbeddedAssets.ReadVerified(null, 3, AbcSha256));
        foreach (var sample in new[] { "abd", "ab", "abc\n", "ab\r\nc" })
        {
            using var stream = new MemoryStream(Encoding.ASCII.GetBytes(sample));
            Assert.ThrowsException<IOException>(() => SshTerminalEmbeddedAssets.ReadVerified(stream, 3, AbcSha256));
        }
    }

    [TestMethod]
    public void ManifestLoadDoesNotFallbackToDiskOrNetwork()
    {
        var requests = 0;
        Assert.ThrowsException<IOException>(() => SshTerminalEmbeddedAssets.Load(name =>
        {
            Assert.AreEqual("RdpSync.SshTerminal.index.html", name);
            requests++;
            return null;
        }));
        Assert.AreEqual(1, requests);
        StringAssert.Contains(SshTerminalEmbeddedAssets.ResponseHeaders, "frame-ancestors 'none'");
        StringAssert.Contains(SshTerminalEmbeddedAssets.ResponseHeaders, "connect-src 'none'");
    }
}

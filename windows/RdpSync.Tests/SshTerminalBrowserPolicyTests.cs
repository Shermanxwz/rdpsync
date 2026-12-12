// SPDX-License-Identifier: GPL-3.0-only
using _1RM.View.Host.ProtocolHosts;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace RdpSync.Tests;

[TestClass]
public sealed class SshTerminalBrowserPolicyTests
{
    private const string Page = SshTerminalWebBridge.Page;
    private const string Script = "https://rdpsync-terminal.invalid/v1/xterm.js";
    private const string Css = "https://rdpsync-terminal.invalid/v1/xterm.css";

    [TestMethod]
    public void RejectsRedirectsFramesAndReloadEvenToTheTrustedPage()
    {
        var policy = new SshTerminalBrowserPolicy();
        Assert.IsFalse(policy.TryStart(Page, 1, isRedirect: true, isMainFrame: true));
        Assert.IsFalse(policy.TryStart(Page, 1, isRedirect: false, isMainFrame: false));
        Assert.IsFalse(policy.TryStart(Page + "#fragment", 1, isRedirect: false, isMainFrame: true));
        Assert.IsTrue(policy.TryStart(Page, 1, isRedirect: false, isMainFrame: true));
        Assert.IsFalse(policy.TryStart(Page, 1, isRedirect: true, isMainFrame: true));
        Assert.IsTrue(policy.TryComplete(Page, 1, success: true));
        Assert.IsFalse(policy.TryStart(Page, 2, isRedirect: false, isMainFrame: true));
    }

    [TestMethod]
    public void OnlyInitialDocumentSourceCanLoadExactScopedResourceType()
    {
        var policy = new SshTerminalBrowserPolicy();
        Assert.IsFalse(policy.CanResolve(Page, "GET", SshTerminalResourceType.Document, true));
        Assert.IsTrue(policy.TryStart(Page, 1, isRedirect: false, isMainFrame: true));
        Assert.IsTrue(policy.CanResolve(Page, "GET", SshTerminalResourceType.Document, true));
        Assert.IsTrue(policy.CanResolve(Script, "GET", SshTerminalResourceType.Script, true));
        Assert.IsTrue(policy.CanResolve(Css, "GET", SshTerminalResourceType.Style, true));
        Assert.IsFalse(policy.CanResolve(Page, "GET", SshTerminalResourceType.Document, false));
        Assert.IsFalse(policy.CanResolve(Script, "POST", SshTerminalResourceType.Script, true));
        Assert.IsFalse(policy.CanResolve(Script, "GET", SshTerminalResourceType.Document, true));
        Assert.IsFalse(policy.CanResolve(Script, "GET", SshTerminalResourceType.Other, true));
        Assert.IsFalse(policy.CanResolve(Css + "?bypass", "GET", SshTerminalResourceType.Style, true));
        Assert.IsTrue(policy.TryComplete(Page, 1, success: true));
        Assert.IsFalse(policy.CanResolve(Script, "GET", SshTerminalResourceType.Script, true));
    }

    [TestMethod]
    public void MessagesRequireBothReportedAndCurrentTopLevelOriginsAndExactCompletion()
    {
        var policy = new SshTerminalBrowserPolicy();
        Assert.IsTrue(policy.TryStart(Page, 1, isRedirect: false, isMainFrame: true));
        Assert.IsFalse(policy.TryComplete(Page, 2, success: true));
        Assert.IsFalse(policy.MainDocumentCanMessage(Page, Page));
        Assert.IsTrue(policy.TryComplete(Page, 1, success: true));
        Assert.IsFalse(policy.MainDocumentCanMessage(Page, Page + "#other"));
        Assert.IsFalse(policy.MainDocumentCanMessage("https://other.invalid/", Page));
        Assert.IsTrue(policy.MainDocumentCanMessage(Page, Page));
        policy.Close();
        Assert.IsFalse(policy.MainDocumentCanMessage(Page, Page));
    }

    [TestMethod]
    public void SameNavigationWithFailedOrWrongCompletionClosesPolicy()
    {
        foreach (var failure in new[] { (Page, false), ("about:blank", true) })
        {
            var policy = new SshTerminalBrowserPolicy();
            Assert.IsTrue(policy.TryStart(Page, 1, isRedirect: false, isMainFrame: true));
            Assert.IsFalse(policy.TryComplete(failure.Item1, 1, failure.Item2));
            Assert.IsFalse(policy.TryStart(Page, 2, isRedirect: false, isMainFrame: true));
            Assert.IsFalse(policy.MainDocumentCanMessage(Page, Page));
        }
    }
}

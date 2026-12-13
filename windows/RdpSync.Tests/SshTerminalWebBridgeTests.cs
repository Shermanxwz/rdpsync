// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using _1RM.View.Host.ProtocolHosts;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace RdpSync.Tests;

[TestClass]
public sealed class SshTerminalWebBridgeTests
{
    private const string Page = SshTerminalWebBridge.Page;

    [TestMethod]
    public void LocalPageAndResourcesRequireExactAddressAndMethod()
    {
        Assert.IsTrue(SshTerminalWebBridge.IsMainPage(Page));
        Assert.IsTrue(SshTerminalWebBridge.IsPackagedResource(Page, "GET"));
        Assert.IsTrue(SshTerminalWebBridge.IsPackagedResource("https://rdpsync-terminal.invalid/v1/xterm.js", "GET"));
        foreach (var uri in new[] { Page + "#fragment", Page + "?arg=x", Page + "/",
            "https://rdpsync-terminal.invalid.evil.invalid/v1/index.html",
            "https://rdpsync-terminal.invalid@evil.invalid/v1/index.html", "about:blank",
            "http://rdpsync-terminal.invalid/v1/index.html", "https://rdpsync-terminal.invalid/v1/unlisted.js" })
        {
            Assert.IsFalse(SshTerminalWebBridge.IsMainPage(uri));
            Assert.IsFalse(SshTerminalWebBridge.IsPackagedResource(uri, "GET"));
        }
        Assert.IsFalse(SshTerminalWebBridge.IsPackagedResource(Page, "POST"));
    }

    [TestMethod]
    public void InputAndResizeAreAcceptedOnlyAfterReadyAndWithTheExactPageAndNonce()
    {
        using var bridge = new SshTerminalWebBridge();
        var nonce = Begin(bridge);
        var input = JsonSerializer.Serialize(new { v = 1, kind = "input", nonce, data = "G1vkvQ==" });
        Assert.IsFalse(bridge.Receive(Page, input, out _));
        Assert.IsFalse(bridge.Receive(Page + "#fragment", Ready(nonce), out _));
        Assert.IsFalse(bridge.Receive(Page, Ready(new string('0', 32)), out _));
        Assert.IsTrue(bridge.Receive(Page, Ready(nonce), out var ready));
        Assert.AreEqual(SshTerminalMessageKind.Ready, ready.Kind);
        Assert.IsFalse(bridge.Receive(Page, Ready(nonce), out _));
        Assert.IsTrue(bridge.Receive(Page, input, out var message));
        Assert.AreEqual(SshTerminalMessageKind.Input, message.Kind);
        CollectionAssert.AreEqual(new byte[] { 0x1b, 0x5b, 0xe4, 0xbd }, message.Bytes.ToArray());
        Assert.IsTrue(bridge.Receive(Page, JsonSerializer.Serialize(new { v = 1, kind = "resize", nonce, cols = 500, rows = 300 }), out var size));
        Assert.AreEqual(500u, size.Columns);
        Assert.AreEqual(300u, size.Rows);
    }

    [TestMethod]
    public void MalformedDuplicateOrOutOfBoundsMessagesCannotInvokeCapabilities()
    {
        using var bridge = new SshTerminalWebBridge();
        var nonce = Activate(bridge);
        var bad = new[] {
            "[]",
            "/*comment*/" + Ready(nonce),
            JsonSerializer.Serialize(new { v = 1, kind = "openExternal", nonce, url = "https://example.invalid/" }),
            JsonSerializer.Serialize(new { v = 1, kind = "clipboard", nonce, data = "QQ==" }),
            JsonSerializer.Serialize(new { v = 1, kind = "resize", nonce, cols = 501, rows = 24 }),
            JsonSerializer.Serialize(new { v = 1, kind = "resize", nonce, cols = "80", rows = 24 }),
            JsonSerializer.Serialize(new { v = 1, kind = "input", nonce, data = "QZ==" }), // noncanonical tail bits
            JsonSerializer.Serialize(new { v = 1, kind = "input", nonce, data = "QQ==", extra = true }),
            JsonSerializer.Serialize(new { v = 1, kind = "input", nonce, data = Convert.ToBase64String(new byte[SshTerminalWebBridge.MaxFrameBytes + 1]) }),
            "{\"v\":1,\"v\":1,\"kind\":\"input\",\"nonce\":\"" + nonce + "\",\"data\":\"QQ==\"}",
            new string('x', SshTerminalWebBridge.MaxMessageCharacters + 1),
        };
        foreach (var json in bad) Assert.IsFalse(bridge.Receive(Page, json, out _));
    }

    [TestMethod]
    public async Task OutputIsOpaqueBase64AndBackpressureRequiresMatchingAcknowledgment()
    {
        using var bridge = new SshTerminalWebBridge();
        var nonce = Activate(bridge);
        string? posted = null;
        var bytes = System.Text.Encoding.UTF8.GetBytes("</script>\u001B[31m你");
        var pending = bridge.SendOutputAsync(bytes, (json, _) =>
        {
            posted = json;
            return Task.CompletedTask;
        }, CancellationToken.None);
        Assert.IsFalse(pending.IsCompleted);
        Assert.IsNotNull(posted);
        Assert.IsFalse(posted.Contains("</script>", StringComparison.Ordinal));
        using var document = JsonDocument.Parse(posted);
        Assert.AreEqual(nonce, document.RootElement.GetProperty("nonce").GetString());
        CollectionAssert.AreEqual(bytes, Convert.FromBase64String(document.RootElement.GetProperty("data").GetString()!));
        var seq = document.RootElement.GetProperty("seq").GetInt32();
        await Assert.ThrowsExceptionAsync<InvalidOperationException>(() =>
            bridge.SendOutputAsync(new byte[] { 1 }, (_, _) => throw new InvalidOperationException("Overlapped output."), CancellationToken.None));
        Assert.IsFalse(bridge.Receive(Page, Ack(nonce, seq + 1), out _));
        Assert.IsFalse(bridge.Receive(Page + "?bogus", Ack(nonce, seq), out _));
        Assert.IsTrue(bridge.Receive(Page, Ack(nonce, seq), out var ack));
        Assert.AreEqual(SshTerminalMessageKind.OutputAcknowledged, ack.Kind);
        Assert.IsFalse(bridge.Receive(Page, Ack(nonce, seq), out _));
        await pending.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [TestMethod]
    public async Task CancelledOutputClosesGenerationAndNonceCannotBeReused()
    {
        using var old = new SshTerminalWebBridge();
        var former = Activate(old);
        using var stop = new CancellationTokenSource();
        var pending = old.SendOutputAsync(new byte[] { 4 }, (_, _) => Task.CompletedTask, stop.Token);
        stop.Cancel();
        try
        {
            await pending.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Fail("Expected canceled output.");
        }
        catch (OperationCanceledException) { }
        Assert.IsFalse(old.Receive(Page, Ack(former, 1), out _));
        Assert.ThrowsException<ObjectDisposedException>(() => old.BeginAfterNavigation(Page));
        using var current = new SshTerminalWebBridge();
        var fresh = Begin(current);
        Assert.AreNotEqual(former, fresh);
        Assert.IsFalse(current.Receive(Page, Ready(former), out _));
        Assert.IsTrue(current.Receive(Page, Ready(fresh), out _));
    }

    [TestMethod]
    public void CopyPasteContextMenuAndFontSizeRoundTripAndOsc52RemainsBlocked()
    {
        using var bridge = new SshTerminalWebBridge();
        var nonce = Activate(bridge);

        // Copy message from terminal selection
        var copyB64 = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("hello 中文"));
        Assert.IsTrue(bridge.Receive(Page, JsonSerializer.Serialize(new { v = 1, kind = "copy", nonce, data = copyB64 }), out var copyMsg));
        Assert.AreEqual(SshTerminalMessageKind.Copy, copyMsg.Kind);
        Assert.AreEqual("hello 中文", System.Text.Encoding.UTF8.GetString(copyMsg.Bytes.Span));

        // Paste request & host paste command
        Assert.IsTrue(bridge.Receive(Page, JsonSerializer.Serialize(new { v = 1, kind = "paste_request", nonce }), out var pasteReq));
        Assert.AreEqual(SshTerminalMessageKind.PasteRequest, pasteReq.Kind);
        using var pasteDoc = JsonDocument.Parse(bridge.BuildPasteCommand("ls -la\r\n"));
        Assert.AreEqual("paste", pasteDoc.RootElement.GetProperty("kind").GetString());
        Assert.AreEqual(nonce, pasteDoc.RootElement.GetProperty("nonce").GetString());
        Assert.AreEqual("ls -la\r\n", System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(pasteDoc.RootElement.GetProperty("data").GetString()!)));

        // Context menu & font size bounds (10..24)
        Assert.IsTrue(bridge.Receive(Page, JsonSerializer.Serialize(new { v = 1, kind = "context_menu", nonce, hasSelection = true }), out var ctxMsg));
        Assert.AreEqual(SshTerminalMessageKind.ContextMenu, ctxMsg.Kind);
        Assert.IsTrue(ctxMsg.HasSelection);
        Assert.IsTrue(bridge.Receive(Page, JsonSerializer.Serialize(new { v = 1, kind = "font_size", nonce, size = 18 }), out var fontMsg));
        Assert.AreEqual(SshTerminalMessageKind.FontSize, fontMsg.Kind);
        Assert.AreEqual(18u, fontMsg.FontSize);
        Assert.IsFalse(bridge.Receive(Page, JsonSerializer.Serialize(new { v = 1, kind = "font_size", nonce, size = 99 }), out _));

        // Confirm OSC 52 and OSC 8 remain blocked in packaged terminal.js
        var assets = SshTerminalEmbeddedAssets.LoadPackaged(typeof(SshTerminalEmbeddedAssets).Assembly);
        Assert.IsTrue(assets.TryOpen("https://rdpsync-terminal.invalid/v1/terminal.js", "GET", out var stream, out _));
        using var reader = new System.IO.StreamReader(stream!);
        var js = reader.ReadToEnd();
        StringAssert.Contains(js, "registerOscHandler(52, () => true)");
        StringAssert.Contains(js, "registerOscHandler(8, () => true)");
        StringAssert.Contains(js, "scrollback: 5000");
    }

    private static string Begin(SshTerminalWebBridge bridge)
    {
        using var hello = JsonDocument.Parse(bridge.BeginAfterNavigation(Page));
        return hello.RootElement.GetProperty("nonce").GetString()!;
    }
    private static string Activate(SshTerminalWebBridge bridge)
    {
        var nonce = Begin(bridge);
        Assert.IsTrue(bridge.Receive(Page, Ready(nonce), out _));
        return nonce;
    }
    private static string Ready(string nonce) => JsonSerializer.Serialize(new { v = 1, kind = "ready", nonce });
    private static string Ack(string nonce, int seq) => JsonSerializer.Serialize(new { v = 1, kind = "ack", nonce, seq });
}

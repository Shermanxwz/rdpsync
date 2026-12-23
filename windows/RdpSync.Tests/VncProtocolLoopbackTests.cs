// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using _1RM.Service.Ssh;
using _1RM.Service.Vnc;
using _1RM.View.Host.ProtocolHosts;
using System.Windows.Input;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace RdpSync.Tests;

[TestClass]
public sealed class VncProtocolLoopbackTests
{
    private sealed class Surface : IRfbSurface
    {
        public int Width { get; private set; }
        public int Height { get; private set; }
        internal int[] Buffer = [];
        public Span<int> Pixels => Buffer;
        public void Resize(int width, int height)
        {
            Width = width;
            Height = height;
            Buffer = new int[width * height];
        }
        public void Begin() { }
        public void End(bool publish) { }
    }

    private sealed class Peer(string[] fields)
    {
        internal int Port => int.Parse(fields[1]);
        internal int SshPort => int.Parse(fields[2]);
        internal string Pin => fields[3];
        internal string Secret => Encoding.UTF8.GetString(Convert.FromBase64String(fields[4]));
        internal string Fingerprint => fields[5].ToUpperInvariant();
    }

    private readonly VncProfile _profile = new() { Name = "Screen", Host = "127.0.0.1", ClipboardSync = true };
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory();
    [TestCleanup] public void Clean() => _dir.Delete(true);

    private static async Task WithPeer(string mode, Func<Peer, Task> run)
    {
        var classpath = Environment.GetEnvironmentVariable("RDPSYNC_VNC_PEER");
        Assert.IsFalse(string.IsNullOrWhiteSpace(classpath), "Compile the shared Java peer and set RDPSYNC_VNC_PEER.");
        var start = new ProcessStartInfo("java") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in new[] { "-cp", classpath!, "com.rdp.sync.vnc.VncLoopbackPeer", mode }) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var stderr = process.StandardError.ReadToEndAsync();
        try
        {
            var line = await process.StandardOutput.ReadLineAsync(timeout.Token);
            var fields = line?.Split('\t');
            Assert.IsTrue(fields is { Length: 6 } && fields[0] == "READY", "RFB test peer failed to start.");
            await run(new Peer(fields!));
            await process.WaitForExitAsync(timeout.Token);
            if (process.ExitCode != 0)
            {
                var errors = await stderr;
                var step = System.Text.RegularExpressions.Regex.Match(errors, @"RFB peer failed at [a-zA-Z ]+").Value;
                Assert.Fail($"RFB peer rejected {mode}. {step}");
            }
        }
        finally { if (!process.HasExited) process.Kill(true); }
    }

    private async Task Connect(Peer peer, string mode)
    {
        var profile = _profile with { Port = peer.Port };
        if (mode == "ios") profile = profile with { TargetOs = "ios", ClipboardSync = false };
        var verifier = new VncCertificatePins(_dir.FullName, _profile);
        var useUsername = mode is "apple" or "tls" || mode.StartsWith("reject", StringComparison.Ordinal);
        var login = new VncLogin(useUsername ? "测试" : "", peer.Secret);
        var surface = new Surface();
        var clips = new List<string>();
        int frames = 0;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        VncClient client = null!;
        client = new VncClient(profile, login, verifier, surface, stats =>
        {
            frames++;
            if (stats.Width == 8)
            {
                Assert.AreEqual(24, stats.Height);
                CheckPixels(surface.Buffer);
                if (frames != 1) return;
                Assert.AreEqual(VncResize.Available, stats.Resize);
                client.ViewOnly = true;
                client.SetViewport(1024, 768, true);
                client.Key(VncKeys.Return, true);
                client.Text("ignored");
                client.Pointer(0, 0, 1);
                client.Chord(VncKeys.Alt, VncKeys.Tab);
                client.SendClipboard("ignored");
                client.ViewOnly = false;
                client.SendClipboard("回传🍎\n");
                client.Text("中🍎");
                client.Chord(VncKeys.Ctrl, 'c');
                foreach (var mask in new[] { 1, 0, 2, 0, 4, 0, 8, 0, 16, 0, 32, 0, 64, 0 }) client.Pointer(90, 80, mask);
                client.Pointer(1, 2, 1);
                client.Pointer(6, 20, 1);
                client.Pointer(6, 20, 0);
                client.Pointer(3, 4, 4);
                client.Pointer(3, 4, 0);
            }
            else
            {
                Assert.AreEqual(2, stats.Width);
                CollectionAssert.AreEqual(new[] { unchecked((int)0xff010203), unchecked((int)0xff040506) }, surface.Buffer);
                if (mode == "short") client.SendClipboard("é\r\n");
                if (mode == "ios")
                {
                    client.ViewOnly = true;
                    client.PasteOnIos("ignored");
                    client.ViewOnly = false;
                    client.PasteOnIos("");
                    client.PasteOnIos(new string('界', RfbClipboard.Limit / 3 + 1));
                    var timer = Stopwatch.StartNew();
                    client.PasteOnIos("粘贴🍎\n");
                    Assert.IsTrue(timer.ElapsedMilliseconds >= 40, "Expected a pasteboard delivery delay.");
                    client.Chord(VncKeys.Esc);
                }
                if (frames == 4) Assert.IsNotNull(stats.Rtt);
            }
        }, clips.Add);
        if (mode == "frames")
        {
            // Disable the pending resize before the first server layout. Any 251 would break the wire sequence.
            client.SetViewport(1024, 768, true);
            client.ViewOnly = true;
            client.ViewOnly = false;
        }
        using (client)
        {
            try
            {
                if (mode == "ssh")
                {
                    using var session = await NativeSshSession.ConnectPasswordAsync("127.0.0.1", peer.SshPort, "fixture", peer.Secret, peer.Pin, cts.Token);
                    VncTransport.RunForwarded(profile, client, session, cts.Token);
                }
                else client.Run(profile.Host, profile.Port, cts.Token);
            }
            catch (EndOfStreamException) when (frames > 0) { }
            catch (IOException e) when (frames > 0 && e.InnerException is SocketException) { }
        }
        Assert.AreEqual(mode == "frames" ? 4 : 1, frames);
        if (mode == "frames") CollectionAssert.AreEqual(new[] { "中文", "é", "剪贴板🍎\n" }, clips);
    }

    private static void CheckPixels(int[] pixels)
    {
        for (int i = 0; i < pixels.Length; i++)
        {
            int x = i % 8, y = i / 8;
            bool other = y == 2 && x is 1 or 2 || (y is 7 or 17 or 18) && x % 2 == 1 || y == 9 && x == 7;
            var expected = unchecked((int)(other ? 0xffabcdef : 0xff112233));
            if (y == 22)
            {
                foreach (int shift in new[] { 0, 8, 16 })
                    Assert.IsTrue(Math.Abs(((pixels[i] >> shift) & 255) - ((expected >> shift) & 255)) <= 4);
            }
            else Assert.AreEqual(expected, pixels[i], $"Pixel {x},{y}");
        }
    }

    private Task Rejection(string mode, string? expected) => WithPeer(mode, async peer =>
    {
        var error = await Assert.ThrowsExceptionAsync<AuthenticationException>(() => Connect(peer, mode));
        var headline = mode.StartsWith("rejectLogin", StringComparison.Ordinal) ? "VNC 认证失败，请核对登录信息。" : "服务器拒绝连接。";
        Assert.IsFalse(error.Message.Contains(peer.Secret) || error.Message.Contains("测试"));
        Assert.AreEqual(expected == null ? headline : $"{headline}\n服务器消息 · {expected}", error.Message);
    });

    [TestMethod, Timeout(60000)]
    public async Task Rfb38ReportsSanitizedRejectionsAndKeepsLoginRetry()
    {
        await Rejection("rejectTypes", "Too many authentication failures");
        await Rejection("rejectLogin", "登录被拒绝 … … �");
        await Rejection("rejectLoginLimit", new string('x', 199));
        await Rejection("rejectLogin37", null);
    }

    [TestMethod, Timeout(60000)]
    public async Task IncompleteOrOversizedReasonsKeepOriginalFailure()
    {
        foreach (var phase in new[] { "rejectTypes", "rejectLogin" })
            foreach (var suffix in new[] { "Eof", "Truncated", "Empty", "Oversize", "Negative" })
                await Rejection(phase + suffix, null);
    }

    [TestMethod, Timeout(150000)]
    public async Task NoneClassicAppleAndSsh()
    {
        foreach (var mode in new[] { "none33", "none37", "none", "classic", "short", "apple", "ssh" })
            await WithPeer(mode, peer => Connect(peer, mode));
    }

    [TestMethod, Timeout(60000)]
    public Task IosPasteProvidesUtf8BeforeCommandVEvenWithSyncOff() => WithPeer("ios", peer => Connect(peer, "ios"));

    [TestMethod, Timeout(60000)]
    public Task AllEncodingsRotationClipboardKeysAndContinuousUpdates() => WithPeer("frames", peer => Connect(peer, "frames"));

    [TestMethod, Timeout(150000)]
    public async Task TlsApprovalPinningAndChangedLeafRejection()
    {
        var pins = new VncCertificatePins(_dir.FullName, _profile);
        await WithPeer("tls", async peer =>
        {
            var prompt = await Assert.ThrowsExceptionAsync<VncPinRequired>(() => Connect(peer, "tls"));
            Assert.IsNull(prompt.Previous);
            Assert.AreEqual(peer.Fingerprint, prompt.Presented);
            pins.Approve(prompt);
            Assert.ThrowsException<AuthenticationException>(() => pins.Approve(prompt));
            for (int i = 0; i < 6; i++) await Connect(peer, "tls");
        });
        await WithPeer("downgrade", peer =>
            Assert.ThrowsExceptionAsync<AuthenticationException>(() => Connect(peer, "downgrade")));
        await WithPeer("changed", async peer =>
        {
            var prompt = await Assert.ThrowsExceptionAsync<VncPinRequired>(() => Connect(peer, "tls"));
            Assert.AreNotEqual(peer.Fingerprint, prompt.Previous);
            pins.Verify(prompt.Previous!);
        });
    }

    [TestMethod, Timeout(60000)]
    public Task TlsNoneRequiresAProvenLeafEvenWithoutLogin() => WithPeer("noLeaf", async peer =>
    {
        try
        {
            await Connect(peer, "noLeaf");
            Assert.Fail("Accepted a TLS peer without a certificate.");
        }
        catch (AuthenticationException error) { Assert.IsFalse(error is VncPinRequired); }
        catch (IOException) { /* Schannel may close the connection on a fatal TLS alert. */ }
        Assert.IsFalse(new VncCertificatePins(_dir.FullName, _profile).Pinned);
    });

    [TestMethod, Timeout(60000)]
    public async Task RejectUnencryptedPlainAndMapPhysicalKeys()
    {
        await WithPeer("plain", peer =>
            Assert.ThrowsExceptionAsync<AuthenticationException>(() => Connect(peer, "plain")));
        for (int i = 0; i < 12; ++i)
            Assert.AreEqual(0xffbe + i, VncTabHost.KeySymbol((Key)((int)Key.F1 + i), ModifierKeys.None, false));
        Assert.AreEqual(VncKeys.Super, VncTabHost.KeySymbol(Key.LWin, ModifierKeys.Windows, false));
        Assert.AreEqual(VncKeys.Meta, VncTabHost.KeySymbol(Key.LWin, ModifierKeys.Windows, true));
        Assert.AreEqual(VncKeys.Alt, VncTabHost.KeySymbol(Key.LeftAlt, ModifierKeys.Alt, true));
        Assert.AreEqual(VncKeys.Delete, VncTabHost.KeySymbol(Key.Delete, ModifierKeys.None, false));
        Assert.AreEqual(0xff51, VncTabHost.KeySymbol(Key.Left, ModifierKeys.None, false));
        Assert.AreEqual(0xe9, VncKeys.Symbol(0xe9));
    }

    [TestMethod]
    public void ClassicClipboardPrefersValidUtf8AndFallsBackForTheWholeMessage()
    {
        var received = new List<string>();
        var clipboard = new RfbClipboard((_, _) => Assert.Fail("Unexpected reply"), received.Add);
        clipboard.Read(Encoding.UTF8.GetBytes("屏幕🍎"), false, true, true);
        clipboard.Read([0xe9], false, true, true);
        clipboard.Read([0xc3, 0xa9, 0xe9], false, true, true);
        clipboard.Read(Encoding.UTF8.GetBytes("ignored"), false, false, true);
        CollectionAssert.AreEqual(new[] { "屏幕🍎", "é", "Ã©é" }, received);
    }

    [TestMethod]
    public void TightSingleColorUsesPackedPaddedRowsAndRejectsIndexOne()
    {
        var frame = new Surface();
        frame.Resize(9, 2);
        using var decoder = new RfbDecoder(frame);
        // Two bytes per row. Padding bits may be set and must not carry into the next row.
        var input = new RfbWire(new MemoryStream([0x40, 1, 0, 1, 2, 3, 0, 0x7f, 0, 0x7f, 42]));
        decoder.Decode(input, 0, 0, 9, 2, 7);
        Assert.IsTrue(Array.TrueForAll(frame.Buffer, pixel => pixel == unchecked((int)0xff010203)));
        Assert.AreEqual(42, input.Byte());
        var invalid = new RfbWire(new MemoryStream([0x40, 1, 0, 1, 2, 3, 0, 0x80]));
        Assert.ThrowsException<InvalidDataException>(() => decoder.Decode(invalid, 0, 0, 9, 1, 7));
    }

    [TestMethod]
    public void MalformedRectanglesAndInflationAreBounded()
    {
        var frame = new Surface();
        frame.Resize(2, 1);
        using var decoder = new RfbDecoder(frame);
        static RfbWire Input(params byte[] data) => new(new MemoryStream(data));
        Assert.ThrowsException<InvalidDataException>(() => RfbDecoder.CheckSize(65535, 65535));
        Assert.ThrowsException<InvalidDataException>(() => decoder.Decode(Input(), 2, 0, 1, 1, 0));
        Assert.ThrowsException<InvalidDataException>(() => decoder.Decode(Input(0, 2, 0, 0), 0, 0, 1, 1, 1));
        Assert.ThrowsException<InvalidDataException>(() => decoder.Decode(Input(127, 0, 0, 0), 0, 0, 1, 1, 16));
        Assert.ThrowsException<InvalidDataException>(() => decoder.Decode(Input(0x40, 3), 0, 0, 1, 1, 7));
    }

    private Task Live(string mode, Action<VncClient, int, Surface, VncStats> frame,
        Action<VncClient>? before = null, Action<VncCursor?>? cursor = null) => WithPeer(mode, peer =>
    {
        var p = _profile with { Port = peer.Port };
        var surface = new Surface();
        int n = 0;
        long now = 0;
        VncClient client = null!;
        client = new VncClient(p, new VncLogin("", null), new VncCertificatePins(_dir.FullName, p), surface, stats =>
        {
            frame(client, ++n, surface, stats);
            now = (n % 20 == 1 ? n + 1 : n) * 100L;
        }, _ => { }, cursor, () => now);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using (client)
        {
            before?.Invoke(client);
            if (mode == "cursorLimit") Assert.ThrowsException<InvalidDataException>(() => client.Run(p.Host, p.Port, cts.Token));
            else Assert.ThrowsException<EndOfStreamException>(() => client.Run(p.Host, p.Port, cts.Token));
        }
        Assert.AreEqual(mode switch { "quality" => 41, "resize" => 4, "cursor" => 2, _ => 0 }, n);
        Assert.AreEqual(mode is "cursor" or "quality", client.DeliveredFrame);
        return Task.CompletedTask;
    });

    [TestMethod] public Task ResizeCoalescesUsesAcknowledgedScreenAndStopsOnRefusal() =>
        Live("resize", (c, n, surface, stats) =>
        {
            Assert.AreEqual(n == 1 ? 2 : 800, surface.Width);
            Assert.AreEqual(n == 1 ? 1 : 602, surface.Height);
            Assert.AreEqual(n < 3 ? VncResize.Available : VncResize.Refused, stats.Resize);
            if (n == 1)
            {
                c.SetViewport(960, 640, true);
                c.SetViewport(1001, 777, true);
            }
            if (n >= 3) c.SetViewport(1200, 900, true);
            if (n == 4) c.Chord(VncKeys.Esc);
        }, c => c.SetViewport(801, 603, true));

    [TestMethod] public void ResizeRequiresPermissionLayoutAndMeaningfulChange()
    {
        VncScreen[] screens = [new(33, 0, 0, 400, 600, 42), new(34, 400, 0, 400, 600, 0)];
        foreach (var os in new[] { "generic", "linux", "macos", "ios" })
        {
            Assert.AreEqual(os is "generic" or "linux", VncDisplay.DefaultEnabled(os));
            var display = new VncDisplay(os);
            using var bytes = new MemoryStream();
            var wire = new RfbWire(bytes);
            void Update(int width, int height, bool enabled)
            {
                display.Viewport(width, height, enabled);
                display.SendIfNeeded(wire, 800, 600);
            }
            Update(4097, 123, true);
            display.Announce(0, 0, screens);
            Assert.AreEqual(screens[1], display.Screens[1]);
            Update(4097, 123, false);
            Update(815, 614, true);
            Update(800, 600, true);
            Assert.AreEqual(0L, bytes.Length);
            Update(4097, 123, true);
            display.Announce(1, 0, screens);
            Update(4097, 123, true);
            Assert.AreEqual(os == "ios" ? 0L : 24L, bytes.Length);
            if (os == "ios") continue;
            bytes.Position = 0;
            Assert.AreEqual(0xfb00, wire.U16());
            Assert.AreEqual(4096, wire.U16());
            Assert.AreEqual(320, wire.U16());
        }
    }

    [TestMethod] public Task QualitySwitchesInPlaceThenAdaptsToMeasuredFence() =>
        Live("quality", (c, n, _, stats) =>
        {
            if (n == 1) foreach (var value in new[] { "high", "high", "low", "balanced", "auto" }) c.SetQualityPreset(value);
            Assert.AreEqual("auto", stats.Preset);
            Assert.AreEqual(n < 41 ? VncTier.Balanced : VncTier.Low, stats.Tier);
            if (n == 41)
            {
                Assert.AreEqual(200L, stats.Rtt);
                Assert.AreEqual(10, stats.Fps);
                c.Chord(VncKeys.Esc);
            }
        });

    [TestMethod] public void QualityRequiresStableVotesAndCooldown()
    {
        var q = new VncQuality("auto");
        Assert.IsFalse(q.Observe(1000, 60, null));
        Assert.IsFalse(q.Observe(2000, 15, 45));
        Assert.IsTrue(q.Observe(3000, 12, 40));
        Assert.AreEqual(VncTier.High, q.Tier);
        Assert.IsFalse(q.Observe(4000, 15, 131));
        Assert.IsFalse(q.Observe(5000, 15, 130));
        Assert.IsFalse(q.Observe(6000, 15, 46));
        Assert.IsTrue(q.Observe(7000, 15, 65));
        Assert.AreEqual(VncTier.Balanced, q.Tier);
        Assert.IsFalse(q.Observe(8000, 2, 22));
        Assert.IsTrue(q.Observe(11000, 1, null));
        Assert.AreEqual(VncTier.Low, q.Tier);
        Assert.IsTrue(q.Select("high", 12000));
        Assert.IsFalse(q.Observe(18000, 1, 300));
        Assert.IsFalse(q.Observe(19000, 1, 300));
        Assert.AreEqual(VncTier.High, q.Tier);
    }

    [TestMethod] public async Task CursorUsesHotspotMaskAndHideWithoutModifyingDesktop()
    {
        var shapes = new List<VncCursor?>();
        await Live("cursor", (_, _, surface, stats) =>
        {
            Assert.AreEqual("Raw", stats.Encoding);
            CollectionAssert.AreEqual(new[] { unchecked((int)0xff010203), unchecked((int)0xff040506) }, surface.Buffer);
        }, cursor: shapes.Add);
        Assert.AreEqual(2, shapes.Count);
        var cursor = shapes[0]!;
        Assert.AreEqual((9, 2, 8, 1), (cursor.Width, cursor.Height, cursor.HotX, cursor.HotY));
        var expected = new int[18];
        expected[0] = expected[8] = expected[10] = unchecked((int)0xff112233);
        CollectionAssert.AreEqual(expected, cursor.ArgbPixels);
        Assert.IsNull(shapes[1]);
    }

    [TestMethod] public async Task CursorRejectsOversizeAndInvalidHotspotBeforeReadingPixels()
    {
        await Live("cursorLimit", (_, _, _, _) => Assert.Fail());
        using var decoder = new RfbDecoder(new Surface());
        var wire = new RfbWire(Stream.Null);
        Assert.ThrowsException<InvalidDataException>(() => decoder.Cursor(wire, 0, 0, 1, 257));
        Assert.ThrowsException<InvalidDataException>(() => decoder.Cursor(wire, 1, 0, 1, 1));
        Assert.IsNull(decoder.Cursor(wire, 0, 0, 12, 0));
    }

    [TestMethod] public void OnlyEstablishedTransportFailuresRetryAndRealFramesResetBudget()
    {
        var recovery = new VncRecovery();
        Assert.IsNull(recovery.Next(new EndOfStreamException()));
        recovery.Delivered();
        int[] seconds = [1, 2, 4, 8, 12];
        Exception[] errors = [new EndOfStreamException(), new SocketException(), new TimeoutException(),
            new Renci.SshNet.Common.SshConnectionException("Closed"), new IOException()];
        for (int i = 0; i < seconds.Length; ++i)
            Assert.AreEqual(new VncRecovery.Retry(i + 1, seconds[i]), recovery.Next(errors[i]));
        Assert.IsNull(recovery.Next(new EndOfStreamException()));
        recovery.Delivered();
        Assert.AreEqual(1, recovery.Next(new EndOfStreamException())!.Attempt);
        recovery.Delivered();
        Assert.AreEqual(1, recovery.Next(new EndOfStreamException())!.Attempt);
        Assert.IsNull(recovery.Next(new SocketException(), cancelled: true));
        Assert.IsNull(recovery.Next(new SocketException()));
    }

    [TestMethod] public void RecoveryNeverRetriesTrustAuthProtocolOrCancellationEvenWhenWrapped()
    {
        Exception[] failures = [new VncLoginRequired(false), new VncPinRequired("fixture", null, "new"),
            new SshFingerprintRequired("new", "old"), new SshHostTrustException("Declined"), new SshLoginFailed(),
            new AuthenticationException(), new Renci.SshNet.Common.SshAuthenticationException("Rejected"),
            new InvalidDataException(), new OperationCanceledException(), new ObjectDisposedException("session")];
        foreach (var failure in failures)
        {
            var recovery = new VncRecovery();
            recovery.Delivered();
            Assert.IsNull(recovery.Next(failure));
            recovery.Delivered();
            Assert.IsNull(recovery.Next(new IOException("Closed", failure)));
        }
    }

    [TestMethod] public void TunnelAndFilesResolveOnlyOneLinkedSshIdentity()
    {
        var host = new _1RM.Service.Sync.SshProfileWire(Guid.NewGuid().ToString("D"), "Jump", _profile.Host, 22,
            "fixture", "", [], "", "", 0);
        var other = host with { Id = Guid.NewGuid().ToString("D") };
        var p = _profile with { ConnectionMode = "ssh_tunnel", SshProfileId = host.Id };
        Assert.AreSame(host, VncTransport.LinkedHost(p, [other, host]));
        Assert.IsNull(VncTransport.LinkedHost(p, [other]));
        Assert.IsNull(VncTransport.LinkedHost(p, [host, host]));
        Assert.IsNull(VncTransport.LinkedHost(_profile with { SshProfileId = host.Id }, [host]));
    }
}

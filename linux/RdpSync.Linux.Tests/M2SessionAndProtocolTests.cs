// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Input;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using RdpSync.Linux.Core.Platform;
using RdpSync.Linux.Core.Security;
using RdpSync.Linux.Core.Ssh;
using RdpSync.Linux.Core.Vnc;
using RdpSync.Linux.Services;

namespace RdpSync.Linux.Tests;

[TestClass]
public sealed class M2SessionAndProtocolTests
{
    private sealed class TestRfbSurface : IRfbSurface
    {
        private int[] _pixels;
        public int Width { get; private set; }
        public int Height { get; private set; }
        public int PublishCount { get; private set; }

        public TestRfbSurface(int width, int height)
        {
            Width = width;
            Height = height;
            _pixels = new int[width * height];
        }

        public Span<int> Pixels => _pixels.AsSpan(0, Width * Height);

        public void Resize(int width, int height)
        {
            Width = width;
            Height = height;
            _pixels = new int[width * height];
        }

        public void Begin() { }
        public void Changed(int x, int y, int w, int h) { }
        public void End(bool publish)
        {
            if (publish) PublishCount++;
        }

        public uint GetPixel(int x, int y) => unchecked((uint)_pixels[y * Width + x]);
    }

    [TestMethod]
    public void AvaloniaVncKeyMapper_MapsFunctionAsciiModifiersAndNavigationKeySyms()
    {
        Assert.AreEqual(0xffbe, AvaloniaVncKeyMapper.ToKeySym(Key.F1, KeyModifiers.None));
        Assert.AreEqual(0xffc9, AvaloniaVncKeyMapper.ToKeySym(Key.F12, KeyModifiers.None));
        Assert.AreEqual((int)'a', AvaloniaVncKeyMapper.ToKeySym(Key.A, KeyModifiers.None));
        Assert.AreEqual((int)'A', AvaloniaVncKeyMapper.ToKeySym(Key.A, KeyModifiers.Shift));
        Assert.AreEqual((int)'2', AvaloniaVncKeyMapper.ToKeySym(Key.D2, KeyModifiers.None));
        Assert.AreEqual((int)'@', AvaloniaVncKeyMapper.ToKeySym(Key.D2, KeyModifiers.Shift));
        Assert.AreEqual(VncKeys.Ctrl, AvaloniaVncKeyMapper.ToKeySym(Key.LeftCtrl, KeyModifiers.None));
        Assert.AreEqual(VncKeys.Alt + 1, AvaloniaVncKeyMapper.ToKeySym(Key.RightAlt, KeyModifiers.None));
        Assert.AreEqual(VncKeys.Super, AvaloniaVncKeyMapper.ToKeySym(Key.LWin, KeyModifiers.None, macTarget: false));
        Assert.AreEqual(VncKeys.Meta, AvaloniaVncKeyMapper.ToKeySym(Key.LWin, KeyModifiers.None, macTarget: true));
        Assert.AreEqual(0xff51, AvaloniaVncKeyMapper.ToKeySym(Key.Left, KeyModifiers.None));
        Assert.AreEqual(0xff53, AvaloniaVncKeyMapper.ToKeySym(Key.Right, KeyModifiers.None));
        Assert.AreEqual((int)'_', AvaloniaVncKeyMapper.ToKeySym(Key.OemMinus, KeyModifiers.Shift));
        Assert.AreEqual((int)'{', AvaloniaVncKeyMapper.ToKeySym(Key.OemOpenBrackets, KeyModifiers.Shift));
    }

    [TestMethod]
    public void RfbDecoder_DecodesRawCopyRectHextileZlibZrleTightAndRichCursor()
    {
        var surface = new TestRfbSurface(8, 8);
        using var decoder = new RfbDecoder(surface);

        // 1. Raw (encoding 0) on 2x2 at (0,0): BGRA [0x33, 0x22, 0x11, 0x00] => 0xFF112233
        using (var ms = new MemoryStream())
        {
            for (int i = 0; i < 4; i++)
                ms.Write([0x33, 0x22, 0x11, 0x00]);
            ms.Position = 0;
            decoder.Decode(new RfbWire(ms), 0, 0, 2, 2, 0);
        }
        Assert.AreEqual(0xFF112233u, surface.GetPixel(0, 0));
        Assert.AreEqual(0xFF112233u, surface.GetPixel(1, 1));

        // 2. CopyRect (encoding 1): copy 2x2 from (0,0) -> (2,2)
        using (var ms = new MemoryStream())
        {
            var w = new RfbWire(ms);
            w.Put16(0);
            w.Put16(0);
            ms.Position = 0;
            decoder.Decode(new RfbWire(ms), 2, 2, 2, 2, 1);
        }
        Assert.AreEqual(0xFF112233u, surface.GetPixel(2, 2));
        Assert.AreEqual(0xFF112233u, surface.GetPixel(3, 3));

        // 3. Hextile (encoding 5): 4x4 at (4,0) with bg=0xFF102030 & 1 subrect (1,1,2x2) fg=0xFFA0B0C0
        using (var ms = new MemoryStream())
        {
            var w = new RfbWire(ms);
            w.Put(2 | 4 | 8); // BackgroundSpecified | ForegroundSpecified | AnySubrects
            ms.Write([0x30, 0x20, 0x10, 0x00]); // bg BGRX
            ms.Write([0xC0, 0xB0, 0xA0, 0x00]); // fg BGRX
            w.Put(1); // 1 subrect
            w.Put((1 << 4) | 1); // dx=1, dy=1
            w.Put(((2 - 1) << 4) | (2 - 1)); // sw=2, sh=2
            ms.Position = 0;
            decoder.Decode(new RfbWire(ms), 4, 0, 4, 4, 5);
        }
        Assert.AreEqual(0xFF102030u, surface.GetPixel(4, 0));
        Assert.AreEqual(0xFFA0B0C0u, surface.GetPixel(5, 1));
        Assert.AreEqual(0xFFA0B0C0u, surface.GetPixel(6, 2));

        // 4. Zlib (encoding 6): persistent zlib stream across 2 consecutive rectangles
        using (var zBacking = new MemoryStream())
        using (var zStream = new ZLibStream(zBacking, CompressionLevel.Fastest, leaveOpen: true))
        {
            // Frame A: 1x1 at (0,4) -> 0xFF445566
            zStream.Write([0x66, 0x55, 0x44, 0x00]);
            zStream.Flush();
            var chunkA = zBacking.ToArray();
            zBacking.SetLength(0);

            using (var frameMs = new MemoryStream())
            {
                var fw = new RfbWire(frameMs);
                fw.Put32(chunkA.Length);
                frameMs.Write(chunkA);
                frameMs.Position = 0;
                decoder.Decode(new RfbWire(frameMs), 0, 4, 1, 1, 6);
            }
            Assert.AreEqual(0xFF445566u, surface.GetPixel(0, 4));

            // Frame B on same persistent zlib stream: 1x1 at (1,4) -> 0xFF778899
            zStream.Write([0x99, 0x88, 0x77, 0x00]);
            zStream.Flush();
            var chunkB = zBacking.ToArray();

            using (var frameMs = new MemoryStream())
            {
                var fw = new RfbWire(frameMs);
                fw.Put32(chunkB.Length);
                frameMs.Write(chunkB);
                frameMs.Position = 0;
                decoder.Decode(new RfbWire(frameMs), 1, 4, 1, 1, 6);
            }
            Assert.AreEqual(0xFF778899u, surface.GetPixel(1, 4));
        }

        // 5. ZRLE (encoding 16): mode=1 (solid fill) 2x2 at (2,4) with CPIXEL [B=0xEF, G=0xCD, R=0xAB]
        using (var zrleCompressed = new MemoryStream())
        {
            using (var zs = new ZLibStream(zrleCompressed, CompressionLevel.Fastest, leaveOpen: true))
            {
                zs.Write([0x01, 0xEF, 0xCD, 0xAB]);
                zs.Flush();
            }
            var zrlePayload = zrleCompressed.ToArray();
            using var frameMs = new MemoryStream();
            var fw = new RfbWire(frameMs);
            fw.Put32(zrlePayload.Length);
            frameMs.Write(zrlePayload);
            frameMs.Position = 0;
            decoder.Decode(new RfbWire(frameMs), 2, 4, 2, 2, 16);
        }
        Assert.AreEqual(0xFFABCDEFu, surface.GetPixel(2, 4));
        Assert.AreEqual(0xFFABCDEFu, surface.GetPixel(3, 5));

        // 6. Tight (encoding 7): Fill mode (control = 0x80 => kind=8) with RGB [0x10, 0xB9, 0x81]
        using (var ms = new MemoryStream([0x80, 0x10, 0xB9, 0x81]))
        {
            decoder.Decode(new RfbWire(ms), 4, 4, 2, 2, 7);
        }
        Assert.AreEqual(0xFF10B981u, surface.GetPixel(4, 4));
        Assert.AreEqual(0xFF10B981u, surface.GetPixel(5, 5));

        // 7. RichCursor (-239): 2x1 cursor, hotspot (1,0), 1st pixel opaque, 2nd pixel transparent
        using (var ms = new MemoryStream([
            0x20, 0x40, 0x60, 0x00,
            0x11, 0x22, 0x33, 0x00,
            0x80, // mask bit 7 = 1 (opaque), bit 6 = 0 (transparent)
        ]))
        {
            var cursor = decoder.Cursor(new RfbWire(ms), 1, 0, 2, 1);
            Assert.IsNotNull(cursor);
            Assert.AreEqual(2, cursor.Width);
            Assert.AreEqual(1, cursor.Height);
            Assert.AreEqual(1, cursor.HotX);
            Assert.AreEqual(unchecked((int)0xFF604020), cursor.ArgbPixels[0]);
            Assert.AreEqual(0, cursor.ArgbPixels[1]);
        }
    }

    [TestMethod]
    public void RfbClipboard_ClassicLatin1AndExtendedZlibRoundtrip()
    {
        var sentPackets = new List<(int Encoding, byte[] Payload)>();
        string? receivedText = null;
        var clip = new RfbClipboard((enc, bytes) => sentPackets.Add((enc, bytes)), txt => receivedText = txt);

        // Classic Latin-1 read & offer
        var classicBytes = Encoding.Latin1.GetBytes("hello\r\nvnc");
        clip.Read(classicBytes, extended: false, enabled: true, writable: false);
        Assert.AreEqual("hello\nvnc", receivedText);

        Assert.IsTrue(clip.Offer("clipboard-line1\nline2"));
        Assert.AreEqual(1, sentPackets.Count);
        Assert.AreEqual(0, sentPackets[0].Encoding);
        Assert.AreEqual("clipboard-line1\nline2", Encoding.Latin1.GetString(sentPackets[0].Payload));

        // Negotiate Extended UTF-8 clipboard capability (caps = Text(1) | Provide(1<<28) | Request(1<<29) | Notify(1<<30) | Caps(1<<24))
        uint capsFlags = 1u | (1u << 24) | (1u << 28);
        var capsPacket = new byte[8];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(capsPacket.AsSpan(0, 4), capsFlags);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(capsPacket.AsSpan(4, 4), RfbClipboard.Limit);
        clip.Read(capsPacket, extended: true, enabled: true, writable: true);

        sentPackets.Clear();
        Assert.IsTrue(clip.Offer("跨平台剪贴板同步测试"));
        Assert.IsTrue(sentPackets.Count >= 1);

        // Feed that extended Provide packet (4-byte flags + zlib payload) into a second RfbClipboard receiver
        var lastSent = sentPackets[^1];
        var framedExtended = new byte[4 + lastSent.Payload.Length];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(framedExtended.AsSpan(0, 4), lastSent.Encoding);
        Buffer.BlockCopy(lastSent.Payload, 0, framedExtended, 4, lastSent.Payload.Length);

        string? rxUtf8 = null;
        var rxClip = new RfbClipboard((_, _) => { }, t => rxUtf8 = t);
        rxClip.Read(framedExtended, extended: true, enabled: true, writable: false);
        Assert.AreEqual("跨平台剪贴板同步测试", rxUtf8);
    }

    [TestMethod]
    public void VncQualityAndDisplay_AdaptsTierAndEmitsSetDesktopSize()
    {
        var q = new VncQuality("auto");
        Assert.AreEqual(VncTier.Balanced, q.Tier);
        // Two consecutive agreeing high-RTT votes degrade to Low (single transient spike is debounced)
        Assert.IsFalse(q.Observe(10_000, fps: 12, rtt: 260));
        Assert.IsTrue(q.Observe(11_000, fps: 12, rtt: 260));
        Assert.AreEqual(VncTier.Low, q.Tier);
        // Sustained low RTT + healthy FPS (>=4s after last tier switch, 2 agreeing votes) upgrades to High
        Assert.IsFalse(q.Observe(16_000, fps: 24, rtt: 15));
        Assert.IsTrue(q.Observe(17_000, fps: 24, rtt: 12));
        Assert.AreEqual(VncTier.High, q.Tier);

        var display = new VncDisplay("linux");
        display.Viewport(1440, 900, enabled: true);
        display.Announce(0, 0, [new VncScreen(7, 0, 0, 1024, 768, 0)]);
        Assert.AreEqual(VncResize.Available, display.Resize);

        using var ms = new MemoryStream();
        display.SendIfNeeded(new RfbWire(ms), 1024, 768);
        var sent = ms.ToArray();
        Assert.IsTrue(sent.Length > 8);
        Assert.AreEqual(251, sent[0]); // SetDesktopSize client message type 251
    }

    [TestMethod]
    public void Vt100TerminalBuffer_ParsesAnsi256TrueColorCjkAltScreenScrollbackAndSelection()
    {
        var term = new Vt100TerminalBuffer(cols: 24, rows: 5, maxScrollback: 100);

        // OSC window title + TrueColor + 256-color
        term.FeedText("\x1b]0;devbox@linux:~/app\x07");
        Assert.AreEqual("devbox@linux:~/app", term.WindowTitle);

        term.FeedText("\x1b[38;2;16;185;129;48;2;15;23;42mOK\x1b[0m ");
        var snap1 = term.SnapshotViewport();
        Assert.AreEqual(0xFF10B981u, snap1.Rows[0][0].ForegroundArgb);
        Assert.AreEqual(0xFF0F172Au, snap1.Rows[0][0].BackgroundArgb);

        // Split UTF-8 multi-byte CJK across single-byte Feed calls
        var cjkBytes = Encoding.UTF8.GetBytes("中文终端");
        foreach (var b in cjkBytes)
            term.Feed([b]);

        var snap2 = term.SnapshotViewport();
        Assert.AreEqual('中', snap2.Rows[0][3].Codepoint);
        Assert.IsTrue((snap2.Rows[0][3].Flags & VtCellFlags.WideLead) != 0);
        Assert.IsTrue((snap2.Rows[0][4].Flags & VtCellFlags.WideContinuation) != 0);
        StringAssert.Contains(term.GetVisibleText(), "OK 中文终端");
        Assert.AreEqual("OK 中文", term.GetSelectedText(0, 0, 0, 6));

        // Alternate screen (?1049h -> TUI -> ?1049l) preserves main screen & cursor
        term.FeedText("\x1b[?1049h\x1b[2J\x1b[Hhtop-fullscreen-tui");
        Assert.IsTrue(term.IsAlternateScreen);
        StringAssert.Contains(term.GetVisibleText(), "htop-fullscreen-tui");
        term.FeedText("\x1b[?1049l");
        Assert.IsFalse(term.IsAlternateScreen);
        StringAssert.Contains(term.GetVisibleText(), "OK 中文终端");

        // Bracketed paste mode
        term.FeedText("\x1b[?2004h");
        Assert.IsTrue(term.BracketedPasteMode);
        var pasted = Encoding.UTF8.GetString(term.EncodePasteBytes("ls -la"));
        Assert.AreEqual("\x1b[200~ls -la\x1b[201~", pasted);

        // Scrollback generation
        for (int i = 1; i <= 10; i++)
            term.FeedText($"\r\nline-{i}");
        Assert.IsTrue(term.ScrollbackCount >= 5);
        term.ScrollViewport(3);
        Assert.AreEqual(3, term.ViewScrollOffset);
        term.ResetScrollViewport();
        Assert.AreEqual(0, term.ViewScrollOffset);
    }

    [TestMethod]
    public void SshTerminalInputEncoder_EncodesXtermCursorCtrlFunctionAndReservesCopyPaste()
    {
        Assert.IsNull(SshTerminalInputEncoder.EncodeKeyDown(Key.C, KeyModifiers.Control | KeyModifiers.Shift, false));
        Assert.IsNull(SshTerminalInputEncoder.EncodeKeyDown(Key.V, KeyModifiers.Control | KeyModifiers.Shift, false));

        CollectionAssert.AreEqual(new byte[] { 0x03 },
            SshTerminalInputEncoder.EncodeKeyDown(Key.C, KeyModifiers.Control, false));
        Assert.AreEqual("\x1b[A",
            Encoding.UTF8.GetString(SshTerminalInputEncoder.EncodeKeyDown(Key.Up, KeyModifiers.None, false)!));
        Assert.AreEqual("\x1bOA",
            Encoding.UTF8.GetString(SshTerminalInputEncoder.EncodeKeyDown(Key.Up, KeyModifiers.None, true)!));
        Assert.AreEqual("\x1b[Z",
            Encoding.UTF8.GetString(SshTerminalInputEncoder.EncodeKeyDown(Key.Tab, KeyModifiers.Shift, false)!));
        Assert.AreEqual("\x1bOP",
            Encoding.UTF8.GetString(SshTerminalInputEncoder.EncodeKeyDown(Key.F1, KeyModifiers.None, false)!));
    }

    [TestMethod]
    public async Task SshTrustCoordinator_EnforcesTofuFirstUseSilentPinMatchAndBlocksKeyChangeWithoutApproval()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "rdpsync-ssh-trust-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var paths = RdpSyncPaths.Create(tempDir);
            var protector = new LinuxSecretProtector(paths, allowLibSecret: false);
            var pins = new SshLocalHostPins(paths.SshPinsDir, protector);

            var endpoint = SshEndpoint.Parse("127.0.0.1", 22022);
            var fp1 = SshHostFingerprint.Calculate(Encoding.UTF8.GetBytes("host-key-1"));
            var fp2 = SshHostFingerprint.Calculate(Encoding.UTF8.GetBytes("host-key-2"));

            var coordinator = new SshTrustCoordinator(
                pins,
                (ep, _) => Task.FromResult(new SshHostKeyChallenge(ep, "ssh-ed25519", fp1)));

            // 1. First-use rejection blocks before transport opens
            bool transportOpened = false;
            await Assert.ThrowsExceptionAsync<SshHostTrustException>(() =>
                coordinator.ConnectAfterTrustAsync(
                    endpoint,
                    (_, _) => Task.FromResult<string?>(null),
                    (_, _) => { transportOpened = true; return Task.FromResult("bad"); },
                    CancellationToken.None));
            Assert.IsFalse(transportOpened);
            Assert.IsNull(pins.Read(endpoint));

            // 2. First-use approval saves TOFU pin and connects
            SshHostKeyChallenge? seenChallenge = null;
            var res1 = await coordinator.ConnectAfterTrustAsync(
                endpoint,
                (ch, _) => { seenChallenge = ch; return Task.FromResult<string?>(ch.Fingerprint); },
                (pin, _) => Task.FromResult(pin),
                CancellationToken.None);
            Assert.IsNotNull(seenChallenge);
            Assert.IsFalse(seenChallenge.IsKeyChange);
            Assert.AreEqual(fp1, res1);
            Assert.AreEqual(fp1, pins.Read(endpoint));

            // 3. Subsequent connect with matching pin does NOT prompt review
            int reviewCalls = 0;
            var res2 = await coordinator.ConnectAfterTrustAsync(
                endpoint,
                (ch, _) => { reviewCalls++; return Task.FromResult<string?>(ch.Fingerprint); },
                (pin, _) => Task.FromResult(pin),
                CancellationToken.None);
            Assert.AreEqual(0, reviewCalls);
            Assert.AreEqual(fp1, res2);

            // 4. Key change detected during handshake -> rejection hard-blocks and preserves old pin
            SshHostKeyChallenge? changeChallenge = null;
            await Assert.ThrowsExceptionAsync<SshHostTrustException>(() =>
                coordinator.ConnectAfterTrustAsync<string>(
                    endpoint,
                    (ch, _) => { changeChallenge = ch; return Task.FromResult<string?>(null); },
                    (pin, _) => throw new SshFingerprintRequired(fp2, pin),
                    CancellationToken.None));
            Assert.IsNotNull(changeChallenge);
            Assert.IsTrue(changeChallenge.IsKeyChange);
            Assert.AreEqual(fp1, changeChallenge.PreviousFingerprint);
            Assert.AreEqual(fp2, changeChallenge.Fingerprint);
            Assert.AreEqual(fp1, pins.Read(endpoint));

            // 5. Key change explicit replacement updates stored pin and reconnects
            var res3 = await coordinator.ConnectAfterTrustAsync(
                endpoint,
                (ch, _) => Task.FromResult<string?>(ch.Fingerprint),
                (pin, _) =>
                {
                    if (pin == fp1)
                        throw new SshFingerprintRequired(fp2, pin);
                    return Task.FromResult(pin);
                },
                CancellationToken.None);
            Assert.AreEqual(fp2, res3);
            Assert.AreEqual(fp2, pins.Read(endpoint));
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [TestMethod]
    public async Task LinuxSftpService_RealLoopbackSshd_MkdirUploadListRenameDownloadSha256AndDelete()
    {
        if (!File.Exists("/usr/sbin/sshd") || !File.Exists("/usr/bin/ssh-keygen"))
            Assert.Inconclusive("Local sshd / ssh-keygen not installed on this runner.");

        var tempDir = Path.Combine(Path.GetTempPath(), "rdpsync-sftp-ut-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        Process? sshdProc = null;

        try
        {
            int port = AllocateFreeTcpPort();
            var hostKeyPath = Path.Combine(tempDir, "ssh_host_ed25519_key");
            var clientKeyPath = Path.Combine(tempDir, "id_ed25519");
            RunCommandChecked("/usr/bin/ssh-keygen", $"-q -t ed25519 -N \"\" -f \"{hostKeyPath}\"");
            RunCommandChecked("/usr/bin/ssh-keygen", $"-q -t ed25519 -N \"\" -f \"{clientKeyPath}\"");

            var authKeysPath = Path.Combine(tempDir, "authorized_keys");
            File.Copy(clientKeyPath + ".pub", authKeysPath, overwrite: true);

            var sftpRoot = Path.Combine(tempDir, "remote_root");
            Directory.CreateDirectory(sftpRoot);

            var currentUser = Environment.UserName;
            var sshdConfigPath = Path.Combine(tempDir, "sshd_config");
            File.WriteAllText(sshdConfigPath, string.Join("\n", [
                $"Port {port}",
                "ListenAddress 127.0.0.1",
                $"HostKey {hostKeyPath}",
                $"PidFile {Path.Combine(tempDir, "sshd.pid")}",
                $"AuthorizedKeysFile {authKeysPath}",
                "PubkeyAuthentication yes",
                "PasswordAuthentication no",
                "KbdInteractiveAuthentication no",
                "UsePAM no",
                "StrictModes no",
                $"AllowUsers {currentUser}",
                "Subsystem sftp internal-sftp",
                ""
            ]));

            sshdProc = Process.Start(new ProcessStartInfo("/usr/sbin/sshd", $"-D -e -f \"{sshdConfigPath}\"")
            {
                UseShellExecute = false,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
            })!;

            await WaitTcpOpenAsync(port, TimeSpan.FromSeconds(5));

            var paths = RdpSyncPaths.Create(Path.Combine(tempDir, "appdata"));
            var protector = new LinuxSecretProtector(paths, allowLibSecret: false);
            var pins = new SshLocalHostPins(paths.SshPinsDir, protector);
            var coordinator = new SshTrustCoordinator(pins);
            var endpoint = SshEndpoint.Parse("127.0.0.1", port);
            var privateKeyBytes = await File.ReadAllBytesAsync(clientKeyPath);

            using var sftp = await coordinator.ConnectAfterTrustAsync(
                endpoint,
                (ch, _) => Task.FromResult<string?>(ch.Fingerprint),
                (pin, ct) => LinuxSftpService.ConnectVerifiedAsync(
                    "127.0.0.1", port, currentUser, null, privateKeyBytes, null, pin, ct),
                CancellationToken.None);

            Assert.IsTrue(sftp.IsConnected);

            // Breadcrumbs & formatting unit checks
            var crumbs = LinuxSftpService.BuildBreadcrumbs("/var/log/nginx");
            Assert.AreEqual(4, crumbs.Count);
            Assert.AreEqual("/var/log", LinuxSftpService.GetParentDirectory("/var/log/nginx"));
            Assert.AreEqual("1.5 MB", LinuxSftpService.FormatReadableSize(1572864));

            // 1. mkdir
            await sftp.CreateDirectoryAsync(sftpRoot, "alpha_dir");
            var targetDir = LinuxSftpService.CombineRemotePath(sftpRoot, "alpha_dir");

            // 2. upload 32 KB deterministic random payload
            var payload = new byte[32 * 1024];
            RandomNumberGenerator.Fill(payload);
            var expectedSha256 = Convert.ToHexString(SHA256.HashData(payload));
            var localSrc = Path.Combine(tempDir, "sample.bin");
            await File.WriteAllBytesAsync(localSrc, payload);

            double lastProgress = 0.0;
            var remoteInitial = LinuxSftpService.CombineRemotePath(targetDir, "sample.bin");
            await sftp.UploadFileAsync(localSrc, remoteInitial, prog => lastProgress = prog);
            Assert.AreEqual(1.0, lastProgress, 0.001);

            // 3. list verify
            var entries = await sftp.ListDirectoryAsync(targetDir, showHidden: true);
            Assert.AreEqual(1, entries.Count);
            Assert.AreEqual("sample.bin", entries[0].Name);
            Assert.AreEqual(payload.Length, entries[0].SizeBytes);

            // 4. rename
            var oldRemote = LinuxSftpService.CombineRemotePath(targetDir, "sample.bin");
            var renamedRemote = LinuxSftpService.CombineRemotePath(targetDir, "renamed_sample.bin");
            await sftp.RenameAsync(oldRemote, renamedRemote);

            // 5. download & verify SHA-256
            var localDst = Path.Combine(tempDir, "downloaded.bin");
            await sftp.DownloadFileAsync(renamedRemote, localDst);
            var downloadedSha256 = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(localDst)));
            Assert.AreEqual(expectedSha256, downloadedSha256);

            // 6. delete file + directory
            await sftp.DeleteAsync(renamedRemote, isDirectory: false);
            var afterFileDel = await sftp.ListDirectoryAsync(targetDir, showHidden: true);
            Assert.AreEqual(0, afterFileDel.Count);
            await sftp.DeleteAsync(targetDir, isDirectory: true);
            Assert.IsFalse(Directory.Exists(targetDir));
        }
        finally
        {
            if (sshdProc != null && !sshdProc.HasExited)
            {
                try { sshdProc.Kill(entireProcessTree: true); sshdProc.WaitForExit(2000); } catch { }
            }
            sshdProc?.Dispose();
            if (Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }
    }

    private static int AllocateFreeTcpPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static void RunCommandChecked(string fileName, string args)
    {
        using var proc = Process.Start(new ProcessStartInfo(fileName, args)
        {
            UseShellExecute = false,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        })!;
        proc.WaitForExit(5000);
        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"{fileName} exited with {proc.ExitCode}: {proc.StandardError.ReadToEnd()}");
    }

    private static async Task WaitTcpOpenAsync(int port, TimeSpan timeout)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            try
            {
                using var tcp = new TcpClient();
                await tcp.ConnectAsync(IPAddress.Loopback, port);
                return;
            }
            catch
            {
                await Task.Delay(60);
            }
        }
        throw new TimeoutException($"sshd did not listen on 127.0.0.1:{port} within {timeout.TotalSeconds}s.");
    }
}

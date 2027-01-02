// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Security;
using System.Net.Sockets;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using RdpSync.Linux.Core.Ssh;
using Renci.SshNet.Common;

namespace RdpSync.Linux.Core.Vnc;

public sealed class RfbWire(Stream stream)
{
    public Stream Stream { get; } = stream;

    public int Byte()
    {
        var b = Stream.ReadByte();
        return b < 0 ? throw new EndOfStreamException() : b;
    }

    public int U16()
    {
        Span<byte> buffer = stackalloc byte[2];
        Stream.ReadExactly(buffer);
        return BinaryPrimitives.ReadUInt16BigEndian(buffer);
    }

    public int I32()
    {
        Span<byte> buffer = stackalloc byte[4];
        Stream.ReadExactly(buffer);
        return BinaryPrimitives.ReadInt32BigEndian(buffer);
    }

    public byte[] Bytes(int size, int limit = 1024 * 1024)
    {
        Require(size >= 0 && size <= limit);
        var data = new byte[size];
        Stream.ReadExactly(data);
        return data;
    }

    public void Put(int value) => Stream.WriteByte(checked((byte)value));

    public void Put16(int value)
    {
        Span<byte> buf = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(buf, checked((ushort)value));
        Stream.Write(buf);
    }

    public void Put32(int value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(buf, value);
        Stream.Write(buf);
    }

    public static void Require(bool ok)
    {
        if (!ok) throw new InvalidDataException("无效的 RFB 消息。");
    }
}

public sealed class RfbInflate : Stream
{
    private sealed class SegmentEnd : IOException { }

    private Stream? _source;
    private int _remaining;
    private ZLibStream? _zlib;
    private BufferedStream? _buffer;

    public RfbWire Begin(RfbWire src, int length)
    {
        RfbWire.Require(length is > 0 and <= 67_108_864 && _remaining == 0);
        _source = src.Stream;
        _remaining = length;
        _zlib ??= new ZLibStream(this, CompressionMode.Decompress, true);
        _buffer ??= new BufferedStream(_zlib, 16384);
        return new RfbWire(_buffer);
    }

    public void Finish()
    {
        try
        {
            RfbWire.Require(_buffer!.ReadByte() < 0 && _remaining == 0);
            Reset();
        }
        catch (SegmentEnd)
        {
            RfbWire.Require(_remaining == 0);
        }
        _source = null;
    }

    public void Reset()
    {
        _buffer?.Dispose();
        _buffer = null;
        _zlib = null;
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        if (buffer.Length == 0) return 0;
        if (_remaining == 0) throw new SegmentEnd();
        int n = _source!.Read(buffer[..Math.Min(buffer.Length, _remaining)]);
        if (n <= 0) throw new EndOfStreamException();
        _remaining -= n;
        return n;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) Reset();
        base.Dispose(disposing);
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

public sealed class RfbClipboard(Action<int, byte[]> send, Action<string> receive)
{
    public const int Limit = 1_048_576;
    private const int Text = 1, Caps = 1 << 24, Request = 1 << 25, Peek = 1 << 26, Notify = 1 << 27, Provide = 1 << 28;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private readonly object _gate = new();
    private int _actions, _max;
    private byte[]? _pending;

    public void Clear()
    {
        lock (_gate) _pending = null;
    }

    public bool Offer(string value)
    {
        if (value.Length > Limit) return false;
        var normalized = value.ReplaceLineEndings("\n").Split('\0', 2)[0];
        lock (_gate)
        {
            if ((_actions & (Provide | Text)) != (Provide | Text))
            {
                send(0, Encoding.Latin1.GetBytes(normalized));
                return true;
            }
            var data = Encoding.UTF8.GetBytes(normalized.Replace("\n", "\r\n") + '\0');
            if (data.Length > Limit) return false;
            _pending = data;
            if (data.Length <= _max || (_actions & Notify) == 0) SendText(data);
            else send(Notify | Text, Array.Empty<byte>());
            return true;
        }
    }

    private void SendText(byte[] data)
    {
        using var target = new MemoryStream();
        using (var stream = new ZLibStream(target, CompressionLevel.Fastest, true))
        {
            new RfbWire(stream).Put32(data.Length);
            stream.Write(data);
        }
        send(Provide | Text, target.ToArray());
    }

    public void Read(byte[] payload, bool extended, bool enabled, bool writable)
    {
        lock (_gate)
        {
            if (!extended)
            {
                if (enabled)
                {
                    string value;
                    try { value = StrictUtf8.GetString(payload); }
                    catch (DecoderFallbackException) { value = Encoding.Latin1.GetString(payload); }
                    _pending = null;
                    receive(value.Replace("\r\n", "\n"));
                }
                return;
            }
            using var buffer = new MemoryStream(payload, false);
            var source = new RfbWire(buffer);
            int flags = source.I32();
            bool text = (flags & Text) != 0;
            if ((flags & Caps) != 0)
            {
                RfbWire.Require(payload.Length == 4 + 4 * BitOperations.PopCount((uint)(flags & 65535)));
                _actions = flags;
                _max = text ? Math.Max(0, source.I32()) : 0;
                send(Caps | Request | Peek | Notify | Provide | Text, new byte[4]);
                return;
            }
            switch (flags & unchecked((int)0xff000000))
            {
                case Request when text && writable && _pending != null:
                    SendText(_pending);
                    break;
                case Peek when writable:
                    send(Notify | (_pending == null ? 0 : Text), Array.Empty<byte>());
                    break;
                case Notify when enabled:
                    _pending = null;
                    if (text && (_actions & Request) != 0)
                        send(Request | Text, Array.Empty<byte>());
                    break;
                case Provide when text && enabled:
                    using (var stream = new ZLibStream(buffer, CompressionMode.Decompress))
                    {
                        var input = new RfbWire(stream);
                        var data = input.Bytes(input.I32(), Limit);
                        RfbWire.Require(data.Length > 0 && data[^1] == 0);
                        _pending = null;
                        receive(StrictUtf8.GetString(data, 0, data.Length - 1).Replace("\r\n", "\n"));
                    }
                    break;
            }
        }
    }
}

public static class VncKeys
{
    public const int Shift = 0xffe1, Ctrl = 0xffe3, Meta = 0xffe7, Alt = 0xffe9, Super = 0xffeb;
    public const int Esc = 0xff1b, Tab = 0xff09, Delete = 0xffff, Backspace = 0xff08, Return = 0xff0d;

    public static int Symbol(int c) => c switch
    {
        8 => Backspace,
        9 => Tab,
        10 or 13 => Return,
        27 => Esc,
        127 => Delete,
        >= 32 and <= 126 or >= 160 and <= 255 => c,
        _ => 0x01000000 | c,
    };
}

public readonly record struct VncScreen(int Id, int X, int Y, int Width, int Height, int Flags);

public enum VncResize
{
    Unknown,
    Available,
    Refused,
}

public sealed class VncDisplay(string targetOs)
{
    private (int Width, int Height)? _pending, _sent;
    private bool _outstanding;

    public IReadOnlyList<VncScreen> Screens { get; private set; } = Array.Empty<VncScreen>();
    public VncResize Resize { get; private set; }
    public static bool DefaultEnabled(string os) => os is "generic" or "linux";

    public void Viewport(int width, int height, bool enabled)
    {
        if (!enabled || targetOs == "ios" || width <= 0 || height <= 0)
        {
            _pending = _sent = null;
            return;
        }
        static int Snap(int size) => Math.Clamp(size, 320, 4096) & ~1;
        _pending = (Snap(width), Snap(height));
    }

    public void Announce(int reason, int status, IReadOnlyList<VncScreen> layout)
    {
        if (reason == 1)
        {
            _outstanding = false;
            if (status != 0)
            {
                Resize = VncResize.Refused;
                _pending = null;
                return;
            }
        }
        Screens = layout;
        if (Resize != VncResize.Refused)
            Resize = layout.Count == 0 ? VncResize.Unknown : VncResize.Available;
    }

    public void SendIfNeeded(RfbWire wire, int width, int height)
    {
        if (_pending is not { } size || Resize != VncResize.Available || _outstanding) return;
        _pending = null;
        if (size == _sent || (Math.Abs(size.Width - width) < 16 && Math.Abs(size.Height - height) < 16)) return;
        var screen = Screens[0];
        _sent = size;
        _outstanding = true;
        wire.Put(251); wire.Put(0); wire.Put16(size.Width); wire.Put16(size.Height);
        wire.Put(1); wire.Put(0); wire.Put32(screen.Id);
        wire.Put16(0); wire.Put16(0); wire.Put16(size.Width); wire.Put16(size.Height); wire.Put32(screen.Flags);
    }

    public static VncScreen[] ReadScreens(RfbWire wire)
    {
        var screens = new VncScreen[wire.Byte()];
        wire.Byte();
        wire.U16();
        for (int i = 0; i < screens.Length; ++i)
            screens[i] = new VncScreen(wire.I32(), wire.U16(), wire.U16(), wire.U16(), wire.U16(), wire.I32());
        return screens;
    }
}

public enum VncTier
{
    High,
    Balanced,
    Low,
}

public sealed class VncQuality(string initial)
{
    public string Preset { get; private set; } = initial;
    public VncTier Tier { get; private set; } = TierFor(initial);
    private VncTier? _candidate;
    private long? _changedAt;

    public (int Jpeg, int Compression) Hints => Tier switch
    {
        VncTier.High => (8, 3),
        VncTier.Low => (3, 8),
        _ => (6, 5),
    };

    private static VncTier TierFor(string value) => value switch
    {
        "high" => VncTier.High,
        "low" => VncTier.Low,
        "auto" or "balanced" => VncTier.Balanced,
        _ => throw new ArgumentOutOfRangeException(nameof(value)),
    };

    public bool Select(string value, long nowMs)
    {
        if (value == Preset) return false;
        Tier = TierFor(value);
        Preset = value;
        _candidate = null;
        _changedAt = nowMs;
        return true;
    }

    public bool Observe(long nowMs, int fps, long? rtt)
    {
        if (Preset != "auto") return false;
        var vote = rtt > 130 || fps <= 2 ? VncTier.Low
            : (rtt <= 45 && fps >= 12 ? VncTier.High : VncTier.Balanced);
        if (vote == Tier)
        {
            _candidate = null;
            return false;
        }
        var previous = _candidate;
        _candidate = vote;
        if (previous != vote || (_changedAt is long last && nowMs - last < 4000))
            return false;
        Tier = vote;
        _changedAt = nowMs;
        _candidate = null;
        return true;
    }
}

public sealed class VncLogin(string username, string? password)
{
    public string Username { get; } = username;
    public string? Password { get; } = password;
}

public sealed class VncLoginRequired(bool usernameRequired) : IOException("需要 VNC 登录凭据。")
{
    public bool UsernameRequired { get; } = usernameRequired;
}

public sealed class RfbSecurity(VncProfile profile, VncLogin login, IVncCertificateVerifier verifier)
{
    public string Name { get; private set; } = string.Empty;

    public Stream Negotiate(Stream stream)
    {
        var wire = new RfbWire(stream);
        var minor = Encoding.ASCII.GetString(wire.Bytes(12)) switch
        {
            "RFB 003.003\n" => 3,
            "RFB 003.007\n" => 7,
            "RFB 003.008\n" or "RFB 003.889\n" => 8,
            _ => throw new InvalidDataException("服务器不支持 RFB 3.3 / 3.7 / 3.8。"),
        };
        stream.Write(Encoding.ASCII.GetBytes($"RFB 003.00{minor}\n"));
        int type;
        if (minor == 3)
        {
            type = wire.I32();
        }
        else
        {
            var offered = wire.Bytes(wire.Byte());
            if (offered.Length == 0 && minor == 8)
                throw Rejected(wire, "服务器拒绝连接。");
            byte[] order = login.Username.Length == 0 && offered.Contains((byte)2)
                ? [19, 2, 30, 1]
                : [19, 30, 2, 1];
            type = order.FirstOrDefault(b => offered.Contains(b));
        }

        if (type != 19 && verifier.Pinned)
            throw new AuthenticationException("此设备已固定 TLS 证书，拒绝降级连接。");
        if (minor != 3 && type != 0)
            wire.Put(type);

        switch (type)
        {
            case 1: Name = "None"; break;
            case 2: Name = "VNC"; Classic(wire); break;
            case 30: Name = "Apple ARD"; Apple(wire); break;
            case 19: wire = VeNCrypt(wire); break;
            default: throw new AuthenticationException("没有可用的 VNC 认证方式。");
        }

        if ((type != 1 || minor == 8) && wire.I32() != 0)
        {
            const string failed = "VNC 认证失败，请核对登录信息。";
            throw minor == 8 ? Rejected(wire, failed) : new AuthenticationException(failed);
        }
        wire.Put(1);
        return wire.Stream;
    }

    private AuthenticationException Rejected(RfbWire wire, string message)
    {
        string text;
        try
        {
            if (wire.Stream.CanTimeout) wire.Stream.ReadTimeout = 1_500;
            int length = wire.I32();
            if (length is < 1 or > 1024) return new AuthenticationException(message);
            text = Encoding.UTF8.GetString(wire.Bytes(length, 1024));
        }
        catch (IOException)
        {
            return new AuthenticationException(message);
        }

        static string Clean(string value) => Regex.Replace(value, @"[\p{Cc}\p{Cf}\p{Z}]+", " ").Trim();
        var safe = Clean(text);
        var credentials = new[] { login.Password ?? string.Empty, login.Username, profile.Username }
            .Select(Clean).Where(value => value.Length > 0).OrderByDescending(value => value.Length);
        foreach (var value in credentials)
            safe = safe.Replace(value, "…", StringComparison.OrdinalIgnoreCase);
        if (safe.Length > 200)
            safe = safe[..(char.IsHighSurrogate(safe[199]) ? 199 : 200)].TrimEnd();
        return new AuthenticationException(safe.Length == 0 ? message : $"{message}\n服务器消息 · {safe}");
    }

    private string Password(bool user) =>
        login.Password == null || (user && login.Username.Length == 0)
            ? throw new VncLoginRequired(user)
            : login.Password;

    private void Classic(RfbWire wire)
    {
        var secret = Encoding.UTF8.GetBytes(Password(false));
        var key = new byte[8];
        try
        {
            for (int i = 0; i < Math.Min(8, secret.Length); ++i)
            {
                var b = secret[i];
                for (int j = 0; j < 8; ++j)
                    key[i] |= (byte)(((b >> j) & 1) << (7 - j));
            }
            using var des = DES.Create();
            des.Key = key;
            wire.Stream.Write(des.EncryptEcb(wire.Bytes(16), PaddingMode.None));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secret);
            CryptographicOperations.ZeroMemory(key);
        }
    }

    private void Apple(RfbWire wire)
    {
        var secret = Password(true);
        var generator = wire.U16();
        var size = wire.U16();
        RfbWire.Require(size is >= 32 and <= 512);
        BigInteger Number() => new(wire.Bytes(size), isUnsigned: true, isBigEndian: true);
        var prime = Number();
        var server = Number();
        RfbWire.Require(prime.GetBitLength() >= 256 && !prime.IsEven && generator > 1 && generator < prime - 1 && server > 1 && server < prime - 1);

        var random = RandomNumberGenerator.GetBytes(32);
        random[0] |= 128;
        var exponent = new BigInteger(random, isUnsigned: true, isBigEndian: true);
        CryptographicOperations.ZeroMemory(random);

        byte[] Fixed(BigInteger number)
        {
            var bytes = new byte[size];
            RfbWire.Require(number.TryWriteBytes(bytes.AsSpan(size - number.GetByteCount(true)), out _, true, true));
            return bytes;
        }

        var shared = Fixed(BigInteger.ModPow(server, exponent, prime));
        var key = MD5.HashData(shared);
        var block = new byte[128];
        try
        {
            void Field(string text, int offset)
            {
                if (text.Contains('\0') || Encoding.UTF8.GetByteCount(text) > 63)
                    throw new AuthenticationException("Apple 登录字段最多 63 个 UTF-8 字节。");
                Encoding.UTF8.GetBytes(text.AsSpan(), block.AsSpan(offset, 63));
            }
            Field(login.Username, 0);
            Field(secret, 64);
            using var aes = Aes.Create();
            aes.Key = key;
            wire.Stream.Write(aes.EncryptEcb(block, PaddingMode.None));
            wire.Stream.Write(Fixed(BigInteger.ModPow(generator, exponent, prime)));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(shared);
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(block);
        }
    }

    private RfbWire VeNCrypt(RfbWire wire)
    {
        RfbWire.Require(wire.Byte() == 0 && wire.Byte() == 2);
        wire.Put16(2);
        RfbWire.Require(wire.Byte() == 0);
        var offered = Enumerable.Range(0, wire.Byte()).Select(_ => wire.I32()).ToArray();
        int[] order = login.Username.Length == 0
            ? [261, 262, 260, 258, 259, 257]
            : [262, 261, 260, 259, 258, 257];
        var subtype = order.FirstOrDefault(id => offered.Contains(id));
        if (subtype == 0)
            throw new AuthenticationException("没有支持的 VeNCrypt TLS 类型。");

        wire.Put32(subtype);
        RfbWire.Require(wire.Byte() == 1);

        var tls = new SslStream(wire.Stream, false, (_, leaf, _, _) => leaf != null);
        try
        {
            tls.AuthenticateAsClient(new SslClientAuthenticationOptions
            {
                TargetHost = profile.Host,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                AllowRenegotiation = false,
            });
            var leaf = tls.RemoteCertificate ?? throw new AuthenticationException();
            verifier.Verify(Convert.ToHexString(SHA256.HashData(leaf.GetRawCertData())));
            Name = $"VeNCrypt {subtype} / {tls.SslProtocol}";
            var inner = new RfbWire(tls);
            switch (subtype)
            {
                case 257 or 260:
                    break;
                case 258 or 261:
                    Classic(inner);
                    break;
                case 259 or 262:
                    var secret = Encoding.UTF8.GetBytes(Password(true));
                    var user = Encoding.UTF8.GetBytes(login.Username);
                    try
                    {
                        RfbWire.Require(secret.Length <= 4096 && user.Length <= 512);
                        inner.Put32(user.Length);
                        inner.Put32(secret.Length);
                        tls.Write(user);
                        tls.Write(secret);
                    }
                    finally
                    {
                        CryptographicOperations.ZeroMemory(secret);
                    }
                    break;
            }
            return inner;
        }
        catch
        {
            tls.Dispose();
            throw;
        }
    }
}

public sealed record VncCursor(int Width, int Height, int HotX, int HotY, int[] ArgbPixels);

public interface IRfbSurface
{
    int Width { get; }
    int Height { get; }
    Span<int> Pixels { get; }
    void Resize(int width, int height);
    void Begin();
    void Changed(int x, int y, int w, int h) { }
    void End(bool publish);
}

public delegate void TightCompressedImageDecoder(byte[] encodedBytes, bool isPng, int width, int height, Span<int> destBgraRowMajor, int destStridePixels);

public sealed class RfbDecoder(IRfbSurface frame, TightCompressedImageDecoder? imageDecoder = null) : IDisposable
{
    private readonly RfbInflate[] _streams = Enumerable.Range(0, 6).Select(_ => new RfbInflate()).ToArray();
    private readonly int[] _palette = new int[256];
    private readonly byte[] _scan = new byte[16384 * 4];
    private const int Alpha = unchecked((int)0xff000000);

    public void Dispose()
    {
        foreach (var stream in _streams)
            stream.Dispose();
    }

    public static void CheckSize(int w, int h) =>
        RfbWire.Require(w is > 0 and <= 16384 && h is > 0 and <= 16384 && (long)w * h <= 16_777_216);

    private void CheckRect(int x, int y, int w, int h) =>
        RfbWire.Require(x >= 0 && y >= 0 && w > 0 && h > 0 && x <= frame.Width - w && y <= frame.Height - h);

    private static int Rgb(int r, int g, int b) => Alpha | (r << 16) | (g << 8) | b;
    private static int TightColor(RfbWire src) => Rgb(src.Byte(), src.Byte(), src.Byte());

    private static int Bgr(RfbWire src, bool padding = false)
    {
        int b = src.Byte(), g = src.Byte(), r = src.Byte();
        if (padding) src.Byte();
        return Rgb(r, g, b);
    }

    public VncCursor? Cursor(RfbWire src, int x, int y, int w, int h)
    {
        RfbWire.Require(w is >= 0 and <= 256 && h is >= 0 and <= 256);
        if (w == 0 || h == 0) return null;
        RfbWire.Require(x >= 0 && x < w && y >= 0 && y < h);
        var pixels = new int[w * h];
        for (int i = 0; i < pixels.Length; ++i)
            pixels[i] = Bgr(src, true);
        int stride = (w + 7) / 8;
        for (int row = 0; row < h; ++row)
        {
            src.Stream.ReadExactly(_scan.AsSpan(0, stride));
            for (int col = 0; col < w; ++col)
                if ((_scan[col / 8] & (0x80 >> (col % 8))) == 0)
                    pixels[row * w + col] = 0;
        }
        return new VncCursor(w, h, x, y, pixels);
    }

    private void Fill(int x, int y, int w, int h, int color)
    {
        var pixels = frame.Pixels;
        for (int row = y; row < y + h; ++row)
            pixels.Slice(row * frame.Width + x, w).Fill(color);
    }

    public void Decode(RfbWire src, int x, int y, int w, int h, int encoding)
    {
        CheckRect(x, y, w, h);
        switch (encoding)
        {
            case 0:
                Raw(src, x, y, w, h);
                break;
            case 1:
            {
                int sx = src.U16(), sy = src.U16();
                CheckRect(sx, sy, w, h);
                var pixels = frame.Pixels;
                for (int r = 0; r < h; r++)
                {
                    var i = sy < y ? h - r - 1 : r;
                    pixels.Slice((sy + i) * frame.Width + sx, w).CopyTo(pixels.Slice((y + i) * frame.Width + x, w));
                }
                break;
            }
            case 5:
                Hextile(src, x, y, w, h);
                break;
            case 6:
                Raw(_streams[4].Begin(src, src.I32()), x, y, w, h);
                _streams[4].Finish();
                break;
            case 16:
                Zrle(_streams[5].Begin(src, src.I32()), x, y, w, h);
                _streams[5].Finish();
                break;
            case 7:
            case -260:
                Tight(src, x, y, w, h);
                break;
            default:
                throw new InvalidDataException($"不支持的 RFB 编码 ({encoding})。");
        }
    }

    private void Raw(RfbWire src, int x, int y, int w, int h, bool compact = false)
    {
        var pixels = frame.Pixels;
        for (int row = y; row < y + h; ++row)
        {
            var dest = pixels.Slice(row * frame.Width + x, w);
            if (compact)
            {
                src.Stream.ReadExactly(_scan.AsSpan(0, w * 3));
                for (int i = 0, p = 0; i < w; ++i, p += 3)
                    dest[i] = Rgb(_scan[p + 2], _scan[p + 1], _scan[p]);
            }
            else
            {
                src.Stream.ReadExactly(MemoryMarshal.AsBytes(dest));
                for (int i = 0; i < w; ++i)
                    dest[i] |= Alpha;
            }
        }
    }

    private void Hextile(RfbWire src, int x, int y, int w, int h)
    {
        int? bg = null, fg = null;
        for (int ty = y; ty < y + h; ty += 16)
        for (int tx = x; tx < x + w; tx += 16)
        {
            int tw = Math.Min(16, x + w - tx), th = Math.Min(16, y + h - ty);
            var mask = src.Byte();
            if ((mask & 1) != 0)
            {
                Raw(src, tx, ty, tw, th);
                continue;
            }
            RfbWire.Require(mask < 32);
            if ((mask & 2) != 0) bg = Bgr(src, true);
            if ((mask & 4) != 0) fg = Bgr(src, true);
            Fill(tx, ty, tw, th, bg ?? throw new InvalidDataException());
            if ((mask & 8) == 0) continue;
            for (int n = src.Byte(); n > 0; --n)
            {
                int color = (mask & 16) != 0 ? Bgr(src, true) : fg ?? throw new InvalidDataException();
                int xy = src.Byte(), wh = src.Byte();
                int dx = xy >> 4, dy = xy & 15, sw = (wh >> 4) + 1, sh = (wh & 15) + 1;
                RfbWire.Require(dx + sw <= tw && dy + sh <= th);
                Fill(tx + dx, ty + dy, sw, sh, color);
            }
        }
    }

    private void Indexed(RfbWire src, int x, int y, int w, int h, int colors, int bits)
    {
        var pixels = frame.Pixels;
        for (int row = y; row < y + h; ++row)
        {
            int value = 0, offset = row * frame.Width + x;
            for (int i = 0; i < w; ++i)
            {
                var shift = i * bits % 8;
                if (shift == 0) value = src.Byte();
                var index = (value >> (8 - shift - bits)) & ((1 << bits) - 1);
                RfbWire.Require(index < colors);
                pixels[offset++] = _palette[index];
            }
        }
    }

    private void Zrle(RfbWire src, int x, int y, int w, int h)
    {
        var pixels = frame.Pixels;
        for (int ty = y; ty < y + h; ty += 64)
        for (int tx = x; tx < x + w; tx += 64)
        {
            int tw = Math.Min(64, x + w - tx), th = Math.Min(64, y + h - ty);
            int mode = src.Byte(), n = mode & 127;
            RfbWire.Require(mode is <= 16 or 128 or >= 130);
            for (int i = 0; i < n; ++i)
                _palette[i] = Bgr(src);

            if (mode == 0) Raw(src, tx, ty, tw, th, true);
            else if (mode == 1) Fill(tx, ty, tw, th, _palette[0]);
            else if (mode <= 16) Indexed(src, tx, ty, tw, th, n, n == 2 ? 1 : n <= 4 ? 2 : 4);
            else
            {
                int pos = 0;
                while (pos < tw * th)
                {
                    var code = n == 0 ? 128 : src.Byte();
                    RfbWire.Require(n == 0 || (code & 127) < n);
                    var color = n == 0 ? Bgr(src) : _palette[code & 127];
                    int length = 1, b;
                    if (code >= 128)
                    {
                        do
                        {
                            b = src.Byte();
                            length += b;
                            RfbWire.Require(length <= tw * th - pos);
                        } while (b == 255);
                    }
                    for (int i = 0; i < length; ++i, ++pos)
                        pixels[(ty + pos / tw) * frame.Width + tx + pos % tw] = color;
                }
            }
        }
    }

    private static int CompactLength(RfbWire src)
    {
        int a = src.Byte();
        if (a < 128) return a;
        int b = src.Byte();
        return (a & 127) | ((b & 127) << 7) | (b >= 128 ? src.Byte() << 14 : 0);
    }

    private static int Channel(int sample, int left, int up, int corner, int shift)
    {
        int Part(int c) => (c >> shift) & 255;
        return (Part(sample) + Math.Clamp(Part(left) + Part(up) - Part(corner), 0, 255)) & 255;
    }

    private void Tight(RfbWire src, int x, int y, int w, int h)
    {
        int control = src.Byte(), kind = control >> 4;
        for (var i = 0; i < 4; i++)
            if ((control & (1 << i)) != 0) _streams[i].Reset();

        if (kind == 8)
        {
            Fill(x, y, w, h, TightColor(src));
            return;
        }
        if (kind is 9 or 10)
        {
            var rawImg = src.Bytes(CompactLength(src), 4_194_303);
            if (imageDecoder == null)
                throw new InvalidDataException("当前上下文未配置 Tight JPEG/PNG 解码器。");
            var dest = frame.Pixels[(y * frame.Width + x)..];
            imageDecoder(rawImg, kind == 10, w, h, dest, frame.Width);
            return;
        }

        RfbWire.Require(kind <= 7);
        int filter = (kind & 4) != 0 ? src.Byte() : 0;
        RfbWire.Require(filter <= 2);
        int colors = filter == 1 ? src.Byte() + 1 : 0;
        for (int i = 0; i < colors; ++i)
            _palette[i] = TightColor(src);

        int bits = colors == 0 ? 24 : colors <= 2 ? 1 : 8;
        int bytes = h * ((w * bits + 7) / 8);
        var stream = _streams[kind & 3];
        var data = bytes < 12 ? src : stream.Begin(src, CompactLength(src));
        if (colors > 0)
        {
            Indexed(data, x, y, w, h, colors, bits);
        }
        else
        {
            var pixels = frame.Pixels;
            for (int r = 0; r < h; ++r)
            {
                data.Stream.ReadExactly(_scan.AsSpan(0, 3 * w));
                int i = (y + r) * frame.Width + x;
                for (int c = 0, p = 0; c < w; ++c, p += 3, ++i)
                {
                    int sample = Rgb(_scan[p], _scan[p + 1], _scan[p + 2]);
                    if (filter == 0)
                    {
                        pixels[i] = sample;
                    }
                    else
                    {
                        int left = c > 0 ? pixels[i - 1] : 0, up = r > 0 ? pixels[i - frame.Width] : 0;
                        int corner = c > 0 && r > 0 ? pixels[i - frame.Width - 1] : 0;
                        pixels[i] = Rgb(
                            Channel(sample, left, up, corner, 16),
                            Channel(sample, left, up, corner, 8),
                            Channel(sample, left, up, corner, 0));
                    }
                }
            }
        }
        if (bytes >= 12) stream.Finish();
    }
}

public sealed record VncStats(
    string Security,
    string Encoding,
    int Width,
    int Height,
    int Fps,
    long? Rtt,
    string Preset,
    VncTier Tier,
    VncResize Resize,
    bool HasFrame)
{
    public string Quality => (Preset == "auto" ? "自动 · " : string.Empty) +
        (Tier switch { VncTier.High => "高清", VncTier.Low => "省流", _ => "均衡" });

    public override string ToString() =>
        $"{Security} · {Width}×{Height} · {Fps} FPS · RTT {(Rtt is long r ? r + " ms" : "—")} · {Encoding} · {Quality}";
}

public sealed class VncRecovery
{
    public sealed record Retry(int Attempt, int Seconds);
    private static readonly int[] Delays = [1, 2, 4, 8, 12];
    private int _attempts;
    private bool _established;

    public void Reset() { _attempts = 0; _established = false; }
    public void Delivered() { _attempts = 0; _established = true; }

    public Retry? Next(Exception failure, bool cancelled = false)
    {
        if (cancelled || !_established || _attempts == Delays.Length || !Transient(failure))
        {
            Reset();
            return null;
        }
        return new Retry(_attempts + 1, Delays[_attempts++]);
    }

    private static bool Transient(Exception failure)
    {
        if (failure is not (IOException or SocketException or TimeoutException or SshConnectionException))
            return false;
        for (Exception? error = failure; error != null; error = error.InnerException)
        {
            if (error is VncLoginRequired or AuthenticationException or CryptographicException or InvalidDataException
                or SshFingerprintRequired or SshHostTrustException or SshAuthenticationException or SshLoginFailed
                or OperationCanceledException or ObjectDisposedException or FileNotFoundException or DirectoryNotFoundException)
            {
                return false;
            }
        }
        return true;
    }
}

public sealed class VncClient : IDisposable
{
    private readonly VncProfile _profile;
    private readonly IRfbSurface _frame;
    private readonly RfbSecurity _security;
    private readonly RfbClipboard _clipboard;
    private readonly Action<VncStats> _onFrame;
    private readonly Action<VncCursor?>? _onCursor;
    private readonly TightCompressedImageDecoder? _imageDecoder;
    private readonly Func<long> _clock;
    private readonly VncDisplay _display;
    private readonly VncQuality _quality;
    private readonly TcpClient _socket = new();
    private readonly object _writeLock = new();

    private RfbWire? _output;
    private RfbWire _src = null!;
    private volatile bool _closed, _viewOnly, _clipboardSync;
    private bool _continuous, _triedContinuous, _fence;
    private long? _lastPing;
    private bool _awaitingPong, _pixelsUpdated;
    private long? _rtt;
    private string _encoding = "—";

    public bool DeliveredFrame { get; private set; }

    public VncClient(
        VncProfile profile,
        VncLogin login,
        IVncCertificateVerifier verifier,
        IRfbSurface frame,
        Action<VncStats> onFrame,
        Action<string> onClipboard,
        Action<VncCursor?>? onCursor = null,
        TightCompressedImageDecoder? imageDecoder = null,
        Func<long>? clock = null)
    {
        _profile = profile;
        _frame = frame;
        _onFrame = onFrame;
        _onCursor = onCursor;
        _imageDecoder = imageDecoder;
        _clock = clock ?? (() => Environment.TickCount64);
        _quality = new VncQuality(profile.QualityPreset);
        _display = new VncDisplay(profile.TargetOs);
        _security = new RfbSecurity(profile, login, verifier);
        _viewOnly = profile.ViewOnly;
        _clipboardSync = profile.ClipboardSync;
        _clipboard = new RfbClipboard((flags, data) => Send(w =>
        {
            w.Put(6); w.Put(0); w.Put16(0);
            w.Put32(flags == 0 ? data.Length : -(4 + data.Length));
            if (flags != 0) w.Put32(flags);
            w.Stream.Write(data);
        }), onClipboard);
    }

    public bool ViewOnly
    {
        get => _viewOnly;
        set
        {
            _viewOnly = value;
            if (!value) return;
            lock (_writeLock) _display.Viewport(0, 0, false);
            _clipboard.Clear();
        }
    }

    public bool ClipboardSync
    {
        get => _clipboardSync;
        set
        {
            _clipboardSync = value;
            if (!value) _clipboard.Clear();
        }
    }

    public void Dispose()
    {
        _closed = true;
        _socket.Dispose();
    }

    public void Run(string host, int port, CancellationToken ct)
    {
        using var cancel = ct.Register(Dispose);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        try
        {
            _socket.ConnectAsync(host, port, timeout.Token).AsTask().GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && timeout.IsCancellationRequested)
        {
            throw new TimeoutException("VNC 连接超时。");
        }
        _socket.NoDelay = true;
        _socket.ReceiveTimeout = 20_000;
        _socket.SendTimeout = 15_000;
        _socket.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);

        using var transport = _security.Negotiate(_socket.GetStream());
        using var input = new BufferedStream(transport, 65536);
        _src = new RfbWire(input);
        int width = _src.U16(), height = _src.U16();
        _src.Bytes(16);
        _src.Bytes(_src.I32());
        RfbDecoder.CheckSize(width, height);
        _frame.Resize(width, height);
        _socket.ReceiveTimeout = 0;

        lock (_writeLock)
        {
            _output = new RfbWire(new BufferedStream(transport, 16384));
            Setup();
            Request(false);
        }

        using var decoder = new RfbDecoder(_frame, _imageDecoder);
        Loop(decoder);
    }

    private void Send(Action<RfbWire> action)
    {
        lock (_writeLock)
        {
            if (_closed || _output == null) return;
            action(_output);
            _output.Stream.Flush();
        }
    }

    private void Setup() => Send(w =>
    {
        w.Put32(0);
        w.Stream.Write([32, 24, 0, 1, 0, 255, 0, 255, 0, 255, 16, 8, 0, 0, 0, 0]);
        Encodings(w);
    });

    private void Encodings(RfbWire w)
    {
        var (quality, level) = _quality.Hints;
        int[] encodings = _imageDecoder != null
            ? [1, 7, 16, 6, 5, 0, -260, -308, -223, -224, -239, -312, -313, quality - 32, level - 256, unchecked((int)0xc0a1e5ce)]
            : [1, 16, 6, 5, 0, -308, -223, -224, -239, -312, -313, level - 256, unchecked((int)0xc0a1e5ce)];
        w.Put(2);
        w.Put(0);
        w.Put16(encodings.Length);
        foreach (var e in encodings)
            w.Put32(e);
    }

    public void SetQualityPreset(string preset)
    {
        lock (_writeLock)
            if (_quality.Select(preset, _clock()))
                Send(Encodings);
    }

    public void SetViewport(int width, int height, bool enabled)
    {
        lock (_writeLock)
        {
            _display.Viewport(width, height, enabled && !ViewOnly);
            ResizeIfNeeded();
        }
    }

    private void ResizeIfNeeded()
    {
        if (!ViewOnly)
            Send(w => _display.SendIfNeeded(w, _frame.Width, _frame.Height));
    }

    private void Request(bool incremental, bool enable = false) => Send(w =>
    {
        w.Put(enable ? 150 : 3);
        w.Put(enable || incremental ? 1 : 0);
        w.Put32(0);
        w.Put16(_frame.Width);
        w.Put16(_frame.Height);
    });

    private void Loop(RfbDecoder decoder)
    {
        long start = _clock();
        int frames = 0, fps = 0;
        while (!_closed)
        {
            switch (_src.Byte())
            {
                case 0:
                    var resized = Update(decoder);
                    if (!_continuous || resized) Request(!resized);
                    if (resized && _continuous) Request(false, true);
                    var now = _clock();
                    if (_fence && (_lastPing == null || now - _lastPing >= (_awaitingPong ? 8000 : 2000)))
                    {
                        _lastPing = now;
                        _awaitingPong = true;
                        var ping = new byte[8];
                        BinaryPrimitives.WriteInt64BigEndian(ping, now);
                        SendFence(int.MinValue, ping);
                    }
                    if (_pixelsUpdated)
                    {
                        DeliveredFrame = true;
                        ++frames;
                    }
                    VncStats stats;
                    lock (_writeLock)
                    {
                        if (now - start >= 1000)
                        {
                            fps = (int)(frames * 1000L / (now - start));
                            if (frames > 0 && _quality.Observe(now, fps, _rtt))
                                Send(Encodings);
                            frames = 0;
                            start = now;
                        }
                        stats = new VncStats(
                            _security.Name,
                            _encoding,
                            _frame.Width,
                            _frame.Height,
                            fps,
                            _rtt,
                            _quality.Preset,
                            _quality.Tier,
                            _display.Resize,
                            DeliveredFrame);
                    }
                    _onFrame(stats);
                    break;

                case 1:
                    _src.Bytes(3);
                    _src.Bytes(_src.U16() * 6);
                    break;

                case 2:
                    break;

                case 3:
                    _src.Bytes(3);
                    int size = _src.I32();
                    RfbWire.Require(size != int.MinValue);
                    _clipboard.Read(_src.Bytes(Math.Abs(size), RfbClipboard.Limit + 8192), size < 0, ClipboardSync, !ViewOnly);
                    break;

                case 150:
                    if (!_triedContinuous) { _triedContinuous = _continuous = true; Request(false, true); }
                    else if (_continuous) { _continuous = false; Request(true); }
                    break;

                case 248:
                    _src.Bytes(3);
                    int flags = _src.I32();
                    var data = _src.Bytes(_src.Byte(), 64);
                    _fence = true;
                    if (flags < 0)
                        SendFence(flags & 3, data);
                    else if (_awaitingPong && data.Length == 8 && BinaryPrimitives.ReadInt64BigEndian(data) == _lastPing)
                    {
                        _rtt = Math.Max(0, _clock() - _lastPing.GetValueOrDefault());
                        _awaitingPong = false;
                    }
                    break;

                default:
                    throw new InvalidDataException("服务器发送了未知的 RFB 消息。");
            }
        }
    }

    private void SendFence(int flags, byte[] data) => Send(w =>
    {
        w.Put(248); w.Put(0); w.Put16(0); w.Put32(flags); w.Put(data.Length); w.Stream.Write(data);
    });

    private bool Update(RfbDecoder decoder)
    {
        _src.Byte();
        int count = _src.U16();
        bool resized = false, complete = false, locked = false;
        bool layoutChanged = false, cursorChanged = false;
        VncCursor? cursor = null;
        _pixelsUpdated = false;
        long volume = 0;
        try
        {
            for (int n = 0; n < count; n++)
            {
                int x = _src.U16(), y = _src.U16(), w = _src.U16(), h = _src.U16(), encoding = _src.I32();
                if (encoding == -224) break;
                if (encoding is -223 or -308)
                {
                    if (encoding == -308)
                    {
                        var screens = VncDisplay.ReadScreens(_src);
                        lock (_writeLock) _display.Announce(x, y, screens);
                        layoutChanged = true;
                        if (x == 1 && y != 0) continue;
                    }
                    if (w != _frame.Width || h != _frame.Height)
                    {
                        RfbDecoder.CheckSize(w, h);
                        RfbWire.Require((volume += (long)w * h) <= 67_108_864);
                        if (locked) { locked = false; _frame.End(false); }
                        _frame.Resize(w, h);
                        resized = true;
                    }
                    continue;
                }
                RfbWire.Require((volume += (long)w * h) <= 67_108_864);
                if (encoding == -239)
                {
                    cursor = decoder.Cursor(_src, x, y, w, h);
                    cursorChanged = true;
                    continue;
                }
                if (!locked) { _frame.Begin(); locked = true; }
                decoder.Decode(_src, x, y, w, h, encoding);
                _pixelsUpdated = true;
                _frame.Changed(x, y, w, h);
                _encoding = encoding switch { 0 => "Raw", 1 => "CopyRect", 5 => "Hextile", 6 => "Zlib", 16 => "ZRLE", _ => "Tight" };
            }
            complete = true;
        }
        finally
        {
            if (locked) _frame.End(complete);
        }
        if (layoutChanged) lock (_writeLock) ResizeIfNeeded();
        if (cursorChanged) _onCursor?.Invoke(cursor);
        return resized;
    }

    private static void KeyEvent(RfbWire w, int symbol, bool down)
    {
        w.Put(4); w.Put(down ? 1 : 0); w.Put16(0); w.Put32(symbol);
    }

    public void Key(int symbol, bool down)
    {
        if (!ViewOnly) Send(w => KeyEvent(w, symbol, down));
    }

    public void Chord(params int[] symbols)
    {
        if (!ViewOnly)
        {
            Send(w =>
            {
                foreach (int key in symbols) KeyEvent(w, key, true);
                for (int i = symbols.Length - 1; i >= 0; --i) KeyEvent(w, symbols[i], false);
            });
        }
    }

    public void SendCtrlAltDel() => Chord(VncKeys.Ctrl, VncKeys.Alt, VncKeys.Delete);

    public void Text(string text)
    {
        if (!ViewOnly)
        {
            Send(w =>
            {
                foreach (var c in text.EnumerateRunes())
                {
                    var sym = VncKeys.Symbol(c.Value);
                    KeyEvent(w, sym, true);
                    KeyEvent(w, sym, false);
                }
            });
        }
    }

    public void Pointer(int x, int y, int mask)
    {
        if (!ViewOnly)
        {
            Send(w =>
            {
                w.Put(5);
                w.Put(mask);
                w.Put16(Math.Clamp(x, 0, Math.Max(0, _frame.Width - 1)));
                w.Put16(Math.Clamp(y, 0, Math.Max(0, _frame.Height - 1)));
            });
        }
    }

    public bool SendClipboard(string text) => !ViewOnly && !_closed && _clipboard.Offer(text);
}

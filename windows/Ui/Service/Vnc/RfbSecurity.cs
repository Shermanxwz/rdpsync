// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.IO;
using System.Linq;
using System.Net.Security;
using System.Numerics;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using static _1RM.Service.Vnc.RfbWire;

namespace _1RM.Service.Vnc;

internal sealed class VncLogin(string username, string? password)
{
    internal string Username { get; } = username;
    internal string? Password { get; } = password;
}

internal sealed class VncLoginRequired(bool usernameRequired) : IOException("需要 VNC 登录凭据。")
{
    internal bool UsernameRequired { get; } = usernameRequired;
}

internal interface IVncCertificateVerifier
{
    bool Pinned { get; }
    void Verify(string fingerprint);
}

internal sealed class RfbSecurity(VncProfile profile, VncLogin login, IVncCertificateVerifier verifier)
{
    internal string Name { get; private set; } = "";

    internal Stream Negotiate(Stream stream)
    {
        var wire = new RfbWire(stream);
        var minor = Encoding.ASCII.GetString(wire.Bytes(12)) switch
        {
            "RFB 003.003\n" => 3, "RFB 003.007\n" => 7,
            "RFB 003.008\n" or "RFB 003.889\n" => 8,
            _ => throw new InvalidDataException("服务器不支持 RFB 3.3 / 3.7 / 3.8。")
        };
        stream.Write(Encoding.ASCII.GetBytes($"RFB 003.00{minor}\n"));
        int type;
        if (minor == 3) type = wire.I32();
        else
        {
            var offered = wire.Bytes(wire.Byte());
            if (offered.Length == 0 && minor == 8) throw Rejected(wire, "服务器拒绝连接。");
            byte[] order = login.Username.Length == 0 && offered.Contains((byte)2) ? [19, 2, 30, 1] : [19, 30, 2, 1];
            type = order.FirstOrDefault(b => offered.Contains(b));
        }
        if (type != 19 && verifier.Pinned) throw new AuthenticationException("此设备已固定 TLS 证书，拒绝降级连接。");
        if (minor != 3 && type != 0) wire.Put(type);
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

    // RFC 6143 §7.1.2–3. A missing diagnostic must never hide the original rejection.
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
        catch (IOException) { return new AuthenticationException(message); }

        // Never show raw peer text or echoed login fields in the disconnect notice.
        static string Clean(string value) => Regex.Replace(value, @"[\p{Cc}\p{Cf}\p{Z}]+", " ").Trim();
        var safe = Clean(text);
        var credentials = new[] { login.Password ?? "", login.Username, profile.Username }
            .Select(Clean).Where(value => value.Length > 0).OrderByDescending(value => value.Length);
        foreach (var value in credentials) safe = safe.Replace(value, "…", StringComparison.OrdinalIgnoreCase);
        if (safe.Length > 200) safe = safe[..(char.IsHighSurrogate(safe[199]) ? 199 : 200)].TrimEnd();
        return new AuthenticationException(safe.Length == 0 ? message : $"{message}\n服务器消息 · {safe}");
    }

    private string Password(bool user) =>
        login.Password == null || user && login.Username.Length == 0 ? throw new VncLoginRequired(user) : login.Password;

    private void Classic(RfbWire wire)
    {
        var secret = Encoding.UTF8.GetBytes(Password(false));
        var key = new byte[8];
        try
        {
            for (int i = 0; i < Math.Min(8, secret.Length); ++i)
            {
                var b = secret[i];
                for (int j = 0; j < 8; ++j) key[i] |= (byte)(((b >> j) & 1) << (7 - j));
            }
            using var des = DES.Create();
            des.Key = key;
            wire.Stream.Write(des.EncryptEcb(wire.Bytes(16), PaddingMode.None));
        }
        finally { CryptographicOperations.ZeroMemory(secret); CryptographicOperations.ZeroMemory(key); }
    }

    private void Apple(RfbWire wire)
    {
        var secret = Password(true);
        var generator = wire.U16();
        var size = wire.U16();
        Require(size is >= 32 and <= 512);
        BigInteger Number() => new(wire.Bytes(size), isUnsigned: true, isBigEndian: true);
        var prime = Number();
        var server = Number();
        Require(prime.GetBitLength() >= 256 && !prime.IsEven && generator > 1 && generator < prime - 1 && server > 1 && server < prime - 1);
        var random = RandomNumberGenerator.GetBytes(32);
        random[0] |= 128;
        var exponent = new BigInteger(random, isUnsigned: true, isBigEndian: true);
        CryptographicOperations.ZeroMemory(random);
        byte[] Fixed(BigInteger number)
        {
            var bytes = new byte[size];
            Require(number.TryWriteBytes(bytes.AsSpan(size - number.GetByteCount(true)), out _, true, true));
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
        Require(wire.Byte() == 0 && wire.Byte() == 2);
        wire.Put16(2);
        Require(wire.Byte() == 0);
        var offered = Enumerable.Range(0, wire.Byte()).Select(_ => wire.I32()).ToArray();
        // Prefer X509 and use the configured username to choose between Plain and VNC.
        // Subtype 256 is unencrypted and must never be selected.
        int[] order = login.Username.Length == 0 ? [261, 262, 260, 258, 259, 257] : [262, 261, 260, 259, 258, 257];
        var subtype = order.FirstOrDefault(id => offered.Contains(id));
        if (subtype == 0) throw new AuthenticationException("没有支持的 VeNCrypt TLS 类型。");
        wire.Put32(subtype);
        Require(wire.Byte() == 1);
        // Require proof of possession and pin the negotiated leaf before any application data.
        var tls = new SslStream(wire.Stream, false, (_, leaf, _, _) => leaf != null);
        try
        {
            tls.AuthenticateAsClient(new SslClientAuthenticationOptions
            {
                TargetHost = profile.Host, EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                AllowRenegotiation = false
            });
            var leaf = tls.RemoteCertificate ?? throw new AuthenticationException();
            verifier.Verify(Convert.ToHexString(SHA256.HashData(leaf.GetRawCertData())));
            Name = $"VeNCrypt {subtype} / {tls.SslProtocol}";
            var inner = new RfbWire(tls);
            switch (subtype)
            {
                case 257 or 260: break;
                case 258 or 261: Classic(inner); break;
                case 259 or 262:
                    var secret = Encoding.UTF8.GetBytes(Password(true));
                    var user = Encoding.UTF8.GetBytes(login.Username);
                    try
                    {
                        Require(secret.Length <= 4096 && user.Length <= 512);
                        inner.Put32(user.Length);
                        inner.Put32(secret.Length);
                        tls.Write(user);
                        tls.Write(secret);
                    }
                    finally { CryptographicOperations.ZeroMemory(secret); }
                    break;
            }
            return inner;
        }
        catch { tls.Dispose(); throw; }
    }
}

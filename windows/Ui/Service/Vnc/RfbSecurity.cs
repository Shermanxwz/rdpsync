// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.IO;
using System.Linq;
using System.Net.Security;
using System.Numerics;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using static _1RM.Service.Vnc.RfbWire;

namespace _1RM.Service.Vnc;

internal sealed class VncLogin(string username, string? password, bool alternateIds = false)
{
    internal string Username { get; } = username;
    internal string? Password { get; } = password;
    internal bool AlternateIds { get; } = alternateIds;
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
        if ((type != 1 || minor == 8) && wire.I32() != 0) throw new AuthenticationException("VNC 认证失败，请核对登录信息。");
        wire.Put(1);
        return wire.Stream;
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
        Require(wire.Byte() == 0 && wire.Byte() >= 2);
        wire.Put16(2);
        Require(wire.Byte() == 0);
        var offered = Enumerable.Range(0, wire.Byte()).Select(_ => wire.I32()).ToArray();
        // Each group is Plain, VNC, None. Standard 256 (unencrypted Plain) is never negotiated.
        int[] ids = login.AlternateIds ? [260, 259, 258, 261, 257, 256] : [262, 261, 260, 259, 258, 257];
        int[] order = login.Username.Length == 0 ? [1, 0, 2, 4, 3, 5] : [0, 1, 2, 3, 4, 5];
        var index = order.FirstOrDefault(i => offered.Contains(ids[i]), -1);
        if (index < 0) throw new AuthenticationException("没有支持的 VeNCrypt TLS 类型。");
        wire.Put32(ids[index]);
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
            Name = $"VeNCrypt {ids[index]} / {tls.SslProtocol}";
            var inner = new RfbWire(tls);
            switch (index % 3)
            {
                case 0:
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
                case 1: Classic(inner); break;
            }
            return inner;
        }
        catch { tls.Dispose(); throw; }
    }
}

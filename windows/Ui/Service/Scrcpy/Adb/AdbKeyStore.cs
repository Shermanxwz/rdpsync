// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Buffers.Binary;
using System.IO;
using System.Numerics;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace _1RM.Service.Scrcpy.Adb;

/// <summary>
/// Local-only per-device ADB RSA-2048 keypair implementing AOSP's 524-byte little-endian
/// <c>RSAPublicKey</c> wire encoding and PKCS#1 v1.5 SHA-1 DigestInfo token signing.
/// Never uploaded to WebDAV or exported.
/// </summary>
public sealed class AdbKeyPair : IDisposable
{
    public const string DefaultIdentity = "user@rdpsync";
    public const int AospRsaKeyBytes = 524;
    private const int KeyLengthWords = 64; // 2048 / 32

    private readonly RSA _rsa;
    public string Identity { get; }

    public AdbKeyPair(RSA rsa, string identity = DefaultIdentity)
    {
        _rsa = rsa ?? throw new ArgumentNullException(nameof(rsa));
        if (_rsa.KeySize != 2048)
            throw new ArgumentException($"ADB requires an RSA-2048 key, got {_rsa.KeySize} bits.", nameof(rsa));
        Identity = string.IsNullOrWhiteSpace(identity) ? DefaultIdentity : identity;
    }

    public static AdbKeyPair Generate(string identity = DefaultIdentity) =>
        new(RSA.Create(2048), identity);

    public byte[] ExportPkcs8PrivateKey() => _rsa.ExportPkcs8PrivateKey();

    public static AdbKeyPair FromPkcs8PrivateKey(ReadOnlySpan<byte> pkcs8, string identity = DefaultIdentity)
    {
        var rsa = RSA.Create();
        try
        {
            rsa.ImportPkcs8PrivateKey(pkcs8, out _);
            return new AdbKeyPair(rsa, identity);
        }
        catch
        {
            rsa.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Encodes the RSA-2048 public key into AOSP's 524-byte little-endian <c>RSAPublicKey</c> wire structure,
    /// Base64-encodes it, and appends <c>" &lt;identity&gt;\0"</c>.
    /// </summary>
    public byte[] AdbPublicKeyPayload()
    {
        var binary = EncodeAospPublicKey(_rsa.ExportParameters(includePrivateParameters: false));
        var b64 = Convert.ToBase64String(binary);
        return Encoding.UTF8.GetBytes($"{b64} {Identity}\0");
    }

    /// <summary>
    /// Signs a 20-byte ADB <c>AUTH_TOKEN</c> using PKCS#1 v1.5 SHA-1 DigestInfo over the raw token
    /// (matching AOSP <c>RSA_sign(NID_sha1, token, 20, ...)</c> without re-hashing).
    /// </summary>
    public byte[] SignAuthToken(byte[] token)
    {
        if (token is null) throw new ArgumentNullException(nameof(token));
        if (token.Length != 20)
            throw new ArgumentException($"ADB AUTH token must be 20 bytes, got {token.Length}.", nameof(token));
        return _rsa.SignHash(token, HashAlgorithmName.SHA1, RSASignaturePadding.Pkcs1);
    }

    public bool VerifyAuthTokenSignature(byte[] token, byte[] signature)
    {
        if (token is null || token.Length != 20 || signature is null) return false;
        return _rsa.VerifyHash(token, signature, HashAlgorithmName.SHA1, RSASignaturePadding.Pkcs1);
    }

    /// <summary>
    /// Encodes an RSA-2048 public key into AOSP's 524-byte little-endian <c>RSAPublicKey</c> struct:
    /// <list type="bullet">
    /// <item><c>uint32 len</c> (64)</item>
    /// <item><c>uint32 n0inv</c> (<c>-n^-1 mod 2^32</c>)</item>
    /// <item><c>uint32 n[64]</c></item>
    /// <item><c>uint32 rr[64]</c> (<c>2^4096 mod n</c>)</item>
    /// <item><c>uint32 exponent</c></item>
    /// </list>
    /// </summary>
    public static byte[] EncodeAospPublicKey(RSAParameters parameters)
    {
        if (parameters.Modulus is null || parameters.Exponent is null)
            throw new ArgumentException("RSA public parameters must include Modulus and Exponent.");

        var modulus = new BigInteger(parameters.Modulus, isUnsigned: true, isBigEndian: true);
        if (modulus.GetBitLength() != 2048)
            throw new ArgumentException($"ADB requires RSA-2048 modulus, got {modulus.GetBitLength()} bits.");

        var exponent = new BigInteger(parameters.Exponent, isUnsigned: true, isBigEndian: true);
        var r32 = BigInteger.One << 32;
        var r = BigInteger.One << 2048;
        var rr = (r * r) % modulus;

        var n0 = (uint)(modulus % r32);
        var n0Inv = ModInverse2Pow32(n0);
        uint negN0Inv;
        unchecked { negN0Inv = (uint)(0UL - n0Inv); }

        var buf = new byte[AospRsaKeyBytes];
        var offset = 0;
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(offset, 4), KeyLengthWords);
        offset += 4;
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(offset, 4), negN0Inv);
        offset += 4;

        var nRem = modulus;
        for (var i = 0; i < KeyLengthWords; i++)
        {
            nRem = BigInteger.DivRem(nRem, r32, out var word);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(offset, 4), (uint)word);
            offset += 4;
        }

        var rrRem = rr;
        for (var i = 0; i < KeyLengthWords; i++)
        {
            rrRem = BigInteger.DivRem(rrRem, r32, out var word);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(offset, 4), (uint)word);
            offset += 4;
        }

        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(offset, 4), (uint)exponent);
        return buf;
    }

    private static uint ModInverse2Pow32(uint a)
    {
        // Newton-Raphson modular inverse mod 2^32 (valid for all odd a).
        unchecked
        {
            uint x = a;
            x *= 2u - a * x;
            x *= 2u - a * x;
            x *= 2u - a * x;
            x *= 2u - a * x;
            return x;
        }
    }

    public void Dispose() => _rsa.Dispose();
}

/// <summary>
/// Persists the local per-device ADB RSA-2048 keypair under <c>%APPDATA%\RdpSync\adb-keys\</c>
/// protected at rest with Windows DPAPI (<see cref="DataProtectionScope.CurrentUser"/>).
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class AdbKeyStore
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("RdpSync.Windows.Scrcpy.AdbRsaKey.v1");
    private readonly string _keyFilePath;
    private readonly object _gate = new();

    public AdbKeyStore(string? directory = null)
    {
        var dir = string.IsNullOrWhiteSpace(directory)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RdpSync", "adb-keys")
            : directory;
        _keyFilePath = Path.Combine(dir, "adbkey.dpapi");
    }

    public string KeyFilePath => _keyFilePath;

    public AdbKeyPair GetOrCreate(string identity = AdbKeyPair.DefaultIdentity)
    {
        lock (_gate)
        {
            if (File.Exists(_keyFilePath))
            {
                var cipher = File.ReadAllBytes(_keyFilePath);
                var pkcs8 = ProtectedData.Unprotect(cipher, Entropy, DataProtectionScope.CurrentUser);
                try
                {
                    return AdbKeyPair.FromPkcs8PrivateKey(pkcs8, identity);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(pkcs8);
                }
            }

            var created = AdbKeyPair.Generate(identity);
            var rawKey = created.ExportPkcs8PrivateKey();
            try
            {
                var protectedBytes = ProtectedData.Protect(rawKey, Entropy, DataProtectionScope.CurrentUser);
                var dir = Path.GetDirectoryName(_keyFilePath);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);
                var tmp = _keyFilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    File.WriteAllBytes(tmp, protectedBytes);
                    File.Move(tmp, _keyFilePath, overwrite: true);
                }
                finally
                {
                    try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                }
                return created;
            }
            catch
            {
                created.Dispose();
                throw;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(rawKey);
            }
        }
    }
}

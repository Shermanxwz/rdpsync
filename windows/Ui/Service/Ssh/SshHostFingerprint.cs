// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Security.Cryptography;

namespace _1RM.Service.Ssh;

internal static class SshHostFingerprint
{
    private const string Prefix = "SHA256:";
    internal static string Calculate(ReadOnlySpan<byte> wirePublicKey) =>
        Prefix + Convert.ToBase64String(SHA256.HashData(wirePublicKey)).TrimEnd('=');

    internal static bool TryDecode(string? expected, Span<byte> digest)
    {
        if (digest.Length != 32 || expected is null || expected.Length != Prefix.Length + 43 ||
            !expected.StartsWith(Prefix, StringComparison.Ordinal)) return false;
        var encoded = expected[Prefix.Length..];
        if (!Convert.TryFromBase64String(encoded + "=", digest, out int bytes) || bytes != 32) return false;
        return string.Equals(encoded, Convert.ToBase64String(digest).TrimEnd('='), StringComparison.Ordinal);
    }

    internal static bool Matches(string? expected, ReadOnlySpan<byte> wirePublicKey)
    {
        if (wirePublicKey.IsEmpty) return false;
        Span<byte> wanted = stackalloc byte[32];
        return TryDecode(expected, wanted) && CryptographicOperations.FixedTimeEquals(wanted, SHA256.HashData(wirePublicKey));
    }
}

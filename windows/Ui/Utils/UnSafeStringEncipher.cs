// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Security.Cryptography;
using System.Text;

namespace _1RM.Utils
{
    /// <summary>Local RdpSync profile secrets; unlike the legacy 1Remote cipher, these are bound to the Windows user.</summary>
    public static class UnSafeStringEncipher
    {
        private const string Prefix = "RDPSYNC-DPAPI:v1:";
        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("RdpSync.Windows.ProfileCredential.v1");

        public static string SimpleEncrypt(string txt)
        {
            ArgumentNullException.ThrowIfNull(txt);
            byte[] data = Encoding.UTF8.GetBytes(txt);
            try
            {
                return Prefix + Convert.ToBase64String(ProtectedData.Protect(data, Entropy, DataProtectionScope.CurrentUser));
            }
            finally
            {
                CryptographicOperations.ZeroMemory(data);
            }
        }

        public static string? SimpleDecrypt(string encrypted)
        {
            if (encrypted?.StartsWith(Prefix, StringComparison.Ordinal) != true)
                return null;

            try
            {
                var clear = ProtectedData.Unprotect(
                    Convert.FromBase64String(encrypted.Substring(Prefix.Length)), Entropy, DataProtectionScope.CurrentUser);
                try
                {
                    return Encoding.UTF8.GetString(clear);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(clear);
                }
            }
            catch (FormatException) { return null; }
            catch (CryptographicException) { return null; }
        }

        public static bool IsProtected(string? value) =>
            value?.StartsWith(Prefix, StringComparison.Ordinal) == true;

        public static string EncryptOnce(string value)
            => string.IsNullOrEmpty(value) || value.StartsWith(Prefix, StringComparison.Ordinal)
                ? value : SimpleEncrypt(value);

        // Imported plaintext is passed through; malformed local ciphertext is never treated as a password.
        public static string DecryptOrReturnOriginalString(string original)
            => original?.StartsWith(Prefix, StringComparison.Ordinal) == true
                ? SimpleDecrypt(original) ?? string.Empty : original ?? string.Empty;
    }
}

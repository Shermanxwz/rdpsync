using System;
using System.Security.Cryptography;
using System.Text;

namespace _1RM.Service.Sync
{
    /// <summary>
    /// Protects WebDAV credentials at rest using Windows DPAPI (CurrentUser scope)
    /// so plaintext passwords are never written to RdpSync.json.
    /// </summary>
    public static class DpapiSecretProtector
    {
        private const string Prefix = "DPAPI:v1:";
        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("RdpSync.Windows.WebDav.Credential.v1");

        public static string Protect(string? plainText)
        {
            if (string.IsNullOrEmpty(plainText))
                return string.Empty;

            var plainBytes = Encoding.UTF8.GetBytes(plainText);
            var cipherBytes = ProtectedData.Protect(plainBytes, Entropy, DataProtectionScope.CurrentUser);
            return Prefix + Convert.ToBase64String(cipherBytes);
        }

        public static string Unprotect(string? storedValue, out bool credentialUnavailable)
        {
            credentialUnavailable = false;
            if (string.IsNullOrEmpty(storedValue))
                return string.Empty;

            if (!storedValue.StartsWith(Prefix, StringComparison.Ordinal))
            {
                // Legacy or unprefixed value: treat as unavailable rather than trusting raw string
                credentialUnavailable = true;
                return string.Empty;
            }

            try
            {
                var b64 = storedValue.Substring(Prefix.Length);
                var cipherBytes = Convert.FromBase64String(b64);
                var plainBytes = ProtectedData.Unprotect(cipherBytes, Entropy, DataProtectionScope.CurrentUser);
                return Encoding.UTF8.GetString(plainBytes);
            }
            catch
            {
                credentialUnavailable = true;
                return string.Empty;
            }
        }
    }
}

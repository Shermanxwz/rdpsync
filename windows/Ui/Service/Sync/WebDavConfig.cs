using System;
using Newtonsoft.Json;

namespace _1RM.Service.Sync
{
    public class WebDavConfig
    {
        public string Url { get; set; } = string.Empty;
        public string UserName { get; set; } = string.Empty;
        public string EncryptedPassword { get; set; } = string.Empty;
        public bool IncludePasswords { get; set; } = false;
        public string LastSyncSummary { get; set; } = string.Empty;
        public DateTime? LastSyncTime { get; set; } = null;

        [JsonIgnore]
        public bool IsConfigured =>
            !string.IsNullOrWhiteSpace(Url)
            && !string.IsNullOrWhiteSpace(UserName)
            && !string.IsNullOrWhiteSpace(GetPlainPassword(out var unavailable))
            && !unavailable;

        public string GetPlainPassword(out bool credentialUnavailable)
        {
            return DpapiSecretProtector.Unprotect(EncryptedPassword, out credentialUnavailable);
        }

        public void SetPlainPassword(string? plainPassword)
        {
            EncryptedPassword = DpapiSecretProtector.Protect(plainPassword);
        }
    }
}

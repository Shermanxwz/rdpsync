// SPDX-License-Identifier: GPL-3.0-only
using System;
using Newtonsoft.Json;
using RdpSync.Linux.Core.Security;

namespace RdpSync.Linux.Core.Sync;

public sealed class WebDavConfig
{
    public string Url { get; set; } = string.Empty;
    public string UserName { get; set; } = string.Empty;
    public string EncryptedPassword { get; set; } = string.Empty;
    public bool IncludePasswords { get; set; } = false;
    public string LastSyncSummary { get; set; } = string.Empty;
    public DateTime? LastSyncTime { get; set; } = null;

    public bool IsConfigured(LinuxSecretProtector protector) =>
        !string.IsNullOrWhiteSpace(Url)
        && !string.IsNullOrWhiteSpace(UserName)
        && !string.IsNullOrWhiteSpace(GetPlainPassword(protector, out var unavailable))
        && !unavailable;

    public string GetPlainPassword(LinuxSecretProtector protector, out bool credentialUnavailable)
    {
        ArgumentNullException.ThrowIfNull(protector);
        return protector.UnprotectString(EncryptedPassword, out credentialUnavailable);
    }

    public void SetPlainPassword(LinuxSecretProtector protector, string? plainPassword)
    {
        ArgumentNullException.ThrowIfNull(protector);
        EncryptedPassword = protector.ProtectString(plainPassword);
    }
}

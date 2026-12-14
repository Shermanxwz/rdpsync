// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using _1RM.Service.Ssh;
using _1RM.Service.Sync;
using Newtonsoft.Json;

namespace _1RM.Service.Scrcpy;

public sealed record ResolvedSshTunnelCredential(
    string Host,
    int Port,
    string Username,
    ScrcpySshAuthMethod AuthMethod,
    string? Password,
    byte[]? PrivateKeyBytes,
    string? KeyPassphrase,
    bool FromLinkedSshProfile);

/// <summary>
/// DPAPI (<see cref="DataProtectionScope.CurrentUser"/>) local credential store for Scrcpy SSH tunnel secrets
/// (SSH password, private key PEM bytes, and key passphrase).
/// Private keys and passphrases are NEVER uploaded to WebDAV.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class ScrcpyDeviceCredentials
{
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);
    private static readonly byte[] PasswordEntropy = StrictUtf8.GetBytes("RdpSync.Windows.Scrcpy.SshPassword.v1");
    private static readonly byte[] KeyEntropy = StrictUtf8.GetBytes("RdpSync.Windows.Scrcpy.SshPrivateKey.v1");
    private static readonly byte[] PassphraseEntropy = StrictUtf8.GetBytes("RdpSync.Windows.Scrcpy.SshKeyPassphrase.v1");

    private readonly string _directory;
    private readonly object _gate = new();

    private sealed class StoredRecord
    {
        public string? PasswordB64 { get; set; }
        public string? PrivateKeyB64 { get; set; }
        public string? PassphraseB64 { get; set; }
    }

    public ScrcpyDeviceCredentials(string? baseDirectory = null)
    {
        _directory = string.IsNullOrWhiteSpace(baseDirectory)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RdpSync", "scrcpy-credentials")
            : Path.Combine(baseDirectory, "scrcpy-credentials");
    }

    public string? ReadSshPassword(string profileId)
    {
        lock (_gate)
        {
            var rec = ReadRecord(profileId);
            return UnprotectString(rec?.PasswordB64, PasswordEntropy);
        }
    }

    public void SaveSshPassword(string profileId, string? password)
    {
        ValidateId(profileId);
        lock (_gate)
        {
            var rec = ReadRecord(profileId) ?? new StoredRecord();
            rec.PasswordB64 = string.IsNullOrEmpty(password) ? null : ProtectString(password, PasswordEntropy);
            WriteOrDeleteRecord(profileId, rec);
        }
    }

    public (byte[]? PrivateKey, string? Passphrase) ReadSshPrivateKey(string profileId)
    {
        lock (_gate)
        {
            var rec = ReadRecord(profileId);
            if (rec == null) return (null, null);
            return (UnprotectBytes(rec.PrivateKeyB64, KeyEntropy), UnprotectString(rec.PassphraseB64, PassphraseEntropy));
        }
    }

    public void SaveSshPrivateKey(string profileId, byte[]? privateKeyBytes, string? passphrase)
    {
        ValidateId(profileId);
        lock (_gate)
        {
            var rec = ReadRecord(profileId) ?? new StoredRecord();
            rec.PrivateKeyB64 = privateKeyBytes is { Length: > 0 } ? ProtectBytes(privateKeyBytes, KeyEntropy) : null;
            rec.PassphraseB64 = string.IsNullOrEmpty(passphrase) ? null : ProtectString(passphrase, PassphraseEntropy);
            WriteOrDeleteRecord(profileId, rec);
        }
    }

    public void Delete(string profileId)
    {
        ValidateId(profileId);
        lock (_gate)
        {
            var path = PathFor(profileId);
            if (File.Exists(path)) File.Delete(path);
        }
    }

    public IReadOnlyDictionary<string, string> ReadAllSshPasswords(IEnumerable<ScrcpyProfile> profiles)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var profile in profiles)
        {
            if (profile.ConnectionMode != ScrcpyConnectionMode.SshTunnel) continue;
            if (!string.IsNullOrEmpty(profile.LinkedSshProfileId)) continue;
            var pw = ReadSshPassword(profile.Id);
            if (!string.IsNullOrEmpty(pw))
                result[profile.Id] = pw;
        }
        return result;
    }

    /// <summary>
    /// Resolves effective SSH tunnel endpoint and credentials for a Scrcpy profile.
    /// If <see cref="ScrcpyProfile.LinkedSshProfileId"/> is set, automatically looks up the linked
    /// <see cref="SshProfileWire"/> and its <see cref="SshDeviceCredentials"/> first.
    /// </summary>
    public ResolvedSshTunnelCredential ResolveTunnelCredential(
        ScrcpyProfile profile,
        Func<string, SshProfileWire?>? findLinkedSshProfile = null,
        Func<SshProfileWire, (string? Password, byte[]? KeyBytes, string? Passphrase)>? readLinkedSshSecret = null)
    {
        if (profile.ConnectionMode != ScrcpyConnectionMode.SshTunnel)
            throw new InvalidOperationException("Profile is not configured for SSH tunnel mode.");

        if (!string.IsNullOrEmpty(profile.LinkedSshProfileId) && findLinkedSshProfile != null)
        {
            var linked = findLinkedSshProfile(profile.LinkedSshProfileId)
                ?? throw new InvalidOperationException($"Linked SSH profile '{profile.LinkedSshProfileId}' was not found.");
            var secret = readLinkedSshSecret?.Invoke(linked) ?? (null, null, null);
            var authMethod = secret.KeyBytes is { Length: > 0 }
                ? ScrcpySshAuthMethod.PrivateKey
                : ScrcpySshAuthMethod.Password;
            return new ResolvedSshTunnelCredential(
                Host: linked.Host,
                Port: linked.Port,
                Username: linked.Username,
                AuthMethod: authMethod,
                Password: secret.Password,
                PrivateKeyBytes: secret.KeyBytes,
                KeyPassphrase: secret.Passphrase,
                FromLinkedSshProfile: true);
        }

        var password = ReadSshPassword(profile.Id);
        var (keyBytes, passphrase) = ReadSshPrivateKey(profile.Id);
        return new ResolvedSshTunnelCredential(
            Host: profile.SshHost,
            Port: profile.SshPort,
            Username: profile.SshUsername,
            AuthMethod: profile.SshAuthMethod,
            Password: password,
            PrivateKeyBytes: keyBytes,
            KeyPassphrase: passphrase,
            FromLinkedSshProfile: false);
    }

    private string PathFor(string profileId) => Path.Combine(_directory, $"{profileId}.json");

    private static void ValidateId(string profileId)
    {
        if (!Guid.TryParseExact(profileId, "D", out _))
            throw new ArgumentException($"Invalid profile id: {profileId}", nameof(profileId));
    }

    private StoredRecord? ReadRecord(string profileId)
    {
        ValidateId(profileId);
        var path = PathFor(profileId);
        if (!File.Exists(path)) return null;
        var json = File.ReadAllText(path, StrictUtf8);
        return JsonConvert.DeserializeObject<StoredRecord>(json);
    }

    private void WriteOrDeleteRecord(string profileId, StoredRecord rec)
    {
        var path = PathFor(profileId);
        if (rec.PasswordB64 == null && rec.PrivateKeyB64 == null && rec.PassphraseB64 == null)
        {
            if (File.Exists(path)) File.Delete(path);
            return;
        }
        Directory.CreateDirectory(_directory);
        var json = JsonConvert.SerializeObject(rec, Formatting.None);
        LocalScrcpyProfiles.AtomicWrite(path, json);
    }

    private static string ProtectString(string plain, byte[] entropy)
    {
        var bytes = StrictUtf8.GetBytes(plain);
        try { return ProtectBytes(bytes, entropy); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static string ProtectBytes(byte[] plain, byte[] entropy)
    {
        var cipher = ProtectedData.Protect(plain, entropy, DataProtectionScope.CurrentUser);
        return Convert.ToBase64String(cipher);
    }

    private static string? UnprotectString(string? b64, byte[] entropy)
    {
        var bytes = UnprotectBytes(b64, entropy);
        if (bytes == null) return null;
        try { return StrictUtf8.GetString(bytes); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static byte[]? UnprotectBytes(string? b64, byte[] entropy)
    {
        if (string.IsNullOrEmpty(b64)) return null;
        try
        {
            var cipher = Convert.FromBase64String(b64);
            return ProtectedData.Unprotect(cipher, entropy, DataProtectionScope.CurrentUser);
        }
        catch (CryptographicException)
        {
            return null;
        }
        catch (FormatException)
        {
            return null;
        }
    }
}

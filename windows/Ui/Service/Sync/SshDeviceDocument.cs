// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace _1RM.Service.Sync;

internal enum SshSyncMode { Merge, Upload, Download }

// Non-record class so ToString() never leaks private key or passphrase material.
internal sealed class SshPrivateKeyPayload(string key, string? passphrase = null) : IEquatable<SshPrivateKeyPayload>
{
    internal string Key { get; } = key;
    internal string? Passphrase { get; } = passphrase;

    public bool Equals(SshPrivateKeyPayload? other) =>
        other is not null &&
        string.Equals(Key, other.Key, StringComparison.Ordinal) &&
        string.Equals(Passphrase, other.Passphrase, StringComparison.Ordinal);

    public override bool Equals(object? obj) => Equals(obj as SshPrivateKeyPayload);
    public override int GetHashCode() => HashCode.Combine(Key, Passphrase);
    public override string ToString() => "SshPrivateKeyPayload(redacted)";
}

// Only used for an explicit credential transfer. Never put this object in a catalog, log or merge ancestor.
internal sealed class SshDeviceDocument(
    IReadOnlyList<SshProfileWire> profiles,
    IReadOnlyDictionary<string, string> passwords,
    IReadOnlyDictionary<string, SshPrivateKeyPayload>? privateKeys = null)
{
    internal const string FileName = "rdpsync_ssh_devices.json";
    internal const int MaxBytes = 4 * 1024 * 1024;
    internal const int MaxPrivateKeyBytes = 65_536;
    private const string Format = "rdpsync-ssh-devices";
    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
    private static readonly IReadOnlyDictionary<string, SshPrivateKeyPayload> EmptyPrivateKeys =
        new Dictionary<string, SshPrivateKeyPayload>(StringComparer.Ordinal);
    private static readonly byte[][] AcceptedKeyHeaders =
    [
        Encoding.ASCII.GetBytes("-----BEGIN OPENSSH PRIVATE KEY-----"),
        Encoding.ASCII.GetBytes("-----BEGIN PRIVATE KEY-----"),
        Encoding.ASCII.GetBytes("-----BEGIN ENCRYPTED PRIVATE KEY-----"),
        Encoding.ASCII.GetBytes("-----BEGIN RSA PRIVATE KEY-----"),
        Encoding.ASCII.GetBytes("-----BEGIN EC PRIVATE KEY-----"),
        Encoding.ASCII.GetBytes("-----BEGIN DSA PRIVATE KEY-----"),
    ];

    internal IReadOnlyList<SshProfileWire> Profiles { get; } = profiles;
    internal IReadOnlyDictionary<string, string> Passwords { get; } = passwords;
    internal IReadOnlyDictionary<string, SshPrivateKeyPayload> PrivateKeys { get; } = privateKeys ?? EmptyPrivateKeys;

    private static FormatException Bad() => new("Invalid SSH credential document.");

    internal static bool IsValidPrivateKeyBytes(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length is < 1 or > MaxPrivateKeyBytes) return false;
        foreach (var header in AcceptedKeyHeaders)
        {
            if (bytes.Length > header.Length &&
                bytes[..header.Length].SequenceEqual(header) &&
                (bytes[header.Length] == (byte)'\n' || bytes[header.Length] == (byte)'\r'))
                return true;
        }
        return false;
    }

    internal static bool IsValidPrivateKeyPayload(SshPrivateKeyPayload payload)
    {
        if (string.IsNullOrEmpty(payload.Key)) return false;
        byte[] keyBytes;
        try { keyBytes = Utf8.GetBytes(payload.Key); }
        catch (EncoderFallbackException) { return false; }
        try
        {
            if (!IsValidPrivateKeyBytes(keyBytes)) return false;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(keyBytes);
        }
        if (payload.Passphrase != null)
        {
            try
            {
                var passLen = Utf8.GetByteCount(payload.Passphrase);
                if (passLen is < 1 or > 4096) return false;
            }
            catch (EncoderFallbackException) { return false; }
        }
        return true;
    }

    private void CheckCredentials()
    {
        if (Passwords.Count > 500 || PrivateKeys.Count > 500) throw Bad();
        var ids = Profiles.Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var pair in Passwords)
            if (!ids.Contains(pair.Key) || PrivateKeys.ContainsKey(pair.Key) ||
                string.IsNullOrEmpty(pair.Value) || Utf8.GetByteCount(pair.Value) > 4096)
                throw Bad();
        foreach (var pair in PrivateKeys)
            if (!ids.Contains(pair.Key) || Passwords.ContainsKey(pair.Key) ||
                pair.Value is null || !IsValidPrivateKeyPayload(pair.Value))
                throw Bad();
    }

    internal string Encode()
    {
        var root = SshProfileCodec.ParseObject(SshProfileCodec.Encode(Profiles));
        CheckCredentials();
        root["format"] = Format;
        var values = new JObject();
        foreach (var row in Profiles)
            if (Passwords.TryGetValue(row.Id, out var password)) values[row.Id] = password;
        root["passwords"] = values;
        if (PrivateKeys.Count > 0)
        {
            var keyValues = new JObject();
            foreach (var row in Profiles)
            {
                if (!PrivateKeys.TryGetValue(row.Id, out var payload)) continue;
                var entry = new JObject { ["key"] = payload.Key };
                if (payload.Passphrase != null) entry["passphrase"] = payload.Passphrase;
                keyValues[row.Id] = entry;
            }
            root["privateKeys"] = keyValues;
        }
        var payloadText = root.ToString(Formatting.None);
        return Utf8.GetByteCount(payloadText) <= MaxBytes ? payloadText : throw Bad();
    }

    internal static SshDeviceDocument Decode(string payload)
    {
        try
        {
            if (Utf8.GetByteCount(payload) > MaxBytes) throw Bad();
            var root = SshProfileCodec.ParseObject(payload);
            if (root["format"]?.Type != JTokenType.String || (string?)root["format"] != Format ||
                root["passwords"] is not JObject values || values.Count > 500) throw Bad();
            root.Remove("passwords");

            JObject? rawKeys = null;
            if (root.TryGetValue("privateKeys", StringComparison.Ordinal, out var keysToken))
            {
                if (keysToken is not JObject keysObj || keysObj.Count > 500) throw Bad();
                rawKeys = keysObj;
                root.Remove("privateKeys");
            }

            root["format"] = SshProfileCodec.Protocol;
            var rows = SshProfileCodec.Decode(root.ToString(Formatting.None));
            var secrets = values.Properties().ToDictionary(p => p.Name,
                p => p.Value.Type == JTokenType.String ? (string)p.Value! : throw Bad(), StringComparer.Ordinal);
            var keys = new Dictionary<string, SshPrivateKeyPayload>(StringComparer.Ordinal);
            if (rawKeys != null)
            {
                foreach (var prop in rawKeys.Properties())
                {
                    if (prop.Value is not JObject entry) throw Bad();
                    string? keyText = null;
                    string? passphrase = null;
                    foreach (var field in entry.Properties())
                    {
                        if (field.Name == "key")
                        {
                            if (field.Value.Type != JTokenType.String) throw Bad();
                            keyText = (string)field.Value!;
                        }
                        else if (field.Name == "passphrase")
                        {
                            if (field.Value.Type != JTokenType.String) throw Bad();
                            passphrase = (string)field.Value!;
                        }
                        else throw Bad();
                    }
                    if (keyText == null) throw Bad();
                    keys.Add(prop.Name, new SshPrivateKeyPayload(keyText, passphrase));
                }
            }
            var document = new SshDeviceDocument(rows, secrets, keys);
            document.CheckCredentials();
            return document;
        }
        catch (Exception e) when (e is JsonException or FormatException or ArgumentException or InvalidCastException or EncoderFallbackException)
        {
            // The parser's exception may quote a password, private key, or passphrase.
            throw Bad();
        }
    }

    // The coordinator checks immutable UUID bindings (including deleted rows) before combining lists.
    // Download retains local-only hosts. Missing credentials never delete local ones.
    // The preferred side overrides the other side and may switch a host between password and private key.
    internal SshDeviceDocument Combine(SshDeviceDocument remote, SshSyncMode mode)
    {
        if (mode == SshSyncMode.Upload) return this;
        var preferred = mode == SshSyncMode.Download ? remote : this;
        var other = mode == SshSyncMode.Download ? this : remote;
        var rows = preferred.Profiles.Concat(other.Profiles).DistinctBy(p => p.Id)
            .OrderBy(p => p.SortOrder).ThenBy(p => p.Id, StringComparer.Ordinal).ToArray();
        var secrets = new Dictionary<string, string>(StringComparer.Ordinal);
        var keys = new Dictionary<string, SshPrivateKeyPayload>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            var id = row.Id;
            if (preferred.Passwords.TryGetValue(id, out var pw)) secrets[id] = pw;
            else if (preferred.PrivateKeys.TryGetValue(id, out var pk)) keys[id] = pk;
            else if (other.Passwords.TryGetValue(id, out var otherPw)) secrets[id] = otherPw;
            else if (other.PrivateKeys.TryGetValue(id, out var otherPk)) keys[id] = otherPk;
        }
        return new SshDeviceDocument(rows, secrets, keys);
    }
}

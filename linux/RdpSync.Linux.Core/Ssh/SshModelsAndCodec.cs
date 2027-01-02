// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RdpSync.Linux.Core.Security;
using RdpSync.Linux.Core.Sync;

namespace RdpSync.Linux.Core.Ssh;

public enum SshSyncMode
{
    Merge,
    Upload,
    Download
}

public enum SshSavedCredentialKind
{
    None,
    Password,
    PrivateKey,
    Unavailable
}

public readonly record struct SshSavedCredentialInfo(SshSavedCredentialKind Kind, bool HasPassphrase = false);

public sealed record SshEndpoint
{
    public string Host { get; }
    public int Port { get; }
    private SshEndpoint(string host, int port) => (Host, Port) = (host, port);

    public static SshEndpoint Parse(string host, int port)
    {
        if (port is < 1 or > 65535 || string.IsNullOrEmpty(host) || host.Length > 254)
            throw new ArgumentException("Invalid SSH endpoint.");
        if (host[0] == '[' && host[^1] == ']')
        {
            host = host[1..^1];
            if (!host.Contains(':')) throw new ArgumentException("Invalid SSH endpoint.");
        }
        if (host.Contains(':'))
        {
            if (host.Contains('%') || !IPAddress.TryParse(host, out var ip) || ip.AddressFamily != AddressFamily.InterNetworkV6)
                throw new ArgumentException("Invalid SSH endpoint.");
            return new SshEndpoint(ip.ToString(), port);
        }
        var dns = host.EndsWith(".", StringComparison.Ordinal) ? host[..^1] : host;
        foreach (var label in dns.Split('.'))
        {
            if (label.Length is < 1 or > 63 || label[0] == '-' || label[^1] == '-')
                throw new ArgumentException("Invalid SSH endpoint.");
            foreach (var c in label)
                if (!(c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-'))
                    throw new ArgumentException("Invalid SSH endpoint.");
        }
        if (IPAddress.TryParse(host, out var v4) && v4.AddressFamily == AddressFamily.InterNetwork &&
            !string.Equals(v4.ToString(), host, StringComparison.Ordinal))
            throw new ArgumentException("Invalid SSH endpoint.");
        return new SshEndpoint(host.ToLowerInvariant(), port);
    }

    public string Label => Host.Contains(':')
        ? $"[{Host}]:{Port.ToString(CultureInfo.InvariantCulture)}"
        : $"{Host}:{Port.ToString(CultureInfo.InvariantCulture)}";
}

public interface ISshHostPins
{
    string? Read(SshEndpoint endpoint);
    void SaveFirst(SshEndpoint endpoint, string fingerprint);
}

public interface IReplaceableSshHostPins : ISshHostPins
{
    void Replace(SshEndpoint endpoint, string expected, string replacement);
}

public sealed class SshHostTrustException(string message) : InvalidOperationException(message) { }

public static class SshHostFingerprint
{
    private const string Prefix = "SHA256:";

    public static string Calculate(ReadOnlySpan<byte> wirePublicKey) =>
        Prefix + Convert.ToBase64String(SHA256.HashData(wirePublicKey)).TrimEnd('=');

    public static bool TryDecode(string? expected, Span<byte> digest)
    {
        if (digest.Length != 32 || expected is null || expected.Length != Prefix.Length + 43 ||
            !expected.StartsWith(Prefix, StringComparison.Ordinal)) return false;
        var encoded = expected[Prefix.Length..];
        if (!Convert.TryFromBase64String(encoded + "=", digest, out int bytes) || bytes != 32) return false;
        return string.Equals(encoded, Convert.ToBase64String(digest).TrimEnd('='), StringComparison.Ordinal);
    }

    public static bool Matches(string? expected, ReadOnlySpan<byte> wirePublicKey)
    {
        if (wirePublicKey.IsEmpty) return false;
        Span<byte> wanted = stackalloc byte[32];
        return TryDecode(expected, wanted) && CryptographicOperations.FixedTimeEquals(wanted, SHA256.HashData(wirePublicKey));
    }
}

/// <summary>Current-user SSH host key pins encrypted via LinuxSecretProtector. Never synced or exported.</summary>
public sealed class SshLocalHostPins : IReplaceableSshHostPins
{
    private readonly string _directory;
    private readonly LinuxSecretProtector _protector;

    public SshLocalHostPins(string directory, LinuxSecretProtector protector)
    {
        if (!Path.IsPathFullyQualified(directory))
            throw new ArgumentException("SSH pin storage requires an absolute path.");
        _directory = directory;
        _protector = protector ?? throw new ArgumentNullException(nameof(protector));
    }

    public string? Read(SshEndpoint endpoint)
    {
        var (file, entropy) = GetRecord(endpoint);
        try
        {
            using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (input.Length is <= 0 or > 4096) throw CannotRead();
            var encrypted = new byte[(int)input.Length];
            input.ReadExactly(encrypted);
            if (input.ReadByte() != -1) throw CannotRead();
            var plain = _protector.UnprotectBytes(encrypted, entropy);
            try
            {
                var pin = Encoding.UTF8.GetString(plain);
                Span<byte> digest = stackalloc byte[32];
                if (!SshHostFingerprint.TryDecode(pin, digest)) throw CannotRead();
                return pin;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plain);
            }
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException)
        { throw CannotRead(); }
    }

    private FileStream LockRecord(string file)
    {
        Directory.CreateDirectory(_directory);
        return new FileStream(file + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None,
            1, FileOptions.DeleteOnClose);
    }

    public void Forget(SshEndpoint endpoint, string confirmed)
    {
        var (file, _) = GetRecord(endpoint);
        using var guard = LockRecord(file);
        if (!string.Equals(Read(endpoint), confirmed, StringComparison.Ordinal))
            throw new SshHostTrustException("The host key changed during review.");
        File.Delete(file);
    }

    public void SaveFirst(SshEndpoint endpoint, string fingerprint) => Write(endpoint, fingerprint, null);
    public void Replace(SshEndpoint endpoint, string expected, string replacement) => Write(endpoint, replacement, expected);

    private void Write(SshEndpoint endpoint, string fingerprint, string? expected)
    {
        Span<byte> digest = stackalloc byte[32];
        if (!SshHostFingerprint.TryDecode(fingerprint, digest))
            throw new SshHostTrustException("Invalid SSH fingerprint.");
        var (file, entropy) = GetRecord(endpoint);
        var temp = Path.Combine(_directory, Guid.NewGuid().ToString("N") + ".tmp");
        bool ownsTemp = false;
        try
        {
            using var guard = LockRecord(file);
            if (expected != null && !string.Equals(Read(endpoint), expected, StringComparison.Ordinal))
                throw new SshHostTrustException("The host key changed during review.");
            var plain = Encoding.UTF8.GetBytes(fingerprint);
            byte[] encrypted;
            try { encrypted = _protector.ProtectBytes(plain, entropy); }
            finally { CryptographicOperations.ZeroMemory(plain); }
            using (var sink = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                ownsTemp = true;
                sink.Write(encrypted);
                sink.Flush(flushToDisk: true);
            }
            try
            {
                File.Move(temp, file, overwrite: expected != null);
                ownsTemp = false;
            }
            catch (IOException)
            {
                if (!string.Equals(Read(endpoint), fingerprint, StringComparison.Ordinal))
                    throw new SshHostTrustException("SSH host pin could not be created; an existing pin was not replaced.");
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException)
        { throw new SshHostTrustException("SSH host pin could not be saved."); }
        finally
        {
            if (ownsTemp)
            {
                try { File.Delete(temp); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    private (string File, byte[] Entropy) GetRecord(SshEndpoint endpoint)
    {
        var entropy = SHA256.HashData(Encoding.UTF8.GetBytes("RdpSync SSH host key v1\0" + endpoint.Label));
        return (Path.Combine(_directory, Convert.ToHexString(entropy) + ".pin"), entropy);
    }

    private static SshHostTrustException CannotRead() => new("Unusable local SSH pin; connection blocked.");
}

public sealed record SshProfileWire(
    string Id,
    string Name,
    string Host,
    int Port,
    string Username,
    string Group,
    IReadOnlyList<string> Tags,
    string Icon,
    string Color,
    int SortOrder);

public static class SshProfileCodec
{
    public const string FileName = "rdpsync_ssh_profiles.json";
    public const string Protocol = "rdpsync-ssh-profiles";
    private static readonly string[] Fields = { "id", "name", "host", "port", "username", "group", "tags", "icon", "color", "sortOrder" };
    private static readonly Regex HostPattern = new(@"\A[A-Za-z0-9:.\-]{1,253}\z", RegexOptions.CultureInvariant);

    public static string Encode(IReadOnlyList<SshProfileWire> rows)
    {
        Check(rows);
        var entries = new JArray(rows.Select(p => new JObject
        {
            ["id"] = p.Id,
            ["name"] = p.Name,
            ["host"] = p.Host,
            ["port"] = p.Port,
            ["username"] = p.Username,
            ["group"] = p.Group,
            ["tags"] = new JArray(p.Tags),
            ["icon"] = p.Icon,
            ["color"] = p.Color,
            ["sortOrder"] = p.SortOrder,
        }));
        var payload = new JObject
        {
            ["schema"] = 1,
            ["format"] = Protocol,
            ["profiles"] = entries
        }.ToString(Formatting.None);
        Need(Encoding.UTF8.GetByteCount(payload) <= 1_048_576);
        return payload;
    }

    public static IReadOnlyList<SshProfileWire> Decode(string payload)
    {
        try
        {
            Need(Encoding.UTF8.GetByteCount(payload) <= 1_048_576);
            var root = ParseObject(payload);
            Need(Exact(root, new[] { "schema", "format", "profiles" }));
            Need(Number(root["schema"]) == 1 && Value(root["format"]) == Protocol);
            var entries = (JArray)root["profiles"]!;
            Need(entries.Count <= 500);
            var rows = entries.Select(token =>
            {
                var o = (JObject)token;
                Need(Exact(o, Fields));
                var t = (JArray)o["tags"]!;
                Need(t.Count <= 32);
                return new SshProfileWire(
                    Value(o["id"]), Value(o["name"]), Value(o["host"]), Number(o["port"]),
                    Value(o["username"]), Value(o["group"]), t.Select(Value).ToArray(),
                    Value(o["icon"]), Value(o["color"]), Number(o["sortOrder"]));
            }).ToArray();
            Check(rows);
            return rows;
        }
        catch (Exception e) when (e is JsonException or InvalidCastException or ArgumentException
                                    or FormatException or OverflowException or NullReferenceException)
        {
            throw new FormatException("Invalid SSH profile file");
        }
    }

    internal static JObject ParseObject(string payload)
    {
        using var raw = new StringReader(payload);
        using var reader = new JsonTextReader(raw) { DateParseHandling = DateParseHandling.None, MaxDepth = 8 };
        var root = JObject.Load(reader, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
        Need(!reader.Read());
        return root;
    }

    private static bool Exact(JObject o, IEnumerable<string> fields)
        => new HashSet<string>(fields, StringComparer.Ordinal).SetEquals(o.Properties().Select(p => p.Name));
    private static string Value(JToken? t) => t?.Type == JTokenType.String ? (string)t! : throw Bad();
    private static int Number(JToken? t) => t?.Type == JTokenType.Integer ? (int)t! : throw Bad();
    private static bool Text(string s, int max) => s.Length <= max && !s.Any(char.IsControl);
    private static FormatException Bad() => new("Invalid SSH profile file");
    private static void Need(bool valid) { if (!valid) throw Bad(); }

    private static void Check(IReadOnlyList<SshProfileWire> rows)
    {
        Need(rows.Count <= 500 && rows.Select(r => r.Id).Distinct(StringComparer.Ordinal).Count() == rows.Count);
        foreach (var p in rows)
        {
            Need(Guid.TryParseExact(p.Id, "D", out var id) && id.ToString("D") == p.Id);
            Need(HostPattern.IsMatch(p.Host) && p.Port is >= 1 and <= 65535 && p.SortOrder is >= 0 and <= 1_000_000);
            Need(!string.IsNullOrWhiteSpace(p.Name) && !string.IsNullOrWhiteSpace(p.Username));
            Need(Text(p.Name, 128) && Text(p.Username, 128) && Text(p.Group, 128));
            Need(Text(p.Icon, 64) && Text(p.Color, 32) && p.Tags.Count <= 32 && p.Tags.All(tag => Text(tag, 64)));
        }
    }
}

public sealed class SshPrivateKeyPayload(string key, string? passphrase = null) : IEquatable<SshPrivateKeyPayload>
{
    public string Key { get; } = key;
    public string? Passphrase { get; } = passphrase;

    public bool Equals(SshPrivateKeyPayload? other) =>
        other is not null &&
        string.Equals(Key, other.Key, StringComparison.Ordinal) &&
        string.Equals(Passphrase, other.Passphrase, StringComparison.Ordinal);

    public override bool Equals(object? obj) => Equals(obj as SshPrivateKeyPayload);
    public override int GetHashCode() => HashCode.Combine(Key, Passphrase);
    public override string ToString() => "SshPrivateKeyPayload(redacted)";
}

public sealed class SshDeviceDocument(
    IReadOnlyList<SshProfileWire> profiles,
    IReadOnlyDictionary<string, string> passwords,
    IReadOnlyDictionary<string, SshPrivateKeyPayload>? privateKeys = null)
{
    public const string FileName = "rdpsync_ssh_devices.json";
    public const int MaxBytes = 4 * 1024 * 1024;
    public const int MaxPrivateKeyBytes = 65_536;
    private const string Format = "rdpsync-ssh-devices";
    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
    private static readonly IReadOnlyDictionary<string, SshPrivateKeyPayload> EmptyPrivateKeys =
        new Dictionary<string, SshPrivateKeyPayload>(StringComparer.Ordinal);
    private static readonly byte[][] AcceptedKeyHeaders =
    {
        Encoding.ASCII.GetBytes("-----BEGIN OPENSSH PRIVATE KEY-----"),
        Encoding.ASCII.GetBytes("-----BEGIN PRIVATE KEY-----"),
        Encoding.ASCII.GetBytes("-----BEGIN ENCRYPTED PRIVATE KEY-----"),
        Encoding.ASCII.GetBytes("-----BEGIN RSA PRIVATE KEY-----"),
        Encoding.ASCII.GetBytes("-----BEGIN EC PRIVATE KEY-----"),
        Encoding.ASCII.GetBytes("-----BEGIN DSA PRIVATE KEY-----"),
    };

    public IReadOnlyList<SshProfileWire> Profiles { get; } = profiles;
    public IReadOnlyDictionary<string, string> Passwords { get; } = passwords;
    public IReadOnlyDictionary<string, SshPrivateKeyPayload> PrivateKeys { get; } = privateKeys ?? EmptyPrivateKeys;

    private static FormatException Bad() => new("Invalid SSH credential document.");

    public static bool IsValidPrivateKeyBytes(ReadOnlySpan<byte> bytes)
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

    public static bool IsValidPrivateKeyPayload(SshPrivateKeyPayload payload)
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

    public string Encode()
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

    public static SshDeviceDocument Decode(string payload)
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
            throw Bad();
        }
    }

    public SshDeviceDocument Combine(SshDeviceDocument remote, SshSyncMode mode)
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

public static class SshProfileOrder
{
    public static SshProfileWire[]? MoveVisible(IReadOnlyList<SshProfileWire> rows,
        IEnumerable<string> visibleIds, int from, int to) =>
        ProfileOrder.MoveVisible(rows, visibleIds, from, to, p => p.Id, p => p.SortOrder,
            (p, order) => p with { SortOrder = order }, () => new SshProfileMergeConflict(1));
}

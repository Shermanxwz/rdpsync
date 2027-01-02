// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RdpSync.Linux.Core.Security;
using RdpSync.Linux.Core.Sync;

namespace RdpSync.Linux.Core.Ssh;

public sealed class SshProfileMergeConflict : InvalidOperationException
{
    public int Count { get; }
    public SshProfileMergeConflict(int conflicts)
        : base("SSH profiles were changed on both devices. No data was written.")
        => Count = conflicts;
}

public sealed class SshProfileEndpointChanged : InvalidOperationException
{
    public SshProfileEndpointChanged() : base(
        "An SSH profile ID cannot change host, port, or username. No sync write was made. Use a new profile.") { }
}

public sealed class SshProfileSyncWriteUncertain : IOException
{
    public SshProfileSyncWriteUncertain() : base(
        "SSH profile sync did not finish locally. The remote write may have succeeded. Reconcile explicitly; no automatic retry was performed.") { }
}

public sealed class SshKeyAlreadySaved : InvalidOperationException { }

public sealed class SshDavRecheckFailed : InvalidOperationException
{
    public SshDavRecheckFailed() : base("无法核实 WebDAV 文件版本，未上传。请重新同步。") { }
}

public sealed class SshLogin(string password, byte[]? key = null, Action<SshLogin, string, bool>? bindStoredLogin = null) : IDisposable
{
    public string Password { get; } = password;
    public byte[]? Key { get; } = key;
    public string? Passphrase => Password.Length == 0 ? null : Password;
    private readonly Action<SshLogin, string, bool>? _bindStoredLogin = bindStoredLogin;

    public void BindOnVerifiedHost(string verifiedPin, bool changedKey = false) =>
        _bindStoredLogin?.Invoke(this, verifiedPin, changedKey);

    public void Dispose()
    {
        if (Key != null) CryptographicOperations.ZeroMemory(Key);
    }
}

public sealed class SshDeviceCredentials
{
    public const int MaxKeyBytes = 256 * 1024;
    internal static readonly object WriteLock = new();
    private static ReadOnlySpan<byte> Pending => "RSP1"u8;
    private const int MaxRecord = MaxKeyBytes + 32768;
    private readonly string _file;
    private readonly byte[] _binding;
    private readonly LinuxSecretProtector _protector;
    private static readonly Encoding Strict = new UTF8Encoding(false, true);

    public SshDeviceCredentials(string directory, string scope, SshProfileWire profile, LinuxSecretProtector protector)
    {
        if (!Path.IsPathFullyQualified(directory)) throw new ArgumentException("Expected an absolute directory.");
        _protector = protector ?? throw new ArgumentNullException(nameof(protector));
        var endpoint = SshEndpoint.Parse(profile.Host, profile.Port);
        if (profile.Username.Contains('\0') || profile.Id.Contains('\0') || string.IsNullOrEmpty(scope))
            throw new ArgumentException("Invalid SSH credential scope.");
        _binding = SHA256.HashData(Strict.GetBytes(string.Join("\0", "RdpSync login v1", scope,
            profile.Id, endpoint.Label, profile.Username)));
        _file = Path.Combine(directory, Convert.ToHexString(_binding) + ".lsec");
    }

    private byte[] Entropy(string pin)
    {
        Span<byte> hash = stackalloc byte[32];
        if (!SshHostFingerprint.TryDecode(pin, hash)) throw new SshHostTrustException("Unverified SSH identity.");
        Span<byte> input = stackalloc byte[64];
        _binding.AsSpan().CopyTo(input);
        hash.CopyTo(input[32..]);
        return SHA256.HashData(input);
    }

    public bool Exists => File.Exists(_file);

    public void Forget()
    {
        try { lock (WriteLock) File.Delete(_file); }
        catch (DirectoryNotFoundException) { }
    }

    public void Save(SshLogin value, string pin)
    {
        var bytes = Protect(value, Entropy(pin));
        lock (WriteLock) Replace(bytes);
    }

    public byte[] ProtectPassword(string password, string? pin)
    {
        if (Strict.GetByteCount(password) is < 1 or > 4096) throw new InvalidDataException();
        using var login = new SshLogin(password);
        return pin == null ? [.. Pending, .. Protect(login, _binding)] : Protect(login, Entropy(pin));
    }

    public byte[] ProtectPrivateKey(string key, string? passphrase, string? pin)
    {
        if (string.IsNullOrEmpty(key)) throw new InvalidDataException();
        if (passphrase != null && Strict.GetByteCount(passphrase) is < 1 or > 4096) throw new InvalidDataException();
        var keyBytes = Strict.GetBytes(key);
        try
        {
            if (!SshDeviceDocument.IsValidPrivateKeyBytes(keyBytes)) throw new InvalidDataException();
            using var login = new SshLogin(passphrase ?? string.Empty, keyBytes);
            return pin == null ? [.. Pending, .. Protect(login, _binding)] : Protect(login, Entropy(pin));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(keyBytes);
        }
    }

    private byte[] Protect(SshLogin value, byte[] entropy)
    {
        if (value.Key is { Length: 0 or > MaxKeyBytes } || value.Password.Length > 4096 ||
            value.Key == null && value.Password.Length == 0) throw new InvalidDataException();
        var password = Strict.GetBytes(value.Password);
        var plain = new byte[4 + password.Length + (value.Key?.Length ?? 0)];
        byte[] encrypted;
        try
        {
            BitConverter.TryWriteBytes(plain.AsSpan(), password.Length);
            password.CopyTo(plain, 4);
            value.Key?.CopyTo(plain, 4 + password.Length);
            encrypted = _protector.ProtectBytes(plain, entropy);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(password);
            CryptographicOperations.ZeroMemory(plain);
        }
        if (encrypted.Length > MaxRecord) throw new InvalidDataException();
        return encrypted;
    }

    public void Replace(byte[]? encrypted)
    {
        if (encrypted == null) { Forget(); return; }
        Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
        var temp = _file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var opts = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
            };
            if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
                opts.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

            using (var output = new FileStream(temp, opts))
            {
                output.Write(encrypted);
                output.Flush(true);
            }
            File.Move(temp, _file, true);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
        }
    }

    public byte[]? Capture()
    {
        try { return ReadRecord(); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private byte[] ReadRecord()
    {
        using var input = new FileStream(_file, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length is <= 0 or > MaxRecord) throw new InvalidDataException();
        var bytes = new byte[(int)input.Length];
        input.ReadExactly(bytes);
        return bytes;
    }

    public SshLogin Load(string pin)
    {
        var entropy = Entropy(pin);
        return Open(ReadRecord(), entropy);
    }

    public SshLogin ReadForTransfer(byte[] bytes, string? pin) =>
        Open(bytes, pin == null ? null : Entropy(pin));

    private SshLogin Open(byte[] bytes, byte[]? entropy)
    {
        var pending = bytes.AsSpan().StartsWith(Pending);
        if (!pending && entropy == null) throw new SshHostTrustException("The saved login requires the original host key.");
        var plain = _protector.UnprotectBytes(pending ? bytes[Pending.Length..] : bytes,
            pending ? _binding : entropy!);
        try
        {
            if (plain.Length < 5) throw new InvalidDataException();
            int size = BitConverter.ToInt32(plain, 0);
            if (size < 0 || size > plain.Length - 4 || plain.Length - size - 4 > MaxKeyBytes)
                throw new InvalidDataException();
            var password = Strict.GetString(plain, 4, size);
            if (password.Length > 4096) throw new InvalidDataException();
            if (pending && size == 0 && size + 4 == plain.Length) throw new InvalidDataException();
            return new SshLogin(password, size + 4 == plain.Length ? null : plain[(4 + size)..],
                bindStoredLogin: (value, newPin, changedKey) =>
                {
                    if (!pending && !changedKey) return;
                    lock (WriteLock)
                    {
                        if (Capture() is { } current && current.AsSpan().SequenceEqual(bytes))
                            Save(value, newPin);
                    }
                });
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    public static byte[] ReadSelectedKey(string path)
    {
        if (!Path.IsPathFullyQualified(path))
            throw new IOException("Select a local private key.");
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length is <= 0 or > MaxKeyBytes) throw new InvalidDataException();
        var key = new byte[(int)input.Length];
        try { input.ReadExactly(key); return key; }
        catch { CryptographicOperations.ZeroMemory(key); throw; }
    }
}

internal sealed class SshPasswordBatch(string directory, string scope, ISshHostPins pins, LinuxSecretProtector protector)
{
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);

    private sealed class Entry(SshDeviceCredentials store, byte[]? original, string? pin)
    {
        public readonly SshDeviceCredentials Store = store;
        public readonly byte[]? Original = original;
        public readonly string? Pin = pin;
        public byte[]? Replacement;
        public bool HasChange;
        public string? Password;
        public SshPrivateKeyPayload? PrivateKey;
        public bool IsKey;
    }

    private readonly Dictionary<string, Entry> _entries = new();

    private Entry Inspect(SshProfileWire row)
    {
        if (_entries.TryGetValue(row.Id, out var existing)) return existing;
        var store = new SshDeviceCredentials(directory, scope, row, protector);
        var raw = store.Capture();
        var pin = pins.Read(SshEndpoint.Parse(row.Host, row.Port));
        var entry = new Entry(store, raw, pin);
        if (raw != null)
        {
            using var login = store.ReadForTransfer(raw, pin);
            entry.IsKey = login.Key != null;
            if (!entry.IsKey)
            {
                entry.Password = login.Password;
            }
            else if (login.Key != null && SshDeviceDocument.IsValidPrivateKeyBytes(login.Key))
            {
                try
                {
                    var keyText = StrictUtf8.GetString(login.Key);
                    var payload = new SshPrivateKeyPayload(keyText, login.Passphrase);
                    if (SshDeviceDocument.IsValidPrivateKeyPayload(payload)) entry.PrivateKey = payload;
                }
                catch (DecoderFallbackException)
                {
                }
            }
        }
        _entries.Add(row.Id, entry);
        return entry;
    }

    public (Dictionary<string, string> Passwords, Dictionary<string, SshPrivateKeyPayload> PrivateKeys)
        ReadCredentials(IReadOnlyList<SshProfileWire> rows)
    {
        var passwords = new Dictionary<string, string>(StringComparer.Ordinal);
        var privateKeys = new Dictionary<string, SshPrivateKeyPayload>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            var entry = Inspect(row);
            if (entry.Password is { } password) passwords.Add(row.Id, password);
            else if (entry.PrivateKey is { } privateKey) privateKeys.Add(row.Id, privateKey);
        }
        return (passwords, privateKeys);
    }

    public int Changed { get; private set; }
    public int SkippedKeys { get; private set; }

    public void Stage(SshProfileWire row, string password, bool replacePassword,
        string? verifiedPin = null, bool allowReplaceKey = false)
    {
        var entry = Inspect(row);
        if (verifiedPin != null && entry.Pin != verifiedPin)
            throw new SshHostTrustException("The host key changed during login.");
        if (entry.IsKey && !allowReplaceKey) { SkippedKeys++; return; }
        if (!entry.IsKey && (entry.Password == password || !replacePassword && entry.Password != null)) return;
        entry.Replacement = entry.Store.ProtectPassword(password, entry.Pin);
        entry.HasChange = true;
        Changed++;
    }

    public void StagePrivateKey(SshProfileWire row, SshPrivateKeyPayload payload, bool replaceCredential)
    {
        var entry = Inspect(row);
        if (entry.IsKey && entry.PrivateKey is { } existingKey && existingKey.Equals(payload)) return;
        if ((entry.IsKey || entry.Password != null) && !replaceCredential) return;
        entry.Replacement = entry.Store.ProtectPrivateKey(payload.Key, payload.Passphrase, entry.Pin);
        entry.HasChange = true;
        Changed++;
    }

    public void StageClear(SshProfileWire row)
    {
        var entry = Inspect(row);
        if (entry.Original == null) return;
        entry.Replacement = null;
        entry.HasChange = true;
        Changed++;
    }

    public void Commit(Action persistMetadata)
    {
        lock (SshDeviceCredentials.WriteLock)
        {
            foreach (var entry in _entries.Values)
                if (!entry.Original.AsSpan().SequenceEqual(entry.Store.Capture()))
                    throw new SshProfileMergeConflict(1);
            var written = new Stack<Entry>();
            try
            {
                foreach (var entry in _entries.Values)
                {
                    if (!entry.HasChange) continue;
                    entry.Store.Replace(entry.Replacement);
                    written.Push(entry);
                }
                persistMetadata();
            }
            catch
            {
                bool failed = false;
                while (written.TryPop(out var entry))
                {
                    try { entry.Store.Replace(entry.Original); }
                    catch { failed = true; }
                }
                if (failed) throw new IOException("Could not restore all local SSH credentials.");
                throw;
            }
        }
    }
}

public static class SshProfileMerge
{
    public static IReadOnlyList<SshProfileWire> Merge(
        IReadOnlyList<SshProfileWire> ancestor,
        IReadOnlyList<SshProfileWire> local,
        IReadOnlyList<SshProfileWire> remote)
    {
        foreach (var set in new[] { ancestor, local, remote })
            _ = SshProfileCodec.Encode(set);
        var before = ancestor.ToDictionary(row => row.Id, StringComparer.Ordinal);
        var ours = local.ToDictionary(row => row.Id, StringComparer.Ordinal);
        var theirs = remote.ToDictionary(row => row.Id, StringComparer.Ordinal);
        var result = new List<SshProfileWire>();
        var conflicts = 0;
        foreach (var id in before.Keys.Union(ours.Keys, StringComparer.Ordinal).Union(theirs.Keys, StringComparer.Ordinal))
        {
            before.TryGetValue(id, out var b);
            ours.TryGetValue(id, out var l);
            theirs.TryGetValue(id, out var r);
            SshProfileWire? row;
            if (Same(l, r)) row = l;
            else if (Same(l, b)) row = r;
            else if (Same(r, b)) row = l;
            else { conflicts++; continue; }
            if (row is not null) result.Add(row with { Tags = row.Tags.ToArray() });
        }
        if (conflicts > 0) throw new SshProfileMergeConflict(conflicts);
        var sorted = Ordered(result);
        _ = SshProfileCodec.Encode(sorted);
        return sorted;
    }

    public static SshProfileWire[] Ordered(IEnumerable<SshProfileWire> rows) =>
        rows.OrderBy(row => row.SortOrder).ThenBy(row => row.Id, StringComparer.Ordinal).ToArray();

    private static bool Same(SshProfileWire? one, SshProfileWire? two)
        => one is null || two is null
            ? one is null && two is null
            : (one with { Tags = Array.Empty<string>() }) == (two with { Tags = Array.Empty<string>() }) &&
              one.Tags.SequenceEqual(two.Tags, StringComparer.Ordinal);
}

public sealed class SshProfileDav
{
    public const string FileName = SshProfileCodec.FileName;
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);
    public const int MaxBodyBytes = 1024 * 1024;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);
    private static readonly HttpClient SharedClient = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.None,
        UseCookies = false,
        UseProxy = false,
        ConnectTimeout = TimeSpan.FromSeconds(15),
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        MaxResponseHeadersLength = 16,
        MaxResponseDrainSize = 0,
    }) { Timeout = Timeout.InfiniteTimeSpan };

    private readonly Uri _target;
    public string Destination => _target.AbsoluteUri;
    private readonly Uri _deviceTarget;
    private readonly object _deviceScope = new();
    public string PasswordDestination => _deviceTarget.AbsoluteUri;
    private readonly string _accountName;
    private readonly AuthenticationHeaderValue _authorization;
    private readonly HttpClient _client;
    private readonly object _scope = new();

    public sealed class Snapshot
    {
        internal Snapshot(object scope, bool exists, IReadOnlyList<SshProfileWire> profiles, string? tag,
            IReadOnlyDictionary<string, string>? passwords = null, byte[]? bodyHash = null,
            IReadOnlyDictionary<string, SshPrivateKeyPayload>? privateKeys = null,
            int originalSize = 0, bool needsRepair = false)
        {
            _scope = scope;
            Exists = exists;
            Profiles = Array.AsReadOnly(profiles.ToArray());
            Tag = tag;
            BodyHash = bodyHash;
            Passwords = passwords ?? new Dictionary<string, string>();
            PrivateKeys = privateKeys ?? new Dictionary<string, SshPrivateKeyPayload>();
            OriginalSize = originalSize;
            NeedsRepair = needsRepair;
        }

        private readonly object _scope;
        internal bool BelongsTo(object scope) => ReferenceEquals(_scope, scope);
        public bool Exists { get; }
        public IReadOnlyList<SshProfileWire> Profiles { get; }
        public IReadOnlyDictionary<string, string> Passwords { get; }
        public IReadOnlyDictionary<string, SshPrivateKeyPayload> PrivateKeys { get; }
        public byte[]? BodyHash { get; }
        public int OriginalSize { get; }
        public bool NeedsRepair { get; }
        public bool CanUpdate => !Exists || Tag is not null || BodyHash is not null;
        public string? Tag { get; }
    }

    public SshProfileDav(string baseUrl, string username, string password)
        : this(baseUrl, username, password, SharedClient) { }

    public SshProfileDav(string baseUrl, string username, string password, HttpClient client)
    {
        if (string.IsNullOrWhiteSpace(username) || username.Contains(':') || string.IsNullOrEmpty(password))
            throw WebDavSyncException.ConfigurationRequired();

        var cleanUrl = WebDavSyncService.NormalizeCollectionUrl(baseUrl);
        _target = new Uri(cleanUrl + FileName, UriKind.Absolute);
        _deviceTarget = new Uri(cleanUrl + SshDeviceDocument.FileName, UriKind.Absolute);
        _accountName = username;
        var credential = Encoding.UTF8.GetBytes($"{username}:{password}");
        try
        {
            _authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(credential));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(credential);
        }
        _client = client;
    }

    public string PersistentScopeId()
    {
        bool allowedScheme = _target.Scheme == Uri.UriSchemeHttps ||
                             (_target.Scheme == Uri.UriSchemeHttp && _target.IsLoopback);
        if (!allowedScheme || _accountName.Length > 256 || _accountName.Any(char.IsControl))
            throw new WebDavSyncException("Persistent SSH profile sync requires an HTTPS WebDAV configuration and a valid account.");
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            "RdpSync SSH metadata scope v1\0" + _target.AbsoluteUri + "\0" + _accountName)));
    }

    public Task<Snapshot> DownloadAsync(CancellationToken ct = default, bool replaceDamaged = false)
        => DownloadAsync(false, replaceDamaged, ct);

    public Task<Snapshot> DownloadDevicesAsync(CancellationToken ct = default, bool replaceDamaged = false)
        => DownloadAsync(true, replaceDamaged, ct);

    private async Task<(bool Exists, byte[]? Body, string? StrongTag, bool Comparable)> GetRawAsync(bool devices, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(RequestTimeout);
        using var request = NewRequest(HttpMethod.Get, devices);
        request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true, NoStore = true };
        using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
            .ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.NotFound)
            return (false, null, null, true);
        if (response.StatusCode != HttpStatusCode.OK)
            throw WebDavSyncException.FromHttp((int)response.StatusCode);
        if (response.Content.Headers.ContentEncoding.Count != 0 || response.Content.Headers.ContentRange is not null)
            throw new WebDavSyncException("SSH WebDAV 返回了不支持的文件编码或分段响应。");

        var (tag, comparable) = ReadTag(response.Headers);
        var body = await ReadBoundedAsync(response.Content, devices ? SshDeviceDocument.MaxBytes : MaxBodyBytes, timeout.Token)
            .ConfigureAwait(false);
        return (true, body, tag, comparable);
    }

    private async Task<Snapshot> DownloadAsync(bool devices, bool replaceDamaged, CancellationToken ct)
    {
        var scope = devices ? _deviceScope : _scope;
        var (exists, body, tag, comparable) = await GetRawAsync(devices, ct).ConfigureAwait(false);
        if (!exists || body == null)
            return new Snapshot(scope, false, Array.Empty<SshProfileWire>(), null);

        try
        {
            var hash = comparable ? SHA256.HashData(body) : null;
            Snapshot? TryDecode(int length, bool repaired)
            {
                try
                {
                    var payload = StrictUtf8.GetString(body, 0, length);
                    if (!devices)
                        return new Snapshot(scope, true, SshProfileCodec.Decode(payload), tag,
                            bodyHash: hash, originalSize: body.Length, needsRepair: repaired);
                    var doc = SshDeviceDocument.Decode(payload);
                    return new Snapshot(scope, true, doc.Profiles, tag, doc.Passwords, hash, doc.PrivateKeys,
                        originalSize: body.Length, needsRepair: repaired);
                }
                catch (Exception e) when (e is DecoderFallbackException or FormatException or ArgumentException)
                {
                    return null;
                }
            }

            if (TryDecode(body.Length, false) is { } valid)
                return valid;

            var attempts = 0;
            for (var len = Math.Min(64, body.Length / 2); len > 0; len--)
            {
                var end = body.Length - len;
                var last = end - 1;
                while (last >= 0 && body[last] is (byte)' ' or (byte)'\n' or (byte)'\r' or (byte)'\t')
                    last--;
                if (last < 0 || body[last] != (byte)'}' || !body.AsSpan(end, len).SequenceEqual(body.AsSpan(end - len, len)))
                    continue;
                if (++attempts > 3)
                    break;
                if (TryDecode(end, true) is { } repaired)
                    return repaired;
            }

            if (replaceDamaged)
                return new Snapshot(scope, true, Array.Empty<SshProfileWire>(), tag,
                    bodyHash: hash, originalSize: body.Length, needsRepair: true);

            throw WebDavSyncException.InvalidFormat();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(body);
        }
    }

    public Task UploadAsync(Snapshot snapshot, IReadOnlyList<SshProfileWire> profiles, CancellationToken ct = default)
        => UploadAsync(snapshot, false, () => SshProfileCodec.Encode(profiles), ct);

    public Task UploadDevicesAsync(Snapshot snapshot, SshDeviceDocument document, CancellationToken ct = default)
        => UploadAsync(snapshot, true, document.Encode, ct);

    private async Task UploadAsync(Snapshot snapshot, bool devices, Func<string> encode, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (!snapshot.BelongsTo(devices ? _deviceScope : _scope))
            throw new WebDavSyncException("SSH WebDAV 快照不属于此目标；请重新下载。");
        if (!snapshot.CanUpdate)
            throw new WebDavSyncException("SSH WebDAV 文件版本信息无效，请重新同步。");

        byte[] payload;
        try
        {
            payload = StrictUtf8.GetBytes(encode());
        }
        catch (Exception e) when (e is EncoderFallbackException or FormatException)
        {
            throw WebDavSyncException.InvalidFormat();
        }
        try { await PutAsync(snapshot, devices, payload, ct).ConfigureAwait(false); }
        finally { CryptographicOperations.ZeroMemory(payload); }
    }

    private async Task PutAsync(Snapshot snapshot, bool devices, byte[] payload, CancellationToken ct)
    {
        var limit = devices ? SshDeviceDocument.MaxBytes : MaxBodyBytes;
        if (snapshot.OriginalSize > limit)
            throw WebDavSyncException.InvalidFormat();

        var wireBytes = payload;
        var ownsWire = false;
        if (snapshot.Exists && snapshot.OriginalSize > payload.Length)
        {
            wireBytes = new byte[snapshot.OriginalSize];
            ownsWire = true;
            Buffer.BlockCopy(payload, 0, wireBytes, 0, payload.Length);
            Array.Fill(wireBytes, (byte)' ', payload.Length, wireBytes.Length - payload.Length);
        }

        try
        {
            using (var request = NewRequest(HttpMethod.Put, devices))
            {
                request.Headers.CacheControl = new CacheControlHeaderValue { NoStore = true };
                if (snapshot.Exists)
                {
                    var tag = snapshot.Tag;
                    if (tag is null)
                    {
                        Snapshot current;
                        try { current = await DownloadAsync(devices, snapshot.NeedsRepair, ct).ConfigureAwait(false); }
                        catch (Exception e) when (e is IOException or HttpRequestException or WebDavSyncException or OperationCanceledException)
                        {
                            throw new SshDavRecheckFailed();
                        }
                        if (!current.Exists || current.BodyHash is null || snapshot.BodyHash is null ||
                            !CryptographicOperations.FixedTimeEquals(snapshot.BodyHash, current.BodyHash))
                            throw new WebDavSyncException("SSH WebDAV 文件已变更，请重新同步。", 412);
                        tag = current.Tag ?? "*";
                    }
                    if (!request.Headers.TryAddWithoutValidation("If-Match", tag))
                        throw new WebDavSyncException("SSH WebDAV 无法写入条件请求头。");
                }
                else
                {
                    request.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Any);
                }
                request.Content = new ByteArrayContent(wireBytes);
                request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };

                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(RequestTimeout);
                using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                    .ConfigureAwait(false);
                var code = (int)response.StatusCode;
                if (code is 409 or 412 or 428)
                    throw new WebDavSyncException($"SSH WebDAV 条件写入失败 (HTTP {code})，请重新下载并核对；未重试。", code);
                if (code is not (200 or 201 or 204))
                    throw WebDavSyncException.FromHttp(code);
            }

            var verified = false;
            for (var attempt = 0; attempt < 3; attempt++)
            {
                if (attempt > 0)
                    await Task.Delay(attempt * 250, ct).ConfigureAwait(false);
                try
                {
                    var stored = await GetRawAsync(devices, ct).ConfigureAwait(false);
                    if (stored is { Exists: true, Body: { } storedBytes })
                    {
                        try
                        {
                            if (storedBytes.AsSpan().SequenceEqual(wireBytes))
                            {
                                verified = true;
                                break;
                            }
                        }
                        finally
                        {
                            CryptographicOperations.ZeroMemory(storedBytes);
                        }
                    }
                }
                catch (Exception e) when (e is IOException or HttpRequestException or WebDavSyncException)
                {
                }
            }
            if (!verified)
                throw new WebDavSyncException("SSH WebDAV 上传后回读校验不一致，本机数据已保留，请稍后重新同步。");
        }
        finally
        {
            if (ownsWire)
                CryptographicOperations.ZeroMemory(wireBytes);
        }
    }

    private HttpRequestMessage NewRequest(HttpMethod method, bool devices) =>
        new(method, devices ? _deviceTarget : _target) { Headers = { Authorization = _authorization } };

    private static (string? StrongTag, bool Comparable) ReadTag(HttpResponseHeaders headers)
    {
        if (!headers.NonValidated.TryGetValues("ETag", out var values)) return (null, true);
        if (values.Count != 1) return (null, false);
        var raw = values.ToString();
        var weak = raw.StartsWith("W/", StringComparison.Ordinal);
        if (weak) raw = raw[2..];
        if (raw.Length is < 2 or > 130 || raw[0] != '"' || raw[^1] != '"')
            return (null, false);
        foreach (var c in raw.AsSpan(1, raw.Length - 2))
            if (c < '!' || c > '~' || c == '"') return (null, false);
        return (weak ? null : raw, true);
    }

    private static async Task<byte[]> ReadBoundedAsync(HttpContent content, int limit, CancellationToken ct)
    {
        if (content.Headers.ContentLength > limit)
            throw new WebDavSyncException("SSH WebDAV 文件超过大小限制。");

        using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var body = new MemoryStream();
        var buffer = new byte[16 * 1024];
        while (true)
        {
            var capacity = Math.Min(buffer.Length, limit + 1 - (int)body.Length);
            var read = await stream.ReadAsync(buffer.AsMemory(0, capacity), ct).ConfigureAwait(false);
            if (read == 0) return body.ToArray();
            if (body.Length + read > limit)
                throw new WebDavSyncException("SSH WebDAV 文件超过大小限制。");
            body.Write(buffer, 0, read);
        }
    }
}

public sealed class SshProfileSyncCoordinator
{
    private const int MaxRecordBytes = 4 * 1024 * 1024;
    private const int MaxHistoricalIds = 2000;
    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
    private readonly SshProfileDav? _dav;
    private readonly string _scope;
    private readonly string _directory;
    private readonly string _pinsDirectory;
    private readonly LinuxSecretProtector _protector;
    private readonly string _file;
    private readonly string _lock;

    public static SshProfileSyncCoordinator LocalOnly(string directory, string pinsDirectory, LinuxSecretProtector protector) =>
        new(null, directory, pinsDirectory, protector, "local");

    public static SshProfileSyncCoordinator ForLocalSync(SshProfileDav dav, string directory, string pinsDirectory, LinuxSecretProtector protector)
    {
        _ = dav.PersistentScopeId();
        return new(dav, directory, pinsDirectory, protector, "local");
    }

    public string Scope => _scope;
    public string? Destination => _dav?.Destination;
    public string? PasswordDestination => _dav?.PasswordDestination;

    private SshProfileSyncCoordinator(SshProfileDav? dav, string localDirectory, string pinsDirectory, LinuxSecretProtector protector, string scope)
    {
        if (!Path.IsPathFullyQualified(localDirectory))
            throw new ArgumentException("An absolute SSH metadata path is required.");
        _dav = dav;
        _scope = scope;
        _directory = localDirectory;
        _pinsDirectory = pinsDirectory;
        _protector = protector ?? throw new ArgumentNullException(nameof(protector));
        _file = Path.Combine(localDirectory, _scope + ".json");
        _lock = Path.Combine(localDirectory, _scope + ".lock");
    }

    private sealed record Identity(string Id, SshEndpoint Target, string Username);
    private sealed record Catalog(IReadOnlyList<SshProfileWire> Local, IReadOnlyList<SshProfileWire> Ancestor,
        IReadOnlyList<Identity> History, bool RemoteKnown, string? AncestorScope = null);
    private static Catalog Empty => new(Array.Empty<SshProfileWire>(), Array.Empty<SshProfileWire>(),
        Array.Empty<Identity>(), false);

    private SshLocalHostPins HostPins() => new(_pinsDirectory, _protector);
    private SshPasswordBatch Credentials() => new(_directory, _scope, HostPins(), _protector);

    public IReadOnlyList<SshProfileWire> ReadLocalMetadata()
    {
        using var lease = Lock();
        return Read().Local;
    }

    public SshSavedCredentialInfo InspectLocalCredential(SshProfileWire row, ISshHostPins? pins = null)
    {
        var store = new SshDeviceCredentials(_directory, _scope, row, _protector);
        var raw = store.Capture();
        if (raw == null) return new SshSavedCredentialInfo(SshSavedCredentialKind.None);
        try
        {
            var pin = (pins ?? HostPins()).Read(SshEndpoint.Parse(row.Host, row.Port));
            using var login = store.ReadForTransfer(raw, pin);
            return login.Key != null
                ? new SshSavedCredentialInfo(SshSavedCredentialKind.PrivateKey, !string.IsNullOrEmpty(login.Passphrase))
                : new SshSavedCredentialInfo(SshSavedCredentialKind.Password);
        }
        catch
        {
            return new SshSavedCredentialInfo(SshSavedCredentialKind.Unavailable);
        }
    }

    public (string? Password, byte[]? KeyBytes, string? Passphrase) ReadDecryptedCredential(SshProfileWire row)
    {
        var store = new SshDeviceCredentials(_directory, _scope, row, _protector);
        var raw = store.Capture();
        if (raw == null) return (null, null, null);
        var pin = HostPins().Read(SshEndpoint.Parse(row.Host, row.Port));
        using var login = store.ReadForTransfer(raw, pin);
        if (login.Key != null)
        {
            var copy = login.Key.ToArray();
            return (null, copy, login.Passphrase);
        }
        return (login.Password, null, null);
    }

    public void ReplaceLocalMetadataWithCredential(
        IReadOnlyList<SshProfileWire> profiles,
        IReadOnlyList<SshProfileWire>? expected = null,
        string? credentialId = null,
        string? newPassword = null,
        SshPrivateKeyPayload? newPrivateKey = null,
        bool allowReplaceKey = false,
        bool clearCredential = false)
    {
        using var lease = Lock();
        var before = Read();
        if (expected is not null && SshProfileCodec.Encode(expected) != SshProfileCodec.Encode(before.Local))
            throw new SshProfileMergeConflict(1);
        var local = Canonical(profiles);
        var history = Extend(before.History, local);
        var next = before with { Local = local, History = history };
        if (string.IsNullOrEmpty(credentialId) || (!clearCredential && string.IsNullOrEmpty(newPassword) && newPrivateKey == null))
        {
            Persist(next);
            return;
        }
        var target = local.Single(row => row.Id == credentialId);
        var batch = Credentials();
        if (newPrivateKey != null)
        {
            batch.StagePrivateKey(target, newPrivateKey, replaceCredential: true);
        }
        else if (!string.IsNullOrEmpty(newPassword))
        {
            batch.Stage(target, newPassword, replacePassword: true, allowReplaceKey: allowReplaceKey);
            if (batch.SkippedKeys != 0) throw new SshKeyAlreadySaved();
        }
        else if (clearCredential)
        {
            batch.StageClear(target);
        }
        batch.Commit(() => Persist(next));
    }

    public async Task<IReadOnlyList<SshProfileWire>> ReconcileAsync(
        CancellationToken ct = default,
        IReadOnlyList<SshProfileWire>? expected = null,
        SshSyncMode mode = SshSyncMode.Merge)
    {
        ct.ThrowIfCancellationRequested();
        if (_dav is null) throw WebDavSyncException.ConfigurationRequired();
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        using var lease = Lock();
        var before = Read();
        if (expected is not null && SshProfileCodec.Encode(expected) != SshProfileCodec.Encode(before.Local))
            throw new SshProfileMergeConflict(1);
        var remote = await _dav.DownloadAsync(ct, replaceDamaged: mode == SshSyncMode.Upload && before.Local.Count > 0).ConfigureAwait(false);
        var account = _scope == "local" ? _dav.PersistentScopeId() : null;
        var sameAccount = before.AncestorScope == account;
        if (!remote.Exists && (mode == SshSyncMode.Download || sameAccount && before.RemoteKnown))
            throw new SshProfileMergeConflict(1);

        var history = Extend(before.History, remote.Profiles);
        var cloud = SshProfileMerge.Ordered(remote.Profiles);
        var merged = mode switch
        {
            SshSyncMode.Upload => before.Local,
            SshSyncMode.Download => Canonical(cloud.Concat(before.Local).DistinctBy(p => p.Id).ToArray()),
            _ => SshProfileMerge.Merge(sameAccount ? before.Ancestor : Array.Empty<SshProfileWire>(), before.Local, cloud)
        };
        history = Extend(history, merged);
        var mustUpload = mode != SshSyncMode.Download &&
            (remote.NeedsRepair || !StringComparer.Ordinal.Equals(SshProfileCodec.Encode(merged), SshProfileCodec.Encode(cloud)));
        if (mustUpload && !remote.CanUpdate)
            throw new WebDavSyncException("Invalid SSH WebDAV file version. Sync again to reload the file.");

        var known = remote.Exists || mustUpload;
        var after = new Catalog(merged, mustUpload ? merged : cloud, history, known, known ? account : null);
        var prepared = Encode(after);
        ct.ThrowIfCancellationRequested();
        if (mustUpload)
        {
            try { await _dav.UploadAsync(remote, merged, ct).ConfigureAwait(false); }
            catch (WebDavSyncException e) when (e.StatusCode is 409 or 412 or 428) { throw; }
            catch (Exception e) when (e is IOException or HttpRequestException or WebDavSyncException or OperationCanceledException)
            { throw new SshProfileSyncWriteUncertain(); }
        }

        try { PersistBytes(prepared); }
        catch (Exception e) when (mustUpload && (e is IOException or UnauthorizedAccessException))
        { throw new SshProfileSyncWriteUncertain(); }
        return merged;
    }

    public async Task<(int Hosts, int Passwords, int PrivateKeys, int Changed, int SkippedKeys)> SyncPasswordsAsync(
        SshSyncMode mode, IReadOnlyList<SshProfileWire> expected, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (_dav == null) throw WebDavSyncException.ConfigurationRequired();
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        using var lease = Lock();
        var before = Read();
        if (SshProfileCodec.Encode(expected) != SshProfileCodec.Encode(before.Local))
            throw new SshProfileMergeConflict(1);

        var snapshot = await _dav.DownloadDevicesAsync(ct, replaceDamaged: mode == SshSyncMode.Upload && before.Local.Count > 0).ConfigureAwait(false);
        if (!snapshot.Exists && mode == SshSyncMode.Download)
            throw new WebDavSyncException("WebDAV 上还没有 SSH 含凭据文件，请先从已有凭据的设备上传。", 404);

        var history = Extend(before.History, snapshot.Profiles);
        var remote = new SshDeviceDocument(snapshot.Profiles, snapshot.Passwords, snapshot.PrivateKeys);
        var batch = Credentials();
        var (passwords, privateKeys) = mode == SshSyncMode.Download
            ? (new Dictionary<string, string>(StringComparer.Ordinal), new Dictionary<string, SshPrivateKeyPayload>(StringComparer.Ordinal))
            : batch.ReadCredentials(before.Local);
        var combined = new SshDeviceDocument(before.Local, passwords, privateKeys).Combine(remote, mode);
        var normalizedProfiles = Canonical(combined.Profiles);
        history = Extend(history, normalizedProfiles);
        var prepared = Encode(before with { Local = normalizedProfiles, History = history });

        if (mode != SshSyncMode.Upload)
        {
            var replace = mode == SshSyncMode.Download;
            foreach (var row in combined.Profiles)
            {
                if (remote.Passwords.TryGetValue(row.Id, out var password))
                    batch.Stage(row, password, replacePassword: replace, allowReplaceKey: replace);
                else if (remote.PrivateKeys.TryGetValue(row.Id, out var privateKey))
                    batch.StagePrivateKey(row, privateKey, replaceCredential: replace);
            }
        }
        var upload = mode != SshSyncMode.Download &&
            (snapshot.NeedsRepair || combined.Encode() != remote.Encode() || !snapshot.Exists && combined.Profiles.Count > 0);
        if (upload && !snapshot.CanUpdate)
            throw new WebDavSyncException("SSH WebDAV 文件版本信息无效，请重新同步。");
        ct.ThrowIfCancellationRequested();
        if (upload)
        {
            try { await _dav.UploadDevicesAsync(snapshot, combined, ct).ConfigureAwait(false); }
            catch (WebDavSyncException e) when (e.StatusCode is 409 or 412 or 428) { throw; }
            catch (Exception e) when (e is IOException or HttpRequestException or WebDavSyncException or OperationCanceledException)
            { throw new SshProfileSyncWriteUncertain(); }
        }
        try { batch.Commit(() => PersistBytes(prepared)); }
        catch (Exception) when (upload) { throw new SshProfileSyncWriteUncertain(); }
        return (combined.Profiles.Count, combined.Passwords.Count, combined.PrivateKeys.Count, batch.Changed, batch.SkippedKeys);
    }

    private FileStream Lock()
    {
        Directory.CreateDirectory(_directory);
        return new FileStream(_lock, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    private Catalog Read()
    {
        FileStream file;
        try { file = new FileStream(_file, FileMode.Open, FileAccess.Read, FileShare.Read); }
        catch (FileNotFoundException) { return Empty; }
        using (file)
        {
            try
            {
                if (file.Length is <= 0 or > MaxRecordBytes) throw Bad();
                var bytes = new byte[(int)file.Length];
                file.ReadExactly(bytes);
                if (file.ReadByte() != -1) throw Bad();
                using var stringInput = new StringReader(Utf8.GetString(bytes));
                using var reader = new JsonTextReader(stringInput) { DateParseHandling = DateParseHandling.None, MaxDepth = 10 };
                var root = JObject.Load(reader, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
                string? account = null;
                if (root.ContainsKey("ancestorScope"))
                {
                    account = Field(root, "ancestorScope");
                    if (_scope != "local" || account.Length != 64 || !account.All(Uri.IsHexDigit)) throw Bad();
                    root.Remove("ancestorScope");
                }
                if (reader.Read() || !Exact(root, "schema", "scope", "local", "ancestor", "history", "remoteKnown") ||
                    root["schema"]?.Type != JTokenType.Integer || (int)root["schema"]! != 1 || Field(root, "scope") != _scope ||
                    root["remoteKnown"]?.Type != JTokenType.Boolean ||
                    root["history"] is not JArray entries || entries.Count > MaxHistoricalIds)
                    throw Bad();
                var local = ReadRows(root, "local");
                var ancestor = ReadRows(root, "ancestor");
                var known = (bool)root["remoteKnown"]!;
                if (!known && ancestor.Count != 0) throw Bad();
                var history = new List<Identity>();
                foreach (var token in entries)
                {
                    if (token is not JObject row || !Exact(row, "id", "host", "port", "user") ||
                        row["port"]?.Type != JTokenType.Integer) throw Bad();
                    var id = Field(row, "id");
                    var user = Field(row, "user");
                    if (!Guid.TryParseExact(id, "D", out var uuid) || uuid.ToString("D") != id ||
                        string.IsNullOrWhiteSpace(user) || user.Length > 128 || user.Any(char.IsControl)) throw Bad();
                    history.Add(new Identity(id, SshEndpoint.Parse(Field(row, "host"), (int)row["port"]!), user));
                }
                if (history.Select(row => row.Id).Distinct(StringComparer.Ordinal).Count() != history.Count) throw Bad();
                var validated = Extend(Extend(history, local), ancestor);
                if (validated.Count != history.Count) throw Bad();
                return new Catalog(local, ancestor, validated, known, account);
            }
            catch (Exception e) when (e is JsonException or FormatException or ArgumentException or OverflowException
                                       or InvalidCastException or SshProfileEndpointChanged)
            { throw Bad(); }
        }
    }

    private static IReadOnlyList<SshProfileWire> ReadRows(JObject root, string key) => root[key] is JObject metadata
        ? SshProfileCodec.Decode(metadata.ToString(Formatting.None)) : throw Bad();

    private static IReadOnlyList<SshProfileWire> Canonical(IReadOnlyList<SshProfileWire> profiles) =>
        SshProfileCodec.Decode(SshProfileCodec.Encode(SshProfileMerge.Ordered(profiles)));

    private static IReadOnlyList<Identity> Extend(IReadOnlyList<Identity> history, IReadOnlyList<SshProfileWire> rows)
    {
        var known = history.ToDictionary(row => row.Id, StringComparer.Ordinal);
        foreach (var row in rows)
        {
            var identity = new Identity(row.Id, SshEndpoint.Parse(row.Host, row.Port), row.Username);
            if (known.TryGetValue(identity.Id, out var saved) && saved != identity) throw new SshProfileEndpointChanged();
            known.TryAdd(identity.Id, identity);
        }
        if (known.Count > MaxHistoricalIds)
            throw new InvalidOperationException("The SSH profile identity history is full. Sync stopped without writing.");
        return known.Values.OrderBy(row => row.Id, StringComparer.Ordinal).ToArray();
    }

    private static bool Exact(JObject obj, params string[] fields) =>
        new HashSet<string>(fields, StringComparer.Ordinal).SetEquals(obj.Properties().Select(p => p.Name));

    private static string Field(JObject obj, string key) =>
        obj[key]?.Type == JTokenType.String ? (string)obj[key]! : throw Bad();

    private static FormatException Bad() => new("Invalid SSH metadata state. No sync write was made.");

    private byte[] Encode(Catalog catalog)
    {
        var history = new JArray(catalog.History.Select(x => new JObject
        {
            ["id"] = x.Id, ["host"] = x.Target.Host, ["port"] = x.Target.Port, ["user"] = x.Username
        }));
        var root = new JObject
        {
            ["schema"] = 1, ["scope"] = _scope,
            ["local"] = JObject.Parse(SshProfileCodec.Encode(catalog.Local)),
            ["ancestor"] = JObject.Parse(SshProfileCodec.Encode(catalog.Ancestor)),
            ["history"] = history, ["remoteKnown"] = catalog.RemoteKnown,
        };
        if (catalog.AncestorScope != null) root["ancestorScope"] = catalog.AncestorScope;
        var payload = Utf8.GetBytes(root.ToString(Formatting.None));
        return payload.Length <= MaxRecordBytes ? payload : throw Bad();
    }

    private void Persist(Catalog catalog) => PersistBytes(Encode(catalog));

    private void PersistBytes(byte[] bytes)
    {
        var temporary = Path.Combine(_directory, Guid.NewGuid().ToString("N") + ".tmp");
        bool ownsTemp = false;
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                ownsTemp = true;
                file.Write(bytes);
                file.Flush(flushToDisk: true);
            }
            if (File.Exists(_file)) File.Replace(temporary, _file, null);
            else File.Move(temporary, _file, overwrite: false);
            ownsTemp = false;
        }
        finally
        {
            if (ownsTemp)
            {
                try { File.Delete(temporary); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        }
    }
}

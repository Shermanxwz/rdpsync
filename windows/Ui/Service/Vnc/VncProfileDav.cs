// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using _1RM.Service.Sync;

namespace _1RM.Service.Vnc;

internal sealed class VncDavRecheckFailed : InvalidOperationException
{
    internal VncDavRecheckFailed() : base("无法核实 WebDAV 文件版本，未上传。请重新同步。") { }
}

/// <summary>Conditional transport for separate VNC metadata and opt-in password documents. Merge policy belongs to its caller.</summary>
internal sealed class VncProfileDav
{
    internal const string FileName = VncProfileCodec.FileName;
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);
    internal const int MaxBodyBytes = VncProfileCodec.MaxBytes;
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
    internal string Destination => _target.AbsoluteUri;
    private readonly Uri _deviceTarget;
    private readonly object _deviceScope = new();
    internal string PasswordDestination => _deviceTarget.AbsoluteUri;
    private readonly string _accountName;
    private readonly AuthenticationHeaderValue _authorization;
    private readonly HttpClient _client;
    private readonly object _scope = new();

    internal sealed class Snapshot
    {
        internal Snapshot(object scope, bool exists, IReadOnlyList<VncProfile> profiles, string? tag,
            IReadOnlyDictionary<string, string>? passwords = null, byte[]? bodyHash = null,
            int originalSize = 0, bool needsRepair = false)
        {
            _scope = scope;
            Exists = exists;
            Profiles = Array.AsReadOnly(profiles.ToArray());
            Tag = tag;
            BodyHash = bodyHash;
            Passwords = passwords ?? new Dictionary<string, string>();
            OriginalSize = originalSize;
            NeedsRepair = needsRepair;
        }

        private readonly object _scope;
        internal bool BelongsTo(object scope) => ReferenceEquals(_scope, scope);
        internal bool Exists { get; }
        internal IReadOnlyList<VncProfile> Profiles { get; }
        internal IReadOnlyDictionary<string, string> Passwords { get; }
        internal byte[]? BodyHash { get; }
        internal int OriginalSize { get; }
        internal bool NeedsRepair { get; }
        internal bool CanUpdate => !Exists || Tag is not null || BodyHash is not null;
        internal string? Tag { get; }
    }

    internal VncProfileDav(string baseUrl, string username, string password)
        : this(baseUrl, username, password, SharedClient) { }

    // For fake HTTP responses in tests only. Production uses the no-redirect shared client.
    internal VncProfileDav(string baseUrl, string username, string password, HttpClient client)
    {
        if (string.IsNullOrWhiteSpace(username) || username.Contains(':') || string.IsNullOrEmpty(password))
            throw WebDavSyncException.ConfigurationRequired();

        // Accept the collection URL or its exact VNC document URL.
        var cleanUrl = WebDavSyncService.NormalizeCollectionUrl(baseUrl);
        if (cleanUrl.EndsWith("/" + FileName + "/", StringComparison.Ordinal))
            cleanUrl = WebDavSyncService.NormalizeCollectionUrl(cleanUrl[..^(FileName.Length + 1)]);
        else if (cleanUrl.EndsWith("/" + VncDeviceDocument.FileName + "/", StringComparison.Ordinal))
            cleanUrl = WebDavSyncService.NormalizeCollectionUrl(cleanUrl[..^(VncDeviceDocument.FileName.Length + 1)]);
        _target = new Uri(cleanUrl + FileName, UriKind.Absolute);
        _deviceTarget = new Uri(cleanUrl + VncDeviceDocument.FileName, UriKind.Absolute);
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

    internal string PersistentScopeId(bool devices)
    {
        if (_accountName.Length > 256 || _accountName.Any(char.IsControl))
            throw new WebDavSyncException("Persistent VNC profile sync requires an HTTPS WebDAV configuration and a valid account.");
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            "RdpSync VNC metadata scope v1\0" + (devices ? PasswordDestination : Destination) + "\0" + _accountName)));
    }

    internal Task<Snapshot> DownloadAsync(CancellationToken ct = default, bool replaceDamaged = false)
        => DownloadAsync(false, replaceDamaged, ct);

    internal Task<Snapshot> DownloadDevicesAsync(CancellationToken ct = default, bool replaceDamaged = false)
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
            throw new WebDavSyncException("VNC WebDAV 返回了不支持的文件编码或分段响应。");

        var (tag, comparable) = ReadTag(response.Headers);
        var body = await ReadBoundedAsync(response.Content, devices ? VncDeviceDocument.MaxBytes : MaxBodyBytes, timeout.Token)
            .ConfigureAwait(false);
        return (true, body, tag, comparable);
    }

    private async Task<Snapshot> DownloadAsync(bool devices, bool replaceDamaged, CancellationToken ct)
    {
        var scope = devices ? _deviceScope : _scope;
        var (exists, body, tag, comparable) = await GetRawAsync(devices, ct).ConfigureAwait(false);
        if (!exists || body == null)
            return new Snapshot(scope, false, Array.Empty<VncProfile>(), null);

        try
        {
            var hash = comparable ? SHA256.HashData(body) : null;
            Snapshot? TryDecode(int length, bool repaired)
            {
                try
                {
                    var payload = StrictUtf8.GetString(body, 0, length);
                    if (!devices)
                        return new Snapshot(scope, true, VncProfileCodec.Decode(payload), tag,
                            bodyHash: hash, originalSize: body.Length, needsRepair: repaired);
                    var doc = VncDeviceDocument.Decode(payload);
                    return new Snapshot(scope, true, doc.Profiles, tag, doc.Passwords, hash,
                        originalSize: body.Length, needsRepair: repaired);
                }
                catch (Exception e) when (e is DecoderFallbackException or FormatException or ArgumentException)
                {
                    return null;
                }
            }

            if (TryDecode(body.Length, false) is { } valid)
                return valid;

            // Recover only a small, byte-for-byte duplicate of a valid JSON suffix.
            var attempts = 0;
            for (var len = Math.Min(64, body.Length / 2); len > 0; len--)
            {
                var end = body.Length - len;
                if (body[end - 1] != (byte)'}' || !body.AsSpan(end, len).SequenceEqual(body.AsSpan(end - len, len)))
                    continue;
                if (++attempts > 3)
                    break;
                if (TryDecode(end, true) is { } repaired)
                    return repaired;
            }

            if (replaceDamaged)
                return new Snapshot(scope, true, Array.Empty<VncProfile>(), tag,
                    bodyHash: hash, originalSize: body.Length, needsRepair: true);

            throw WebDavSyncException.InvalidFormat();
        }
        finally { CryptographicOperations.ZeroMemory(body); }
    }

    internal Task UploadAsync(Snapshot snapshot, IReadOnlyList<VncProfile> profiles, CancellationToken ct = default)
        => UploadAsync(snapshot, false, () => VncProfileCodec.Encode(profiles), ct);

    internal Task UploadDevicesAsync(Snapshot snapshot, VncDeviceDocument document, CancellationToken ct = default)
        => UploadAsync(snapshot, true, document.Encode, ct);

    private async Task UploadAsync(Snapshot snapshot, bool devices, Func<string> encode, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (!snapshot.BelongsTo(devices ? _deviceScope : _scope))
            throw new WebDavSyncException("VNC WebDAV 快照不属于此目标；请重新下载。");
        if (!snapshot.CanUpdate)
            throw new WebDavSyncException("VNC WebDAV 文件版本信息无效，请重新同步。");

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
        var limit = devices ? VncDeviceDocument.MaxBytes : MaxBodyBytes;
        if (snapshot.OriginalSize > limit)
            throw WebDavSyncException.InvalidFormat();

        // DAV providers that overwrite without truncating must not retain old trailing bytes.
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
                        // Include password-only changes in the comparison. The wildcard only checks
                        // existence, so another client could still edit between the GET and PUT.
                        Snapshot current;
                        try { current = await DownloadAsync(devices, snapshot.NeedsRepair, ct).ConfigureAwait(false); }
                        catch (Exception e) when (e is IOException or HttpRequestException or WebDavSyncException or OperationCanceledException)
                        {
                            // This request was a GET. Do not report an uncertain write to the caller.
                            throw new VncDavRecheckFailed();
                        }
                        if (!current.Exists || current.BodyHash is null || snapshot.BodyHash is null ||
                            !CryptographicOperations.FixedTimeEquals(snapshot.BodyHash, current.BodyHash))
                            throw new WebDavSyncException("VNC WebDAV 文件已变更，请重新同步。", 412);
                        tag = current.Tag ?? "*";
                    }
                    if (!request.Headers.TryAddWithoutValidation("If-Match", tag))
                        throw new WebDavSyncException("VNC WebDAV 无法写入条件请求头。");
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
                    throw new WebDavSyncException($"VNC WebDAV 条件写入失败 (HTTP {code})，请重新下载并核对；未重试。", code);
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
                throw new WebDavSyncException("VNC WebDAV 上传后回读校验不一致，本机数据已保留，请稍后重新同步。");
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
        // RFC ASCII etagc: ! or # through ~. No whitespace, embedded quotes, or obs-text.
        foreach (var c in raw.AsSpan(1, raw.Length - 2))
            if (c < '!' || c > '~' || c == '"') return (null, false);
        return (weak ? null : raw, true);
    }

    private static async Task<byte[]> ReadBoundedAsync(HttpContent content, int limit, CancellationToken ct)
    {
        if (content.Headers.ContentLength > limit)
            throw new WebDavSyncException("VNC WebDAV 文件超过大小限制。");

        using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var body = new MemoryStream();
        var buffer = new byte[16 * 1024];
        while (true)
        {
            var capacity = Math.Min(buffer.Length, limit + 1 - (int)body.Length);
            var read = await stream.ReadAsync(buffer.AsMemory(0, capacity), ct).ConfigureAwait(false);
            if (read == 0) return body.ToArray();
            if (body.Length + read > limit)
                throw new WebDavSyncException("VNC WebDAV 文件超过大小限制。");
            body.Write(buffer, 0, read);
        }
    }
}

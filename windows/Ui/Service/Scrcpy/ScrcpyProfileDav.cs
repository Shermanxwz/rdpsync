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
using _1RM.Service.Sync;

namespace _1RM.Service.Scrcpy;

/// <summary>
/// Conditional WebDAV transport for <c>rdpsync_scrcpy_profiles.json</c> and <c>rdpsync_scrcpy_devices.json</c>
/// with ETag (<c>If-Match</c> / <c>If-None-Match: *</c>) concurrency protection.
/// </summary>
public sealed class ScrcpyProfileDav
{
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);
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

    private readonly Uri _profilesUri;
    private readonly Uri _devicesUri;
    private readonly AuthenticationHeaderValue _authorization;
    private readonly HttpClient _client;

    public string ProfilesDestination => _profilesUri.AbsoluteUri;
    public string DevicesDestination => _devicesUri.AbsoluteUri;

    public sealed class Snapshot
    {
        public bool Exists { get; }
        public IReadOnlyList<ScrcpyProfile> Profiles { get; }
        public IReadOnlyDictionary<string, string> Passwords { get; }
        public string? ETag { get; }
        public byte[]? BodyHash { get; }
        public int OriginalSize { get; }
        public bool NeedsRepair { get; }
        public bool CanUpdate => !Exists || ETag is not null || BodyHash is not null;

        public Snapshot(
            bool exists,
            IReadOnlyList<ScrcpyProfile> profiles,
            string? eTag,
            IReadOnlyDictionary<string, string>? passwords = null,
            byte[]? bodyHash = null, int originalSize = 0, bool needsRepair = false)
        {
            Exists = exists;
            Profiles = Array.AsReadOnly(profiles.ToArray());
            ETag = eTag;
            Passwords = passwords ?? new Dictionary<string, string>(StringComparer.Ordinal);
            BodyHash = bodyHash;
            OriginalSize = originalSize;
            NeedsRepair = needsRepair;
        }
    }

    public ScrcpyProfileDav(string baseUrl, string username, string password)
        : this(baseUrl, username, password, SharedClient) { }

    public ScrcpyProfileDav(string baseUrl, string username, string password, HttpClient client)
    {
        if (string.IsNullOrWhiteSpace(username) || username.Contains(':') || string.IsNullOrEmpty(password))
            throw WebDavSyncException.ConfigurationRequired();

        var cleanUrl = WebDavSyncService.NormalizeCollectionUrl(baseUrl);
        if (cleanUrl.EndsWith("/" + ScrcpyProfileCodec.FileName + "/", StringComparison.Ordinal))
            cleanUrl = WebDavSyncService.NormalizeCollectionUrl(cleanUrl[..^(ScrcpyProfileCodec.FileName.Length + 1)]);
        else if (cleanUrl.EndsWith("/" + ScrcpyDeviceDocument.FileName + "/", StringComparison.Ordinal))
            cleanUrl = WebDavSyncService.NormalizeCollectionUrl(cleanUrl[..^(ScrcpyDeviceDocument.FileName.Length + 1)]);

        _profilesUri = new Uri(cleanUrl + ScrcpyProfileCodec.FileName, UriKind.Absolute);
        _devicesUri = new Uri(cleanUrl + ScrcpyDeviceDocument.FileName, UriKind.Absolute);
        _client = client ?? throw new ArgumentNullException(nameof(client));

        var cred = Encoding.UTF8.GetBytes($"{username}:{password}");
        try
        {
            _authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(cred));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(cred);
        }
    }

    public Task<Snapshot> DownloadProfilesAsync(CancellationToken ct = default, bool replaceDamaged = false)
        => DownloadAsync(_profilesUri, ScrcpyProfileCodec.MaxDocumentBytes, false, replaceDamaged, ct);

    // Recover only a small, byte-for-byte duplicate of a valid JSON suffix.
    // Merge and download must never accept arbitrary trailing data.
    private async Task<Snapshot> DownloadAsync(Uri uri, int maxBytes, bool passwords, bool replaceDamaged, CancellationToken ct)
    {
        var (exists, body, etag) = await GetRawAsync(uri, maxBytes, ct).ConfigureAwait(false);
        if (!exists || body == null) return new Snapshot(false, Array.Empty<ScrcpyProfile>(), null);
        var hash = SHA256.HashData(body);
        Snapshot? Decode(int length)
        {
            try
            {
                var json = StrictUtf8.GetString(body, 0, length);
                var doc = passwords ? ScrcpyDeviceDocument.Decode(json) : null;
                var rows = doc?.Profiles ?? ScrcpyProfileCodec.Decode(json);
                return new Snapshot(true, rows, etag, doc?.Passwords, hash, body.Length, length != body.Length);
            }
            catch (Exception ex) when (ex is FormatException or ArgumentException) { return null; }
        }

        if (Decode(body.Length) is { } valid) return valid;
        var attempts = 0;
        for (var len = Math.Min(64, body.Length / 2); len > 0; len--)
        {
            var end = body.Length - len;
            if (body[end - 1] != '}' || !body.AsSpan(end, len).SequenceEqual(body.AsSpan(end - len, len))) continue;
            if (++attempts > 3) break;
            if (Decode(end) is { } repaired) return repaired;
        }
        if (replaceDamaged)
            return new Snapshot(true, Array.Empty<ScrcpyProfile>(), etag, null, hash, body.Length, true);
        throw new FormatException("远程手机同步文件损坏。请在本机列表完整的设备上选择上传以恢复。");
    }

    public async Task UploadProfilesAsync(Snapshot baseSnapshot, IReadOnlyList<ScrcpyProfile> profiles, CancellationToken ct = default)
    {
        var json = ScrcpyProfileCodec.Encode(profiles);
        await PutConditionalAsync(_profilesUri, baseSnapshot, StrictUtf8.GetBytes(json), ct).ConfigureAwait(false);
    }

    public Task<Snapshot> DownloadDevicesAsync(CancellationToken ct = default, bool replaceDamaged = false)
        => DownloadAsync(_devicesUri, ScrcpyDeviceDocument.MaxDocumentBytes, true, replaceDamaged, ct);

    public async Task UploadDevicesAsync(Snapshot baseSnapshot, ScrcpyDeviceDocument doc, CancellationToken ct = default)
    {
        var json = doc.Encode();
        await PutConditionalAsync(_devicesUri, baseSnapshot, StrictUtf8.GetBytes(json), ct).ConfigureAwait(false);
    }

    private async Task<(bool Exists, byte[]? Body, string? ETag)> GetRawAsync(Uri uri, int maxBytes, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(RequestTimeout);
        using var req = new HttpRequestMessage(HttpMethod.Get, uri);
        req.Headers.Authorization = _authorization;
        req.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
        using var resp = await _client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
        if (resp.StatusCode == HttpStatusCode.NotFound)
            return (false, null, null);
        if (resp.StatusCode != HttpStatusCode.OK)
            throw new WebDavSyncException($"WebDAV GET failed ({(int)resp.StatusCode})", (int)resp.StatusCode);

        var bytes = await ReadBoundedAsync(resp.Content, maxBytes, cts.Token).ConfigureAwait(false);
        var etag = resp.Headers.ETag is { IsWeak: false } tag ? tag.ToString() : null;
        return (true, bytes, string.IsNullOrWhiteSpace(etag) ? null : etag);
    }

    private async Task PutConditionalAsync(Uri uri, Snapshot baseSnapshot, byte[] payload, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(RequestTimeout);
        var limit = uri == _devicesUri ? ScrcpyDeviceDocument.MaxDocumentBytes : ScrcpyProfileCodec.MaxDocumentBytes;
        if (baseSnapshot.OriginalSize > limit) throw new FormatException("远程手机同步文件过大。");
        // DAV providers that overwrite without truncating must not retain old credential bytes.
        if (baseSnapshot.OriginalSize > payload.Length)
        {
            var used = payload.Length;
            Array.Resize(ref payload, baseSnapshot.OriginalSize);
            Array.Fill(payload, (byte)' ', used, payload.Length - used);
        }
        using var req = new HttpRequestMessage(HttpMethod.Put, uri)
        {
            Content = new ByteArrayContent(payload),
        };
        req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        req.Headers.Authorization = _authorization;
        if (!baseSnapshot.Exists)
        {
            req.Headers.TryAddWithoutValidation("If-None-Match", "*");
        }
        else if (!string.IsNullOrWhiteSpace(baseSnapshot.ETag))
        {
            req.Headers.TryAddWithoutValidation("If-Match", baseSnapshot.ETag);
        }
        else
        {
            var current = await GetRawAsync(uri, limit, cts.Token).ConfigureAwait(false);
            if (current.Body == null || baseSnapshot.BodyHash == null ||
                !CryptographicOperations.FixedTimeEquals(SHA256.HashData(current.Body), baseSnapshot.BodyHash))
                throw new WebDavSyncException("云端远程手机配置已变更，请重新同步。");
            req.Headers.TryAddWithoutValidation("If-Match", "*");
        }

        using var resp = await _client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
        if (resp.StatusCode is HttpStatusCode.PreconditionFailed or HttpStatusCode.Conflict)
            throw new WebDavSyncException("云端远程手机配置已变更，请重新同步。");
        if (!resp.IsSuccessStatusCode)
            throw new WebDavSyncException($"WebDAV PUT failed ({(int)resp.StatusCode})", (int)resp.StatusCode);
        resp.Dispose();

        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (attempt > 0) await Task.Delay(attempt * 250, cts.Token).ConfigureAwait(false);
            try
            {
                var stored = await GetRawAsync(uri, limit, cts.Token).ConfigureAwait(false);
                if (stored.Body != null && stored.Body.AsSpan().SequenceEqual(payload)) return;
            }
            catch (Exception ex) when (ex is WebDavSyncException or IOException or HttpRequestException or FormatException) { }
        }
        throw new WebDavSyncException("远程手机上传后回读校验失败，本机数据已保留，请稍后重新同步。");
    }

    private static async Task<byte[]> ReadBoundedAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream();
        var buf = new byte[16 * 1024];
        while (true)
        {
            var n = await stream.ReadAsync(buf, ct).ConfigureAwait(false);
            if (n == 0) break;
            if (ms.Length + n > maxBytes)
                throw new FormatException($"WebDAV response exceeds {maxBytes} byte limit.");
            ms.Write(buf, 0, n);
        }
        return ms.ToArray();
    }
}

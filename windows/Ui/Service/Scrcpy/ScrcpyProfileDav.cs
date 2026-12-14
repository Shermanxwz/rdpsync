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
        public bool CanUpdate => !Exists || ETag is not null || BodyHash is not null;

        public Snapshot(
            bool exists,
            IReadOnlyList<ScrcpyProfile> profiles,
            string? eTag,
            IReadOnlyDictionary<string, string>? passwords = null,
            byte[]? bodyHash = null)
        {
            Exists = exists;
            Profiles = Array.AsReadOnly(profiles.ToArray());
            ETag = eTag;
            Passwords = passwords ?? new Dictionary<string, string>(StringComparer.Ordinal);
            BodyHash = bodyHash;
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

    public async Task<Snapshot> DownloadProfilesAsync(CancellationToken ct = default)
    {
        var (exists, body, etag) = await GetRawAsync(_profilesUri, ScrcpyProfileCodec.MaxDocumentBytes, ct).ConfigureAwait(false);
        if (!exists)
            return new Snapshot(false, Array.Empty<ScrcpyProfile>(), null);
        var profiles = ScrcpyProfileCodec.Decode(StrictUtf8.GetString(body!));
        return new Snapshot(true, profiles, etag, null, SHA256.HashData(body!));
    }

    public async Task UploadProfilesAsync(Snapshot baseSnapshot, IReadOnlyList<ScrcpyProfile> profiles, CancellationToken ct = default)
    {
        var json = ScrcpyProfileCodec.Encode(profiles);
        await PutConditionalAsync(_profilesUri, baseSnapshot, StrictUtf8.GetBytes(json), ct).ConfigureAwait(false);
    }

    public async Task<Snapshot> DownloadDevicesAsync(CancellationToken ct = default)
    {
        var (exists, body, etag) = await GetRawAsync(_devicesUri, ScrcpyDeviceDocument.MaxDocumentBytes, ct).ConfigureAwait(false);
        if (!exists)
            return new Snapshot(false, Array.Empty<ScrcpyProfile>(), null);
        var doc = ScrcpyDeviceDocument.Decode(StrictUtf8.GetString(body!));
        return new Snapshot(true, doc.Profiles, etag, doc.Passwords, SHA256.HashData(body!));
    }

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
        using var resp = await _client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
        if (resp.StatusCode == HttpStatusCode.NotFound)
            return (false, null, null);
        if (!resp.IsSuccessStatusCode)
            throw new WebDavSyncException($"WebDAV GET failed ({(int)resp.StatusCode})", (int)resp.StatusCode);

        var bytes = await ReadBoundedAsync(resp.Content, maxBytes, cts.Token).ConfigureAwait(false);
        var etag = resp.Headers.ETag?.ToString();
        return (true, bytes, string.IsNullOrWhiteSpace(etag) ? null : etag);
    }

    private async Task PutConditionalAsync(Uri uri, Snapshot baseSnapshot, byte[] payload, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(RequestTimeout);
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

        using var resp = await _client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw new WebDavSyncException($"WebDAV PUT failed ({(int)resp.StatusCode})", (int)resp.StatusCode);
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

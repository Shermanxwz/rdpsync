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

namespace _1RM.Service.Ssh;

/// <summary>Conditional transport for the SSH metadata-only document. Merge policy belongs to its caller.</summary>
internal sealed class SshProfileDav
{
    internal const string FileName = SshProfileCodec.FileName;
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);
    internal const int MaxBodyBytes = 1024 * 1024;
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
    private readonly string _accountName;
    private readonly AuthenticationHeaderValue _authorization;
    private readonly HttpClient _client;
    private readonly object _scope = new();

    internal sealed class Snapshot
    {
        internal Snapshot(object scope, bool exists, IReadOnlyList<SshProfileWire> profiles, string? tag)
        {
            _scope = scope;
            Exists = exists;
            Profiles = Array.AsReadOnly(profiles.ToArray());
            Tag = tag;
        }

        private readonly object _scope;
        internal bool BelongsTo(object scope) => ReferenceEquals(_scope, scope);
        internal bool Exists { get; }
        internal IReadOnlyList<SshProfileWire> Profiles { get; }
        internal bool CanUpdate => !Exists || Tag is not null;
        internal string? Tag { get; }
    }

    internal SshProfileDav(string baseUrl, string username, string password)
        : this(baseUrl, username, password, SharedClient) { }

    // For fake HTTP responses in tests only. Production uses the no-redirect shared client.
    internal SshProfileDav(string baseUrl, string username, string password, HttpClient client)
    {
        if (string.IsNullOrWhiteSpace(username) || username.Contains(':') || string.IsNullOrEmpty(password))
            throw WebDavSyncException.ConfigurationRequired();

        // Accept the collection URL or its exact SSH document URL.
        var cleanUrl = WebDavSyncService.NormalizeCollectionUrl(baseUrl);
        if (cleanUrl.EndsWith("/" + FileName + "/", StringComparison.Ordinal))
            cleanUrl = WebDavSyncService.NormalizeCollectionUrl(cleanUrl[..^(FileName.Length + 1)]);
        _target = new Uri(cleanUrl + FileName, UriKind.Absolute);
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

    // HTTPS-only for durable product sync; raw transport also supports HTTP loopback fixtures.
    internal string PersistentScopeId()
    {
        if (_target.Scheme != Uri.UriSchemeHttps || _accountName.Length > 256 || _accountName.Any(char.IsControl))
            throw new WebDavSyncException("Persistent SSH profile sync requires an HTTPS WebDAV configuration and a valid account.");
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            "RdpSync SSH metadata scope v1\0" + _target.AbsoluteUri + "\0" + _accountName)));
    }

    internal async Task<Snapshot> DownloadAsync(CancellationToken ct = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(RequestTimeout);
        using var request = NewRequest(HttpMethod.Get);
        request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true, NoStore = true };
        using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
            .ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.NotFound)
            return new Snapshot(_scope, false, Array.Empty<SshProfileWire>(), null);
        if (response.StatusCode != HttpStatusCode.OK)
            throw WebDavSyncException.FromHttp((int)response.StatusCode);
        if (response.Content.Headers.ContentEncoding.Count != 0 || response.Content.Headers.ContentRange is not null)
            throw new WebDavSyncException("SSH WebDAV 返回了不支持的文件编码或分段响应。");

        var tag = ReadStrongTag(response.Headers);
        var body = await ReadBoundedAsync(response.Content, timeout.Token).ConfigureAwait(false);
        try
        {
            var profiles = SshProfileCodec.Decode(StrictUtf8.GetString(body));
            return new Snapshot(_scope, true, profiles, tag);
        }
        catch (Exception e) when (e is DecoderFallbackException or FormatException)
        {
            throw WebDavSyncException.InvalidFormat();
        }
    }

    internal async Task UploadAsync(Snapshot snapshot, IReadOnlyList<SshProfileWire> profiles, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (!snapshot.BelongsTo(_scope))
            throw new WebDavSyncException("SSH WebDAV 快照不属于此目标；请重新下载。");
        ArgumentNullException.ThrowIfNull(profiles);
        if (!snapshot.CanUpdate)
            throw new WebDavSyncException("SSH WebDAV 未提供强 ETag，已阻止覆盖现有文件。");

        byte[] payload;
        try
        {
            payload = StrictUtf8.GetBytes(SshProfileCodec.Encode(profiles));
        }
        catch (Exception e) when (e is EncoderFallbackException or FormatException)
        {
            throw WebDavSyncException.InvalidFormat();
        }
        if (payload.Length > MaxBodyBytes)
            throw new WebDavSyncException("SSH WebDAV 文件超过 1 MiB。");

        using var request = NewRequest(HttpMethod.Put);
        if (snapshot.Exists)
        {
            if (!request.Headers.TryAddWithoutValidation("If-Match", snapshot.Tag!))
                throw new WebDavSyncException("SSH WebDAV 无法写入条件请求头。");
        }
        else
        {
            request.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Any);
        }
        request.Content = new ByteArrayContent(payload);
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

    private HttpRequestMessage NewRequest(HttpMethod method) =>
        new(method, _target) { Headers = { Authorization = _authorization } };

    private static string? ReadStrongTag(HttpResponseHeaders headers)
    {
        if (!headers.NonValidated.TryGetValues("ETag", out var values) || values.Count != 1) return null;
        var raw = values.ToString();
        if (raw.Length is < 2 or > 130 || raw[0] != '"' || raw[^1] != '"')
            return null;
        // RFC ASCII etagc: ! or # through ~. No whitespace, embedded quotes, or obs-text.
        foreach (var c in raw.AsSpan(1, raw.Length - 2))
            if (c < '!' || c > '~' || c == '"') return null;
        return raw;
    }

    private static async Task<byte[]> ReadBoundedAsync(HttpContent content, CancellationToken ct)
    {
        if (content.Headers.ContentLength > MaxBodyBytes)
            throw new WebDavSyncException("SSH WebDAV 文件超过 1 MiB。");

        using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var body = new MemoryStream();
        var buffer = new byte[16 * 1024];
        while (true)
        {
            var capacity = Math.Min(buffer.Length, MaxBodyBytes + 1 - (int)body.Length);
            var read = await stream.ReadAsync(buffer.AsMemory(0, capacity), ct).ConfigureAwait(false);
            if (read == 0) return body.ToArray();
            if (body.Length + read > MaxBodyBytes)
                throw new WebDavSyncException("SSH WebDAV 文件超过 1 MiB。");
            body.Write(buffer, 0, read);
        }
    }
}

// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace RdpSync.Linux.Core.Testing;

/// <summary>
/// Loopback HTTP/1.1 WebDAV test server capable of simulating standard WebDAV AND
/// CloudDrive2 / 115open non-truncating overwrite PUT behavior, ETag preconditions,
/// and read-back tamper injection.
/// </summary>
public sealed class LoopbackMockWebDavServer : IDisposable
{
    public sealed class StoredObject
    {
        public byte[] Bytes { get; set; } = Array.Empty<byte>();
        public string ETag { get; set; } = "\"v0\"";
        public int WriteCount { get; set; }
    }

    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _acceptLoop;
    private readonly ConcurrentDictionary<string, StoredObject> _files = new(StringComparer.Ordinal);
    private readonly HashSet<string> _collections = new(StringComparer.Ordinal) { "/", "/dav/" };
    private readonly object _lock = new();
    private int _etagCounter;

    public string BaseUrl { get; }
    public string CollectionUrl => BaseUrl + "dav/";
    public string Username { get; }
    public string Password { get; }

    /// <summary>
    /// When true, overwriting an existing file with fewer bytes leaves the old trailing tail intact,
    /// accurately reproducing CloudDrive2 / 115open non-truncating WebDAV PUT behavior.
    /// </summary>
    public bool SimulateNonTruncatingPut { get; set; } = true;

    /// <summary>
    /// When true, GET responses omit the ETag header (exercising SHA-256 BodyHash fallback paths).
    /// </summary>
    public bool OmitETagHeader { get; set; } = false;

    /// <summary>
    /// Optional hook invoked right after a PUT write completes (e.g. to simulate read-back tampering).
    /// </summary>
    public Action<string, StoredObject>? OnAfterPut { get; set; }

    public int PutRequestCount => _putRequestCount;
    public int GetRequestCount => _getRequestCount;
    private int _putRequestCount;
    private int _getRequestCount;

    public LoopbackMockWebDavServer(
        string username = "dav-tester",
        string? password = null,
        bool simulateNonTruncatingPut = true)
    {
        Username = username;
        Password = password ?? ("pw-" + Guid.NewGuid().ToString("N")[..12]);
        SimulateNonTruncatingPut = simulateNonTruncatingPut;

        var port = ReserveFreeLoopbackPort();
        BaseUrl = $"http://127.0.0.1:{port}/";
        _listener.Prefixes.Add(BaseUrl);
        _listener.Start();
        _acceptLoop = Task.Run(AcceptLoopAsync);
    }

    private static int ReserveFreeLoopbackPort()
    {
        using var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        return ((IPEndPoint)tcp.LocalEndpoint).Port;
    }

    public byte[]? GetRawBytes(string fileName)
    {
        var path = NormalizePath("/dav/" + fileName.TrimStart('/'));
        lock (_lock)
        {
            return _files.TryGetValue(path, out var obj) ? (byte[])obj.Bytes.Clone() : null;
        }
    }

    public void SeedRawBytes(string fileName, byte[] rawBytes)
    {
        var path = NormalizePath("/dav/" + fileName.TrimStart('/'));
        lock (_lock)
        {
            var tag = NextETag(rawBytes);
            _files[path] = new StoredObject
            {
                Bytes = (byte[])rawBytes.Clone(),
                ETag = tag,
                WriteCount = 1,
            };
        }
    }

    public void SeedUtf8(string fileName, string content) =>
        SeedRawBytes(fileName, new UTF8Encoding(false, true).GetBytes(content));

    public IReadOnlyCollection<string> ListStoredFileNames()
    {
        lock (_lock)
        {
            var list = new List<string>();
            foreach (var key in _files.Keys)
            {
                if (key.StartsWith("/dav/", StringComparison.Ordinal))
                    list.Add(key["/dav/".Length..]);
                else
                    list.Add(key.TrimStart('/'));
            }
            list.Sort(StringComparer.Ordinal);
            return list;
        }
    }

    private string NextETag(byte[] data)
    {
        var n = Interlocked.Increment(ref _etagCounter);
        var hash = Convert.ToHexString(SHA256.HashData(data))[..12];
        return $"\"e{n}-{hash}\"";
    }

    private static string NormalizePath(string rawPath)
    {
        if (string.IsNullOrEmpty(rawPath)) return "/";
        return rawPath.StartsWith('/') ? rawPath : "/" + rawPath;
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try
            {
                ctx = await _listener.GetContextAsync().ConfigureAwait(false);
            }
            catch (Exception) when (_cts.IsCancellationRequested || !_listener.IsListening)
            {
                break;
            }
            _ = Task.Run(() => HandleContextAsync(ctx));
        }
    }

    private async Task HandleContextAsync(HttpListenerContext ctx)
    {
        var req = ctx.Request;
        var resp = ctx.Response;
        try
        {
            if (!IsAuthorized(req))
            {
                resp.StatusCode = 401;
                resp.AddHeader("WWW-Authenticate", "Basic realm=\"RdpSyncMock\"");
                resp.ContentLength64 = 0;
                resp.Close();
                return;
            }

            var path = NormalizePath(req.Url?.AbsolutePath ?? "/");
            var method = req.HttpMethod.ToUpperInvariant();

            switch (method)
            {
                case "OPTIONS":
                    resp.StatusCode = 200;
                    resp.AddHeader("DAV", "1, 2");
                    resp.AddHeader("Allow", "OPTIONS, PROPFIND, MKCOL, GET, HEAD, PUT, DELETE");
                    resp.ContentLength64 = 0;
                    break;

                case "PROPFIND":
                {
                    bool exists;
                    lock (_lock)
                    {
                        exists = _collections.Contains(EnsureTrailingSlash(path)) || _files.ContainsKey(path);
                    }
                    if (!exists)
                    {
                        resp.StatusCode = 404;
                        resp.ContentLength64 = 0;
                        break;
                    }
                    var xml = Encoding.UTF8.GetBytes(
                        "<?xml version=\"1.0\" encoding=\"utf-8\"?><d:multistatus xmlns:d=\"DAV:\"><d:response><d:href>"
                        + WebUtility.HtmlEncode(path)
                        + "</d:href><d:propstat><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response></d:multistatus>");
                    resp.StatusCode = 207;
                    resp.ContentType = "application/xml; charset=utf-8";
                    resp.ContentLength64 = xml.Length;
                    await resp.OutputStream.WriteAsync(xml).ConfigureAwait(false);
                    break;
                }

                case "MKCOL":
                {
                    var col = EnsureTrailingSlash(path);
                    lock (_lock)
                    {
                        if (_collections.Contains(col))
                        {
                            resp.StatusCode = 405;
                        }
                        else
                        {
                            _collections.Add(col);
                            resp.StatusCode = 201;
                        }
                    }
                    resp.ContentLength64 = 0;
                    break;
                }

                case "GET":
                case "HEAD":
                {
                    Interlocked.Increment(ref _getRequestCount);
                    byte[]? payload = null;
                    string? etag = null;
                    lock (_lock)
                    {
                        if (_files.TryGetValue(path, out var obj))
                        {
                            payload = (byte[])obj.Bytes.Clone();
                            etag = obj.ETag;
                        }
                    }
                    if (payload == null)
                    {
                        resp.StatusCode = 404;
                        resp.ContentLength64 = 0;
                        break;
                    }
                    resp.StatusCode = 200;
                    resp.ContentType = "application/json; charset=utf-8";
                    if (!OmitETagHeader && etag != null)
                        resp.AddHeader("ETag", etag);
                    resp.ContentLength64 = payload.Length;
                    if (method == "GET")
                        await resp.OutputStream.WriteAsync(payload).ConfigureAwait(false);
                    break;
                }

                case "PUT":
                {
                    Interlocked.Increment(ref _putRequestCount);
                    using var ms = new MemoryStream();
                    await req.InputStream.CopyToAsync(ms).ConfigureAwait(false);
                    var incoming = ms.ToArray();

                    var ifNoneMatch = req.Headers["If-None-Match"]?.Trim();
                    var ifMatch = req.Headers["If-Match"]?.Trim();

                    StoredObject? storedForHook = null;
                    int statusCode;
                    string? newTag = null;

                    lock (_lock)
                    {
                        var parent = EnsureTrailingSlash(Path.GetDirectoryName(path)?.Replace('\\', '/') ?? "/");
                        if (!_collections.Contains(parent))
                        {
                            statusCode = 409;
                        }
                        else
                        {
                            var exists = _files.TryGetValue(path, out var current);
                            if (ifNoneMatch == "*" && exists)
                            {
                                statusCode = 412;
                            }
                            else if (!string.IsNullOrEmpty(ifMatch))
                            {
                                if (!exists || current == null)
                                {
                                    statusCode = 412;
                                }
                                else if (ifMatch != "*" && !string.Equals(ifMatch, current.ETag, StringComparison.Ordinal))
                                {
                                    statusCode = 412;
                                }
                                else
                                {
                                    storedForHook = ApplyWriteLocked(path, current, incoming, out newTag);
                                    statusCode = 204;
                                }
                            }
                            else
                            {
                                storedForHook = ApplyWriteLocked(path, exists ? current : null, incoming, out newTag);
                                statusCode = exists ? 204 : 201;
                            }
                        }
                    }

                    if (storedForHook != null && OnAfterPut != null)
                    {
                        lock (_lock)
                        {
                            OnAfterPut(path, storedForHook);
                        }
                    }

                    resp.StatusCode = statusCode;
                    if (!OmitETagHeader && newTag != null && statusCode is 200 or 201 or 204)
                        resp.AddHeader("ETag", newTag);
                    resp.ContentLength64 = 0;
                    break;
                }

                case "DELETE":
                {
                    lock (_lock)
                    {
                        resp.StatusCode = _files.TryRemove(path, out _) ? 204 : 404;
                    }
                    resp.ContentLength64 = 0;
                    break;
                }

                default:
                    resp.StatusCode = 405;
                    resp.ContentLength64 = 0;
                    break;
            }
        }
        catch
        {
            try { resp.StatusCode = 500; } catch { }
        }
        finally
        {
            try { resp.Close(); } catch { }
        }
    }

    private StoredObject ApplyWriteLocked(string path, StoredObject? existing, byte[] incoming, out string newTag)
    {
        byte[] finalBytes;
        if (SimulateNonTruncatingPut && existing != null && existing.Bytes.Length > incoming.Length)
        {
            // CloudDrive2 / 115open non-truncating overwrite behavior:
            // Writes bytes [0..incoming.Length) and leaves old bytes [incoming.Length..existing.Length) intact!
            finalBytes = (byte[])existing.Bytes.Clone();
            Buffer.BlockCopy(incoming, 0, finalBytes, 0, incoming.Length);
        }
        else
        {
            finalBytes = (byte[])incoming.Clone();
        }

        newTag = NextETag(finalBytes);
        var next = new StoredObject
        {
            Bytes = finalBytes,
            ETag = newTag,
            WriteCount = (existing?.WriteCount ?? 0) + 1,
        };
        _files[path] = next;
        return next;
    }

    private bool IsAuthorized(HttpListenerRequest req)
    {
        var auth = req.Headers["Authorization"];
        if (string.IsNullOrWhiteSpace(auth) || !auth.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase))
            return false;
        try
        {
            var raw = Encoding.UTF8.GetString(Convert.FromBase64String(auth["Basic ".Length..].Trim()));
            var idx = raw.IndexOf(':');
            if (idx <= 0) return false;
            var u = raw[..idx];
            var p = raw[(idx + 1)..];
            return string.Equals(u, Username, StringComparison.Ordinal)
                && string.Equals(p, Password, StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    private static string EnsureTrailingSlash(string p) =>
        p.EndsWith('/') ? p : p + "/";

    public void Dispose()
    {
        _cts.Cancel();
        try { _listener.Stop(); } catch { }
        try { _listener.Close(); } catch { }
        try { _acceptLoop.Wait(TimeSpan.FromSeconds(1)); } catch { }
        _cts.Dispose();
    }
}

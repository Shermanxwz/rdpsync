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

namespace _1RM.Service.Sync
{
    public enum SyncFile
    {
        Profiles,
        LegacyWithPasswords
    }

    public enum SyncDirection
    {
        Merge,
        Upload,
        Download
    }

    public static class SyncFileExtensions
    {
        public static string FileName(this SyncFile file) => file switch
        {
            SyncFile.Profiles => "rdpsync_profiles.json",
            SyncFile.LegacyWithPasswords => "rdpsync_devices.json",
            _ => "rdpsync_profiles.json"
        };
    }

    public sealed class WebDavSyncException : Exception
    {
        public int? StatusCode { get; }

        public WebDavSyncException(string message, int? statusCode = null) : base(message)
        {
            StatusCode = statusCode;
        }

        public static WebDavSyncException FromHttp(int code) => code switch
        {
            401 => new WebDavSyncException("WebDAV 认证失败 (HTTP 401)，请检查用户名或密码。", code),
            403 => new WebDavSyncException("WebDAV 权限不足 (HTTP 403)，请确认该目录允许读写。", code),
            404 => new WebDavSyncException("WebDAV 路径不存在 (HTTP 404)。", code),
            412 or 428 => new WebDavSyncException($"云端文件已变化或要求版本校验 (HTTP {code})，请重新读取后合并。", code),
            _ => new WebDavSyncException($"WebDAV 请求失败 (HTTP {code})。", code)
        };

        public static WebDavSyncException MissingFile(SyncFile file) =>
            new WebDavSyncException($"云端未找到 {file.FileName()}，请先执行“上传”或“双向合并”。", 404);

        public static WebDavSyncException InvalidFormat() =>
            new WebDavSyncException("云端同步文件格式无效，本机数据未做任何改动。");

        public static WebDavSyncException UnverifiedWrite(SyncFile file) =>
            new WebDavSyncException($"云端 {file.FileName()} 上传后回读校验不一致，本机数据未做任何改动，请稍后重试。");

        public static WebDavSyncException ConfigurationRequired() =>
            new WebDavSyncException("请先配置 WebDAV 地址、用户名与密码。");
    }

    /// <summary>
    /// Protocol-compatible port of com.rdp.sync.network.WebDavSyncService from rdpsync-android.
    /// Supports PROPFIND, recursive MKCOL, .rdpsync_webdav_test verification, schema v1 payloads,
    /// trailing whitespace padding for non-truncating WebDAV backends, and post-PUT read-back checks.
    /// </summary>
    public sealed class WebDavSyncService
    {
        private const string JsonMediaType = "application/json";
        internal const int MaxSyncBytes = 8 * 1024 * 1024;
        private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);
        private static readonly HttpClient SharedClient = new HttpClient(new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(15),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            AutomaticDecompression = DecompressionMethods.None,
            UseCookies = false,
            AllowAutoRedirect = false
        })
        {
            Timeout = TimeSpan.FromSeconds(30)
        };

        private readonly HttpClient _client;

        public WebDavSyncService(HttpClient? client = null)
        {
            _client = client ?? SharedClient;
        }

        public static string NormalizeCollectionUrl(string baseUrl)
        {
            if (string.IsNullOrWhiteSpace(baseUrl))
                throw WebDavSyncException.ConfigurationRequired();

            var trimmed = baseUrl.Trim().TrimEnd('/');
            foreach (SyncFile sf in Enum.GetValues(typeof(SyncFile)))
            {
                var suffix = "/" + sf.FileName();
                if (trimmed.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                {
                    trimmed = trimmed.Substring(0, trimmed.Length - suffix.Length);
                    break;
                }
            }

            var normalized = trimmed.TrimEnd('/') + "/";
            if (!Uri.TryCreate(normalized, UriKind.Absolute, out var uri)
                || (uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback))
                || !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            {
                throw new WebDavSyncException("WebDAV 需要 HTTPS；HTTP 仅限回环地址，不接受 URL 中的凭据、查询参数或片段。");
            }
            return normalized;
        }

        public static string BuildFileUrl(string baseUrl, SyncFile file) =>
            NormalizeCollectionUrl(baseUrl) + file.FileName();

        public async Task<string> TestConnectionAsync(
            string baseUrl,
            string username,
            string password,
            CancellationToken ct = default)
        {
            var cleanBaseUrl = NormalizeCollectionUrl(baseUrl);
            if (string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(password))
                throw WebDavSyncException.ConfigurationRequired();

            await EnsureCollectionExistsAsync(cleanBaseUrl, username, password, ct).ConfigureAwait(false);
            await VerifyReadWriteAsync(cleanBaseUrl, username, password, ct).ConfigureAwait(false);
            return "WebDAV 连接正常，目录可读写。";
        }

        // Only a merge uses validators. Bind the GET and PUT to the same credentials and file.
        private sealed class Snapshot(
            List<JObject> rows,
            bool missing,
            EntityTagHeaderValue? strongTag,
            int originalSize = 0,
            bool needsRepair = false)
        {
            public List<JObject> Rows { get; } = rows;
            public bool Missing { get; } = missing;
            public EntityTagHeaderValue? StrongTag { get; } = strongTag;
            public int OriginalSize { get; } = originalSize;
            public bool NeedsRepair { get; } = needsRepair;
        }

        internal async Task<T> MergeCloudAsync<T>(
            string baseUrl, string username, string password, SyncFile file,
            Func<List<JObject>, (JArray Payload, T Result)> merge, CancellationToken ct)
        {
            var previous = await ReadAsync(baseUrl, username, password, file, true, ct).ConfigureAwait(false);
            var (payload, result) = merge(previous.Rows);
            await WriteAsync(payload, baseUrl, username, password, file, ct, previous).ConfigureAwait(false);
            return result;
        }

        public Task<string> SyncToCloudAsync(
            JArray devices,
            string baseUrl,
            string username,
            string password,
            SyncFile file = SyncFile.Profiles,
            CancellationToken ct = default) =>
            WriteAsync(devices, baseUrl, username, password, file, ct, null);

        private async Task<string> WriteAsync(
            JArray devices, string baseUrl, string username, string password,
            SyncFile file, CancellationToken ct, Snapshot? previous)
        {
            var cleanBaseUrl = NormalizeCollectionUrl(baseUrl);
            await EnsureCollectionExistsAsync(cleanBaseUrl, username, password, ct).ConfigureAwait(false);

            var targetUrl = BuildFileUrl(cleanBaseUrl, file);
            int existingSize;
            if (previous != null)
            {
                existingSize = previous.Missing ? 0 : previous.OriginalSize;
            }
            else
            {
                var existing = await ReadRawAsync(targetUrl, username, password, ct).ConfigureAwait(false);
                existingSize = 0;
                if (existing is { } rawExisting)
                {
                    existingSize = rawExisting.Bytes.Length;
                    CryptographicOperations.ZeroMemory(rawExisting.Bytes);
                }
            }

            var payloadObj = new JObject
            {
                ["schema"] = 1,
                ["app"] = "RdpSync",
                ["updatedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                ["devices"] = devices
            };
            var payload = payloadObj.ToString(Formatting.Indented);
            var wireBytes = StrictUtf8.GetBytes(payload);
            if (existingSize > wireBytes.Length)
            {
                var padded = new byte[existingSize];
                Buffer.BlockCopy(wireBytes, 0, padded, 0, wireBytes.Length);
                Array.Fill(padded, (byte)' ', wireBytes.Length, existingSize - wireBytes.Length);
                CryptographicOperations.ZeroMemory(wireBytes);
                wireBytes = padded;
            }

            try
            {
                using (var req = CreateRequest(HttpMethod.Put, targetUrl, username, password))
                {
                    if (previous?.Missing == true) req.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Any);
                    else if (previous?.StrongTag is { } tag) req.Headers.IfMatch.Add(tag);
                    var content = new ByteArrayContent(wireBytes);
                    content.Headers.ContentType = new MediaTypeHeaderValue(JsonMediaType) { CharSet = "utf-8" };
                    req.Content = content;

                    using var resp = await SendSafeAsync(req, ct).ConfigureAwait(false);
                    EnsureDavSuccess(resp);
                }

                var verified = false;
                for (var attempt = 0; attempt < 3; attempt++)
                {
                    if (attempt > 0)
                        await Task.Delay(attempt * 250, ct).ConfigureAwait(false);
                    try
                    {
                        var stored = await ReadRawAsync(targetUrl, username, password, ct).ConfigureAwait(false);
                        if (stored is { } rawStored)
                        {
                            try
                            {
                                if (rawStored.Bytes.AsSpan().SequenceEqual(wireBytes))
                                {
                                    verified = true;
                                    break;
                                }
                            }
                            finally
                            {
                                CryptographicOperations.ZeroMemory(rawStored.Bytes);
                            }
                        }
                    }
                    catch (WebDavSyncException)
                    {
                    }
                }
                if (!verified)
                    throw WebDavSyncException.UnverifiedWrite(file);

                return $"Synced {devices.Count} devices";
            }
            finally
            {
                CryptographicOperations.ZeroMemory(wireBytes);
            }
        }

        public async Task<List<JObject>> SyncFromCloudAsync(
            string baseUrl,
            string username,
            string password,
            SyncFile file = SyncFile.Profiles,
            bool missingIsEmpty = false,
            CancellationToken ct = default) =>
            (await ReadAsync(baseUrl, username, password, file, missingIsEmpty, ct).ConfigureAwait(false)).Rows;

        private async Task<(byte[] Bytes, EntityTagHeaderValue? StrongTag)?> ReadRawAsync(
            string targetUrl, string username, string password, CancellationToken ct)
        {
            using var req = CreateRequest(HttpMethod.Get, targetUrl, username, password);
            req.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true, NoStore = true };
            req.Headers.TryAddWithoutValidation("Accept-Encoding", "identity");
            using var resp = await SendSafeAsync(req, ct).ConfigureAwait(false);

            if (resp.StatusCode == HttpStatusCode.NotFound)
                return null;

            if (!resp.IsSuccessStatusCode)
                throw WebDavSyncException.FromHttp((int)resp.StatusCode);

            if (resp.Content.Headers.ContentEncoding.Count != 0 || resp.Content.Headers.ContentRange is not null)
                throw WebDavSyncException.InvalidFormat();
            if (resp.Content.Headers.ContentLength > MaxSyncBytes)
                throw WebDavSyncException.InvalidFormat();

            using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var ms = new MemoryStream();
            var buf = new byte[16 * 1024];
            while (true)
            {
                var cap = Math.Min(buf.Length, MaxSyncBytes + 1 - (int)ms.Length);
                var n = await stream.ReadAsync(buf.AsMemory(0, cap), ct).ConfigureAwait(false);
                if (n == 0) break;
                if (ms.Length + n > MaxSyncBytes)
                    throw WebDavSyncException.InvalidFormat();
                ms.Write(buf, 0, n);
            }
            var validator = resp.Headers.ETag is { IsWeak: false } tag && tag.Tag != "*" ? tag : null;
            return (ms.ToArray(), validator);
        }

        private static (List<JObject> Rows, bool Repaired) DecodeDevicesWithRepair(byte[] bytes)
        {
            static List<JObject>? TryCandidate(byte[] raw, int length)
            {
                try
                {
                    var jsonStr = StrictUtf8.GetString(raw, 0, length);
                    var arr = ParseDevicesArray(jsonStr);
                    var result = new List<JObject>(arr.Count);
                    foreach (var token in arr)
                    {
                        if (token is not JObject obj)
                            return null;
                        result.Add(obj);
                    }
                    return result;
                }
                catch
                {
                    return null;
                }
            }

            if (TryCandidate(bytes, bytes.Length) is { } valid)
                return (valid, false);

            var attempts = 0;
            for (var len = Math.Min(64, bytes.Length / 2); len > 0; len--)
            {
                var end = bytes.Length - len;
                var last = end - 1;
                while (last >= 0 && bytes[last] is (byte)' ' or (byte)'\n' or (byte)'\r' or (byte)'\t')
                    last--;
                if (last < 0 || (bytes[last] != (byte)'}' && bytes[last] != (byte)']'))
                    continue;
                if (!bytes.AsSpan(end, len).SequenceEqual(bytes.AsSpan(end - len, len)))
                    continue;
                if (++attempts > 3)
                    break;
                if (TryCandidate(bytes, end) is { } repaired)
                    return (repaired, true);
            }

            throw WebDavSyncException.InvalidFormat();
        }

        private async Task<Snapshot> ReadAsync(
            string baseUrl, string username, string password, SyncFile file, bool missingIsEmpty, CancellationToken ct)
        {
            var cleanBaseUrl = NormalizeCollectionUrl(baseUrl);
            await EnsureCollectionExistsAsync(cleanBaseUrl, username, password, ct).ConfigureAwait(false);

            var targetUrl = BuildFileUrl(cleanBaseUrl, file);
            var raw = await ReadRawAsync(targetUrl, username, password, ct).ConfigureAwait(false);
            if (raw == null)
            {
                if (missingIsEmpty)
                    return new Snapshot(new List<JObject>(), true, null);
                throw WebDavSyncException.MissingFile(file);
            }

            var (bytes, validator) = raw.Value;
            try
            {
                var (rows, repaired) = DecodeDevicesWithRepair(bytes);
                return new Snapshot(rows, false, validator, bytes.Length, repaired);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(bytes);
            }
        }

        public static JArray ParseDevicesArray(string jsonStr)
        {
            try
            {
                var trimmed = (jsonStr ?? string.Empty).Trim();
                if (string.IsNullOrEmpty(trimmed))
                    throw WebDavSyncException.InvalidFormat();

                if (trimmed.StartsWith("{", StringComparison.Ordinal))
                {
                    var root = JObject.Parse(trimmed);
                    var devicesToken = root["devices"];
                    if (devicesToken is not JArray devicesArr)
                        throw WebDavSyncException.InvalidFormat();
                    return devicesArr;
                }

                if (trimmed.StartsWith("[", StringComparison.Ordinal))
                {
                    return JArray.Parse(trimmed);
                }

                throw WebDavSyncException.InvalidFormat();
            }
            catch (WebDavSyncException)
            {
                throw;
            }
            catch
            {
                // Never echo raw JSON text because it may contain passwords.
                throw WebDavSyncException.InvalidFormat();
            }
        }

        private async Task VerifyReadWriteAsync(string cleanBaseUrl, string username, string password, CancellationToken ct)
        {
            var testUrl = cleanBaseUrl + ".rdpsync_webdav_test-" + Guid.NewGuid().ToString("N");
            var marker = Guid.NewGuid().ToString("N");
            using var putReq = CreateRequest(HttpMethod.Put, testUrl, username, password);
            putReq.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Any);
            putReq.Content = new StringContent(marker, Encoding.UTF8, "text/plain");
            using var putResp = await SendSafeAsync(putReq, ct).ConfigureAwait(false);
            EnsureDavSuccess(putResp);

            using var getReq = CreateRequest(HttpMethod.Get, testUrl, username, password);
            using var getResp = await SendSafeAsync(getReq, ct).ConfigureAwait(false);
            EnsureDavSuccess(getResp);
            if (await getResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false) != marker)
                throw WebDavSyncException.InvalidFormat();

            // A failed write or mismatched response must never lead to DELETE.
            using var delReq = CreateRequest(HttpMethod.Delete, testUrl, username, password);
            if (getResp.Headers.ETag is { IsWeak: false } tag && tag.Tag != "*")
                delReq.Headers.IfMatch.Add(tag);
            using var delResp = await SendSafeAsync(delReq, ct).ConfigureAwait(false);
            EnsureDavSuccess(delResp);
        }

        private async Task EnsureCollectionExistsAsync(string cleanBaseUrl, string username, string password, CancellationToken ct)
        {
            var initialCheck = await PropfindAsync(cleanBaseUrl, username, password, ct).ConfigureAwait(false);
            if (initialCheck.Ok)
                return;
            if (initialCheck.StatusCode != 404)
                throw WebDavSyncException.FromHttp(initialCheck.StatusCode);

            var uri = new Uri(cleanBaseUrl);
            var authorityPrefix = $"{uri.Scheme}://{uri.Authority}";
            var path = uri.AbsolutePath;
            for (var end = 1; end < path.Length; end++)
            {
                if (path[end] != '/' || path[end - 1] == '/') continue;
                var currentUrl = authorityPrefix + path[..(end + 1)];
                var probe = await PropfindAsync(currentUrl, username, password, ct).ConfigureAwait(false);
                if (!probe.Ok && probe.StatusCode != 404)
                    throw WebDavSyncException.FromHttp(probe.StatusCode);

                if (!probe.Ok)
                {
                    using var mkcolReq = CreateRequest(new HttpMethod("MKCOL"), currentUrl, username, password);
                    using var mkcolResp = await SendSafeAsync(mkcolReq, ct).ConfigureAwait(false);
                    int code = (int)mkcolResp.StatusCode;
                    if (code != 201 && code != 204 && code != 405 && !mkcolResp.IsSuccessStatusCode)
                    {
                        throw WebDavSyncException.FromHttp(code);
                    }
                }
            }

            var finalCheck = await PropfindAsync(cleanBaseUrl, username, password, ct).ConfigureAwait(false);
            if (!finalCheck.Ok)
                throw WebDavSyncException.FromHttp(finalCheck.StatusCode);
        }

        private async Task<(bool Ok, int StatusCode)> PropfindAsync(string url, string username, string password, CancellationToken ct)
        {
            const string body = "<?xml version=\"1.0\" encoding=\"utf-8\" ?>\n<d:propfind xmlns:d=\"DAV:\"><d:prop><d:resourcetype/></d:prop></d:propfind>";
            using var req = CreateRequest(new HttpMethod("PROPFIND"), url, username, password);
            req.Headers.TryAddWithoutValidation("Depth", "0");
            req.Content = new StringContent(body, Encoding.UTF8, "application/xml");

            using var resp = await SendSafeAsync(req, ct).ConfigureAwait(false);
            int code = (int)resp.StatusCode;
            bool ok = resp.IsSuccessStatusCode || code == 207 || code == 201 || code == 204;
            return (ok, code);
        }

        private async Task<HttpResponseMessage> SendSafeAsync(HttpRequestMessage request, CancellationToken ct)
        {
            try
            {
                return await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new WebDavSyncException("WebDAV 连接超时，请检查网络或服务器地址。");
            }
            catch (HttpRequestException)
            {
                throw new WebDavSyncException("无法连接到 WebDAV 服务器，请检查 URL 与网络连通性。");
            }
        }

        private static HttpRequestMessage CreateRequest(HttpMethod method, string url, string username, string password)
        {
            if (string.IsNullOrWhiteSpace(username) || username.Contains(':') || username.Any(char.IsControl))
                throw WebDavSyncException.ConfigurationRequired();
            var req = new HttpRequestMessage(method, url);
            var rawCreds = Encoding.UTF8.GetBytes($"{username}:{password}");
            try
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(rawCreds));
            }
            finally
            {
                CryptographicOperations.ZeroMemory(rawCreds);
            }
            return req;
        }

        private static void EnsureDavSuccess(HttpResponseMessage resp)
        {
            int code = (int)resp.StatusCode;
            if (!resp.IsSuccessStatusCode && code != 207 && code != 201 && code != 204)
                throw WebDavSyncException.FromHttp(code);
        }
    }
}

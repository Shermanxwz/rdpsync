using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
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

        public static WebDavSyncException ConfigurationRequired() =>
            new WebDavSyncException("请先配置 WebDAV 地址、用户名与密码。");
    }

    /// <summary>
    /// Protocol-compatible port of com.rdp.sync.network.WebDavSyncService from rdpsync-android.
    /// Supports PROPFIND, recursive MKCOL, .rdpsync_webdav_test verification, and schema v1 payloads.
    /// </summary>
    public sealed class WebDavSyncService
    {
        private const string JsonMediaType = "application/json";
        private static readonly HttpClient SharedClient = new HttpClient(new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(15),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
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
        private sealed class Snapshot(List<JObject> rows, bool missing, EntityTagHeaderValue? strongTag)
        {
            public List<JObject> Rows { get; } = rows;
            public bool Missing { get; } = missing;
            public EntityTagHeaderValue? StrongTag { get; } = strongTag;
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

            var payloadObj = new JObject
            {
                ["schema"] = 1,
                ["app"] = "RdpSync",
                ["updatedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                ["devices"] = devices
            };
            var payload = payloadObj.ToString(Formatting.Indented);
            var targetUrl = BuildFileUrl(cleanBaseUrl, file);

            using var req = CreateRequest(HttpMethod.Put, targetUrl, username, password);
            if (previous?.Missing == true) req.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Any);
            else if (previous?.StrongTag is { } tag) req.Headers.IfMatch.Add(tag);
            req.Content = new StringContent(payload, Encoding.UTF8, JsonMediaType);

            using var resp = await SendSafeAsync(req, ct).ConfigureAwait(false);
            EnsureDavSuccess(resp);
            return $"Synced {devices.Count} devices";
        }

        public async Task<List<JObject>> SyncFromCloudAsync(
            string baseUrl,
            string username,
            string password,
            SyncFile file = SyncFile.Profiles,
            bool missingIsEmpty = false,
            CancellationToken ct = default) =>
            (await ReadAsync(baseUrl, username, password, file, missingIsEmpty, ct).ConfigureAwait(false)).Rows;

        private async Task<Snapshot> ReadAsync(
            string baseUrl, string username, string password, SyncFile file, bool missingIsEmpty, CancellationToken ct)
        {
            var cleanBaseUrl = NormalizeCollectionUrl(baseUrl);
            await EnsureCollectionExistsAsync(cleanBaseUrl, username, password, ct).ConfigureAwait(false);

            var targetUrl = BuildFileUrl(cleanBaseUrl, file);
            using var req = CreateRequest(HttpMethod.Get, targetUrl, username, password);
            using var resp = await SendSafeAsync(req, ct).ConfigureAwait(false);

            if (resp.StatusCode == HttpStatusCode.NotFound)
            {
                if (missingIsEmpty)
                    return new Snapshot(new List<JObject>(), true, null);
                throw WebDavSyncException.MissingFile(file);
            }

            if (!resp.IsSuccessStatusCode)
                throw WebDavSyncException.FromHttp((int)resp.StatusCode);

            var jsonStr = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var arr = ParseDevicesArray(jsonStr);
            var result = new List<JObject>(arr.Count);
            foreach (var token in arr)
            {
                if (token is not JObject obj)
                    throw WebDavSyncException.InvalidFormat();
                result.Add(obj);
            }
            var validator = resp.Headers.ETag is { IsWeak: false } tag && tag.Tag != "*" ? tag : null;
            return new Snapshot(result, false, validator);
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
            if (initialCheck.StatusCode is 401 or 403)
                throw WebDavSyncException.FromHttp(initialCheck.StatusCode);

            var uri = new Uri(cleanBaseUrl);
            var authorityPrefix = $"{uri.Scheme}://{uri.Authority}";
            var segments = uri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
            var currentPath = "/";

            foreach (var seg in segments)
            {
                currentPath = currentPath.TrimEnd('/') + "/" + seg + "/";
                var currentUrl = authorityPrefix + currentPath;
                var probe = await PropfindAsync(currentUrl, username, password, ct).ConfigureAwait(false);
                if (probe.StatusCode is 401 or 403)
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
                return await _client.SendAsync(request, ct).ConfigureAwait(false);
            }
            catch (TaskCanceledException)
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
            req.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(rawCreds));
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

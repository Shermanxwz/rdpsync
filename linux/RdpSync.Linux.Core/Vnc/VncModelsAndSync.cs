// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using RdpSync.Linux.Core.Platform;
using RdpSync.Linux.Core.Security;
using RdpSync.Linux.Core.Sync;

namespace RdpSync.Linux.Core.Vnc;

public enum VncSyncMode
{
    Merge,
    Upload,
    Download,
}

public interface IVncCertificateVerifier
{
    bool Pinned { get; }
    void Verify(string fingerprint);
}

public sealed class VncPinRequired(string key, string? previous, string presented)
    : AuthenticationException("请核对 VNC TLS 证书。")
{
    public string Key { get; } = key;
    public string? Previous { get; } = previous;
    public string Presented { get; } = presented;
}

public sealed class VncDavRecheckFailed : InvalidOperationException
{
    public VncDavRecheckFailed() : base("无法核实 WebDAV 文件版本，未上传。请重新同步。") { }
}

public sealed record VncProfile
{
    public string Id { get; init; } = Guid.NewGuid().ToString("D");
    public string Name { get; init; } = string.Empty;
    public string ConnectionMode { get; init; } = "direct";
    public string Host { get; init; } = string.Empty;
    public int Port { get; init; } = 5900;
    public string? SshProfileId { get; init; }
    public string Username { get; init; } = string.Empty;
    public string TargetOs { get; init; } = "generic";
    public bool ViewOnly { get; init; }
    public string ScaleMode { get; init; } = "fit";
    public string QualityPreset { get; init; } = "auto";
    public bool ClipboardSync { get; init; }
    public string InputMode { get; init; } = "touch";
    public string Group { get; init; } = string.Empty;
    public IReadOnlyList<string> Tags { get; init; } = Array.Empty<string>();
    public int SortOrder { get; init; }

    public bool Tunneled => ConnectionMode == "ssh_tunnel";
    public string Address => Host.Contains(':') ? $"[{Host}]:{Port}" : $"{Host}:{Port}";
    public string OsLabel => TargetOs switch
    {
        "ios" => "iPhone",
        "macos" => "macOS",
        "linux" => "Linux",
        _ => "通用"
    };

    public string Binding => string.Join(
        "\0",
        ConnectionMode,
        Host,
        Port.ToString(CultureInfo.InvariantCulture),
        SshProfileId ?? string.Empty,
        Username);

    public static bool IsCanonicalUuid(string? v) =>
        Guid.TryParseExact(v, "D", out var id) && id.ToString("D") == v;

    public static IReadOnlyList<VncProfile> Sort(IEnumerable<VncProfile> rows) =>
        rows.OrderBy(p => p.SortOrder).ThenBy(p => p.Id, StringComparer.Ordinal).ToArray();

    private static bool ValidHost(string? host)
    {
        if (host is not { Length: >= 1 and <= 253 }) return false;
        if (host.Contains(':'))
            return Regex.IsMatch(host, @"\A[A-Fa-f0-9:.]+\z") && IPAddress.TryParse(host, out _);
        var name = host.EndsWith('.') ? host[..^1] : host;
        return name.Split('.').All(label => Regex.IsMatch(label, @"\A[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?\z"));
    }

    public void Validate()
    {
        static bool Text(string value, int max) => value != null && value.Length <= max && !value.Any(char.IsControl);
        if (!IsCanonicalUuid(Id)
            || string.IsNullOrWhiteSpace(Name) || !Text(Name, 128)
            || ConnectionMode is not ("direct" or "ssh_tunnel")
            || (Tunneled ? !IsCanonicalUuid(SshProfileId) : SshProfileId != null)
            || !ValidHost(Host)
            || Port is < 1 or > 65535
            || !Text(Username, 128)
            || TargetOs is not ("generic" or "ios" or "macos" or "linux")
            || ScaleMode is not ("fit" or "fill" or "original")
            || QualityPreset is not ("auto" or "balanced" or "high" or "low")
            || InputMode is not ("touch" or "trackpad")
            || SortOrder is < 0 or > 1_000_000
            || !Text(Group, 128)
            || Tags.Count > 32
            || Tags.Any(t => string.IsNullOrWhiteSpace(t) || !Text(t, 64)))
        {
            throw new FormatException("VNC 设备配置无效，请检查地址、端口、名称与 SSH 主机。");
        }
    }
}

public sealed class VncDeviceDocument(
    IReadOnlyList<VncProfile> profiles,
    IReadOnlyDictionary<string, string> passwords)
{
    public const string FileName = "rdpsync_vnc_devices.json";
    public const int MaxBytes = 4 * 1024 * 1024;

    public IReadOnlyList<VncProfile> Profiles { get; } = VncProfile.Sort(profiles);
    public IReadOnlyDictionary<string, string> Passwords { get; } = ValidateAndCopy(profiles, passwords);

    private static IReadOnlyDictionary<string, string> ValidateAndCopy(
        IReadOnlyList<VncProfile> rows,
        IReadOnlyDictionary<string, string> pw)
    {
        _ = VncProfileCodec.Write(rows, pw);
        return new Dictionary<string, string>(pw, StringComparer.Ordinal);
    }

    public string Encode() => VncProfileCodec.Write(Profiles, Passwords);
    public static VncDeviceDocument Decode(string payload) => VncProfileCodec.Read(payload, true);
}

public static class VncProfileCodec
{
    public const string FileName = "rdpsync_vnc_profiles.json";
    public const int MaxBytes = 2 * 1024 * 1024;
    private const string MetadataFormat = "rdpsync-vnc-profiles";
    private const string DevicesFormat = "rdpsync-vnc-devices";
    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);

    public static string Encode(IReadOnlyList<VncProfile> rows) => Write(rows, null);
    public static IReadOnlyList<VncProfile> Decode(string payload) => Read(payload, false).Profiles;

    private static void Require(bool value)
    {
        if (!value) throw new FormatException("VNC 文件无效。");
    }

    private static string Quote(string s)
    {
        var b = new StringBuilder("\"");
        foreach (var c in s)
        {
            if (c is '"' or '\\') b.Append('\\').Append(c);
            else if (c < 32) b.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
            else b.Append(c);
        }
        return b.Append('"').ToString();
    }

    public static string Row(VncProfile p)
    {
        p.Validate();
        return new StringBuilder("{\"id\":").Append(Quote(p.Id))
            .Append(",\"name\":").Append(Quote(p.Name))
            .Append(",\"connectionMode\":").Append(Quote(p.ConnectionMode))
            .Append(",\"host\":").Append(Quote(p.Host))
            .Append(",\"port\":").Append(p.Port.ToString(CultureInfo.InvariantCulture))
            .Append(",\"sshProfileId\":").Append(p.SshProfileId == null ? "null" : Quote(p.SshProfileId))
            .Append(",\"username\":").Append(Quote(p.Username))
            .Append(",\"targetOs\":").Append(Quote(p.TargetOs))
            .Append(",\"viewOnly\":").Append(p.ViewOnly ? "true" : "false")
            .Append(",\"scaleMode\":").Append(Quote(p.ScaleMode))
            .Append(",\"qualityPreset\":").Append(Quote(p.QualityPreset))
            .Append(",\"clipboardSync\":").Append(p.ClipboardSync ? "true" : "false")
            .Append(",\"inputMode\":").Append(Quote(p.InputMode))
            .Append(",\"group\":").Append(Quote(p.Group))
            .Append(",\"tags\":[").AppendJoin(',', p.Tags.Select(Quote))
            .Append("],\"sortOrder\":").Append(p.SortOrder.ToString(CultureInfo.InvariantCulture))
            .Append('}')
            .ToString();
    }

    internal static string Write(IReadOnlyList<VncProfile> rows, IReadOnlyDictionary<string, string>? passwords)
    {
        Require(rows.Count <= 500);
        var ids = rows.Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
        Require(ids.Count == rows.Count);
        var body = ",\"schema\":1,\"profiles\":[" + string.Join(",", VncProfile.Sort(rows).Select(Row)) + "]";
        var metadata = "{\"format\":" + Quote(MetadataFormat) + body + "}";
        Require(Utf8.GetByteCount(metadata) <= MaxBytes);
        if (passwords == null) return metadata;
        var entries = passwords.OrderBy(p => p.Key, StringComparer.Ordinal).Select(pair =>
        {
            Require(ids.Contains(pair.Key) && Utf8.GetByteCount(pair.Value) is >= 1 and <= 4096);
            return Quote(pair.Key) + ":" + Quote(pair.Value);
        });
        var wire = "{\"format\":" + Quote(DevicesFormat) + body + ",\"passwords\":{" + string.Join(",", entries) + "}}";
        Require(Utf8.GetByteCount(wire) <= VncDeviceDocument.MaxBytes);
        return wire;
    }

    private static void Fields(JsonElement obj, int count)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in obj.EnumerateObject())
            Require(names.Add(property.Name) && names.Count <= count);
        Require(names.Count == count);
    }

    private static string Text(JsonElement e) => e.GetString() ?? throw new FormatException();

    private static VncProfile ParseProfile(JsonElement obj)
    {
        Fields(obj, 16);
        string S(string k) => Text(obj.GetProperty(k));
        var tags = obj.GetProperty("tags");
        Require(tags.GetArrayLength() <= 32);
        return new VncProfile
        {
            Id = S("id"),
            Name = S("name"),
            ConnectionMode = S("connectionMode"),
            Host = S("host"),
            Port = obj.GetProperty("port").GetInt32(),
            SshProfileId = obj.GetProperty("sshProfileId").GetString(),
            Username = S("username"),
            TargetOs = S("targetOs"),
            ViewOnly = obj.GetProperty("viewOnly").GetBoolean(),
            ScaleMode = S("scaleMode"),
            QualityPreset = S("qualityPreset"),
            ClipboardSync = obj.GetProperty("clipboardSync").GetBoolean(),
            InputMode = S("inputMode"),
            Group = S("group"),
            Tags = tags.EnumerateArray().Select(Text).ToArray(),
            SortOrder = obj.GetProperty("sortOrder").GetInt32(),
        };
    }

    internal static VncDeviceDocument Read(string payload, bool devices)
    {
        try
        {
            Require(Utf8.GetByteCount(payload) <= (devices ? VncDeviceDocument.MaxBytes : MaxBytes));
            using var json = JsonDocument.Parse(payload, new JsonDocumentOptions
            {
                MaxDepth = 6,
                CommentHandling = JsonCommentHandling.Disallow,
                AllowTrailingCommas = false,
            });
            var root = json.RootElement;
            Fields(root, devices ? 4 : 3);
            Require(root.GetProperty("schema").GetInt32() == 1
                && Text(root.GetProperty("format")) == (devices ? DevicesFormat : MetadataFormat));
            var array = root.GetProperty("profiles");
            Require(array.GetArrayLength() <= 500);
            var rows = VncProfile.Sort(array.EnumerateArray().Select(ParseProfile));
            var passwords = new Dictionary<string, string>(StringComparer.Ordinal);
            if (devices)
            {
                foreach (var p in root.GetProperty("passwords").EnumerateObject())
                    Require(passwords.TryAdd(p.Name, Text(p.Value)) && passwords.Count <= 500);
            }
            _ = Write(rows, devices ? passwords : null);
            return new VncDeviceDocument(rows, passwords);
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or FormatException or InvalidOperationException or ArgumentException or OverflowException)
        {
            throw new FormatException("VNC 文件无效。");
        }
    }
}

public sealed class VncProfileDav
{
    public const string FileName = VncProfileCodec.FileName;
    public const int MaxBodyBytes = VncProfileCodec.MaxBytes;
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

    private readonly Uri _target;
    private readonly Uri _deviceTarget;
    private readonly object _scope = new();
    private readonly object _deviceScope = new();
    private readonly string _accountName;
    private readonly AuthenticationHeaderValue _authorization;
    private readonly HttpClient _client;

    public string Destination => _target.AbsoluteUri;
    public string PasswordDestination => _deviceTarget.AbsoluteUri;

    public sealed class Snapshot
    {
        private readonly object _scope;

        public Snapshot(
            object scope,
            bool exists,
            IReadOnlyList<VncProfile> profiles,
            string? tag,
            IReadOnlyDictionary<string, string>? passwords = null,
            byte[]? bodyHash = null,
            int originalSize = 0,
            bool needsRepair = false)
        {
            _scope = scope;
            Exists = exists;
            Profiles = Array.AsReadOnly(profiles.ToArray());
            Tag = tag;
            BodyHash = bodyHash;
            Passwords = passwords ?? new Dictionary<string, string>(StringComparer.Ordinal);
            OriginalSize = originalSize;
            NeedsRepair = needsRepair;
        }

        internal bool BelongsTo(object scope) => ReferenceEquals(_scope, scope);
        public bool Exists { get; }
        public IReadOnlyList<VncProfile> Profiles { get; }
        public IReadOnlyDictionary<string, string> Passwords { get; }
        public byte[]? BodyHash { get; }
        public int OriginalSize { get; }
        public bool NeedsRepair { get; }
        public bool CanUpdate => !Exists || Tag is not null || BodyHash is not null;
        public string? Tag { get; }
    }

    public VncProfileDav(string baseUrl, string username, string password)
        : this(baseUrl, username, password, SharedClient) { }

    public VncProfileDav(string baseUrl, string username, string password, HttpClient client)
    {
        if (string.IsNullOrWhiteSpace(username) || username.Contains(':') || string.IsNullOrEmpty(password))
            throw WebDavSyncException.ConfigurationRequired();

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
        _client = client ?? SharedClient;
    }

    public string PersistentScopeId(bool devices)
    {
        if (_accountName.Length > 256 || _accountName.Any(char.IsControl))
            throw new WebDavSyncException("Persistent VNC profile sync requires an HTTPS WebDAV configuration and a valid account.");
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            "RdpSync VNC metadata scope v1\0" + (devices ? PasswordDestination : Destination) + "\0" + _accountName)));
    }

    public Task<Snapshot> DownloadAsync(CancellationToken ct = default, bool replaceDamaged = false)
        => DownloadCoreAsync(false, replaceDamaged, ct);

    public Task<Snapshot> DownloadDevicesAsync(CancellationToken ct = default, bool replaceDamaged = false)
        => DownloadCoreAsync(true, replaceDamaged, ct);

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

    private async Task<Snapshot> DownloadCoreAsync(bool devices, bool replaceDamaged, CancellationToken ct)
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

            var trimmedLen = body.Length;
            while (trimmedLen > 0 && body[trimmedLen - 1] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
                trimmedLen--;

            var attempts = 0;
            for (var len = Math.Min(64, trimmedLen / 2); len > 0; len--)
            {
                var end = trimmedLen - len;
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
        finally
        {
            CryptographicOperations.ZeroMemory(body);
        }
    }

    public Task UploadAsync(Snapshot snapshot, IReadOnlyList<VncProfile> profiles, CancellationToken ct = default)
        => UploadCoreAsync(snapshot, false, () => VncProfileCodec.Encode(profiles), ct);

    public Task UploadDevicesAsync(Snapshot snapshot, VncDeviceDocument document, CancellationToken ct = default)
        => UploadCoreAsync(snapshot, true, document.Encode, ct);

    private async Task UploadCoreAsync(Snapshot snapshot, bool devices, Func<string> encode, CancellationToken ct)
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
        try
        {
            await PutAsync(snapshot, devices, payload, ct).ConfigureAwait(false);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(payload);
        }
    }

    private async Task PutAsync(Snapshot snapshot, bool devices, byte[] payload, CancellationToken ct)
    {
        var limit = devices ? VncDeviceDocument.MaxBytes : MaxBodyBytes;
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
                        try
                        {
                            current = await DownloadCoreAsync(devices, snapshot.NeedsRepair, ct).ConfigureAwait(false);
                        }
                        catch (Exception e) when (e is IOException or HttpRequestException or WebDavSyncException or OperationCanceledException)
                        {
                            throw new VncDavRecheckFailed();
                        }
                        if (!current.Exists || current.BodyHash is null || snapshot.BodyHash is null ||
                            !CryptographicOperations.FixedTimeEquals(snapshot.BodyHash, current.BodyHash))
                        {
                            throw new WebDavSyncException("VNC WebDAV 文件已变更，请重新同步。", 412);
                        }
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

public sealed record VncAncestor(string Metadata, Dictionary<string, string> Hashes);

public sealed class VncState
{
    public IReadOnlyList<VncProfile> Profiles { get; private init; } = Array.Empty<VncProfile>();
    public Dictionary<string, string> Passwords { get; private init; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> Bindings { get; init; } = new(StringComparer.Ordinal);
    public Dictionary<string, VncAncestor> Ancestors { get; init; } = new(StringComparer.Ordinal);

    public static string Digest(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    public static WebDavSyncException Conflict() =>
        new("VNC 存在并发修改或设备标识与端点不一致，请核对后重试。", 412);

    public VncState Update(
        IReadOnlyList<VncProfile> rows,
        IReadOnlyDictionary<string, string>? passwords = null,
        Dictionary<string, VncAncestor>? history = null,
        IEnumerable<VncProfile>? observed = null)
    {
        var ids = rows.Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
        var retained = (passwords ?? Passwords)
            .Where(p => ids.Contains(p.Key))
            .ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
        _ = new VncDeviceDocument(rows, retained).Encode();

        var bindings = new Dictionary<string, string>(Bindings, StringComparer.Ordinal);
        foreach (var p in Profiles.Concat(observed ?? Array.Empty<VncProfile>()).Concat(rows))
        {
            var hash = Digest(p.Binding);
            if (!bindings.TryAdd(p.Id, hash) && bindings[p.Id] != hash)
                throw Conflict();
        }
        if (bindings.Count > 4096 || (history ?? Ancestors).Count > 8)
            throw new FormatException("本地 VNC 记录已达上限。");

        return new VncState
        {
            Profiles = VncProfile.Sort(rows),
            Passwords = retained,
            Bindings = bindings,
            Ancestors = history ?? Ancestors,
        };
    }

    public VncState Upsert(VncProfile row, string? password)
    {
        var old = Profiles.FirstOrDefault(p => p.Id == row.Id);
        var order = old?.SortOrder ?? (Profiles.Select(p => p.SortOrder).DefaultIfEmpty(-1).Max() + 1);
        var rows = Profiles.Where(p => p.Id != row.Id).Append(row with { SortOrder = order });
        if (order > 1_000_000)
            rows = rows.Select((p, i) => p with { SortOrder = i });

        var secrets = new Dictionary<string, string>(Passwords, StringComparer.Ordinal);
        if (password == string.Empty) secrets.Remove(row.Id);
        else if (password != null) secrets[row.Id] = password;
        return Update(rows.ToArray(), secrets);
    }
}

public static class VncSyncCoordinator
{
    private static string? Hash(string? value) => value == null ? null : VncState.Digest(value);
    private static string? Key(VncProfile? p) => p == null ? null : VncProfileCodec.Row(p);

    private static bool KeepLocal(string? before, string? local, string? remote)
    {
        if (local == remote || remote == before) return true;
        if (local == before) return false;
        throw VncState.Conflict();
    }

    public static async Task<VncState> ReconcileAsync(
        VncState state,
        VncProfileDav dav,
        VncSyncMode mode,
        bool devices,
        Func<VncState, Action> prepareCommit,
        CancellationToken ct = default)
    {
        var replaceDamaged = mode == VncSyncMode.Upload && state.Profiles.Count > 0;
        var snapshot = await (devices
            ? dav.DownloadDevicesAsync(ct, replaceDamaged)
            : dav.DownloadAsync(ct, replaceDamaged)).ConfigureAwait(false);

        var scope = dav.PersistentScopeId(devices);
        var ancestor = state.Ancestors.GetValueOrDefault(scope);
        if (!snapshot.Exists && (ancestor != null || mode == VncSyncMode.Download))
            throw VncState.Conflict();

        var before = (ancestor == null ? Array.Empty<VncProfile>() : VncProfileCodec.Decode(ancestor.Metadata))
            .ToDictionary(p => p.Id, StringComparer.Ordinal);
        var local = state.Profiles.ToDictionary(p => p.Id, StringComparer.Ordinal);
        var remote = snapshot.Profiles.ToDictionary(p => p.Id, StringComparer.Ordinal);

        var next = new List<VncProfile>();
        var secrets = new Dictionary<string, string>(state.Passwords, StringComparer.Ordinal);
        foreach (var id in before.Keys.Union(local.Keys).Union(remote.Keys))
        {
            var ours = local.GetValueOrDefault(id);
            var theirs = remote.GetValueOrDefault(id);
            var row = mode switch
            {
                VncSyncMode.Upload => ours,
                VncSyncMode.Download => theirs ?? ours,
                _ => KeepLocal(Key(before.GetValueOrDefault(id)), Key(ours), Key(theirs)) ? ours : theirs,
            };

            if (devices && mode != VncSyncMode.Upload)
            {
                var l = secrets.GetValueOrDefault(id);
                var r = snapshot.Passwords.GetValueOrDefault(id);
                var value = mode == VncSyncMode.Download
                    ? r ?? l
                    : KeepLocal(ancestor?.Hashes.GetValueOrDefault(id), Hash(l), Hash(r)) ? l : r;
                if (value != null && row == null)
                    throw VncState.Conflict();
                if (value == null) secrets.Remove(id);
                else secrets[id] = value;
            }
            if (row != null) next.Add(row);
        }

        var merged = state.Update(next, secrets, observed: snapshot.Profiles);
        var changed = VncProfileCodec.Encode(merged.Profiles) != VncProfileCodec.Encode(snapshot.Profiles)
            || (devices && (merged.Passwords.Count != snapshot.Passwords.Count
                || merged.Passwords.Any(p => snapshot.Passwords.GetValueOrDefault(p.Key) != p.Value)));

        var push = mode != VncSyncMode.Download
            && (snapshot.NeedsRepair || changed || (!snapshot.Exists && mode == VncSyncMode.Upload));

        var history = new Dictionary<string, VncAncestor>(state.Ancestors, StringComparer.Ordinal);
        if (snapshot.Exists || push)
        {
            history[scope] = new VncAncestor(
                VncProfileCodec.Encode(push ? merged.Profiles : snapshot.Profiles),
                devices
                    ? (push ? merged.Passwords : snapshot.Passwords)
                        .ToDictionary(p => p.Key, p => VncState.Digest(p.Value), StringComparer.Ordinal)
                    : new Dictionary<string, string>(StringComparer.Ordinal));
        }

        var updated = merged.Update(merged.Profiles, history: history);
        var commit = prepareCommit(updated);
        if (push)
        {
            if (devices)
                await dav.UploadDevicesAsync(snapshot, new VncDeviceDocument(updated.Profiles, updated.Passwords), ct).ConfigureAwait(false);
            else
                await dav.UploadAsync(snapshot, updated.Profiles, ct).ConfigureAwait(false);
        }
        commit();
        return updated;
    }
}

public sealed class LocalVncProfiles
{
    private const int MaxBytes = 64 * 1024 * 1024;
    private const string Prefix = "RdpSync.VNC.v1\n";
    private static readonly byte[] CatalogEntropy = Encoding.UTF8.GetBytes("RdpSync.Linux.Vnc.Catalog.v1");

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly LinuxSecretProtector _protector;

    public string DirectoryPath { get; }
    public string FilePath { get; }

    private sealed record Catalog(
        string Documents,
        Dictionary<string, string> Bindings,
        Dictionary<string, VncAncestor> Ancestors);

    public LocalVncProfiles(string directory, LinuxSecretProtector protector)
    {
        DirectoryPath = directory ?? throw new ArgumentNullException(nameof(directory));
        _protector = protector ?? throw new ArgumentNullException(nameof(protector));
        FilePath = Path.Combine(directory, "vnc-catalog.bin");
    }

    public VncState Read()
    {
        var file = new FileInfo(FilePath);
        if (!file.Exists) return new VncState();
        if (file.Length > MaxBytes) throw new InvalidDataException("VNC 存储文件超过大小限制。");

        var text = _protector.UnprotectString(File.ReadAllText(FilePath, Encoding.UTF8), out var unavailable, CatalogEntropy);
        if (unavailable || !text.StartsWith(Prefix, StringComparison.Ordinal))
            throw new InvalidDataException("无法解密本机 VNC 设备目录。");

        var local = JsonSerializer.Deserialize<Catalog>(text[Prefix.Length..])
            ?? throw new InvalidDataException("本机 VNC 目录格式损坏。");
        var doc = VncDeviceDocument.Decode(local.Documents);
        return new VncState
        {
            Bindings = local.Bindings ?? new Dictionary<string, string>(StringComparer.Ordinal),
            Ancestors = local.Ancestors ?? new Dictionary<string, VncAncestor>(StringComparer.Ordinal),
        }.Update(
            doc.Profiles,
            doc.Passwords,
            observed: (local.Ancestors?.Values ?? Enumerable.Empty<VncAncestor>())
                .SelectMany(a => VncProfileCodec.Decode(a.Metadata)));
    }

    private Action Prepare(VncState state)
    {
        var catalog = new Catalog(
            new VncDeviceDocument(state.Profiles, state.Passwords).Encode(),
            state.Bindings,
            state.Ancestors);
        var envelope = _protector.ProtectString(Prefix + JsonSerializer.Serialize(catalog), CatalogEntropy);
        if (envelope.Length > MaxBytes)
            throw new InvalidDataException("VNC 目录数据过大。");

        return () =>
        {
            RdpSyncPaths.CreatePrivateDirectory(DirectoryPath);
            AtomicWriteOwnerOnly(FilePath, envelope);
        };
    }

    public void Edit(Func<VncState, VncState> change)
    {
        if (!_gate.Wait(TimeSpan.FromSeconds(5)))
            throw new InvalidOperationException("正在同步 VNC，请稍后重试。");
        try
        {
            Prepare(change(Read()))();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<VncState> SyncAsync(
        VncProfileDav dav,
        VncSyncMode mode,
        bool passwords,
        CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await VncSyncCoordinator.ReconcileAsync(Read(), dav, mode, passwords, Prepare, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    internal static void AtomicWriteOwnerOnly(string path, string content)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            RdpSyncPaths.CreatePrivateDirectory(dir);
        var tmp = Path.Combine(dir ?? ".", $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(tmp, content, new UTF8Encoding(false, true));
            LinuxSecretProtector.EnforceOwnerOnlyFileMode(tmp);
            File.Move(tmp, path, overwrite: true);
            LinuxSecretProtector.EnforceOwnerOnlyFileMode(path);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }
}

public sealed class VncCertificatePins(string directory, VncProfile profile) : IVncCertificateVerifier
{
    private static readonly object Gate = new();
    private readonly string _key = VncState.Digest(profile.Id + "\0" + profile.Binding);
    private string PinFile => Path.Combine(directory, "vnc-pins", _key + ".sha256");

    private string? Read()
    {
        if (!File.Exists(PinFile)) return null;
        var value = File.ReadAllText(PinFile, Encoding.UTF8).Trim();
        if (value.Length != 64 || Convert.FromHexString(value).Length != 32)
            throw new InvalidDataException("无效的 VNC TLS 证书指纹。");
        return value;
    }

    public bool Pinned
    {
        get
        {
            lock (Gate) return Read() != null;
        }
    }

    public void Verify(string fingerprint)
    {
        lock (Gate)
        {
            var old = Read();
            if (old != fingerprint)
                throw new VncPinRequired(_key, old, fingerprint);
        }
    }

    public void Approve(VncPinRequired prompt)
    {
        lock (Gate)
        {
            if (prompt.Key != _key || Read() != prompt.Previous || Convert.FromHexString(prompt.Presented).Length != 32)
                throw new AuthenticationException("证书状态已更改，请重新连接。");
            LocalVncProfiles.AtomicWriteOwnerOnly(PinFile, prompt.Presented);
        }
    }
}

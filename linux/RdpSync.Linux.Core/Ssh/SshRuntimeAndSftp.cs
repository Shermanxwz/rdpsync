// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace RdpSync.Linux.Core.Ssh;

public sealed class SshLoginFailed() : IOException("SSH 认证或连接失败，请核对主机、端口及用户名密码/私钥。") { }

public sealed class SshFingerprintRequired : Exception
{
    public string Presented { get; }
    public string? PreviouslyExpected { get; }

    public SshFingerprintRequired(string presented, string? previouslyExpected)
        : base(previouslyExpected is null ? "SSH 主机指纹尚未核验。" : "SSH 主机密钥发生变更！")
    {
        Presented = presented;
        PreviouslyExpected = previouslyExpected;
    }
}

public sealed record SshHostKeyChallenge(
    SshEndpoint Endpoint,
    string Algorithm,
    string Fingerprint,
    string? PreviousFingerprint = null)
{
    public bool IsKeyChange => !string.IsNullOrEmpty(PreviousFingerprint);
}

public sealed class NativeSshSession : IDisposable
{
    private readonly SshClient _client;
    private readonly PrivateKeyFile? _key;

    private NativeSshSession(SshClient client, PrivateKeyFile? key)
    {
        _client = client;
        _key = key;
    }

    public bool IsConnected => _client.IsConnected;

    public static Task<NativeSshSession> ConnectPasswordAsync(
        string host,
        int port,
        string username,
        string password,
        string? expectedFingerprint,
        CancellationToken ct)
    {
        EnsureVerifiedFingerprint(expectedFingerprint);
        return ConnectAsync(
            host,
            port,
            username,
            new PasswordAuthenticationMethod(username, password),
            null,
            expectedFingerprint,
            ct);
    }

    public static async Task<NativeSshSession> ConnectKeyAsync(
        string host,
        int port,
        string username,
        Stream privateKey,
        string? passphrase,
        string? expectedFingerprint,
        CancellationToken ct)
    {
        EnsureVerifiedFingerprint(expectedFingerprint);
        var key = string.IsNullOrEmpty(passphrase)
            ? new PrivateKeyFile(privateKey)
            : new PrivateKeyFile(privateKey, passphrase);
        try
        {
            return await ConnectAsync(
                host,
                port,
                username,
                new PrivateKeyAuthenticationMethod(username, key),
                key,
                expectedFingerprint,
                ct).ConfigureAwait(false);
        }
        catch
        {
            key.Dispose();
            throw;
        }
    }

    private static async Task<NativeSshSession> ConnectAsync(
        string host,
        int port,
        string username,
        AuthenticationMethod auth,
        PrivateKeyFile? key,
        string? expectedFingerprint,
        CancellationToken ct)
    {
        var client = await ConnectVerifiedAsync(
            host,
            port,
            username,
            auth,
            expectedFingerprint,
            info => new SshClient(info),
            ct).ConfigureAwait(false);
        return new NativeSshSession(client, key);
    }

    public static async Task<T> ConnectVerifiedAsync<T>(
        string host,
        int port,
        string username,
        AuthenticationMethod auth,
        string? expectedFingerprint,
        Func<ConnectionInfo, T> create,
        CancellationToken ct) where T : BaseClient
    {
        EnsureVerifiedFingerprint(expectedFingerprint);
        if (Uri.CheckHostName(host) == UriHostNameType.Unknown
            || port is < 1 or > 65535
            || string.IsNullOrWhiteSpace(username)
            || username.IndexOfAny(['\r', '\n', '\0']) >= 0)
        {
            throw new ArgumentException("无效的 SSH 目标地址或用户名。");
        }

        string? rejected = null;
        int verified = 0;
        var connection = new ConnectionInfo(host, port, username, auth)
        {
            Timeout = TimeSpan.FromSeconds(12),
        };
        var client = create(connection);
        client.KeepAliveInterval = TimeSpan.FromSeconds(15);
        client.HostKeyReceived += (_, e) =>
        {
            e.CanTrust = false;
            if (e.HostKey.Length is < 1 or > 16 * 1024) return;
            var matched = SshHostFingerprint.Matches(expectedFingerprint, e.HostKey);
            if (!matched)
                Interlocked.Exchange(ref rejected, SshHostFingerprint.Calculate(e.HostKey));
            else
                Interlocked.Exchange(ref verified, 1);
            e.CanTrust = matched;
        };

        try
        {
            await client.ConnectAsync(ct).ConfigureAwait(false);
            if (Volatile.Read(ref verified) == 0 || Volatile.Read(ref rejected) is not null)
                throw new IOException("SSH 主机密钥未通过校验。");
            return client;
        }
        catch (OperationCanceledException)
        {
            client.Dispose();
            throw;
        }
        catch (Exception ex)
        {
            client.Dispose();
            if (Volatile.Read(ref rejected) is string presented)
                throw new SshFingerprintRequired(presented, expectedFingerprint);
            if (ex is SocketException or SshOperationTimeoutException
                or IOException { InnerException: SocketException })
            {
                throw new IOException("无法连接至 SSH 主机，请检查网络或端口。");
            }
            throw new SshLoginFailed();
        }
    }

    private static void EnsureVerifiedFingerprint(string? fingerprint)
    {
        Span<byte> hash = stackalloc byte[32];
        if (!SshHostFingerprint.TryDecode(fingerprint, hash))
            throw new ArgumentException("必须先通过 SSH 主机指纹校验。", nameof(fingerprint));
    }

    public ForwardedPortLocal OpenLocalPortForward(string targetHost, int targetPort)
    {
        if (targetPort is < 1 or > 65535 || Uri.CheckHostName(targetHost) == UriHostNameType.Unknown)
            throw new ArgumentException("无效的端口转发目标地址。");
        var forward = new ForwardedPortLocal("127.0.0.1", 0, targetHost, (uint)targetPort);
        try
        {
            _client.AddForwardedPort(forward);
            forward.Start();
            return forward;
        }
        catch
        {
            forward.Dispose();
            throw;
        }
    }

    public ShellStream OpenTerminal(uint columns, uint rows)
    {
        if (columns is < 1 or > 500 || rows is < 1 or > 300)
            throw new ArgumentOutOfRangeException(nameof(columns), "无效的终端行列尺寸。");
        return _client.CreateShellStream("xterm-256color", columns, rows, 0, 0, 64 * 1024);
    }

    public void Dispose()
    {
        try { _client.Dispose(); }
        finally { _key?.Dispose(); }
    }
}

public sealed class SshTrustCoordinator
{
    private readonly ISshHostPins _pins;
    private readonly Func<SshEndpoint, CancellationToken, Task<SshHostKeyChallenge>> _probe;

    public SshTrustCoordinator(ISshHostPins pins)
        : this(pins, ProbeAsync) { }

    public SshTrustCoordinator(
        ISshHostPins pins,
        Func<SshEndpoint, CancellationToken, Task<SshHostKeyChallenge>> probe)
    {
        _pins = pins ?? throw new ArgumentNullException(nameof(pins));
        _probe = probe ?? throw new ArgumentNullException(nameof(probe));
    }

    public async Task<string> ResolvePinAsync(
        SshEndpoint endpoint,
        Func<SshHostKeyChallenge, CancellationToken, Task<string?>> review,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var pin = _pins.Read(endpoint);
        if (pin is not null)
        {
            if (!IsFingerprint(pin))
                throw new SshHostTrustException("本地保存的 SSH 主机指纹格式损坏。");
            return pin;
        }

        var challenge = await _probe(endpoint, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (challenge.Endpoint != endpoint || !IsFingerprint(challenge.Fingerprint))
            throw new SshHostTrustException("远端 SSH 主机返回了无效的主机公钥。");

        var verified = await review(challenge, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (!SameFingerprint(verified?.Trim(), challenge.Fingerprint))
            throw new SshHostTrustException("用户未信任该 SSH 主机指纹，已阻断连接（未发送任何凭据）。");

        _pins.SaveFirst(endpoint, challenge.Fingerprint);
        return challenge.Fingerprint;
    }

    public async Task<T> ConnectAfterTrustAsync<T>(
        SshEndpoint endpoint,
        Func<SshHostKeyChallenge, CancellationToken, Task<string?>> review,
        Func<string, CancellationToken, Task<T>> openPinnedTransport,
        CancellationToken ct)
    {
        var pin = await ResolvePinAsync(endpoint, review, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        try
        {
            return await openPinnedTransport(pin, ct).ConfigureAwait(false);
        }
        catch (SshFingerprintRequired changed) when (
            _pins is IReplaceableSshHostPins writable
            && SameFingerprint(changed.PreviouslyExpected, pin)
            && IsFingerprint(changed.Presented)
            && !SameFingerprint(changed.Presented, pin))
        {
            ct.ThrowIfCancellationRequested();
            var next = new SshHostKeyChallenge(endpoint, "SSH", changed.Presented, pin);
            var accepted = await review(next, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (!SameFingerprint(accepted?.Trim(), next.Fingerprint))
                throw new SshHostTrustException("检测到 SSH 主机密钥变更且未获替换授权，已阻断连接以防范中间人攻击。");

            writable.Replace(endpoint, pin, next.Fingerprint);
            ct.ThrowIfCancellationRequested();
            return await openPinnedTransport(next.Fingerprint, ct).ConfigureAwait(false);
        }
    }

    private static bool IsFingerprint(string? value)
    {
        Span<byte> hash = stackalloc byte[32];
        return SshHostFingerprint.TryDecode(value, hash);
    }

    private static bool SameFingerprint(string? left, string? right)
    {
        Span<byte> l = stackalloc byte[32];
        Span<byte> r = stackalloc byte[32];
        return SshHostFingerprint.TryDecode(left, l)
            && SshHostFingerprint.TryDecode(right, r)
            && CryptographicOperations.FixedTimeEquals(l, r);
    }

    public static async Task<SshHostKeyChallenge> ProbeAsync(SshEndpoint endpoint, CancellationToken ct)
    {
        const string unused = "rdpsync-hostkey-probe";
        var info = new ConnectionInfo(
            endpoint.Host,
            endpoint.Port,
            unused,
            new PasswordAuthenticationMethod(unused, string.Empty))
        {
            Timeout = TimeSpan.FromSeconds(12),
        };
        using var client = new SshClient(info);
        SshHostKeyChallenge? captured = null;
        client.HostKeyReceived += (_, e) =>
        {
            e.CanTrust = false;
            if (e.HostKey.Length is > 0 and <= 16 * 1024)
            {
                Interlocked.CompareExchange(
                    ref captured,
                    new SshHostKeyChallenge(endpoint, SafeAlgorithm(e.HostKeyName), SshHostFingerprint.Calculate(e.HostKey)),
                    null);
            }
        };

        try
        {
            await client.ConnectAsync(ct).ConfigureAwait(false);
        }
        catch (SshConnectionException) when (captured is not null)
        {
            ct.ThrowIfCancellationRequested();
            return captured!;
        }
        throw new SshHostTrustException("无法在未认证状态下探测 SSH 主机公钥。");
    }

    private static string SafeAlgorithm(string value)
    {
        if (value.Length is < 1 or > 64) return "SSH";
        foreach (var c in value)
            if (c is < '!' or > '~') return "SSH";
        return value;
    }
}

public sealed class SshTerminalChannel : IDisposable
{
    public const int MaxInputFrame = 16 * 1024;
    private const int OutputFrame = 16 * 1024;

    private readonly Stream _pty;
    private readonly IDisposable? _session;
    private readonly Action<uint, uint> _resize;
    private readonly SemaphoreSlim _serialize = new(1, 1);
    private int _disposed;
    private int _reading;

    public SshTerminalChannel(Stream pty, IDisposable? session, Action<uint, uint> resize)
    {
        _pty = pty;
        _session = session;
        _resize = resize;
    }

    public static async Task<SshTerminalChannel> OpenVerifiedAsync(
        Func<CancellationToken, Task<NativeSshSession>> openVerifiedSession,
        uint columns,
        uint rows,
        CancellationToken ct)
    {
        ValidateSize(columns, rows);
        ct.ThrowIfCancellationRequested();
        var session = await openVerifiedSession(ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            var pty = await Task.Run(() => session.OpenTerminal(columns, rows), ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested)
            {
                pty.Dispose();
                ct.ThrowIfCancellationRequested();
            }
            return new SshTerminalChannel(pty, session, (c, r) => pty.ChangeWindowSize(c, r, 0, 0));
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }

    public async Task ReadOutputAsync(Func<ReadOnlyMemory<byte>, CancellationToken, Task> render, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (Interlocked.Exchange(ref _reading, 1) != 0)
            throw new InvalidOperationException("SSH 终端通道只允许单个输出读取循环。");

        using var cancellation = ct.Register(() =>
        {
            _ = Task.Run(() =>
            {
                try { Dispose(); } catch { }
            });
        });

        var buffer = new byte[OutputFrame];
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var amount = await _pty.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
            if (amount == 0) return;
            await render(buffer.AsMemory(0, amount).ToArray(), ct).ConfigureAwait(false);
        }
    }

    public async Task WriteInputAsync(ReadOnlyMemory<byte> bytes, CancellationToken ct)
    {
        if (bytes.IsEmpty || bytes.Length > MaxInputFrame)
            throw new ArgumentOutOfRangeException(nameof(bytes), "无效的终端输入帧大小。");

        await _serialize.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            await _pty.WriteAsync(bytes, ct).ConfigureAwait(false);
            await _pty.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _serialize.Release();
        }
    }

    public async Task ResizeAsync(uint columns, uint rows, CancellationToken ct)
    {
        ValidateSize(columns, rows);
        await _serialize.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            await Task.Run(() => _resize(columns, rows), ct).ConfigureAwait(false);
        }
        finally
        {
            _serialize.Release();
        }
    }

    public static void ValidateSize(uint columns, uint rows)
    {
        if (columns is < 1 or > 500 || rows is < 1 or > 300)
            throw new ArgumentOutOfRangeException(nameof(columns), "无效的终端行列范围。");
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _pty.Dispose(); }
        finally { _session?.Dispose(); }
    }
}

public sealed record SftpBreadcrumbSegment(string Label, string FullPath);

public sealed record SftpEntryItem(
    string Name,
    string FullPath,
    bool IsDirectory,
    bool IsSymbolicLink,
    long SizeBytes,
    string SizeText,
    string PermissionsText,
    string OctalPermissions,
    DateTime ModifiedTime,
    string ModifiedText)
{
    public string IconText => IsDirectory ? "[DIR]" : (IsSymbolicLink ? "[LNK]" : "[FILE]");
    public string TypeLabel => IsDirectory ? "目录" : (IsSymbolicLink ? "链接" : "文件");
}

public sealed class LinuxSftpService : IDisposable
{
    private readonly SftpClient _client;
    private readonly PrivateKeyFile? _keyFile;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private LinuxSftpService(SftpClient client, PrivateKeyFile? keyFile)
    {
        _client = client;
        _keyFile = keyFile;
    }

    public string WorkingDirectory => _client.WorkingDirectory;
    public bool IsConnected => _client.IsConnected;

    public static async Task<LinuxSftpService> ConnectVerifiedAsync(
        string host,
        int port,
        string username,
        string? password,
        byte[]? privateKeyBytes,
        string? keyPassphrase,
        string expectedFingerprint,
        CancellationToken ct)
    {
        PrivateKeyFile? key = null;
        AuthenticationMethod auth;
        if (privateKeyBytes is { Length: > 0 })
        {
            var ms = new MemoryStream(privateKeyBytes, writable: false);
            key = string.IsNullOrEmpty(keyPassphrase)
                ? new PrivateKeyFile(ms)
                : new PrivateKeyFile(ms, keyPassphrase);
            auth = new PrivateKeyAuthenticationMethod(username, key);
        }
        else
        {
            auth = new PasswordAuthenticationMethod(username, password ?? string.Empty);
        }

        try
        {
            var client = await NativeSshSession.ConnectVerifiedAsync(
                host,
                port,
                username,
                auth,
                expectedFingerprint,
                info => new SftpClient(info) { OperationTimeout = TimeSpan.FromSeconds(25) },
                ct).ConfigureAwait(false);
            return new LinuxSftpService(client, key);
        }
        catch
        {
            key?.Dispose();
            throw;
        }
    }

    public static string FormatReadableSize(long bytes)
    {
        if (bytes < 0) return "—";
        if (bytes < 1024) return $"{bytes} B";
        double kb = bytes / 1024.0;
        if (kb < 1024.0) return $"{kb.ToString("0.0", CultureInfo.InvariantCulture)} KB";
        double mb = kb / 1024.0;
        if (mb < 1024.0) return $"{mb.ToString("0.0", CultureInfo.InvariantCulture)} MB";
        double gb = mb / 1024.0;
        return $"{gb.ToString("0.0", CultureInfo.InvariantCulture)} GB";
    }

    public static IReadOnlyList<SftpBreadcrumbSegment> BuildBreadcrumbs(string remotePath)
    {
        var clean = NormalizeRemotePath(remotePath);
        var list = new List<SftpBreadcrumbSegment> { new("/", "/") };
        if (clean == "/") return list;

        var parts = clean.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var accum = string.Empty;
        foreach (var part in parts)
        {
            accum += "/" + part;
            list.Add(new SftpBreadcrumbSegment(part, accum));
        }
        return list;
    }

    public static string NormalizeRemotePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "/";
        var normalized = path.Trim().Replace('\\', '/');
        while (normalized.Contains("//", StringComparison.Ordinal))
            normalized = normalized.Replace("//", "/", StringComparison.Ordinal);
        if (!normalized.StartsWith('/'))
            normalized = "/" + normalized;
        if (normalized.Length > 1 && normalized.EndsWith('/'))
            normalized = normalized.TrimEnd('/');
        return normalized;
    }

    public static string CombineRemotePath(string directory, string name)
    {
        var dir = NormalizeRemotePath(directory);
        var cleanName = name.Trim().Trim('/');
        if (string.IsNullOrEmpty(cleanName) || cleanName is "." or ".." || cleanName.Contains('/'))
            throw new ArgumentException("无效的远端文件或目录名称。");
        return dir == "/" ? "/" + cleanName : dir + "/" + cleanName;
    }

    public static string GetParentDirectory(string path)
    {
        var clean = NormalizeRemotePath(path);
        if (clean == "/") return "/";
        var idx = clean.LastIndexOf('/');
        return idx <= 0 ? "/" : clean[..idx];
    }

    public async Task<IReadOnlyList<SftpEntryItem>> ListDirectoryAsync(
        string remotePath,
        bool showHidden,
        CancellationToken ct = default)
    {
        var target = NormalizeRemotePath(remotePath);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                var raw = _client.ListDirectory(target);
                var list = new List<SftpEntryItem>();
                foreach (var entry in raw)
                {
                    ct.ThrowIfCancellationRequested();
                    if (entry.Name is "." or "..") continue;
                    if (!showHidden && entry.Name.StartsWith('.')) continue;

                    var (sym, oct) = FormatPermissions(entry);
                    var isDir = entry.IsDirectory;
                    var sizeText = isDir ? "—" : FormatReadableSize(entry.Length);
                    var modText = entry.LastWriteTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

                    list.Add(new SftpEntryItem(
                        Name: entry.Name,
                        FullPath: entry.FullName,
                        IsDirectory: isDir,
                        IsSymbolicLink: entry.IsSymbolicLink,
                        SizeBytes: isDir ? -1 : entry.Length,
                        SizeText: sizeText,
                        PermissionsText: sym,
                        OctalPermissions: oct,
                        ModifiedTime: entry.LastWriteTime,
                        ModifiedText: modText));
                }

                return (IReadOnlyList<SftpEntryItem>)list
                    .OrderByDescending(x => x.IsDirectory)
                    .ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
                    .ToArray();
            }, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task CreateDirectoryAsync(string parentDir, string folderName, CancellationToken ct = default)
    {
        var fullPath = CombineRemotePath(parentDir, folderName);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await Task.Run(() => _client.CreateDirectory(fullPath), ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task UploadFileAsync(
        string localFilePath,
        string remoteFilePath,
        Action<double>? onProgress = null,
        CancellationToken ct = default)
    {
        var info = new FileInfo(localFilePath);
        if (!info.Exists)
            throw new FileNotFoundException("找不到待上传的本地文件。", localFilePath);

        var total = Math.Max(1L, info.Length);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await Task.Run(() =>
            {
                using var src = File.OpenRead(localFilePath);
                using var dst = _client.Open(remoteFilePath, FileMode.Create, FileAccess.Write);
                var buf = new byte[32 * 1024];
                long sent = 0;
                onProgress?.Invoke(0.0);
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    var n = src.Read(buf, 0, buf.Length);
                    if (n <= 0) break;
                    dst.Write(buf, 0, n);
                    sent += n;
                    onProgress?.Invoke(Math.Clamp((double)sent / total, 0.0, 1.0));
                }
                dst.Flush();
                onProgress?.Invoke(1.0);
            }, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task DownloadFileAsync(
        string remoteFilePath,
        string localFilePath,
        Action<double>? onProgress = null,
        CancellationToken ct = default)
    {
        var dir = Path.GetDirectoryName(localFilePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await Task.Run(() =>
            {
                var attrs = _client.GetAttributes(remoteFilePath);
                var total = Math.Max(1L, attrs.Size);
                using var src = _client.OpenRead(remoteFilePath);
                using var dst = File.Create(localFilePath);
                var buf = new byte[32 * 1024];
                long received = 0;
                onProgress?.Invoke(0.0);
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    var n = src.Read(buf, 0, buf.Length);
                    if (n <= 0) break;
                    dst.Write(buf, 0, n);
                    received += n;
                    onProgress?.Invoke(Math.Clamp((double)received / total, 0.0, 1.0));
                }
                dst.Flush();
                onProgress?.Invoke(1.0);
            }, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task RenameAsync(string oldRemotePath, string newRemotePath, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await Task.Run(() => _client.RenameFile(oldRemotePath, newRemotePath), ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task DeleteAsync(string remotePath, bool isDirectory, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await Task.Run(() =>
            {
                if (isDirectory)
                    DeleteDirectoryRecursiveInternal(remotePath, ct);
                else
                    _client.DeleteFile(remotePath);
            }, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private void DeleteDirectoryRecursiveInternal(string remoteDir, CancellationToken ct)
    {
        foreach (var entry in _client.ListDirectory(remoteDir))
        {
            ct.ThrowIfCancellationRequested();
            if (entry.Name is "." or "..") continue;
            if (entry.IsDirectory && !entry.IsSymbolicLink)
                DeleteDirectoryRecursiveInternal(entry.FullName, ct);
            else
                _client.DeleteFile(entry.FullName);
        }
        _client.DeleteDirectory(remoteDir);
    }

    private static (string sym, string oct) FormatPermissions(ISftpFile f)
    {
        int o = (f.OwnerCanRead ? 4 : 0) + (f.OwnerCanWrite ? 2 : 0) + (f.OwnerCanExecute ? 1 : 0);
        int g = (f.GroupCanRead ? 4 : 0) + (f.GroupCanWrite ? 2 : 0) + (f.GroupCanExecute ? 1 : 0);
        int t = (f.OthersCanRead ? 4 : 0) + (f.OthersCanWrite ? 2 : 0) + (f.OthersCanExecute ? 1 : 0);
        static string B(int v) => ((v & 4) != 0 ? "r" : "-") + ((v & 2) != 0 ? "w" : "-") + ((v & 1) != 0 ? "x" : "-");
        return ($"{B(o)}{B(g)}{B(t)} ({o}{g}{t})", $"{o}{g}{t}");
    }

    public void Dispose()
    {
        try { _client.Dispose(); }
        finally { _keyFile?.Dispose(); }
    }
}

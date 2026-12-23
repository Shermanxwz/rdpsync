// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Renci.SshNet;

namespace _1RM.Service.Ssh;

// Do not retain server-provided error text. Unknown SSH failures must not cause a login retry.
internal sealed class SshLoginFailed() : IOException("SSH connection failed") { }

public sealed class SshFingerprintRequired : Exception
{
    public string Presented { get; }
    public string? PreviouslyExpected { get; }
    internal SshFingerprintRequired(string presented, string? previouslyExpected)
        : base(previouslyExpected is null ? "SSH host identity is unverified" : "SSH host identity changed")
        => (Presented, PreviouslyExpected) = (presented, previouslyExpected);
}

/// <summary>One explicitly requested endpoint and one authentication method. Does not start scripts or persist secrets.</summary>
public sealed class NativeSshSession : IDisposable
{
    private readonly SshClient _client;
    private readonly PrivateKeyFile? _key;
    private NativeSshSession(SshClient client, PrivateKeyFile? key) => (_client, _key) = (client, key);

    public static Task<NativeSshSession> ConnectPasswordAsync(string host, int port, string username,
        string password, string? expectedFingerprint, CancellationToken ct)
    {
        EnsureVerifiedFingerprint(expectedFingerprint);
        return ConnectAsync(host, port, username, new PasswordAuthenticationMethod(username, password), null, expectedFingerprint, ct);
    }

    public static async Task<NativeSshSession> ConnectKeyAsync(string host, int port, string username,
        Stream privateKey, string? passphrase, string? expectedFingerprint, CancellationToken ct)
    {
        EnsureVerifiedFingerprint(expectedFingerprint);
        var key = new PrivateKeyFile(privateKey, passphrase);
        try
        {
            return await ConnectAsync(host, port, username, new PrivateKeyAuthenticationMethod(username, key),
                key, expectedFingerprint, ct).ConfigureAwait(false);
        }
        catch { key.Dispose(); throw; }
    }

    private static async Task<NativeSshSession> ConnectAsync(string host, int port, string username,
        AuthenticationMethod auth, PrivateKeyFile? key, string? expectedFingerprint, CancellationToken ct)
    {
        var client = await ConnectVerifiedAsync(host, port, username, auth, expectedFingerprint,
            info => new SshClient(info), ct).ConfigureAwait(false);
        return new NativeSshSession(client, key);
    }

    // Both transports refuse unknown or changed keys in the actual KEX callback.
    internal static async Task<T> ConnectVerifiedAsync<T>(string host, int port, string username,
        AuthenticationMethod auth, string? expectedFingerprint, Func<ConnectionInfo, T> create,
        CancellationToken ct) where T : BaseClient
    {
        EnsureVerifiedFingerprint(expectedFingerprint);
        if (Uri.CheckHostName(host) == UriHostNameType.Unknown || port is < 1 or > 65535 ||
            string.IsNullOrWhiteSpace(username) || username.IndexOfAny(new[] { '\r', '\n', '\0' }) >= 0)
            throw new ArgumentException("Invalid SSH endpoint");

        string? rejected = null;
        int verified = 0;
        var connection = new ConnectionInfo(host, port, username, auth) { Timeout = TimeSpan.FromSeconds(12) };
        var client = create(connection);
        client.KeepAliveInterval = TimeSpan.FromSeconds(15);
        client.HostKeyReceived += (_, e) =>
        {
            e.CanTrust = false;
            if (e.HostKey.Length is < 1 or > 16 * 1024) return;
            var matched = SshHostFingerprint.Matches(expectedFingerprint, e.HostKey);
            if (!matched) Interlocked.Exchange(ref rejected, SshHostFingerprint.Calculate(e.HostKey));
            else Interlocked.Exchange(ref verified, 1);
            e.CanTrust = matched;
        };

        try
        {
            await client.ConnectAsync(ct).ConfigureAwait(false);
            if (Volatile.Read(ref verified) == 0 || Volatile.Read(ref rejected) is not null)
                throw new IOException("SSH host key was not verified");
            return client;
        }
        catch (OperationCanceledException) { client.Dispose(); throw; }
        catch (Exception ex)
        {
            client.Dispose();
            if (Volatile.Read(ref rejected) is string presented) throw new SshFingerprintRequired(presented, expectedFingerprint);
            // Do not surface server-controlled exception messages or auth contents to logs/UI.
            if (ex is System.Net.Sockets.SocketException or Renci.SshNet.Common.SshOperationTimeoutException
                or IOException { InnerException: System.Net.Sockets.SocketException })
                throw new IOException("SSH transport unavailable");
            throw new SshLoginFailed();
        }
    }

    private static void EnsureVerifiedFingerprint(string? fingerprint)
    {
        Span<byte> hash = stackalloc byte[32];
        if (!SshHostFingerprint.TryDecode(fingerprint, hash))
            throw new ArgumentException("A verified SSH host key pin is required.", nameof(fingerprint));
    }

    // A loopback listener is scoped to this verified SSH session. No PTY or remote command is opened.
    internal ForwardedPortLocal OpenLocalPortForward(string target, int port)
    {
        if (port is < 1 or > 65535 || Uri.CheckHostName(target) == UriHostNameType.Unknown)
            throw new ArgumentException("Invalid forwarding endpoint");
        var forward = new ForwardedPortLocal("127.0.0.1", 0, target, (uint)port);
        try
        {
            _client.AddForwardedPort(forward);
            forward.Start();
            return forward;
        }
        catch { forward.Dispose(); throw; }
    }

    public ShellStream OpenTerminal(uint columns, uint rows)
    {
        if (columns is < 1 or > 500 || rows is < 1 or > 300)
            throw new ArgumentOutOfRangeException(nameof(columns), "Invalid SSH terminal size");
        return _client.CreateShellStream("xterm-256color", columns, rows, 0, 0, 64 * 1024);
    }

    public void Dispose()
    {
        try { _client.Dispose(); } finally { _key?.Dispose(); }
    }
}

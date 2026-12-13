// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using _1RM.Service.Sync;
using Renci.SshNet;

namespace _1RM.Service.Ssh;

/// <summary>One explicit action and one credential. The fingerprint prompt always precedes the login prompt.</summary>
internal sealed class VerifiedNativeSsh(SshTrustCoordinator trust, Window owner, SshProfileWire row,
    Func<string, CancellationToken, Task<SshLogin>> request)
{
    private readonly SshEndpoint _endpoint = SshEndpoint.Parse(row.Host, row.Port);

    private async Task<T> AfterReview<T>(Func<SshLogin, string, CancellationToken, Task<T>> operation, CancellationToken ct)
    {
        SshLogin? login = null;
        try
        {
            return await trust.ConnectAfterTrustAsync(_endpoint,
                (challenge, token) => SshFingerprintDialog.AskAsync(owner, challenge, token),
                async (pin, token) =>
                {
                    var changedKey = login != null;
                    var current = login ??= await request(pin, token).ConfigureAwait(false);
                    return await current.AuthenticateAsync(pin,
                        () => Task.Run(() => operation(current, pin, token), token), token, changedKey).ConfigureAwait(false);
                }, ct).ConfigureAwait(false);
        }
        finally { login?.Dispose(); }
    }

    internal Task<NativeSshSession> TerminalAsync(CancellationToken ct) =>
        AfterReview<NativeSshSession>(async (login, pin, token) =>
        {
            if (login.Key == null)
                return await NativeSshSession.ConnectPasswordAsync(_endpoint.Host, _endpoint.Port, row.Username,
                    login.Password, pin, token).ConfigureAwait(false);
            using var key = new MemoryStream(login.Key, writable: false);
            return await NativeSshSession.ConnectKeyAsync(_endpoint.Host, _endpoint.Port, row.Username, key,
                login.Passphrase, pin, token).ConfigureAwait(false);
        }, ct);

    internal Task<SftpPage> ListHomeAsync(CancellationToken ct) =>
        AfterReview<SftpPage>(async (login, pin, token) =>
        {
            using var stream = login.Key == null ? null : new MemoryStream(login.Key, writable: false);
            using var key = stream == null ? null : new PrivateKeyFile(stream, login.Passphrase);
            using AuthenticationMethod method = key == null
                ? new PasswordAuthenticationMethod(row.Username, login.Password)
                : new PrivateKeyAuthenticationMethod(row.Username, key);
            return await ReadOnlySftp.HomeAsync(_endpoint, row.Username, pin, method, token).ConfigureAwait(false);
        }, ct);

    internal Task<SftpClient> OpenSftpClientAsync(CancellationToken ct) =>
        AfterReview<SftpClient>(async (login, pin, token) =>
        {
            using var stream = login.Key == null ? null : new MemoryStream(login.Key, writable: false);
            using var key = stream == null ? null : new PrivateKeyFile(stream, login.Passphrase);
            using AuthenticationMethod method = key == null
                ? new PasswordAuthenticationMethod(row.Username, login.Password)
                : new PrivateKeyAuthenticationMethod(row.Username, key);
            return await NativeSshSession.ConnectVerifiedAsync(_endpoint.Host, _endpoint.Port, row.Username,
                method, pin, info => new SftpClient(info) { OperationTimeout = TimeSpan.FromSeconds(20) },
                token).ConfigureAwait(false);
        }, ct);
}

// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace _1RM.Service.Ssh;

/// <summary>Native connection entry point for a future SSH tab. No legacy scripts or automatic SFTP.</summary>
internal sealed class VerifiedNativeSsh(SshTrustCoordinator trust)
{
    internal Task<NativeSshSession> ConnectPasswordAsync(Window owner, SshEndpoint target, string username,
        Func<string> loadPassword, CancellationToken ct) =>
        trust.ConnectAfterTrustAsync(target, (challenge, token) => SshFingerprintDialog.AskAsync(owner, challenge, token),
            (pin, token) => NativeSshSession.ConnectPasswordAsync(target.Host, target.Port, username, loadPassword(), pin, token), ct);

    internal Task<NativeSshSession> ConnectKeyAsync(Window owner, SshEndpoint target, string username,
        Func<(Stream Key, string? Passphrase)> loadKey, CancellationToken ct) =>
        trust.ConnectAfterTrustAsync(target, (challenge, token) => SshFingerprintDialog.AskAsync(owner, challenge, token),
            async (pin, token) =>
            {
                var (key, passphrase) = loadKey();
                using (key)
                    return await NativeSshSession.ConnectKeyAsync(target.Host, target.Port, username, key, passphrase, pin, token)
                        .ConfigureAwait(false);
            }, ct);
}

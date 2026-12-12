// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Renci.SshNet;

namespace _1RM.Service.Ssh;

internal sealed record SftpEntry(string Name, bool Directory, bool Link, long? Bytes);
internal sealed record SftpPage(IReadOnlyList<SftpEntry> Items, bool Limited);

/// <summary>List only the authenticated home. Never execute, follow links or open a path supplied by the server.</summary>
internal static class ReadOnlySftp
{
    private const int Limit = 500;
    private const int NameBudget = 32768;

    internal static bool IsDisplayName(string name) =>
        name is { Length: > 0 and <= 255 } and not "." and not ".." &&
        !name.Any(c => char.IsControl(c) || c is '/' or '\\' or '\u061c' or '\u200e' or '\u200f'
            or (>= '\u202a' and <= '\u202e') or (>= '\u2066' and <= '\u2069'));

    internal static async Task<SftpPage> HomeAsync(SshEndpoint target, string username, string fingerprint,
        AuthenticationMethod authentication, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        using var client = await NativeSshSession.ConnectVerifiedAsync(target.Host, target.Port, username,
            authentication, fingerprint, info => new SftpClient(info) { OperationTimeout = TimeSpan.FromSeconds(15) },
            token).ConfigureAwait(false);
        using var cancel = token.Register(() => { try { client.Dispose(); } catch (Exception) { } });
        try
        {
            var count = 0;
            var chars = 0;
            var items = new List<SftpEntry>();
            var limited = false;
            await foreach (var item in client.ListDirectoryAsync(".", token).ConfigureAwait(false))
            {
                token.ThrowIfCancellationRequested();
                if (++count > 2048) { limited = true; break; }
                if (!IsDisplayName(item.Name)) continue;
                chars += item.Name.Length;
                if (items.Count >= Limit || chars > NameBudget) { limited = true; break; }
                var link = item.IsSymbolicLink;
                items.Add(new SftpEntry(item.Name, item.IsDirectory && !link, link,
                    item.IsRegularFile && !link ? item.Length : null));
            }
            token.ThrowIfCancellationRequested();
            return new SftpPage(items.OrderByDescending(i => i.Directory)
                .ThenBy(i => i.Name, StringComparer.Ordinal).ToArray(), limited);
        }
        catch (Exception) when (token.IsCancellationRequested) { throw new OperationCanceledException(token); }
        catch (Exception) { throw new IOException("SFTP directory listing failed."); }
    }
}

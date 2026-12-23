// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using _1RM.Service.Ssh;
using _1RM.View.Ssh;

namespace _1RM.Service.Vnc;

internal static class VncTransport
{
    // Called on the session worker. Host-key review and saved-login resolution are shared with SSH/SFTP.
    internal static async Task RunAsync(Window owner, VncProfile profile, VncClient client, CancellationToken ct)
    {
        profile.Validate();
        if (!profile.Tunneled) { client.Run(profile.Host, profile.Port, ct); return; }
        var catalog = SshProfileSyncCoordinator.LocalOnly(SshSessionWindows.Root);
        var jump = catalog.ReadLocalMetadata().SingleOrDefault(s => s.Id == profile.SshProfileId)
            ?? throw new InvalidDataException("找不到关联的 SSH 主机，请先同步 SSH 列表。");
        var credentials = new SshDeviceCredentials(SshSessionWindows.Root, catalog.Scope, jump);
        var native = new VerifiedNativeSsh(new SshTrustCoordinator(new SshLocalHostPins()), owner, jump,
            (pin, token) => owner.Dispatcher.InvokeAsync(() => SshSessionWindows.ResolveLogin(owner, jump.Name, pin,
                credentials, null, jump, token, false), DispatcherPriority.Normal, token).Task);
        using var session = await native.TerminalAsync(ct).ConfigureAwait(false);
        RunForwarded(profile, client, session, ct);
    }

    internal static void RunForwarded(VncProfile profile, VncClient client, NativeSshSession session, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var forward = session.OpenLocalPortForward(profile.Host, profile.Port);
        client.Run("127.0.0.1", checked((int)forward.BoundPort), ct);
    }
}

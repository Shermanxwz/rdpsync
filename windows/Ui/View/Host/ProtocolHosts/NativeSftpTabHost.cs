// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Globalization;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using _1RM.Model.Protocol;
using _1RM.Service.Ssh;
using _1RM.Service.Sync;
using _1RM.View.Ssh;

namespace _1RM.View.Host.ProtocolHosts;

/// <summary>The tab owns a verified SFTP connection independently of the originating desktop tunnel.</summary>
internal sealed class NativeSftpTabHost : HostBase, IDisposable
{
    private readonly Func<Window, VerifiedNativeSsh> _native;
    private CancellationTokenSource? _session;
    private bool _disposed;

    internal NativeSftpTabHost(SshProfileWire row, Func<Window, VerifiedNativeSsh> native)
        : base(new SFTP
        {
            Id = row.Id, DisplayName = "SFTP · " + row.Name, Address = row.Host, UserName = row.Username,
            Port = row.Port.ToString(CultureInfo.InvariantCulture)
        }, canFullScreen: false)
    {
        _native = native;
        Status = ProtocolHostStatus.Initialized;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Stretch;
    }

    public override ProtocolHostType GetProtocolHostType() => ProtocolHostType.Native;
    public override IntPtr GetHostHwnd() => IntPtr.Zero;

    public override void Conn()
    {
        if (_disposed || _session != null || ParentWindow is not Window owner) return;
        var session = _session = new CancellationTokenSource();
        var view = new ContentControl
        {
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch
        };
        Content = view;
        Status = ProtocolHostStatus.Connecting;
        Dispatcher.InvokeAsync(async () =>
        {
            if (_session != session) return;
            var connected = await SshSftpExplorer.AttachAsync(owner, view, _native(owner), session.Token);
            if (_session == session)
                Status = connected ? ProtocolHostStatus.Connected : ProtocolHostStatus.Disconnected;
        });
    }

    public override void ReConn() { Stop(); Conn(); }
    public override void Close() { Dispose(); base.Close(); }

    private void Stop()
    {
        var session = _session;
        _session = null;
        session?.Cancel();
        session?.Dispose();
        Content = null;
        Status = ProtocolHostStatus.Disconnected;
    }

    public void Dispose()
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.InvokeAsync(Dispose); return; }
        if (_disposed) return;
        _disposed = true;
        Stop();
    }
}

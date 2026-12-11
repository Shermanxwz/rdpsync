// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using _1RM.Model;
using _1RM.Model.Protocol;
using _1RM.Service.Ssh;

namespace _1RM.View.Host.ProtocolHosts;

/// <summary>A locally hosted VT implementation, not a plain transcript. Renderer callbacks must be raised on the UI thread.</summary>
internal interface ISshTerminalRenderer
{
    FrameworkElement View { get; }
    event Action<ReadOnlyMemory<byte>> Input;
    event Action<uint, uint> ResizeRequested;
    Task RenderBytesAsync(ReadOnlyMemory<byte> frame, CancellationToken ct);
    void ShowStatus(string message);
    void Focus();
}

/// <summary>Not registered as a default runner. Requires a reviewed renderer before constructing an SSH tab.</summary>
internal sealed class NativeSshTabHost : HostBase
{
    private readonly ISshTerminalRenderer _renderer;
    private readonly Func<CancellationToken, Task<NativeSshSession>> _openVerified;
    private Generation? _active;
    private bool _closed;
    private uint _columns = 80, _rows = 24;

    private sealed record TerminalInput(byte[]? Bytes, uint Columns = 0, uint Rows = 0);
    private sealed class Generation
    {
        internal readonly CancellationTokenSource Stop = new();
        internal readonly Channel<TerminalInput> Input = Channel.CreateBounded<TerminalInput>(
            new BoundedChannelOptions(32) { SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.Wait });
    }

    // Call this from a dedicated native route before legacy commands and auto-SFTP.
    // Leave the application runner unset until a reviewed renderer is available.
    internal static NativeSshTabHost CreateVerified(SSH resolvedProfile, Window owner, ISshTerminalRenderer renderer,
        Func<string> loadPassword, Func<(Stream Key, string? Passphrase)> loadKey)
    {
        owner.Dispatcher.VerifyAccess();
        if (!int.TryParse(resolvedProfile.Port, NumberStyles.None, CultureInfo.InvariantCulture, out var port))
            throw new ArgumentException("Invalid SSH port.");
        var endpoint = SshEndpoint.Parse(resolvedProfile.Address, port);
        var username = resolvedProfile.UserName;
        var usePrivateKey = resolvedProfile.UsePrivateKeyForConnect == true;
        var native = new VerifiedNativeSsh(new SshTrustCoordinator(new SshLocalHostPins()));
        return new NativeSshTabHost(resolvedProfile, renderer, token => usePrivateKey
            ? native.ConnectKeyAsync(owner, endpoint, username, loadKey, token)
            : native.ConnectPasswordAsync(owner, endpoint, username, loadPassword, token));
    }

    private NativeSshTabHost(SSH profile, ISshTerminalRenderer renderer,
        Func<CancellationToken, Task<NativeSshSession>> openVerified) : base(profile)
    {
        _renderer = renderer;
        _openVerified = openVerified;
        Content = renderer.View;
        renderer.Input += WriteInput;
        renderer.ResizeRequested += Resize;
    }

    public override ProtocolHostType GetProtocolHostType() => ProtocolHostType.Native;
    public override IntPtr GetHostHwnd() => IntPtr.Zero;
    public override void FocusOnMe() => _renderer.Focus();

    public override void Conn()
    {
        Dispatcher.VerifyAccess();
        if (_closed) return;
        StopActive();
        var current = new Generation();
        _active = current;
        Status = ProtocolHostStatus.Connecting;
        _renderer.ShowStatus("Connecting to verified SSH host…");
        _ = RunAsync(current, _columns, _rows);
    }

    public override void ReConn() => Conn();

    public override void Close()
    {
        Dispatcher.VerifyAccess();
        if (_closed) return;
        _closed = true;
        _renderer.Input -= WriteInput;
        _renderer.ResizeRequested -= Resize;
        StopActive();
        Status = ProtocolHostStatus.Disconnected;
        base.Close();
    }

    private void StopActive()
    {
        var previous = _active;
        _active = null;
        if (previous is null) return;
        previous.Input.Writer.TryComplete();
        try { previous.Stop.Cancel(); } catch (AggregateException) { }
    }

    private void WriteInput(ReadOnlyMemory<byte> bytes)
    {
        Dispatcher.VerifyAccess();
        if (_active is null || Status != ProtocolHostStatus.Connected || bytes.IsEmpty) return;
        if (bytes.Length > SshTerminalChannel.MaxInputFrame ||
            !_active.Input.Writer.TryWrite(new TerminalInput(bytes.ToArray())))
        {
            StopActive();
            Status = ProtocolHostStatus.Disconnected;
            _renderer.ShowStatus("SSH input buffer limit reached. Disconnected without sending the rejected input.");
        }
    }

    private void Resize(uint columns, uint rows)
    {
        Dispatcher.VerifyAccess();
        if (columns is < 1 or > 500 || rows is < 1 or > 300) return;
        _columns = columns;
        _rows = rows;
        if (Status == ProtocolHostStatus.Connected)
            _active?.Input.Writer.TryWrite(new TerminalInput(null, columns, rows));
    }

    private async Task RunAsync(Generation current, uint columns, uint rows)
    {
        var ct = current.Stop.Token;
        SshTerminalChannel? channel = null;
        Task? reader = null, writer = null;
        try
        {
            channel = await SshTerminalChannel.OpenVerifiedAsync(_openVerified, columns, rows, ct);
            if (_active != current) return;
            Status = ProtocolHostStatus.Connected;
            _renderer.ShowStatus("SSH connected.");
            if (columns != _columns || rows != _rows)
                current.Input.Writer.TryWrite(new TerminalInput(null, _columns, _rows));

            reader = channel.ReadOutputAsync((frame, token) => Dispatcher.InvokeAsync(
                () => _active == current ? _renderer.RenderBytesAsync(frame, token) : Task.CompletedTask,
                DispatcherPriority.Normal, token).Task.Unwrap(), ct);
            writer = ForwardInputAsync(channel, current.Input.Reader, ct);
            var completed = await Task.WhenAny(reader, writer);
            await completed;
            if (_active == current) _renderer.ShowStatus("SSH session ended.");
        }
        catch (Exception)
        {
            if (_active == current && !ct.IsCancellationRequested)
                _renderer.ShowStatus("SSH connection could not be verified or completed.");
        }
        finally
        {
            current.Input.Writer.TryComplete();
            if (_active == current)
            {
                _active = null;
                Status = ProtocolHostStatus.Disconnected;
            }
            try { current.Stop.Cancel(); } catch (AggregateException) { }
            if (channel is not null)
            {
                try { await Task.Run(channel.Dispose); } catch (Exception) { }
            }
            if (reader is not null) await IgnoreStopAsync(reader);
            if (writer is not null) await IgnoreStopAsync(writer);
            current.Stop.Dispose();
        }
    }

    private static async Task ForwardInputAsync(SshTerminalChannel channel, ChannelReader<TerminalInput> reader,
        CancellationToken ct)
    {
        await foreach (var entry in reader.ReadAllAsync(ct).ConfigureAwait(false))
        {
            if (entry.Bytes is byte[] bytes)
                await channel.WriteInputAsync(bytes, ct).ConfigureAwait(false);
            else
                await channel.ResizeAsync(entry.Columns, entry.Rows, ct).ConfigureAwait(false);
        }
    }

    private static async Task IgnoreStopAsync(Task completion)
    {
        try { await completion; } catch (Exception) { }
    }
}

// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace _1RM.Service.Ssh;

/// <summary>Owns one verified SSH PTY and exposes bytes, not lines or decoded/loggable commands.</summary>
internal sealed class SshTerminalChannel : IDisposable
{
    internal const int MaxInputFrame = 16 * 1024;
    private const int OutputFrame = 16 * 1024;
    private readonly Stream _pty;
    private readonly IDisposable? _session;
    private readonly Action<uint, uint> _resize;
    private readonly SemaphoreSlim _serialize = new(1);
    private int _disposed;
    private int _reading;

    internal SshTerminalChannel(Stream pty, IDisposable? session, Action<uint, uint> resize) =>
        (_pty, _session, _resize) = (pty, session, resize);

    internal static async Task<SshTerminalChannel> OpenVerifiedAsync(
        Func<CancellationToken, Task<NativeSshSession>> openVerifiedSession,
        uint columns, uint rows, CancellationToken ct)
    {
        ValidateSize(columns, rows);
        ct.ThrowIfCancellationRequested();
        var session = await openVerifiedSession(ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            // The library's PTY-request APIs are synchronous; keep them off the WPF dispatcher.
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

    // Single read loop; await renderer backpressure instead of queuing an unbounded transcript.
    internal async Task ReadOutputAsync(Func<ReadOnlyMemory<byte>, CancellationToken, Task> render, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (Interlocked.Exchange(ref _reading, 1) != 0)
            throw new InvalidOperationException("An SSH terminal can have only one output reader.");
        using var cancellation = ct.Register(() =>
        {
            _ = Task.Run(() =>
            {
                try { Dispose(); } catch (Exception) { }
            });
        });
        var buffer = new byte[OutputFrame];
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var amount = await _pty.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
            if (amount == 0) return;
            // Renderer owns the callback's frame. Preserve even split UTF-8 and VT sequences.
            await render(buffer.AsMemory(0, amount).ToArray(), ct).ConfigureAwait(false);
        }
    }

    internal async Task WriteInputAsync(ReadOnlyMemory<byte> bytes, CancellationToken ct)
    {
        if (bytes.IsEmpty || bytes.Length > MaxInputFrame)
            throw new ArgumentOutOfRangeException(nameof(bytes), "Invalid SSH terminal input frame size.");
        await _serialize.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            await _pty.WriteAsync(bytes, ct).ConfigureAwait(false);
            // SSH.NET ShellStream may retain a small write until its buffer is flushed.
            await _pty.FlushAsync(ct).ConfigureAwait(false);
        }
        finally { _serialize.Release(); }
    }

    internal async Task ResizeAsync(uint columns, uint rows, CancellationToken ct)
    {
        ValidateSize(columns, rows);
        await _serialize.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            await Task.Run(() => _resize(columns, rows), ct).ConfigureAwait(false);
        }
        finally { _serialize.Release(); }
    }

    internal static void ValidateSize(uint columns, uint rows)
    {
        if (columns is < 1 or > 500 || rows is < 1 or > 300)
            throw new ArgumentOutOfRangeException(nameof(columns), "Invalid SSH terminal size.");
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _pty.Dispose(); }
        finally { _session?.Dispose(); }
        // _serialize deliberately not disposed here: already-running operations may release it.
        // SemaphoreSlim lazily creates a kernel wait handle only if one is requested, which this class never does.
    }
}

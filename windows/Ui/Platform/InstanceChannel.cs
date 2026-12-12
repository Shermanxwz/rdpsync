// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;

namespace RdpSync.Platform;

/// <summary>Forward one launch request to the current user's instance. All reads are bounded.</summary>
internal sealed class InstanceChannel : IDisposable
{
    private const int MaxMessage = 64 * 1024;
    private readonly string _name;
    private readonly NamedPipeServerStream? _server;
    private readonly CancellationTokenSource _closed = new();
    private readonly Dispatcher _dispatcher;
    private readonly TaskCompletionSource<Action<string>> _bound =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static readonly UTF8Encoding Utf8 = new(false, true);
    public bool IsServer => _server != null;

    public event Action<string> OnMessageReceived
    {
        add { if (!_bound.TrySetResult(value)) throw new InvalidOperationException("Listener already attached."); }
        remove { /* The sole listener lives until application shutdown. */ }
    }

    internal InstanceChannel(string name)
    {
        _name = name;
        _dispatcher = Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
        try
        {
            _server = new NamedPipeServerStream(name, PipeDirection.In, 1,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, MaxMessage + 4, 0);
        }
        catch (IOException) { return; }
        _ = ListenAsync(_server, _closed.Token);
    }

    public void NamedPipeSendMessage(string message)
    {
        var bytes = Utf8.GetBytes(message);
        if (bytes.Length is 0 or > MaxMessage) throw new ArgumentOutOfRangeException(nameof(message));
        using var peer = new NamedPipeClientStream(".", _name, PipeDirection.Out,
            PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        peer.Connect(3000);
        peer.WriteAsync(BitConverter.GetBytes(bytes.Length), timeout.Token).AsTask().GetAwaiter().GetResult();
        peer.WriteAsync(bytes, timeout.Token).AsTask().GetAwaiter().GetResult();
    }

    private async Task ListenAsync(NamedPipeServerStream server, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(4));
                var header = new byte[4];
                await server.ReadExactlyAsync(header, timeout.Token).ConfigureAwait(false);
                int length = BinaryPrimitives.ReadInt32LittleEndian(header);
                if (length is < 1 or > MaxMessage) continue;
                var bytes = new byte[length];
                await server.ReadExactlyAsync(bytes, timeout.Token).ConfigureAwait(false);
                string message = Utf8.GetString(bytes);
                var accept = await _bound.Task.WaitAsync(ct).ConfigureAwait(false);
                await _dispatcher.InvokeAsync(() => accept(message), DispatcherPriority.Normal, ct);
            }
            catch (Exception) when (ct.IsCancellationRequested) { return; }
            catch (Exception error) { LocalDiagnostics.Record(LocalDiagnostics.Level.Warning, error); }
            finally
            {
                try { if (server.IsConnected) server.Disconnect(); }
                catch (ObjectDisposedException) { }
                catch (IOException) { }
            }
        }
    }

    public void Dispose()
    {
        _closed.Cancel();
        _server?.Dispose();
        _closed.Dispose();
    }
}

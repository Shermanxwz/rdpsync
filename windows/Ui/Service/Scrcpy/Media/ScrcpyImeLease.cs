// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using _1RM.Service.Scrcpy.Adb;

namespace _1RM.Service.Scrcpy.Media;

/// <summary>The Android shell confirms InputReader registration and owns recovery on EOF.</summary>
internal sealed class ScrcpyImeLease : IDisposable
{
    private readonly object _gate = new();
    private readonly IDisposable _link;
    private readonly Stream _input;
    private readonly Stream _output;
    private readonly Timer _timer;
    private volatile bool _closed;
    internal bool Active => !_closed;

    internal static string Script(string name)
    {
        using var stream = typeof(ScrcpyImeLease).Assembly.GetManifestResourceStream($"RdpSync.PhoneInput.{name}.sh")
            ?? throw new IOException("Keyboard support file unavailable.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Replace("\r\n", "\n");
    }

    internal static async Task<ScrcpyImeLease> OpenAsync(AdbClient? adb, AdbHostBridgeClient? usb,
        string? serial, bool hardware, Action lost)
    {
        var service = $"shell:rdpsync_hardware={(hardware ? 1 : 0)}\n" + Script("lease");
        if (adb != null)
        {
            var stream = adb.OpenStream(service, 4000);
            stream.ReadTimeoutMs = 6000;
            return new ScrcpyImeLease(stream, stream.InputStream, stream.OutputStream, lost);
        }
        if (usb == null || string.IsNullOrWhiteSpace(serial)) throw new IOException("Keyboard link closed.");
        using var timeout = new CancellationTokenSource(4000);
        var socket = await usb.OpenServerServiceAsync(serial, service, timeout.Token).ConfigureAwait(false);
        socket.ReceiveTimeout = 6000;
        socket.SendTimeout = 4000;
        return new ScrcpyImeLease(socket, socket.GetStream(), socket.GetStream(), lost);
    }

    internal ScrcpyImeLease(IDisposable link, Stream input, Stream output, Action lost)
    {
        _link = link;
        _input = input;
        _output = output;
        try
        {
            if (_input.ReadByte() is not ('R' or 'H')) throw new IOException("Keyboard not detected by Android.");
            _timer = new Timer(_ =>
            {
                lock (_gate)
                {
                    if (_closed) return;
                    try
                    {
                        _output.Write("keep\n"u8);
                        Expect('R');
                        return;
                    }
                    catch (Exception)
                    {
                        _closed = true;
                        _timer?.Dispose();
                        _link.Dispose();
                    }
                }
                lost();
            }, null, 4000, 4000);
        }
        catch
        {
            link.Dispose();
            throw;
        }
    }

    private void Expect(char value)
    {
        if (_input.ReadByte() != value) throw new IOException("Soft keyboard control unavailable.");
    }

    internal void Verify()
    {
        lock (_gate)
        {
            if (_closed) throw new IOException("Keyboard link closed.");
            _output.Write("verify\n"u8);
            Expect('R');
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_closed) return;
            _closed = true;
            _timer.Dispose();
            using (_link)
            {
                _output.Write("stop\n"u8);
                Expect('D');
            }
        }
    }
}

// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace _1RM.Service.Scrcpy.Adb;

public static class AdbProtocol
{
    public const int HeaderBytes = 24;
    public const int A_SYNC = 0x434e5953;
    public const int A_CNXN = 0x4e584e43;
    public const int A_OPEN = 0x4e45504f;
    public const int A_OKAY = 0x59414b4f;
    public const int A_CLSE = 0x45534c43;
    public const int A_WRTE = 0x45545257;
    public const int A_AUTH = 0x48545541;

    public const int A_VERSION = 0x01000001;
    public const int DefaultMaxData = 256 * 1024;
    public const int MaxAcceptedPayload = 4 * 1024 * 1024;

    public const int AuthToken = 1;
    public const int AuthSignature = 2;
    public const int AuthRsaPublicKey = 3;

    public const string DefaultBanner = "host::features=shell_v2,cmd,stat_v2,ls_v2,fixed_push_mkdir,apex,abb,sendrecv_v2";

    public readonly record struct ParsedHeader(
        int Command,
        int Arg0,
        int Arg1,
        int DataLength,
        int DataCrc32,
        int Magic);

    public static int Checksum(ReadOnlySpan<byte> data)
    {
        unchecked
        {
            var sum = 0;
            for (var i = 0; i < data.Length; i++)
                sum += data[i];
            return sum;
        }
    }

    public static ParsedHeader ParseHeader(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length != HeaderBytes)
            throw new ArgumentException($"ADB header must be {HeaderBytes} bytes.", nameof(bytes));

        var command = BinaryPrimitives.ReadInt32LittleEndian(bytes[0..4]);
        var arg0 = BinaryPrimitives.ReadInt32LittleEndian(bytes[4..8]);
        var arg1 = BinaryPrimitives.ReadInt32LittleEndian(bytes[8..12]);
        var dataLength = BinaryPrimitives.ReadInt32LittleEndian(bytes[12..16]);
        var dataCrc32 = BinaryPrimitives.ReadInt32LittleEndian(bytes[16..20]);
        var magic = BinaryPrimitives.ReadInt32LittleEndian(bytes[20..24]);

        int expectedMagic;
        unchecked { expectedMagic = command ^ -1; }
        if (magic != expectedMagic)
            throw new IOException($"Invalid ADB packet magic: cmd=0x{(uint)command:x8} magic=0x{(uint)magic:x8}");
        if (dataLength < 0 || dataLength > MaxAcceptedPayload)
            throw new IOException($"Invalid ADB payload length: {dataLength}");

        return new ParsedHeader(command, arg0, arg1, dataLength, dataCrc32, magic);
    }
}

public sealed class AdbMessage
{
    public int Command { get; }
    public int Arg0 { get; }
    public int Arg1 { get; }
    public byte[] Data { get; }

    public AdbMessage(int command, int arg0, int arg1, byte[]? data = null)
    {
        Command = command;
        Arg0 = arg0;
        Arg1 = arg1;
        Data = data ?? Array.Empty<byte>();
    }

    public byte[] EncodeHeader()
    {
        var buf = new byte[AdbProtocol.HeaderBytes];
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(0, 4), Command);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(4, 4), Arg0);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(8, 4), Arg1);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(12, 4), Data.Length);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(16, 4), AdbProtocol.Checksum(Data));
        int magic;
        unchecked { magic = Command ^ -1; }
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(20, 4), magic);
        return buf;
    }
}

/// <summary>
/// Pure C# ADB protocol client supporting RSA authentication, 256 KiB+ maxdata, and full
/// concurrent stream multiplexing (<c>shell:</c>, <c>sync:</c>, <c>localabstract:</c>, <c>tcpip:</c>).
/// </summary>
public sealed class AdbClient : IDisposable
{
    private readonly IAdbTransport _transport;
    private readonly AdbKeyPair _keyPair;
    private readonly int _requestedMaxData;
    private readonly int _connectTimeoutMs;
    private readonly ConcurrentDictionary<int, AdbStream> _streams = new();
    private int _nextLocalId;
    private int _closed;
    private Thread? _readerThread;

    public int PeerMaxData { get; private set; }
    public string DeviceBanner { get; private set; } = string.Empty;

    public AdbClient(
        IAdbTransport transport,
        AdbKeyPair keyPair,
        int requestedMaxData = AdbProtocol.DefaultMaxData,
        int connectTimeoutMs = 30_000)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _keyPair = keyPair ?? throw new ArgumentNullException(nameof(keyPair));
        _requestedMaxData = requestedMaxData;
        _connectTimeoutMs = connectTimeoutMs;
        PeerMaxData = requestedMaxData;
    }

    /// <summary>
    /// Performs the ADB CNXN/AUTH handshake and launches the background multiplexer reader thread.
    /// </summary>
    public string Connect(string banner = AdbProtocol.DefaultBanner, Action? onAwaitingDeviceAuth = null)
    {
        var cnxnBytes = Encoding.UTF8.GetBytes(banner + "\0");
        _transport.WriteMessage(new AdbMessage(AdbProtocol.A_CNXN, AdbProtocol.A_VERSION, _requestedMaxData, cnxnBytes));

        var sentSignature = false;
        var sentPublicKey = false;
        while (true)
        {
            var msg = _transport.ReadMessage();
            switch (msg.Command)
            {
                case AdbProtocol.A_CNXN:
                    PeerMaxData = Math.Min(_requestedMaxData, Math.Max(4096, msg.Arg1));
                    DeviceBanner = Encoding.UTF8.GetString(msg.Data).TrimEnd('\0');
                    StartReaderLoop();
                    return DeviceBanner;

                case AdbProtocol.A_AUTH:
                    if (msg.Arg0 != AdbProtocol.AuthToken)
                        throw new IOException($"Unexpected ADB AUTH type from device: {msg.Arg0}");
                    if (!sentSignature)
                    {
                        sentSignature = true;
                        var sig = _keyPair.SignAuthToken(msg.Data);
                        _transport.WriteMessage(new AdbMessage(AdbProtocol.A_AUTH, AdbProtocol.AuthSignature, 0, sig));
                    }
                    else if (!sentPublicKey)
                    {
                        sentPublicKey = true;
                        onAwaitingDeviceAuth?.Invoke();
                        var pub = _keyPair.AdbPublicKeyPayload();
                        _transport.WriteMessage(new AdbMessage(AdbProtocol.A_AUTH, AdbProtocol.AuthRsaPublicKey, 0, pub));
                    }
                    else
                    {
                        throw new IOException("ADB authentication rejected by device.");
                    }
                    break;

                default:
                    throw new IOException($"Unexpected ADB message during handshake: 0x{(uint)msg.Command:x8}");
            }
        }
    }

    public AdbStream OpenStream(string destination, int? timeoutMs = null)
    {
        if (Volatile.Read(ref _closed) != 0)
            throw new ObjectDisposedException(nameof(AdbClient));

        var localId = Interlocked.Increment(ref _nextLocalId);
        var stream = new AdbStream(this, localId);
        _streams[localId] = stream;
        var payload = Encoding.UTF8.GetBytes(destination + "\0");
        try
        {
            _transport.WriteMessage(new AdbMessage(AdbProtocol.A_OPEN, localId, 0, payload));
            stream.AwaitOpen(timeoutMs ?? _connectTimeoutMs);
            return stream;
        }
        catch
        {
            _streams.TryRemove(localId, out _);
            stream.MarkClosedLocally();
            throw;
        }
    }

    public AdbStream OpenShell(string command) => OpenStream($"shell:{command}");

    public string ExecShell(string command, int? timeoutMs = null)
    {
        using var stream = OpenStream($"shell:{command}", timeoutMs);
        using var ms = new MemoryStream();
        var buf = new byte[16 * 1024];
        while (true)
        {
            var n = stream.InputStream.Read(buf, 0, buf.Length);
            if (n <= 0) break;
            ms.Write(buf, 0, n);
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    public AdbStream OpenLocalAbstract(string socketName) => OpenStream($"localabstract:{socketName}");

    public string EnableTcpIp(int port = 5555)
    {
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        using var stream = OpenStream($"tcpip:{port}");
        using var ms = new MemoryStream();
        stream.InputStream.CopyTo(ms);
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    internal void SendWrite(int localId, int remoteId, byte[] data) =>
        _transport.WriteMessage(new AdbMessage(AdbProtocol.A_WRTE, localId, remoteId, data));

    internal void SendOkay(int localId, int remoteId) =>
        _transport.WriteMessage(new AdbMessage(AdbProtocol.A_OKAY, localId, remoteId));

    internal void SendClose(int localId, int remoteId)
    {
        _streams.TryRemove(localId, out _);
        if (Volatile.Read(ref _closed) == 0)
        {
            try { _transport.WriteMessage(new AdbMessage(AdbProtocol.A_CLSE, localId, remoteId)); } catch { }
        }
    }

    private void StartReaderLoop()
    {
        var thread = new Thread(() =>
        {
            try
            {
                while (Volatile.Read(ref _closed) == 0)
                {
                    var msg = _transport.ReadMessage();
                    Dispatch(msg);
                }
            }
            catch
            {
                CloseAllStreams();
            }
        })
        {
            IsBackground = true,
            Name = "rdpsync-adb-mux",
        };
        _readerThread = thread;
        thread.Start();
    }

    private void Dispatch(AdbMessage msg)
    {
        switch (msg.Command)
        {
            case AdbProtocol.A_OKAY:
                if (_streams.TryGetValue(msg.Arg1, out var okayStream))
                    okayStream.OnOkay(msg.Arg0);
                break;

            case AdbProtocol.A_WRTE:
                if (_streams.TryGetValue(msg.Arg1, out var writeStream))
                {
                    writeStream.OnWrite(msg.Data);
                    SendOkay(msg.Arg1, msg.Arg0);
                }
                else
                {
                    try { _transport.WriteMessage(new AdbMessage(AdbProtocol.A_CLSE, 0, msg.Arg0)); } catch { }
                }
                break;

            case AdbProtocol.A_CLSE:
                if (_streams.TryRemove(msg.Arg1, out var closeStream))
                    closeStream.OnRemoteClose();
                break;
        }
    }

    private void CloseAllStreams()
    {
        foreach (var kv in _streams)
        {
            if (_streams.TryRemove(kv.Key, out var stream))
                stream.OnRemoteClose();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        CloseAllStreams();
        try { _transport.Dispose(); } catch { }
    }
}

public sealed class AdbStream : IDisposable
{
    private readonly AdbClient _client;
    private readonly TaskCompletionSource<int> _openTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly BlockingCollection<bool> _writeReady = new(16);
    private readonly BlockingCollection<byte[]> _readQueue = new(512);
    private static readonly byte[] EofSentinel = Array.Empty<byte>();

    private int _remoteClosed;
    private int _localClosed;

    public int LocalId { get; }
    public int RemoteId { get; private set; }
    public Stream InputStream { get; }
    public Stream OutputStream { get; }

    internal AdbStream(AdbClient client, int localId)
    {
        _client = client;
        LocalId = localId;
        InputStream = new AdbReadStream(this);
        OutputStream = new AdbWriteStream(this);
    }

    public void ReadFully(byte[] buffer, int offset = 0, int? count = null)
    {
        var len = count ?? (buffer.Length - offset);
        var pos = 0;
        while (pos < len)
        {
            var n = InputStream.Read(buffer, offset + pos, len - pos);
            if (n <= 0)
                throw new EndOfStreamException($"ADB stream reached EOF after {pos}/{len} bytes.");
            pos += n;
        }
    }

    internal void AwaitOpen(int timeoutMs)
    {
        if (!_openTcs.Task.Wait(timeoutMs))
            throw new IOException("Timed out waiting for ADB stream OPEN acknowledgement.");
        RemoteId = _openTcs.Task.GetAwaiter().GetResult();
    }

    internal void OnOkay(int peerRemoteId)
    {
        if (!_openTcs.Task.IsCompleted)
        {
            RemoteId = peerRemoteId;
            _openTcs.TrySetResult(peerRemoteId);
        }
        try { _writeReady.TryAdd(true); } catch (ObjectDisposedException) { }
    }

    internal void OnWrite(byte[] data)
    {
        if (data.Length == 0) return;
        try { _readQueue.Add(data); } catch (InvalidOperationException) { } catch (ObjectDisposedException) { }
    }

    internal void OnRemoteClose()
    {
        if (Interlocked.Exchange(ref _remoteClosed, 1) != 0) return;
        _openTcs.TrySetException(new IOException("ADB stream rejected or closed by remote."));
        try { _writeReady.TryAdd(false); } catch { }
        try { _readQueue.TryAdd(EofSentinel); } catch { }
    }

    internal void MarkClosedLocally()
    {
        Interlocked.Exchange(ref _localClosed, 1);
        try { _writeReady.TryAdd(false); } catch { }
        try { _readQueue.TryAdd(EofSentinel); } catch { }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _localClosed, 1) != 0) return;
        var rid = RemoteId;
        try { _writeReady.TryAdd(false); } catch { }
        try { _readQueue.TryAdd(EofSentinel); } catch { }
        _client.SendClose(LocalId, rid);
    }

    private sealed class AdbReadStream : Stream
    {
        private readonly AdbStream _owner;
        private byte[]? _current;
        private int _offset;

        public AdbReadStream(AdbStream owner) => _owner = owner;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (count == 0) return 0;
            while (_current is null || _offset >= _current.Length)
            {
                byte[] next;
                try { next = _owner._readQueue.Take(); }
                catch { return 0; }

                if (ReferenceEquals(next, EofSentinel))
                {
                    try { _owner._readQueue.TryAdd(EofSentinel); } catch { }
                    return 0;
                }
                _current = next;
                _offset = 0;
            }

            var avail = _current.Length - _offset;
            var toCopy = Math.Min(count, avail);
            Buffer.BlockCopy(_current, _offset, buffer, offset, toCopy);
            _offset += toCopy;
            return toCopy;
        }
    }

    private sealed class AdbWriteStream : Stream
    {
        private readonly AdbStream _owner;
        public AdbWriteStream(AdbStream owner) => _owner = owner;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (count == 0) return;
            if (Volatile.Read(ref _owner._localClosed) != 0 || Volatile.Read(ref _owner._remoteClosed) != 0)
                throw new IOException("ADB stream is closed.");

            var maxChunk = Math.Max(4096, _owner._client.PeerMaxData);
            var pos = 0;
            while (pos < count)
            {
                if (!_owner._writeReady.TryTake(out var ok, TimeSpan.FromSeconds(30)) || !ok
                    || Volatile.Read(ref _owner._localClosed) != 0 || Volatile.Read(ref _owner._remoteClosed) != 0)
                {
                    throw new IOException("ADB stream closed before write acknowledgement.");
                }

                var chunkSize = Math.Min(count - pos, maxChunk);
                var chunk = new byte[chunkSize];
                Buffer.BlockCopy(buffer, offset + pos, chunk, 0, chunkSize);
                _owner._client.SendWrite(_owner.LocalId, _owner.RemoteId, chunk);
                pos += chunkSize;
            }
        }
    }
}

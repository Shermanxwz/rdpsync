// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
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
    public const int DefaultMaxData = 1024 * 1024;
    public const int MaxAcceptedPayload = 4 * 1024 * 1024;
    public const int InitialDelayedAckBytes = 16 * 1024 * 1024;
    public const int MaxPipelinedWrites = 32;
    public const int MaxPipelinedBytes = 32 * 1024;

    public const int AuthToken = 1;
    public const int AuthSignature = 2;
    public const int AuthRsaPublicKey = 3;

    public const string DefaultBanner =
        "host::features=shell_v2,cmd,stat_v2,ls_v2,fixed_push_mkdir,apex,abb,sendrecv_v2,delayed_ack";

    public readonly record struct ParsedHeader(
        int Command,
        int Arg0,
        int Arg1,
        int DataLength,
        int DataCrc32,
        int Magic);

    public static bool ParsePeerSupportsDelayedAck(string? deviceBanner)
    {
        if (string.IsNullOrWhiteSpace(deviceBanner)) return false;
        var idx = deviceBanner.IndexOf("features=", StringComparison.Ordinal);
        if (idx < 0) return false;
        var rest = deviceBanner.Substring(idx + "features=".Length);
        var semi = rest.IndexOf(';');
        if (semi >= 0) rest = rest.Substring(0, semi);
        foreach (var token in rest.Split(','))
        {
            if (string.Equals(token.Trim(), "delayed_ack", StringComparison.Ordinal))
                return true;
        }
        return false;
    }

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
/// Pure C# ADB protocol client supporting RSA authentication, 1 MiB maxdata, ADB <c>delayed_ack</c>
/// sliding-window flow control with legacy fallback, bounded control pipelining, and full concurrent
/// stream multiplexing (<c>shell:</c>, <c>sync:</c>, <c>localabstract:</c>, <c>tcpip:</c>).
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
    private long _lastOpenRttMs;

    public int PeerMaxData { get; private set; }
    public string DeviceBanner { get; private set; } = string.Empty;
    public bool PeerSupportsDelayedAck { get; private set; }
    public long LastOpenRttMs => Interlocked.Read(ref _lastOpenRttMs);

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
                    PeerSupportsDelayedAck = AdbProtocol.ParsePeerSupportsDelayedAck(DeviceBanner);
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

    public AdbStream OpenStream(string destination, int? timeoutMs = null, bool pipelinedWrites = false,
        int receiveCredit = AdbProtocol.InitialDelayedAckBytes)
    {
        if (Volatile.Read(ref _closed) != 0)
            throw new ObjectDisposedException(nameof(AdbClient));

        var localId = Interlocked.Increment(ref _nextLocalId);
        var useDelayedAck = PeerSupportsDelayedAck;
        var stream = new AdbStream(this, localId, useDelayedAck, pipelinedWrites,
            Math.Clamp(receiveCredit, 1, AdbProtocol.InitialDelayedAckBytes));
        _streams[localId] = stream;
        var payload = Encoding.UTF8.GetBytes(destination + "\0");
        var openArg1 = useDelayedAck ? Math.Clamp(receiveCredit, 1, AdbProtocol.InitialDelayedAckBytes) : 0;
        try
        {
            var sw = Stopwatch.StartNew();
            _transport.WriteMessage(new AdbMessage(AdbProtocol.A_OPEN, localId, openArg1, payload));
            stream.AwaitOpen(timeoutMs ?? _connectTimeoutMs);
            sw.Stop();
            Interlocked.Exchange(ref _lastOpenRttMs, Math.Max(1L, sw.ElapsedMilliseconds));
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
        stream.ReadTimeoutMs = timeoutMs ?? _connectTimeoutMs;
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

    public AdbStream OpenLocalAbstract(string socketName, bool pipelinedWrites = false) =>
        OpenStream($"localabstract:{socketName}", pipelinedWrites: pipelinedWrites);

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

    internal void SendOkay(int localId, int remoteId, int ackedBytes = 0)
    {
        if (ackedBytes > 0)
        {
            var ackPayload = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(ackPayload, ackedBytes);
            _transport.WriteMessage(new AdbMessage(AdbProtocol.A_OKAY, localId, remoteId, ackPayload));
        }
        else
        {
            _transport.WriteMessage(new AdbMessage(AdbProtocol.A_OKAY, localId, remoteId));
        }
    }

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
                    okayStream.OnOkay(msg.Arg0, msg.Data);
                break;

            case AdbProtocol.A_WRTE:
                if (_streams.TryGetValue(msg.Arg1, out var writeStream))
                {
                    writeStream.OnWrite(msg.Data);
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
    private const int HighWaterBytes = 512 * 1024;
    private const int HighWaterPackets = 128;
    private const int MaxBufferedBytes = HighWaterBytes + AdbProtocol.InitialDelayedAckBytes + AdbProtocol.MaxAcceptedPayload;
    private const int MaxBufferedPackets = 8192;
    private readonly Queue<byte[]> _readQueue = new();
    private readonly object _readLock = new();
    private int _bufferedBytes, _pendingAckBytes, _pendingAckPackets;
    private long _acknowledgedWrites;
    public long OldestPendingWriteMs
    {
        get
        {
            lock (_writeLock)
            {
                return _pendingWrites.TryPeek(out var first)
                    ? (Stopwatch.GetTimestamp() - first.SentTicks) * 1000 / Stopwatch.Frequency
                    : 0;
            }
        }
    }

    public long AcknowledgedWrites => Interlocked.Read(ref _acknowledgedWrites);

    private readonly object _writeLock = new();
    private sealed class PendingWrite
    {
        public long SentTicks { get; }
        public int RemainingBytes { get; set; }

        public PendingWrite(long sentTicks, int remainingBytes)
        {
            SentTicks = sentTicks;
            RemainingBytes = remainingBytes;
        }
    }

    private readonly Queue<PendingWrite> _pendingWrites = new();
    private bool _useDelayedAck;
    private readonly bool _pipelinedWrites;
    private long _delayedAckWindowBytes;
    private int _legacyInFlightCount;
    private int _legacyInFlightBytes;
    private bool _opened;

    private long _lastWriteRttMs = -1L;
    private double _ewmaWriteRttMs = -1.0;

    private int _remoteClosed;
    private int _localClosed;

    public int LocalId { get; }
    public int RemoteId { get; private set; }
    public bool UseDelayedAck => _useDelayedAck;
    public bool PipelinedWrites => _pipelinedWrites;
    public long LastWriteRttMs => Interlocked.Read(ref _lastWriteRttMs);
    public long EwmaWriteRttMs
    {
        get
        {
            var v = Volatile.Read(ref _ewmaWriteRttMs);
            return v < 0 ? -1L : (long)Math.Round(v);
        }
    }
    public Stream InputStream { get; }
    public Stream OutputStream { get; }

    internal AdbStream(AdbClient client, int localId, bool useDelayedAck = false, bool pipelinedWrites = false,
        int openingCredit = AdbProtocol.InitialDelayedAckBytes)
    {
        _openingCredit = openingCredit;
        _client = client;
        LocalId = localId;
        _useDelayedAck = useDelayedAck;
        _pipelinedWrites = pipelinedWrites;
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

    internal void OnOkay(int peerRemoteId, byte[]? data)
    {
        var nowTicks = Stopwatch.GetTimestamp();
        lock (_writeLock)
        {
            if (!_opened)
            {
                _opened = true;
                RemoteId = peerRemoteId;
                if (_useDelayedAck)
                {
                    if (data is { Length: >= 4 })
                    {
                        var initialWindow = BinaryPrimitives.ReadInt32LittleEndian(data);
                        if (initialWindow > 0)
                        {
                            _delayedAckWindowBytes = initialWindow;
                        }
                        else
                        {
                            _useDelayedAck = false;
                        }
                    }
                    else
                    {
                        // Peer did not include delayed_ack initial window; fall back cleanly to legacy flow control.
                        _useDelayedAck = false;
                    }
                }
                _openTcs.TrySetResult(peerRemoteId);
                Monitor.PulseAll(_writeLock);
                return;
            }

            if (_useDelayedAck)
            {
                var acked = data is { Length: >= 4 } ? BinaryPrimitives.ReadInt32LittleEndian(data) : 0;
                if (acked > 0)
                    _delayedAckWindowBytes += acked;
                RecordWriteAckLocked(nowTicks, acked);
            }
            else
            {
                var releasedBytes = RecordWriteAckLocked(nowTicks, 0);
                if (_legacyInFlightCount > 0) _legacyInFlightCount--;
                _legacyInFlightBytes = Math.Max(0, _legacyInFlightBytes - releasedBytes);
            }

            Monitor.PulseAll(_writeLock);
        }
    }

    private int RecordWriteAckLocked(long nowTicks, int ackedBytes)
    {
        if (_pendingWrites.Count == 0) return 0;

        if (_useDelayedAck && ackedBytes > 0)
        {
            var remaining = ackedBytes;
            long? latestRtt = null;
            while (_pendingWrites.Count > 0 && remaining > 0)
            {
                var head = _pendingWrites.Peek();
                if (head.RemainingBytes <= remaining)
                {
                    _pendingWrites.Dequeue();
                    remaining -= head.RemainingBytes;
                    latestRtt = Math.Max(1L, (long)Math.Round((nowTicks - head.SentTicks) * 1000.0 / Stopwatch.Frequency));
                }
                else
                {
                    head.RemainingBytes -= remaining;
                    remaining = 0;
                }
            }
            if (latestRtt.HasValue)
                UpdateWriteRttSample(latestRtt.Value);
            return ackedBytes;
        }
        else
        {
            var oldest = _pendingWrites.Dequeue();
            var rttMs = Math.Max(1L, (long)Math.Round((nowTicks - oldest.SentTicks) * 1000.0 / Stopwatch.Frequency));
            UpdateWriteRttSample(rttMs);
            return oldest.RemainingBytes;
        }
    }

    private void UpdateWriteRttSample(long rttMs)
    {
        Interlocked.Exchange(ref _lastWriteRttMs, rttMs);
        var prev = Volatile.Read(ref _ewmaWriteRttMs);
        var next = prev < 0 ? rttMs : (prev * 0.75 + rttMs * 0.25);
        Volatile.Write(ref _ewmaWriteRttMs, next);
        Interlocked.Increment(ref _acknowledgedWrites);
    }

    private int AcquireSendCredit(int requested)
    {
        var deadlineTicks = Stopwatch.GetTimestamp() + (long)((_pipelinedWrites ? 18_000L : 30_000L) * (Stopwatch.Frequency / 1000.0));
        lock (_writeLock)
        {
            while (true)
            {
                if (Volatile.Read(ref _localClosed) != 0 || Volatile.Read(ref _remoteClosed) != 0)
                    throw new IOException("ADB stream closed before write acknowledgement.");

                if (_useDelayedAck)
                {
                    if (_delayedAckWindowBytes > 0)
                    {
                        var granted = (int)Math.Min(_delayedAckWindowBytes, requested);
                        _delayedAckWindowBytes -= granted;
                        _pendingWrites.Enqueue(new PendingWrite(Stopwatch.GetTimestamp(), granted));
                        return granted;
                    }
                }
                else
                {
                    var maxCount = _pipelinedWrites ? AdbProtocol.MaxPipelinedWrites : 1;
                    var maxBytes = _pipelinedWrites ? AdbProtocol.MaxPipelinedBytes : int.MaxValue;
                    var canSend = _legacyInFlightCount < maxCount
                                  && (_legacyInFlightCount == 0 || _legacyInFlightBytes + requested <= maxBytes);
                    if (canSend)
                    {
                        _legacyInFlightCount++;
                        _legacyInFlightBytes += requested;
                        _pendingWrites.Enqueue(new PendingWrite(Stopwatch.GetTimestamp(), requested));
                        return requested;
                    }
                }

                var remainingMs = (int)((deadlineTicks - Stopwatch.GetTimestamp()) * 1000.0 / Stopwatch.Frequency);
                if (remainingMs <= 0)
                    throw new IOException("ADB stream timed out waiting for write acknowledgement.");
                Monitor.Wait(_writeLock, Math.Min(remainingMs, 100));
            }
        }
    }

    // The multiplexer's only reader may not wait on a stalled decoder. Withhold
    // credit on this stream until it drains. Other streams continue independently.
    internal void OnWrite(byte[] data)
    {
        var overflow = false;
        lock (_readLock)
        {
            if (Volatile.Read(ref _localClosed) != 0 || Volatile.Read(ref _remoteClosed) != 0) return;
            if (data.Length != 0)
            {
                overflow = _readQueue.Count >= MaxBufferedPackets || _bufferedBytes + data.Length > MaxBufferedBytes;
                if (!overflow)
                {
                    _readQueue.Enqueue(data);
                    _bufferedBytes += data.Length;
                    Monitor.PulseAll(_readLock);
                    if (_bufferedBytes >= HighWaterBytes || _readQueue.Count >= HighWaterPackets)
                    {
                        _pendingAckBytes += data.Length;
                        _pendingAckPackets++;
                        return;
                    }
                }
            }
        }
        if (overflow) Dispose();
        else Acknowledge(data.Length, 1);
    }

    // Bounded metadata/shell reads only. Live video and control can remain silent.
    internal int ReadTimeoutMs { get; set; }

    private byte[]? ReadChunk()
    {
        long start = ReadTimeoutMs > 0 ? Environment.TickCount64 : 0;
        int bytes = 0, packets = 0;
        byte[] data;
        lock (_readLock)
        {
            while (_readQueue.Count == 0)
            {
                if (Volatile.Read(ref _remoteClosed) != 0 || Volatile.Read(ref _localClosed) != 0) return null;
                if (ReadTimeoutMs > 0)
                {
                    long remaining = ReadTimeoutMs - (Environment.TickCount64 - start);
                    if (remaining <= 0) throw new TimeoutException("ADB stream read timed out.");
                    Monitor.Wait(_readLock, (int)remaining);
                }
                else Monitor.Wait(_readLock);
            }
            data = _readQueue.Dequeue();
            _bufferedBytes -= data.Length;
            if (_pendingAckPackets > 0 && _bufferedBytes <= HighWaterBytes / 2 &&
                _readQueue.Count <= HighWaterPackets / 2)
            {
                bytes = _pendingAckBytes;
                packets = _pendingAckPackets;
                _pendingAckBytes = _pendingAckPackets = 0;
            }
        }
        if (packets != 0) Acknowledge(bytes, packets);
        return data;
    }

    // Withhold only earned video credit. On recovery return exactly the withheld
    // bytes, never exceeding the opening window or affecting audio/control ACKs.
    private readonly int _openingCredit;
    internal int OpeningCredit => _openingCredit;
    private int _deferredCredit, _retainedCredit;

    internal void LimitVideoCredit(int limit)
    {
        lock (_readLock) _deferredCredit = Math.Max(0, _openingCredit - Math.Max(24 * 1024, limit));
    }

    private void Acknowledge(int bytes, int packets)
    {
        if (Volatile.Read(ref _localClosed) != 0 || Volatile.Read(ref _remoteClosed) != 0) return;
        if (UseDelayedAck)
        {
            int grant;
            lock (_readLock)
            {
                var available = _retainedCredit + bytes;
                _retainedCredit = Math.Min(_deferredCredit, available);
                grant = available - _retainedCredit;
            }
            if (grant > 0 || bytes == 0) _client.SendOkay(LocalId, RemoteId, grant);
        }
        else for (var i = 0; i < packets; i++) _client.SendOkay(LocalId, RemoteId);
    }

    internal void OnRemoteClose()
    {
        if (Interlocked.Exchange(ref _remoteClosed, 1) != 0) return;
        _openTcs.TrySetException(new IOException("ADB stream rejected or closed by remote."));
        lock (_writeLock) { Monitor.PulseAll(_writeLock); }
        lock (_readLock) { Monitor.PulseAll(_readLock); }
    }

    internal void MarkClosedLocally()
    {
        Interlocked.Exchange(ref _localClosed, 1);
        lock (_writeLock) { Monitor.PulseAll(_writeLock); }
        lock (_readLock) { Monitor.PulseAll(_readLock); }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _localClosed, 1) != 0) return;
        var rid = RemoteId;
        lock (_writeLock) { Monitor.PulseAll(_writeLock); }
        lock (_readLock) { Monitor.PulseAll(_readLock); }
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
                _current = _owner.ReadChunk();
                if (_current is null) return 0;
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
                var chunkSize = _owner.AcquireSendCredit(Math.Min(count - pos, maxChunk));
                var chunk = new byte[chunkSize];
                Buffer.BlockCopy(buffer, offset + pos, chunk, 0, chunkSize);
                _owner._client.SendWrite(_owner.LocalId, _owner.RemoteId, chunk);
                pos += chunkSize;
            }
        }
    }
}

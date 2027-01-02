// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using RdpSync.Linux.Core.Platform;
using RdpSync.Linux.Core.Security;
using RdpSync.Linux.Core.Ssh;
using Renci.SshNet;

namespace RdpSync.Linux.Core.Scrcpy;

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


public sealed record AdbStatResult(int Mode, long Size, long MtimeSeconds)
{
    public bool Exists => Mode != 0 || Size != 0L || MtimeSeconds != 0L;
    public bool IsDirectory => (Mode & 0xF000) == 0x4000;
}

public sealed record AdbDirEntry(string Name, int Mode, long Size, long MtimeSeconds)
{
    public bool IsDirectory => (Mode & 0xF000) == 0x4000;
}

public sealed record ApkInstallResult(bool Success, string Output);

/// <summary>
/// Pure C# ADB <c>sync:</c> protocol client supporting <c>Stat</c>, <c>List</c>, <c>Push</c> (64 KiB chunks),
/// <c>Pull</c>, <c>Mkdir</c>, <c>Delete</c>, <c>Rename</c>, and remote <c>InstallApk</c>.
/// </summary>
public sealed class AdbSyncClient
{
    public const int SyncDataMax = 64 * 1024;
    public const int IdStat = 0x54415453; // "STAT"
    public const int IdList = 0x5453494c; // "LIST"
    public const int IdDent = 0x544e4544; // "DENT"
    public const int IdSend = 0x444e4553; // "SEND"
    public const int IdRecv = 0x56434552; // "RECV"
    public const int IdData = 0x41544144; // "DATA"
    public const int IdDone = 0x454e4f44; // "DONE"
    public const int IdOkay = 0x59414b4f; // "OKAY"
    public const int IdFail = 0x4c494146; // "FAIL"
    public const int IdQuit = 0x54495551; // "QUIT"

    private readonly AdbClient _client;

    public AdbSyncClient(AdbClient client)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
    }

    public AdbStatResult Stat(string remotePath)
    {
        using var stream = _client.OpenStream("sync:");
        SendRequest(stream, IdStat, remotePath);
        var resp = new byte[16];
        stream.ReadFully(resp);
        var id = BinaryPrimitives.ReadInt32LittleEndian(resp.AsSpan(0, 4));
        if (id != IdStat)
            throw new IOException($"Unexpected ADB sync STAT response id: 0x{(uint)id:x8}");
        var mode = BinaryPrimitives.ReadInt32LittleEndian(resp.AsSpan(4, 4));
        var size = BinaryPrimitives.ReadUInt32LittleEndian(resp.AsSpan(8, 4));
        var mtime = BinaryPrimitives.ReadUInt32LittleEndian(resp.AsSpan(12, 4));
        SendQuit(stream);
        return new AdbStatResult(mode, size, mtime);
    }

    public IReadOnlyList<AdbDirEntry> List(string remotePath)
    {
        var entries = new List<AdbDirEntry>();
        using var stream = _client.OpenStream("sync:");
        SendRequest(stream, IdList, remotePath);
        var header = new byte[20];
        while (true)
        {
            stream.ReadFully(header, 0, 4);
            var id = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(0, 4));
            switch (id)
            {
                case IdDent:
                {
                    stream.ReadFully(header, 4, 16);
                    var mode = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4, 4));
                    var size = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(8, 4));
                    var mtime = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(12, 4));
                    var nameLen = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(16, 4));
                    if (nameLen < 0 || nameLen > 64 * 1024)
                        throw new IOException($"Invalid DENT name length: {nameLen}");
                    var nameBytes = new byte[nameLen];
                    stream.ReadFully(nameBytes);
                    entries.Add(new AdbDirEntry(Encoding.UTF8.GetString(nameBytes), mode, size, mtime));
                    break;
                }
                case IdDone:
                    stream.ReadFully(header, 4, 16);
                    SendQuit(stream);
                    return entries;

                case IdFail:
                {
                    stream.ReadFully(header, 4, 4);
                    var msgLen = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4, 4));
                    var msgBytes = new byte[Math.Clamp(msgLen, 0, 64 * 1024)];
                    stream.ReadFully(msgBytes);
                    throw new IOException($"ADB sync LIST failed: {Encoding.UTF8.GetString(msgBytes)}");
                }
                default:
                    throw new IOException($"Unexpected ADB sync LIST id: 0x{(uint)id:x8}");
            }
        }
    }

    public long Push(
        string remotePath,
        Stream input,
        int mode = 0b110_100_100, // 0644
        long totalBytes = -1L,
        long? mtimeSeconds = null,
        Action<long, long>? onProgress = null)
    {
        var mtime = mtimeSeconds ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        using var stream = _client.OpenStream("sync:");
        SendRequest(stream, IdSend, $"{remotePath},{mode}");
        var chunk = new byte[SyncDataMax];
        var hdr = new byte[8];
        long transferred = 0;

        while (true)
        {
            var n = input.Read(chunk, 0, chunk.Length);
            if (n <= 0) break;
            BinaryPrimitives.WriteInt32LittleEndian(hdr.AsSpan(0, 4), IdData);
            BinaryPrimitives.WriteInt32LittleEndian(hdr.AsSpan(4, 4), n);
            stream.OutputStream.Write(hdr, 0, 8);
            stream.OutputStream.Write(chunk, 0, n);
            transferred += n;
            onProgress?.Invoke(transferred, totalBytes);
        }

        BinaryPrimitives.WriteInt32LittleEndian(hdr.AsSpan(0, 4), IdDone);
        unchecked { BinaryPrimitives.WriteInt32LittleEndian(hdr.AsSpan(4, 4), (int)mtime); }
        stream.OutputStream.Write(hdr, 0, 8);

        var resp = new byte[8];
        stream.ReadFully(resp);
        var respId = BinaryPrimitives.ReadInt32LittleEndian(resp.AsSpan(0, 4));
        var respLen = BinaryPrimitives.ReadInt32LittleEndian(resp.AsSpan(4, 4));
        switch (respId)
        {
            case IdOkay:
                SendQuit(stream);
                return transferred;

            case IdFail:
            {
                var msgBytes = new byte[Math.Clamp(respLen, 0, 64 * 1024)];
                stream.ReadFully(msgBytes);
                throw new IOException($"ADB sync PUSH failed: {Encoding.UTF8.GetString(msgBytes)}");
            }
            default:
                throw new IOException($"Unexpected ADB sync PUSH response: 0x{(uint)respId:x8}");
        }
    }

    public long Pull(
        string remotePath,
        Stream output,
        Action<long>? onProgress = null)
    {
        long total = 0;
        using var stream = _client.OpenStream("sync:");
        SendRequest(stream, IdRecv, remotePath);
        var hdr = new byte[8];
        while (true)
        {
            stream.ReadFully(hdr);
            var id = BinaryPrimitives.ReadInt32LittleEndian(hdr.AsSpan(0, 4));
            var len = BinaryPrimitives.ReadInt32LittleEndian(hdr.AsSpan(4, 4));
            switch (id)
            {
                case IdData:
                {
                    if (len < 0 || len > 4 * 1024 * 1024)
                        throw new IOException($"Invalid ADB sync DATA length: {len}");
                    var data = new byte[len];
                    stream.ReadFully(data);
                    output.Write(data, 0, len);
                    total += len;
                    onProgress?.Invoke(total);
                    break;
                }
                case IdDone:
                    SendQuit(stream);
                    return total;

                case IdFail:
                {
                    var msgBytes = new byte[Math.Clamp(len, 0, 64 * 1024)];
                    stream.ReadFully(msgBytes);
                    throw new IOException($"ADB sync PULL failed: {Encoding.UTF8.GetString(msgBytes)}");
                }
                default:
                    throw new IOException($"Unexpected ADB sync PULL id: 0x{(uint)id:x8}");
            }
        }
    }

    public string Mkdir(string remotePath) => _client.ExecShell($"mkdir -p {ShellQuote(remotePath)}");
    public string Delete(string remotePath) => _client.ExecShell($"rm -rf {ShellQuote(remotePath)}");
    public string Rename(string fromPath, string toPath) =>
        _client.ExecShell($"mv {ShellQuote(fromPath)} {ShellQuote(toPath)}");

    public ApkInstallResult InstallApk(
        Stream apkInput,
        long apkSize = -1L,
        Action<long, long>? onProgress = null)
    {
        var remoteTmp = $"/data/local/tmp/rdpsync_install_{Guid.NewGuid():D}.apk";
        try
        {
            Push(remoteTmp, apkInput, mode: 0b110_100_100, totalBytes: apkSize, onProgress: onProgress);
            var output = _client.ExecShell($"pm install -r {ShellQuote(remoteTmp)}").Trim();
            return new ApkInstallResult(output.Contains("Success", StringComparison.Ordinal), output);
        }
        finally
        {
            try { _client.ExecShell($"rm -f {ShellQuote(remoteTmp)}"); } catch { }
        }
    }

    private static void SendRequest(AdbStream stream, int id, string path)
    {
        var pathBytes = Encoding.UTF8.GetBytes(path);
        var buf = new byte[8 + pathBytes.Length];
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(0, 4), id);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(4, 4), pathBytes.Length);
        Buffer.BlockCopy(pathBytes, 0, buf, 8, pathBytes.Length);
        stream.OutputStream.Write(buf, 0, buf.Length);
    }

    private static void SendQuit(AdbStream stream)
    {
        try
        {
            var quit = new byte[8];
            BinaryPrimitives.WriteInt32LittleEndian(quit.AsSpan(0, 4), IdQuit);
            BinaryPrimitives.WriteInt32LittleEndian(quit.AsSpan(4, 4), 0);
            stream.OutputStream.Write(quit, 0, 8);
        }
        catch { }
    }

    internal static string ShellQuote(string arg) => "'" + arg.Replace("'", "'\"'\"'", StringComparison.Ordinal) + "'";
}


/// <summary>
/// Local-only per-device ADB RSA-2048 keypair implementing AOSP's 524-byte little-endian
/// RSAPublicKey wire encoding and PKCS#1 v1.5 SHA-1 DigestInfo token signing.
/// Never uploaded to WebDAV or exported.
/// </summary>
public sealed class AdbKeyPair : IDisposable
{
    public const string DefaultIdentity = "user@rdpsync";
    public const int AospRsaKeyBytes = 524;
    private const int KeyLengthWords = 64;

    private readonly RSA _rsa;
    public string Identity { get; }

    public AdbKeyPair(RSA rsa, string identity = DefaultIdentity)
    {
        _rsa = rsa ?? throw new ArgumentNullException(nameof(rsa));
        if (_rsa.KeySize != 2048)
            throw new ArgumentException($"ADB requires an RSA-2048 key, got {_rsa.KeySize} bits.", nameof(rsa));
        Identity = string.IsNullOrWhiteSpace(identity) ? DefaultIdentity : identity;
    }

    public static AdbKeyPair Generate(string identity = DefaultIdentity) =>
        new(RSA.Create(2048), identity);

    public byte[] ExportPkcs8PrivateKey() => _rsa.ExportPkcs8PrivateKey();

    public static AdbKeyPair FromPkcs8PrivateKey(ReadOnlySpan<byte> pkcs8, string identity = DefaultIdentity)
    {
        var rsa = RSA.Create();
        try
        {
            rsa.ImportPkcs8PrivateKey(pkcs8, out _);
            return new AdbKeyPair(rsa, identity);
        }
        catch
        {
            rsa.Dispose();
            throw;
        }
    }

    public byte[] AdbPublicKeyPayload()
    {
        var binary = EncodeAospPublicKey(_rsa.ExportParameters(includePrivateParameters: false));
        var b64 = Convert.ToBase64String(binary);
        return Encoding.UTF8.GetBytes($"{b64} {Identity}\0");
    }

    public byte[] SignAuthToken(byte[] token)
    {
        ArgumentNullException.ThrowIfNull(token);
        if (token.Length != 20)
            throw new ArgumentException($"ADB AUTH token must be 20 bytes, got {token.Length}.", nameof(token));
        return _rsa.SignHash(token, HashAlgorithmName.SHA1, RSASignaturePadding.Pkcs1);
    }

    public bool VerifyAuthTokenSignature(byte[] token, byte[] signature)
    {
        if (token is null || token.Length != 20 || signature is null) return false;
        return _rsa.VerifyHash(token, signature, HashAlgorithmName.SHA1, RSASignaturePadding.Pkcs1);
    }

    public static byte[] EncodeAospPublicKey(RSAParameters parameters)
    {
        if (parameters.Modulus is null || parameters.Exponent is null)
            throw new ArgumentException("RSA public parameters must include Modulus and Exponent.");

        var modulus = new BigInteger(parameters.Modulus, isUnsigned: true, isBigEndian: true);
        if (modulus.GetBitLength() != 2048)
            throw new ArgumentException($"ADB requires RSA-2048 modulus, got {modulus.GetBitLength()} bits.");

        var exponent = new BigInteger(parameters.Exponent, isUnsigned: true, isBigEndian: true);
        var r32 = BigInteger.One << 32;
        var r = BigInteger.One << 2048;
        var rr = (r * r) % modulus;

        var n0 = (uint)(modulus % r32);
        var n0Inv = ModInverse2Pow32(n0);
        uint negN0Inv;
        unchecked { negN0Inv = (uint)(0UL - n0Inv); }

        var buf = new byte[AospRsaKeyBytes];
        var offset = 0;
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(offset, 4), KeyLengthWords);
        offset += 4;
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(offset, 4), negN0Inv);
        offset += 4;

        var nRem = modulus;
        for (var i = 0; i < KeyLengthWords; i++)
        {
            nRem = BigInteger.DivRem(nRem, r32, out var word);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(offset, 4), (uint)word);
            offset += 4;
        }

        var rrRem = rr;
        for (var i = 0; i < KeyLengthWords; i++)
        {
            rrRem = BigInteger.DivRem(rrRem, r32, out var word);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(offset, 4), (uint)word);
            offset += 4;
        }

        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(offset, 4), (uint)exponent);
        return buf;
    }

    private static uint ModInverse2Pow32(uint a)
    {
        unchecked
        {
            uint x = a;
            x *= 2u - a * x;
            x *= 2u - a * x;
            x *= 2u - a * x;
            x *= 2u - a * x;
            return x;
        }
    }

    public void Dispose() => _rsa.Dispose();
}

/// <summary>
/// Persists the local per-device ADB RSA-2048 keypair under DataDir/adb-keys/adbkey.enc
/// encrypted at rest via LinuxSecretProtector (libsecret keyring or 0600 AES-256-GCM master key).
/// </summary>
public sealed class AdbKeyStore
{
    private static readonly byte[] SecretPurpose = Encoding.UTF8.GetBytes("RdpSync.Linux.Scrcpy.AdbRsaKey.v1");
    private readonly string _keyFilePath;
    private readonly LinuxSecretProtector _protector;
    private readonly object _gate = new();

    public AdbKeyStore(RdpSyncPaths paths, LinuxSecretProtector protector)
        : this(Path.Combine((paths ?? throw new ArgumentNullException(nameof(paths))).DataDir, "adb-keys"), protector)
    {
    }

    public AdbKeyStore(string directory, LinuxSecretProtector protector)
    {
        if (string.IsNullOrWhiteSpace(directory))
            throw new ArgumentException("ADB key directory is required.", nameof(directory));
        _protector = protector ?? throw new ArgumentNullException(nameof(protector));
        _keyFilePath = Path.Combine(directory, "adbkey.enc");
    }

    public string KeyFilePath => _keyFilePath;

    public AdbKeyPair GetOrCreate(string identity = AdbKeyPair.DefaultIdentity)
    {
        lock (_gate)
        {
            if (File.Exists(_keyFilePath))
            {
                var cipher = File.ReadAllBytes(_keyFilePath);
                var pkcs8 = _protector.UnprotectBytes(cipher, SecretPurpose);
                try
                {
                    return AdbKeyPair.FromPkcs8PrivateKey(pkcs8, identity);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(pkcs8);
                }
            }

            var created = AdbKeyPair.Generate(identity);
            var rawKey = created.ExportPkcs8PrivateKey();
            try
            {
                var protectedBytes = _protector.ProtectBytes(rawKey, SecretPurpose);
                var dir = Path.GetDirectoryName(_keyFilePath);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);
                var tmp = _keyFilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    File.WriteAllBytes(tmp, protectedBytes);
                    if (OperatingSystem.IsLinux())
                    {
                        try { File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite); } catch { }
                    }
                    File.Move(tmp, _keyFilePath, overwrite: true);
                }
                finally
                {
                    try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                }
                return created;
            }
            catch
            {
                created.Dispose();
                throw;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(rawKey);
            }
        }
    }
}

public interface IAdbTransport : IDisposable
{
    AdbMessage ReadMessage();
    void WriteMessage(AdbMessage message);
}

public sealed class StreamAdbTransport : IAdbTransport
{
    private readonly Stream _input;
    private readonly Stream _output;
    private readonly Action? _onDispose;
    private readonly object _writeLock = new();
    private int _disposed;

    public StreamAdbTransport(Stream bidirectionalStream, Action? onDispose = null)
        : this(bidirectionalStream, bidirectionalStream, onDispose) { }

    public StreamAdbTransport(Stream input, Stream output, Action? onDispose = null)
    {
        _input = input ?? throw new ArgumentNullException(nameof(input));
        _output = output ?? throw new ArgumentNullException(nameof(output));
        _onDispose = onDispose;
    }

    public AdbMessage ReadMessage()
    {
        var headerBytes = new byte[AdbProtocol.HeaderBytes];
        ReadExact(_input, headerBytes);
        var hdr = AdbProtocol.ParseHeader(headerBytes);
        var data = hdr.DataLength == 0 ? Array.Empty<byte>() : new byte[hdr.DataLength];
        if (hdr.DataLength > 0)
            ReadExact(_input, data);
        return new AdbMessage(hdr.Command, hdr.Arg0, hdr.Arg1, data);
    }

    public void WriteMessage(AdbMessage message)
    {
        var header = message.EncodeHeader();
        lock (_writeLock)
        {
            _output.Write(header, 0, header.Length);
            if (message.Data.Length > 0)
                _output.Write(message.Data, 0, message.Data.Length);
            _output.Flush();
        }
    }

    internal static void ReadExact(Stream stream, byte[] buffer)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = stream.Read(buffer, offset, buffer.Length - offset);
            if (read <= 0)
                throw new EndOfStreamException($"ADB transport closed after {offset}/{buffer.Length} bytes.");
            offset += read;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _onDispose?.Invoke(); } catch { }
        try { _input.Dispose(); } catch { }
        if (!ReferenceEquals(_input, _output))
        {
            try { _output.Dispose(); } catch { }
        }
    }
}

public sealed class TcpAdbTransport : IAdbTransport
{
    public const int SocketBufferBytes = 256 * 1024;
    private readonly TcpClient _tcp;
    private readonly StreamAdbTransport _inner;

    private TcpAdbTransport(TcpClient tcp)
    {
        _tcp = tcp;
        _inner = new StreamAdbTransport(tcp.GetStream(), () => tcp.Dispose());
    }

    public static async Task<TcpAdbTransport> ConnectAsync(
        string host,
        int port,
        int connectTimeoutMs = 15_000,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(host)) throw new ArgumentException("ADB host is required.", nameof(host));
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));

        var tcp = new TcpClient
        {
            NoDelay = true,
            ReceiveBufferSize = SocketBufferBytes,
            SendBufferSize = SocketBufferBytes,
        };
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(connectTimeoutMs);
        try
        {
            await tcp.ConnectAsync(host, port, cts.Token).ConfigureAwait(false);
            return new TcpAdbTransport(tcp);
        }
        catch
        {
            tcp.Dispose();
            throw;
        }
    }

    public AdbMessage ReadMessage() => _inner.ReadMessage();
    public void WriteMessage(AdbMessage message) => _inner.WriteMessage(message);
    public void Dispose() => _inner.Dispose();
}

public sealed class SshTunneledAdbTransport : IAdbTransport
{
    private readonly SshClient _sshClient;
    private readonly PrivateKeyFile? _privateKeyFile;
    private readonly ForwardedPortLocal _forwardedPort;
    private readonly TcpAdbTransport _tcpTransport;
    private int _disposed;

    public uint LocalBoundPort => _forwardedPort.BoundPort;
    public string RemoteAdbHost { get; }
    public int RemoteAdbPort { get; }

    private SshTunneledAdbTransport(
        SshClient sshClient,
        PrivateKeyFile? privateKeyFile,
        ForwardedPortLocal forwardedPort,
        TcpAdbTransport tcpTransport,
        string remoteAdbHost,
        int remoteAdbPort)
    {
        _sshClient = sshClient;
        _privateKeyFile = privateKeyFile;
        _forwardedPort = forwardedPort;
        _tcpTransport = tcpTransport;
        RemoteAdbHost = remoteAdbHost;
        RemoteAdbPort = remoteAdbPort;
    }

    public static async Task<SshTunneledAdbTransport> ConnectAsync(
        string sshHost,
        int sshPort,
        string sshUsername,
        string? password,
        byte[]? privateKeyBytes,
        string? passphrase,
        string expectedHostFingerprint,
        string remoteAdbHost = "127.0.0.1",
        int remoteAdbPort = 5555,
        int connectTimeoutMs = 15_000,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(remoteAdbHost))
            throw new ArgumentException("Remote ADB host is required.", nameof(remoteAdbHost));
        if (remoteAdbPort is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(remoteAdbPort));

        PrivateKeyFile? keyFile = null;
        AuthenticationMethod auth;
        if (privateKeyBytes is { Length: > 0 })
        {
            using var ms = new MemoryStream(privateKeyBytes, writable: false);
            keyFile = string.IsNullOrEmpty(passphrase)
                ? new PrivateKeyFile(ms)
                : new PrivateKeyFile(ms, passphrase);
            auth = new PrivateKeyAuthenticationMethod(sshUsername, keyFile);
        }
        else
        {
            auth = new PasswordAuthenticationMethod(sshUsername, password ?? string.Empty);
        }

        SshClient? client = null;
        ForwardedPortLocal? forward = null;
        try
        {
            client = await NativeSshSession.ConnectVerifiedAsync(
                sshHost,
                sshPort,
                sshUsername,
                auth,
                expectedHostFingerprint,
                info => new SshClient(info),
                ct).ConfigureAwait(false);

            forward = new ForwardedPortLocal("127.0.0.1", 0, remoteAdbHost, (uint)remoteAdbPort);
            client.AddForwardedPort(forward);
            forward.Start();

            var tcp = await TcpAdbTransport.ConnectAsync("127.0.0.1", (int)forward.BoundPort, connectTimeoutMs, ct)
                .ConfigureAwait(false);
            return new SshTunneledAdbTransport(client, keyFile, forward, tcp, remoteAdbHost, remoteAdbPort);
        }
        catch
        {
            try { forward?.Stop(); } catch { }
            try { forward?.Dispose(); } catch { }
            try { client?.Dispose(); } catch { }
            try { keyFile?.Dispose(); } catch { }
            throw;
        }
    }

    public AdbMessage ReadMessage() => _tcpTransport.ReadMessage();
    public void WriteMessage(AdbMessage message) => _tcpTransport.WriteMessage(message);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _tcpTransport.Dispose(); } catch { }
        try { _forwardedPort.Stop(); } catch { }
        try { _forwardedPort.Dispose(); } catch { }
        try { _sshClient.Dispose(); } catch { }
        try { _privateKeyFile?.Dispose(); } catch { }
    }
}

public sealed record AdbUsbDeviceInfo(
    string Serial,
    string State,
    string? Product,
    string? Model,
    string? Device,
    string? TransportId);

public sealed class AdbHostBridgeClient
{
    public const int DefaultAdbServerPort = 5037;
    private static readonly Regex DeviceLineRegex = new(
        @"^(?<serial>\S+)\s+(?<state>device|offline|unauthorized|recovery|sideload|bootloader|host)(?<rest>.*)$",
        RegexOptions.Compiled);

    public string AdbExecutablePath { get; }
    public int ServerPort { get; }

    public AdbHostBridgeClient(string? adbExecutablePath = null, int serverPort = DefaultAdbServerPort)
    {
        AdbExecutablePath = string.IsNullOrWhiteSpace(adbExecutablePath)
            ? ResolveLinuxAdbPath()
            : adbExecutablePath;
        ServerPort = serverPort;
    }

    public static string ResolveLinuxAdbPath()
    {
        var envOverride = Environment.GetEnvironmentVariable("RDPSYNC_ADB_PATH");
        if (!string.IsNullOrWhiteSpace(envOverride) && File.Exists(envOverride))
            return envOverride;

        var bundled = Path.Combine(AppContext.BaseDirectory, "scrcpy", "adb");
        if (File.Exists(bundled))
            return bundled;

        foreach (var candidate in new[] { "/usr/bin/adb", "/usr/local/bin/adb", "/snap/bin/adb" })
        {
            if (File.Exists(candidate))
                return candidate;
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var p = Path.Combine(dir, "adb");
            if (File.Exists(p))
                return p;
        }

        return "/usr/bin/adb";
    }

    public bool IsAdbInstalled => File.Exists(AdbExecutablePath);

    public static IReadOnlyList<AdbUsbDeviceInfo> ParseDevicesOutput(string output)
    {
        var result = new List<AdbUsbDeviceInfo>();
        if (string.IsNullOrWhiteSpace(output)) return result;

        using var reader = new StringReader(output);
        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith("List of devices", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("*", StringComparison.Ordinal))
                continue;

            var match = DeviceLineRegex.Match(trimmed);
            if (!match.Success) continue;

            string? product = null, model = null, device = null, transportId = null;
            var rest = match.Groups["rest"].Value;
            foreach (var token in rest.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                var idx = token.IndexOf(':');
                if (idx <= 0 || idx >= token.Length - 1) continue;
                var key = token[..idx];
                var val = token[(idx + 1)..];
                switch (key)
                {
                    case "product": product = val; break;
                    case "model": model = val; break;
                    case "device": device = val; break;
                    case "transport_id": transportId = val; break;
                }
            }

            result.Add(new AdbUsbDeviceInfo(
                Serial: match.Groups["serial"].Value,
                State: match.Groups["state"].Value,
                Product: product,
                Model: model,
                Device: device,
                TransportId: transportId));
        }
        return result;
    }

    public async Task<IReadOnlyList<AdbUsbDeviceInfo>> ListDevicesAsync(CancellationToken ct = default)
    {
        var (exitCode, stdout, stderr) = await RunAdbCommandAsync(["devices", "-l"], ct).ConfigureAwait(false);
        if (exitCode != 0)
            throw new IOException($"adb devices failed (exit {exitCode}): {stderr.Trim()}");
        return ParseDevicesOutput(stdout);
    }

    public async Task<string> EnableTcpIpAsync(string serial, int port = 5555, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(serial)) throw new ArgumentException("Serial is required.", nameof(serial));
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        var (exitCode, stdout, stderr) = await RunAdbCommandAsync(
            ["-s", serial, "tcpip", port.ToString(CultureInfo.InvariantCulture)], ct).ConfigureAwait(false);
        if (exitCode != 0)
            throw new IOException($"adb tcpip failed (exit {exitCode}): {stderr.Trim()}");
        return stdout.Trim();
    }

    public async Task<string> PairWirelessAsync(string host, int port, string pairingCode, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(host)) throw new ArgumentException("Host is required.", nameof(host));
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        if (string.IsNullOrWhiteSpace(pairingCode)) throw new ArgumentException("Pairing code is required.", nameof(pairingCode));
        var (exitCode, stdout, stderr) = await RunAdbCommandAsync(
            ["pair", $"{host}:{port}", pairingCode.Trim()], ct).ConfigureAwait(false);
        var combined = string.IsNullOrWhiteSpace(stdout) ? stderr.Trim() : stdout.Trim();
        if (exitCode != 0 || combined.Contains("Failed:", StringComparison.OrdinalIgnoreCase))
            throw new IOException($"adb pair failed: {combined}");
        return combined;
    }

    public async Task EnsureServerStartedAsync(CancellationToken ct = default)
    {
        var (exitCode, _, stderr) = await RunAdbCommandAsync(["start-server"], ct).ConfigureAwait(false);
        if (exitCode != 0)
            throw new IOException($"adb start-server failed (exit {exitCode}): {stderr.Trim()}");
    }

    public async Task<TcpClient> OpenServerServiceAsync(string serial, string service, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(serial)) throw new ArgumentException("Serial is required.", nameof(serial));
        if (string.IsNullOrWhiteSpace(service)) throw new ArgumentException("Service is required.", nameof(service));

        var tcp = new TcpClient { NoDelay = true };
        try
        {
            await tcp.ConnectAsync(IPAddress.Loopback, ServerPort, ct).ConfigureAwait(false);
            var stream = tcp.GetStream();
            await SendSmartSocketCommandAsync(stream, $"host:transport:{serial}", ct).ConfigureAwait(false);
            await SendSmartSocketCommandAsync(stream, service, ct).ConfigureAwait(false);
            return tcp;
        }
        catch
        {
            tcp.Dispose();
            throw;
        }
    }

    public static byte[] FormatSmartSocketRequest(string command)
    {
        var payload = Encoding.UTF8.GetBytes(command);
        var header = Encoding.ASCII.GetBytes(payload.Length.ToString("X4", CultureInfo.InvariantCulture));
        var framed = new byte[4 + payload.Length];
        Buffer.BlockCopy(header, 0, framed, 0, 4);
        Buffer.BlockCopy(payload, 0, framed, 4, payload.Length);
        return framed;
    }

    private static async Task SendSmartSocketCommandAsync(Stream stream, string command, CancellationToken ct)
    {
        var framed = FormatSmartSocketRequest(command);
        await stream.WriteAsync(framed, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);

        var status = new byte[4];
        await ReadExactAsync(stream, status, ct).ConfigureAwait(false);
        var statusText = Encoding.ASCII.GetString(status);
        if (string.Equals(statusText, "OKAY", StringComparison.Ordinal))
            return;

        if (string.Equals(statusText, "FAIL", StringComparison.Ordinal))
        {
            var lenHex = new byte[4];
            await ReadExactAsync(stream, lenHex, ct).ConfigureAwait(false);
            var msgLen = int.Parse(Encoding.ASCII.GetString(lenHex), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            var msgBytes = new byte[Math.Clamp(msgLen, 0, 64 * 1024)];
            await ReadExactAsync(stream, msgBytes, ct).ConfigureAwait(false);
            throw new IOException($"ADB server rejected '{command}': {Encoding.UTF8.GetString(msgBytes)}");
        }
        throw new IOException($"Unexpected ADB server response '{statusText}' for '{command}'.");
    }

    private static async Task ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct).ConfigureAwait(false);
            if (n <= 0) throw new EndOfStreamException("ADB server socket closed unexpectedly.");
            offset += n;
        }
    }

    private async Task<(int ExitCode, string StdOut, string StdErr)> RunAdbCommandAsync(
        IReadOnlyList<string> args,
        CancellationToken ct)
    {
        if (!File.Exists(AdbExecutablePath))
            throw new FileNotFoundException($"未在系统中检测到 adb 可执行文件（已检查 '{AdbExecutablePath}'）。请执行 sudo apt install adb 后重试。", AdbExecutablePath);

        var psi = new ProcessStartInfo
        {
            FileName = AdbExecutablePath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var arg in args)
            psi.ArgumentList.Add(arg);

        using var proc = Process.Start(psi) ?? throw new IOException("无法启动 adb 进程。");
        var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = proc.StandardError.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        return (proc.ExitCode, await stdoutTask.ConfigureAwait(false), await stderrTask.ConfigureAwait(false));
    }
}

// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

namespace _1RM.Service.Scrcpy.Protocol;

/// <summary>
/// Single-thread FIFO coalescing batch control dispatcher for <c>scrcpy-server v5.1</c>.
/// Guarantees zero UI-thread blocking, strict FIFO ordering around non-MOVE barriers,
/// trailing <c>ACTION_MOVE</c> coalescing per <c>pointerId</c>, 12 ms move pacing with 0 ms
/// immediate barrier flush, bounded batch writes (<c>&lt;= min(64 KiB, peerMaxData)</c>),
/// and true ADB RTT telemetry.
/// </summary>
public sealed class ScrcpyControlDispatcher : IDisposable
{
    public const int DefaultMaxBatchBytes = 64 * 1024;
    public const int MinMaxBatchBytes = 1024;
    public const int DefaultMoveMinIntervalMs = 12;

    private readonly struct QueuedItem
    {
        public readonly bool IsMove;
        public readonly long PointerId;
        public readonly byte[] Payload;

        public QueuedItem(bool isMove, long pointerId, byte[] payload)
        {
            IsMove = isMove;
            PointerId = pointerId;
            Payload = payload;
        }
    }

    private readonly Action<byte[], int, int> _writeBatch;
    private readonly int _maxBatchBytes;
    private readonly int _moveMinIntervalMs;
    private readonly Func<long>? _externalRttProvider;
    private readonly object _queueLock = new();
    private readonly List<QueuedItem> _queue = new(64);
    private readonly Thread _worker;

    private bool _closed;
    private bool _writing;
    private bool _disposed;
    private double _ewmaWriteMs;
    private bool _hasEwma;
    private long _lastWriteDurationMs;
    private long _lastMoveSendTicks;
    private long _batchesSent;
    private long _messagesSent;
    private long _movesCoalesced;

    public ScrcpyControlDispatcher(
        ScrcpyControlWriter writer,
        int peerMaxData = DefaultMaxBatchBytes,
        int moveMinIntervalMs = DefaultMoveMinIntervalMs,
        Func<long>? externalRttProvider = null)
        : this(
            (buf, offset, count) =>
            {
                if (writer is null) throw new ArgumentNullException(nameof(writer));
                writer.WriteRawBatch(buf, offset, count);
            },
            peerMaxData,
            moveMinIntervalMs,
            externalRttProvider)
    {
    }

    internal ScrcpyControlDispatcher(
        Action<byte[], int, int> writeBatch,
        int peerMaxData = DefaultMaxBatchBytes,
        int moveMinIntervalMs = DefaultMoveMinIntervalMs,
        Func<long>? externalRttProvider = null)
    {
        _writeBatch = writeBatch ?? throw new ArgumentNullException(nameof(writeBatch));
        _maxBatchBytes = Math.Clamp(peerMaxData > 0 ? peerMaxData : DefaultMaxBatchBytes, MinMaxBatchBytes, DefaultMaxBatchBytes);
        _moveMinIntervalMs = Math.Max(0, moveMinIntervalMs);
        _externalRttProvider = externalRttProvider;
        _worker = new Thread(RunLoop)
        {
            Name = "ScrcpyControlDispatcher",
            IsBackground = true,
        };
        _worker.Start();
    }

    public int MaxBatchBytes => _maxBatchBytes;
    public int MoveMinIntervalMs => _moveMinIntervalMs;
    public long ControlRttMs
    {
        get
        {
            if (_externalRttProvider is not null)
            {
                var ext = _externalRttProvider();
                if (ext >= 0) return ext;
            }
            return (long)Math.Round(Volatile.Read(ref _ewmaWriteMs));
        }
    }
    public long LastWriteDurationMs => Interlocked.Read(ref _lastWriteDurationMs);
    public long BatchesSent => Interlocked.Read(ref _batchesSent);
    public long MessagesSent => Interlocked.Read(ref _messagesSent);
    public long MovesCoalesced => Interlocked.Read(ref _movesCoalesced);

    public event Action<Exception>? DispatchError;

    /// <summary>
    /// Enqueues a non-coalesceable control message (barrier: DOWN, UP, KEY, SCROLL, RESIZE, UHID, etc.).
    /// Never blocks the caller and immediately wakes any move-pacing wait (0 ms barrier delay).
    /// </summary>
    public bool EnqueueControl(byte[] payload)
    {
        if (payload is null || payload.Length == 0) return false;
        lock (_queueLock)
        {
            if (_closed) return false;
            _queue.Add(new QueuedItem(isMove: false, pointerId: 0L, payload: payload));
            Monitor.PulseAll(_queueLock);
            return true;
        }
    }

    /// <summary>
    /// Enqueues a touch <c>ACTION_MOVE</c> packet. If an earlier MOVE for the same <paramref name="pointerId"/>
    /// already exists after the last non-MOVE barrier, it is replaced in-place so stale moves are dropped
    /// without violating ordering against barriers.
    /// </summary>
    public bool EnqueueTouchMove(long pointerId, byte[] payload)
    {
        if (payload is null || payload.Length == 0) return false;
        lock (_queueLock)
        {
            if (_closed) return false;
            for (var i = _queue.Count - 1; i >= 0; i--)
            {
                var existing = _queue[i];
                if (!existing.IsMove)
                    break; // Barrier: never coalesce across non-MOVE events
                if (existing.PointerId == pointerId)
                {
                    _queue[i] = new QueuedItem(isMove: true, pointerId: pointerId, payload: payload);
                    Interlocked.Increment(ref _movesCoalesced);
                    return true;
                }
            }
            _queue.Add(new QueuedItem(isMove: true, pointerId: pointerId, payload: payload));
            Monitor.PulseAll(_queueLock);
            return true;
        }
    }

    /// <summary>
    /// Waits briefly for pending items to flush (primarily for graceful shutdown and unit tests).
    /// </summary>
    public bool Flush(int timeoutMs = 1500)
    {
        var deadline = Stopwatch.GetTimestamp() + (long)(timeoutMs * (Stopwatch.Frequency / 1000.0));
        lock (_queueLock)
        {
            while (!_closed && (_queue.Count > 0 || _writing))
            {
                var remainingMs = (int)((deadline - Stopwatch.GetTimestamp()) * 1000.0 / Stopwatch.Frequency);
                if (remainingMs <= 0) return false;
                Monitor.Wait(_queueLock, remainingMs);
            }
            return !_closed;
        }
    }

    private void RunLoop()
    {
        var batchBuffer = new byte[_maxBatchBytes];
        var batchItems = new List<byte[]>(32);

        while (true)
        {
            batchItems.Clear();
            var totalBytes = 0;
            var batchHasMove = false;

            lock (_queueLock)
            {
                while (true)
                {
                    while (_queue.Count == 0 && !_closed)
                    {
                        Monitor.Wait(_queueLock);
                    }

                    if (_queue.Count == 0 && _closed)
                        return;

                    // If queue contains only MOVE events, pace them at >= _moveMinIntervalMs (~83 Hz).
                    // Any non-MOVE barrier immediately bypasses pacing (0 ms flush).
                    if (!_closed && _moveMinIntervalMs > 0 && _lastMoveSendTicks > 0 && !HasBarrierLocked())
                    {
                        var elapsedMs = (Stopwatch.GetTimestamp() - _lastMoveSendTicks) * 1000.0 / Stopwatch.Frequency;
                        var waitMs = (int)Math.Ceiling(_moveMinIntervalMs - elapsedMs);
                        if (waitMs > 0)
                        {
                            Monitor.Wait(_queueLock, waitMs);
                            continue;
                        }
                    }

                    break;
                }

                var takeCount = 0;
                for (var i = 0; i < _queue.Count; i++)
                {
                    var queued = _queue[i];
                    var payload = queued.Payload;
                    if (takeCount > 0 && totalBytes + payload.Length > _maxBatchBytes)
                        break;
                    batchItems.Add(payload);
                    if (queued.IsMove) batchHasMove = true;
                    totalBytes += payload.Length;
                    takeCount++;
                    if (totalBytes >= _maxBatchBytes)
                        break;
                }

                if (takeCount > 0)
                {
                    _queue.RemoveRange(0, takeCount);
                    _writing = true;
                }
            }

            if (batchItems.Count == 0)
                continue;

            try
            {
                var sw = Stopwatch.StartNew();
                if (batchItems.Count == 1)
                {
                    var single = batchItems[0];
                    _writeBatch(single, 0, single.Length);
                }
                else
                {
                    if (totalBytes > batchBuffer.Length)
                        batchBuffer = new byte[totalBytes];
                    var offset = 0;
                    for (var i = 0; i < batchItems.Count; i++)
                    {
                        var item = batchItems[i];
                        Buffer.BlockCopy(item, 0, batchBuffer, offset, item.Length);
                        offset += item.Length;
                    }
                    _writeBatch(batchBuffer, 0, offset);
                }
                sw.Stop();

                if (batchHasMove)
                    _lastMoveSendTicks = Stopwatch.GetTimestamp();

                var elapsedMs = sw.Elapsed.TotalMilliseconds;
                Interlocked.Exchange(ref _lastWriteDurationMs, sw.ElapsedMilliseconds);
                var nextEwma = _hasEwma ? (_ewmaWriteMs * 0.75 + elapsedMs * 0.25) : elapsedMs;
                _hasEwma = true;
                Volatile.Write(ref _ewmaWriteMs, nextEwma);
                Interlocked.Increment(ref _batchesSent);
                Interlocked.Add(ref _messagesSent, batchItems.Count);
            }
            catch (Exception ex)
            {
                lock (_queueLock)
                {
                    if (_closed) return;
                    _closed = true;
                    _queue.Clear();
                }
                DispatchError?.Invoke(ex);
                return;
            }
            finally
            {
                lock (_queueLock)
                {
                    _writing = false;
                    if (_queue.Count == 0) Monitor.PulseAll(_queueLock);
                }
            }
        }
    }

    private bool HasBarrierLocked()
    {
        for (var i = 0; i < _queue.Count; i++)
        {
            if (!_queue[i].IsMove)
                return true;
        }
        return false;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_queueLock)
        {
            _closed = true;
            Monitor.PulseAll(_queueLock);
        }
        if (Thread.CurrentThread != _worker && _worker.IsAlive)
        {
            _worker.Join(500);
        }
    }
}

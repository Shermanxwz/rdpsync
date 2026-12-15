// SPDX-License-Identifier: GPL-3.0-only
using System;

namespace _1RM.Service.Scrcpy.Protocol;

/// <summary>Per-stream clock deltas. Remote capture time is not a round-trip measurement.</summary>
public sealed class ScrcpyStreamPressure
{
    public readonly record struct Window(long BacklogMs, long GrowthMs, long ReceivedBps, int Frames, long ElapsedMs = 500);
    private readonly object _gate = new();
    private long _lastArrival = -1, _lastPts = -1, _backlog, _previousBacklog, _bytes;
    private int _frames;
    private long _lastAck, _lastProgress = -1;

    public void ResetVideo()
    {
        lock (_gate)
        {
            _lastArrival = _lastPts = -1;
            _previousBacklog = _backlog = _bytes = _frames = 0;
        }
    }

    public void Received(long nowMs, long ptsUs, int size)
    {
        lock (_gate)
        {
            var pts = ptsUs / 1000;
            var elapsed = nowMs - _lastArrival;
            var media = pts - _lastPts;
            if (_lastArrival < 0 || elapsed is < 0 or > 5000 || media is < 0 or > 5000)
                _backlog = _previousBacklog = 0;
            else
                _backlog = Math.Clamp(_backlog + elapsed - media, 0L, 10_000L);
            _lastArrival = nowMs;
            _lastPts = pts;
            _bytes += size;
            _frames++;
        }
    }

    public long BacklogMs(long nowMs)
    {
        lock (_gate) return _lastArrival >= 0 && nowMs - _lastArrival < 1500 ? _backlog : 0;
    }

    public Window Sample(long elapsedMs)
    {
        lock (_gate)
        {
            var result = new Window(_backlog, _backlog - _previousBacklog, _bytes * 8000 / Math.Max(1, elapsedMs), _frames, elapsedMs);
            _previousBacklog = _backlog;
            _bytes = _frames = 0;
            return result;
        }
    }

    public bool ControlTimedOut(long nowMs, long waitingMs, long acknowledgements)
    {
        lock (_gate)
        {
            if (acknowledgements != _lastAck)
            {
                _lastAck = acknowledgements;
                _lastProgress = nowMs;
            }
            var progress = Math.Max(_lastProgress, _lastArrival);
            var live = progress >= 0 && nowMs - progress is >= 0 and <= 1500;
            return waitingMs >= (live ? 16_000L : 10_000L);
        }
    }

    // Two RTTs of compressed video, not a whole file-transfer window.
    // A 64 KiB floor alone would queue 350 ms ahead of input at 1.5 Mbit/s.
    private static long Budget(int bitRate, long openRttMs) =>
        bitRate * Math.Clamp(openRttMs, 40L, 200L) / 4000L;

    public static int VideoCredit(int bitRate, long openRttMs) =>
        (int)Math.Clamp(Budget(bitRate, openRttMs), 24L * 1024, 256L * 1024);

    // Reserve bounded credit at ADB OPEN, then release it as the encoder recovers.
    internal static int OpeningVideoCredit(int current, bool adaptive, bool tunnel) =>
        !adaptive ? current : Math.Min(current * 2, tunnel ? 96 * 1024 : 256 * 1024);

    public static int AudioCredit(int bitRate, long openRttMs) =>
        (int)Math.Clamp(Budget(bitRate, openRttMs), 12L * 1024, 96L * 1024);
}

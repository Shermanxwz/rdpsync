// SPDX-License-Identifier: GPL-3.0-only
namespace _1RM.Service.Scrcpy.Protocol;

// Arrival and decode run on the reader. The watchdog never holds the decoder's lock.
public sealed class ScrcpyPlaybackHealth
{
    public enum Action { Hold, ResetVideo, RetryConnection }
    private readonly object _gate = new();
    private long _pendingSince = -1, _lastReset = -1;
    private int _outstanding, _attempts, _consecutiveOutputs;
    private bool _damaged, _waitingAfterReset, _needsFirstOutput;
    private long _firstWatchMs = -1;

    private void ClearBacklog()
    {
        _pendingSince = -1;
        _outstanding = 0;
        _damaged = false;
    }

    public void SessionChanged()
    {
        lock (_gate)
        {
            ClearBacklog();
            _needsFirstOutput = true;
        }
    }

    public void Received(long nowMs)
    {
        lock (_gate)
        {
            if (_pendingSince < 0) _pendingSince = nowMs;
            _outstanding++;
        }
    }

    public void Presented()
    {
        lock (_gate)
        {
            ClearBacklog();
            _needsFirstOutput = _waitingAfterReset = false;
            _firstWatchMs = -1;
            if (++_consecutiveOutputs >= 8) _attempts = 0;
        }
    }

    public void ReferencesLost()
    {
        lock (_gate)
        {
            _damaged = true;
            _consecutiveOutputs = 0;
        }
    }

    public Action Evaluate(long nowMs, bool enabled)
    {
        lock (_gate)
        {
            if (!enabled)
            {
                ClearBacklog();
                _waitingAfterReset = false;
                _firstWatchMs = -1;
                return Action.Hold;
            }
            // Static screens send no frames. Silence is not evidence of a stall.
            if (_needsFirstOutput && _firstWatchMs < 0) _firstWatchMs = nowMs;
            var firstTimedOut = _needsFirstOutput && nowMs - _firstWatchMs >= 4_000;
            var stalled = _outstanding >= 4 && nowMs - _pendingSince >= 1_400;
            var resetTimedOut = _waitingAfterReset && nowMs - _lastReset >= 5_000;
            if (!stalled && !_damaged && !resetTimedOut && !firstTimedOut) return Action.Hold;
            if (_lastReset >= 0 && nowMs - _lastReset < 5_000) return Action.Hold;
            if (_attempts >= 2) return Action.RetryConnection;
            _lastReset = nowMs;
            _consecutiveOutputs = 0;
            _attempts++;
            SessionChanged();
            _firstWatchMs = nowMs;
            _waitingAfterReset = true;
            return Action.ResetVideo;
        }
    }
}

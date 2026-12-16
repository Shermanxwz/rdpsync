// SPDX-License-Identifier: GPL-3.0-only
using System;

namespace _1RM.Service.Scrcpy.Protocol;

/// <summary>A_OPEN is spendable immediately. Only a recently measured clean link gets extra
/// headroom. Withhold and release earned video ACKs independently of input/audio.</summary>
public sealed class ScrcpyVideoBudget
{
    private long _rtt, _observed, _lastUseful = -1;
    private int _clean, _low;
    public int Opening { get; }
    public int Current { get; private set; }
    public int Proven { get; private set; }
    public bool Weak { get; private set; }

    public ScrcpyVideoBudget(int rate, long openRttMs, bool tunnel, bool recentPressure, int provenRate)
    {
        _rtt = Math.Clamp(openRttMs, 1, 200);
        var initial = ScrcpyStreamPressure.VideoCredit(rate, _rtt);
        Opening = !tunnel ? ScrcpyStreamPressure.OpeningVideoCredit(initial, true, false)
            : recentPressure ? Math.Min(initial * 2, 48 * 1024)
            : provenRate >= 3_000_000 ? (int)Math.Min(192 * 1024L, Math.Max(Math.Min(initial * 2L, 96 * 1024L), provenRate * _rtt / 5000))
            : ScrcpyStreamPressure.OpeningVideoCredit(initial, true, true);
        Current = Math.Min(initial, Opening);
    }

    public int Observe(long now, int rate, long ackMs, long pendingMs, ScrcpyStreamPressure.Window window)
    {
        var active = window.Frames >= 3;
        var congested = pendingMs >= 200 || ackMs > Math.Max(180L, _rtt * 2 + 50) ||
            window.Frames > 0 && (window.BacklogMs >= 200 || window.GrowthMs >= 90 && window.BacklogMs >= 120);
        if (now - _lastUseful is < 0 or > 5000)
        {
            _clean = _low = 0;
            _observed = 0;
        }
        if (active || congested) _lastUseful = now;
        if (congested)
        {
            _clean = Proven = 0;
            _observed = 0;
            _low = rate <= 900_000 && active && window.BacklogMs >= 200 ? _low + 1 : 0;
            if (_low >= 3) Weak = true;
            var drain = active && window.ReceivedBps > 0 ? (int)Math.Min(rate, window.ReceivedBps) : rate;
            Current = Math.Max(24 * 1024, Math.Min(Current * 3 / 4, ScrcpyStreamPressure.VideoCredit(drain, _rtt)));
        }
        else if (active && pendingMs < 120 && window.BacklogMs < 120 && window.GrowthMs < 60)
        {
            _low = 0;
            // Do not use a queue-inflated RTT as evidence for opening a larger window.
            if (ackMs is >= 1 and <= 200) _rtt = (_rtt * 7 + ackMs + 4) / 8;
            var received = Math.Min(rate, window.ReceivedBps);
            _observed = _observed == 0 ? received : (3 * _observed + received) / 4;
            // A contracted window can itself keep a good link below rate/3.
            var windowBps = Current * 8000L / Math.Max(40L, _rtt);
            _clean = received >= Math.Min(rate / 3L, windowBps * 2 / 3) ? Math.Min(12, _clean + 1) : 0;
            if (_clean >= 12 && _observed >= 1_500_000)
            {
                Proven = (int)_observed;
                Weak = false;
            }
            var target = ScrcpyStreamPressure.VideoCredit((int)Math.Min(rate, _observed * 2), _rtt);
            if (_clean >= 3 && target > Current)
                Current = Math.Min(Opening, Math.Min(target, Current + Math.Max(4096, Current / 8)));
        }
        Current = Math.Min(Current, ScrcpyStreamPressure.VideoCredit(rate, _rtt));
        return Current;
    }
}

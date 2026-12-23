// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;

namespace _1RM.Service.Vnc;

internal readonly record struct VncScreen(int Id, int X, int Y, int Width, int Height, int Flags);
internal enum VncResize { Unknown, Available, Refused }

// Serialized by the client write lock. Only a settled client viewport may create a new target.
internal sealed class VncDisplay(string targetOs)
{
    private (int Width, int Height)? _pending, _sent;
    private bool _outstanding;
    internal IReadOnlyList<VncScreen> Screens { get; private set; } = Array.Empty<VncScreen>();
    internal VncResize Resize { get; private set; }
    internal static bool DefaultEnabled(string os) => os is "generic" or "linux";

    internal void Viewport(int width, int height, bool enabled)
    {
        if (!enabled || targetOs == "ios" || width <= 0 || height <= 0)
        {
            _pending = _sent = null;
            return;
        }
        static int Snap(int size) => Math.Clamp(size, 320, 4096) & ~1;
        _pending = (Snap(width), Snap(height));
    }

    internal void Announce(int reason, int status, IReadOnlyList<VncScreen> layout)
    {
        if (reason == 1)
        {
            _outstanding = false;
            if (status != 0)
            {
                Resize = VncResize.Refused;
                _pending = null;
                return;
            }
        }
        Screens = layout;
        if (Resize != VncResize.Refused) Resize = layout.Count == 0 ? VncResize.Unknown : VncResize.Available;
    }

    internal void SendIfNeeded(RfbWire wire, int width, int height)
    {
        if (_pending is not { } size || Resize != VncResize.Available || _outstanding) return;
        _pending = null;
        if (size == _sent || (Math.Abs(size.Width - width) < 16 && Math.Abs(size.Height - height) < 16)) return;
        var screen = Screens[0];
        _sent = size;
        _outstanding = true;
        wire.Put(251); wire.Put(0); wire.Put16(size.Width); wire.Put16(size.Height);
        wire.Put(1); wire.Put(0); wire.Put32(screen.Id);
        wire.Put16(0); wire.Put16(0); wire.Put16(size.Width); wire.Put16(size.Height); wire.Put32(screen.Flags);
    }

    internal static VncScreen[] ReadScreens(RfbWire wire)
    {
        var screens = new VncScreen[wire.Byte()];
        wire.Byte(); wire.U16();
        for (int i = 0; i < screens.Length; ++i)
            screens[i] = new VncScreen(wire.I32(), wire.U16(), wire.U16(), wire.U16(), wire.U16(), wire.I32());
        return screens;
    }
}

internal enum VncTier { High, Balanced, Low }

// Each measured frame window gets one vote. Require two consecutive votes and a four-second cooldown.
internal sealed class VncQuality(string initial)
{
    internal string Preset { get; private set; } = initial;
    internal VncTier Tier { get; private set; } = TierFor(initial);
    private VncTier? _candidate;
    private long? _changedAt;
    internal (int Jpeg, int Compression) Hints => Tier switch
    {
        VncTier.High => (8, 3), VncTier.Low => (3, 8), _ => (6, 5)
    };
    private static VncTier TierFor(string value) => value switch
    {
        "high" => VncTier.High, "low" => VncTier.Low, "auto" or "balanced" => VncTier.Balanced,
        _ => throw new ArgumentOutOfRangeException(nameof(value))
    };

    internal bool Select(string value, long nowMs)
    {
        if (value == Preset) return false;
        Tier = TierFor(value);
        Preset = value;
        _candidate = null;
        _changedAt = nowMs;
        return true;
    }

    internal bool Observe(long nowMs, int fps, long? rtt)
    {
        if (Preset != "auto") return false;
        var vote = rtt > 130 || fps <= 2 ? VncTier.Low :
            rtt <= 45 && fps >= 12 ? VncTier.High : VncTier.Balanced;
        if (vote == Tier) { _candidate = null; return false; }
        var previous = _candidate;
        _candidate = vote;
        if (previous != vote || (_changedAt is long last && nowMs - last < 4000)) return false;
        Tier = vote;
        _changedAt = nowMs;
        _candidate = null;
        return true;
    }
}

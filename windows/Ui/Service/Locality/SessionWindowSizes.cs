// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using _1RM.Model.Protocol;
using _1RM.Model.Protocol.Base;

namespace _1RM.Service.Locality;

internal sealed record SessionSize(double Width, double Height, long SavedAt);

/// <summary>Normal WPF window sizes in device-independent pixels. Never part of WebDAV.</summary>
internal static class SessionWindowSizes
{
    internal const int Limit = 512;

    internal static string? Key(ProtocolBase? device)
    {
        if (device == null || device.IsTmpSession()) return null;
        if (device is RDP { RdpWindowResizeMode: ERdpWindowResizeMode.Fixed or ERdpWindowResizeMode.FixedFullScreen })
            return null;
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(device.Protocol + "\0" + device.Id)));
    }

    internal static bool Remember(Dictionary<string, SessionSize> sizes, string? key, Size size)
    {
        if (key == null || !Valid(size.Width, size.Height)) return false;
        if (sizes.TryGetValue(key, out var old) && old != null &&
            Math.Abs(old.Width - size.Width) < .5 && Math.Abs(old.Height - size.Height) < .5) return false;
        sizes[key] = new SessionSize(size.Width, size.Height, DateTime.UtcNow.Ticks);
        if (sizes.Count > Limit)
        {
            foreach (var stale in sizes.Where(p => p.Key != key).OrderBy(p => p.Value?.SavedAt ?? 0)
                         .Take(sizes.Count - Limit).Select(p => p.Key).ToArray())
                sizes.Remove(stale);
        }
        return true;
    }

    internal static Size Resolve(Dictionary<string, SessionSize> sizes, string? key, Size work, bool phone)
    {
        var desired = phone ? new Size(480, 880) : new Size(800, 600);
        if (key != null && sizes.TryGetValue(key, out var saved) && saved != null && Valid(saved.Width, saved.Height))
            desired = new Size(saved.Width, saved.Height);
        return new Size(Math.Clamp(desired.Width, 300, Math.Max(300, work.Width)),
            Math.Clamp(desired.Height, 300, Math.Max(300, work.Height)));
    }

    private static bool Valid(double width, double height)
        => width is >= 300 and <= 32768 && height is >= 300 and <= 32768;
}

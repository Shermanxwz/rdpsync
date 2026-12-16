// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using _1RM.Model.Protocol;
using _1RM.Model.Protocol.Base;

namespace _1RM.Service.Locality;

internal sealed record SessionSize(double Width, double Height, long SavedAt, bool Maximized = false);

/// <summary>Normal WPF bounds in DIPs and the last non-minimized state per session. Never part of WebDAV.</summary>
internal static class SessionWindowSizes
{
    internal const int Limit = 512;

    internal static string? Key(ProtocolBase? device)
    {
        if (device == null || device.IsTmpSession()) return null;
        if (device is RDP { RdpWindowResizeMode: ERdpWindowResizeMode.Fixed or ERdpWindowResizeMode.FixedFullScreen })
            return null;
        return Key(device.Protocol, device.Id);
    }

    internal static string? Key(string kind, string? id) => string.IsNullOrWhiteSpace(id) || ProtocolBase.IsTmpSession(id)
        ? null : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(kind + "\0" + id)));

    internal static void AttachStandalone(Window window, string kind, string? id)
    {
        var key = Key(kind, id);
        if (key == null || IoC.TryGet<LocalityService>() is not { } settings) return;
        var area = RdpSync.Platform.DisplayArea.GetCurrentScreen(window.Owner).VirtualWorkingArea;
        var size = settings.StandaloneWindowSize(key, area.Size, new Size(window.Width, window.Height));
        window.Width = size.Width;
        window.Height = size.Height;
        if (settings.SessionMaximized(key)) window.WindowState = WindowState.Maximized;
        Track(window, () => key);
    }

    internal static void Track(Window window, Func<string?> active)
    {
        string? started = null;
        Size initial = default;
        const int WM_ENTERSIZEMOVE = 0x0231, WM_EXITSIZEMOVE = 0x0232;
        IntPtr Observe(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WM_ENTERSIZEMOVE)
            {
                started = window.WindowState == WindowState.Normal ? active() : null;
                initial = window.RenderSize;
            }
            if (msg == WM_EXITSIZEMOVE)
            {
                // Only an actual resize of the same normal, active session owns a new size.
                if (started != null && started == active() && window.WindowState == WindowState.Normal &&
                    initial != window.RenderSize)
                    IoC.Get<LocalityService>().RememberSessionWindow(started, window.RenderSize);
                started = null;
            }
            return IntPtr.Zero;
        }
        var previous = window.WindowState;
        window.StateChanged += (_, _) =>
        {
            var prior = previous;
            previous = window.WindowState;
            // Neither minimizing nor transient full-screen chrome is a size preference.
            if (!window.IsLoaded || previous == WindowState.Minimized || prior == WindowState.Minimized ||
                window.WindowStyle == WindowStyle.None || active() is not { } key) return;
            var bounds = window.RestoreBounds;
            var normal = bounds.IsEmpty ? new Size(window.Width, window.Height) : bounds.Size;
            IoC.Get<LocalityService>().RememberSessionState(key, normal, previous == WindowState.Maximized);
        };
        window.SourceInitialized += (_, _) =>
        {
            var source = HwndSource.FromHwnd(new WindowInteropHelper(window).Handle);
            var hook = new HwndSourceHook(Observe);
            source?.AddHook(hook);
            window.Closed += (_, _) => source?.RemoveHook(hook);
        };
    }

    internal static bool IsMaximized(Dictionary<string, SessionSize> sizes, string? key) =>
        key != null && sizes.TryGetValue(key, out var saved) && saved is { Maximized: true } &&
        Valid(saved.Width, saved.Height);

    internal static bool RememberState(Dictionary<string, SessionSize> sizes, string key, Size normal, bool maximized)
    {
        // RestoreBounds can be stale during a tab switch or clipped on a smaller monitor.
        if (sizes.TryGetValue(key, out var saved) && saved != null && Valid(saved.Width, saved.Height))
            normal = new Size(saved.Width, saved.Height);
        else if (!maximized) return false;
        return Remember(sizes, key, normal, maximized);
    }

    internal static bool Remember(Dictionary<string, SessionSize> sizes, string? key, Size size, bool maximized = false)
    {
        if (key == null || !Valid(size.Width, size.Height)) return false;
        if (sizes.TryGetValue(key, out var old) && old != null &&
            old.Maximized == maximized && Math.Abs(old.Width - size.Width) < .5 && Math.Abs(old.Height - size.Height) < .5) return false;
        sizes[key] = new SessionSize(size.Width, size.Height, DateTime.UtcNow.Ticks, maximized);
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
        return Resolve(sizes, key, work, phone ? new Size(480, 880) : new Size(800, 600));
    }

    internal static Size Resolve(Dictionary<string, SessionSize> sizes, string? key, Size work, Size fallback)
    {
        var desired = fallback;
        if (key != null && sizes.TryGetValue(key, out var saved) && saved != null && Valid(saved.Width, saved.Height))
            desired = new Size(saved.Width, saved.Height);
        return new Size(Math.Clamp(desired.Width, 300, Math.Max(300, work.Width)),
            Math.Clamp(desired.Height, 250, Math.Max(250, work.Height)));
    }

    private static bool Valid(double width, double height)
        => width is >= 300 and <= 32768 && height is >= 250 and <= 32768;
}

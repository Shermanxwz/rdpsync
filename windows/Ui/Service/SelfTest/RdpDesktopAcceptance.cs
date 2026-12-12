// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using _1RM.Utils.RdpFile;
using _1RM.View.Host.ProtocolHosts;
using Newtonsoft.Json.Linq;

namespace _1RM.Service.SelfTest;

/// <summary>Check the live loopback control independently of the test peer and the PNG.</summary>
internal static class RdpDesktopAcceptance
{
    internal static async Task VerifyAsync(AxMsRdpClient09Host host, JObject report, CancellationToken token)
    {
        report["stage"] = "rdp-first-frame";
        await WaitForColorAsync(host, 24, 166, 197, report, token);
        report["rdpFirstSample"] = report["rdpSample"]!.DeepClone();
        if (!host.LocalSharingDisabled())
            throw new InvalidOperationException("An unrequested local RDP resource is enabled.");
        report["rdpLocalSharingDisabled"] = true;
        var control = (AxHost)host.RdpHost.Child;
        report["stage"] = "rdp-remote-input";
        control.Focus();
        var native = control.GetOcx() ?? throw new InvalidOperationException("No ActiveX input interface.");
        new MsRdpClientNonScriptableWrapper(native).SendKeys(
            new[] { 0x1e, 0x1e }, new[] { false, true });
        await WaitForColorAsync(host, 232, 137, 24, report, token);
        report["stage"] = "rdp-frame-after-input";
    }

    private static async Task WaitForColorAsync(AxMsRdpClient09Host host, int red, int green, int blue,
        JObject report, CancellationToken token)
    {
        for (int attempt = 0; attempt < 170; attempt++)
        {
            token.ThrowIfCancellationRequested();
            report["rdpActiveX"] = host.ConnectionDiagnostic;
            if (host.RdpHost.Child is AxHost { IsHandleCreated: true, Visible: true } control &&
                host.ConnectionDiagnostic == "ActiveX OnConnected")
            {
                var size = control.ClientSize;
                report["rdpControlWidth"] = size.Width;
                report["rdpControlHeight"] = size.Height;
                if (size.Width > 128 && size.Height > 128 && FrameMatches(control, size, red, green, blue, report))
                    return;
            }
            await Task.Delay(200, token);
        }
        throw new TimeoutException("Remote desktop did not present the expected fixture frame.");
    }

    private static bool FrameMatches(AxHost control, System.Drawing.Size size, int red, int green, int blue, JObject report)
    {
        // The ActiveX surface is a nested HWND. Its parent's DC clips the RDP
        // child. Read the composited desktop only at points owned by this control.
        var center = control.PointToScreen(new System.Drawing.Point(size.Width / 2, size.Height / 2));
        var dc = GetDC(IntPtr.Zero);
        if (dc == IntPtr.Zero) return false;
        try
        {
            int matched = 0, owned = 0, readable = 0, black = 0, reversed = 0;
            for (int y = -1; y <= 1; y++)
            for (int x = -1; x <= 1; x++)
            {
                var point = new System.Drawing.Point(center.X + 48 * x, center.Y + 48 * y);
                var target = WindowFromPoint(point);
                if (target != control.Handle && !IsChild(control.Handle, target)) continue;
                owned++;
                var rgb = GetPixel(dc, point.X, point.Y);
                if (rgb == -1) continue;
                readable++;
                if (rgb == 0) black++;
                int r = rgb & 255;
                int g = (rgb >> 8) & 255;
                int b = (rgb >> 16) & 255;
                if (Math.Abs(g - green) <= 18)
                {
                    if (Math.Abs(r - red) <= 18 && Math.Abs(b - blue) <= 18) matched++;
                    if (Math.Abs(r - blue) <= 18 && Math.Abs(b - red) <= 18) reversed++;
                }
            }
            report["rdpSample"] = new JObject
            {
                ["owned"] = owned, ["readable"] = readable, ["black"] = black,
                ["matched"] = matched, ["oppositeOrder"] = reversed
            };
            return matched >= 7;
        }
        finally { ReleaseDC(IntPtr.Zero, dc); }
    }

    // VisualBrush excludes the native child. Capture only our tab and its RDP
    // child HWND. Never copy the screen or synthesize an image from the fixture.
    internal static async Task CaptureTabAsync(System.Windows.Window tab, AxMsRdpClient09Host host,
        string path, JObject report, CancellationToken token)
    {
        var top = new WindowInteropHelper(tab).Handle;
        var control = (AxHost)host.RdpHost.Child;
        for (int attempt = 0; attempt < 12; attempt++)
        {
            await Task.Delay(200, token);
            if (!control.IsHandleCreated || !control.Visible || top == IntPtr.Zero ||
                !IsChild(top, control.Handle) || !GetClientRect(top, out var area) ||
                area.Right is < 200 or > 4096 || area.Bottom is < 200 or > 4096) continue;
            var pt = control.PointToScreen(new Point(control.Width / 2, control.Height / 2));
            var target = WindowFromPoint(pt);
            if (target != control.Handle && !IsChild(control.Handle, target)) continue;
            var local = pt;
            if (!ScreenToClient(top, ref local) || local.X < 0 || local.X >= area.Right ||
                local.Y < 0 || local.Y >= area.Bottom) continue;

            using var image = new Bitmap(area.Right, area.Bottom, PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(image))
            {
                var dc = g.GetHdc();
                try
                {
                    if (!PrintWindow(top, dc, 3)) continue; // client only, render full content
                    // Some ActiveX versions paint into a separate native surface.
                    var offset = new Point();
                    if (ClientToScreen(target, ref offset) && ScreenToClient(top, ref offset) &&
                        GetClientRect(target, out var child))
                    {
                        var source = GetDC(target);
                        if (source != IntPtr.Zero)
                        {
                            try { BitBlt(dc, offset.X, offset.Y, child.Right, child.Bottom, source, 0, 0, 0x00CC0020); }
                            finally { ReleaseDC(target, source); }
                        }
                    }
                }
                finally { g.ReleaseHdc(dc); }
            }
            var color = image.GetPixel(local.X, local.Y);
            if (Math.Abs(color.R - 232) > 18 || Math.Abs(color.G - 137) > 18 || Math.Abs(color.B - 24) > 18) continue;
            image.Save(path, ImageFormat.Png);
            report["rdpCapturedPostInput"] = true;
            return;
        }
        throw new InvalidOperationException("The native RDP frame is absent from the tab capture.");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Bounds { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr window, out Bounds rect);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(IntPtr window, ref Point point);
    [DllImport("user32.dll")] private static extern bool ScreenToClient(IntPtr window, ref Point point);
    [DllImport("user32.dll")] private static extern bool PrintWindow(IntPtr window, IntPtr dc, uint flags);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(IntPtr dst, int x, int y, int width, int height,
        IntPtr src, int srcX, int srcY, uint operation);
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(System.Drawing.Point point);
    [DllImport("user32.dll")] private static extern bool IsChild(IntPtr parent, IntPtr child);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr window);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr window, IntPtr dc);
    [DllImport("gdi32.dll")] private static extern int GetPixel(IntPtr dc, int x, int y);
}

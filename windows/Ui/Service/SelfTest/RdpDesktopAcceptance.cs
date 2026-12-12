// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using _1RM.Utils.RdpFile;
using _1RM.View.Host.ProtocolHosts;
using Newtonsoft.Json.Linq;

namespace _1RM.Service.SelfTest;

/// <summary>Read only nine points inside the live loopback control. WPF VisualBrush omits child HWNDs.</summary>
internal static class RdpDesktopAcceptance
{
    internal static async Task VerifyAsync(AxMsRdpClient09Host host, JObject report, CancellationToken token)
    {
        report["stage"] = "rdp-first-frame";
        await WaitForColorAsync(host, 24, 166, 197, report, token);
        var control = (AxHost)host.RdpHost.Child;
        report["stage"] = "rdp-remote-input";
        control.Focus();
        new MsRdpClientNonScriptableWrapper(control.GetOcx()).SendKeys(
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

    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(System.Drawing.Point point);
    [DllImport("user32.dll")] private static extern bool IsChild(IntPtr parent, IntPtr child);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr window);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr window, IntPtr dc);
    [DllImport("gdi32.dll")] private static extern int GetPixel(IntPtr dc, int x, int y);
}

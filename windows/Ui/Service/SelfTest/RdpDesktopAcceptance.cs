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
        for (int attempt = 0; attempt < 100; attempt++)
        {
            token.ThrowIfCancellationRequested();
            report["rdpActiveX"] = host.ConnectionDiagnostic;
            if (host.RdpHost.Child is AxHost { IsHandleCreated: true, Visible: true } control &&
                host.ConnectionDiagnostic == "ActiveX OnConnected")
            {
                var size = control.ClientSize;
                report["rdpControlWidth"] = size.Width;
                report["rdpControlHeight"] = size.Height;
                if (size.Width > 128 && size.Height > 128 && FrameMatches(control.Handle, size, red, green, blue))
                    return;
            }
            await Task.Delay(200, token);
        }
        throw new TimeoutException("Remote desktop did not present the expected fixture frame.");
    }

    private static bool FrameMatches(IntPtr handle, System.Drawing.Size size, int red, int green, int blue)
    {
        var dc = GetDC(handle);
        if (dc == IntPtr.Zero) return false;
        try
        {
            int matched = 0;
            for (int y = -1; y <= 1; y++)
            for (int x = -1; x <= 1; x++)
            {
                var rgb = GetPixel(dc, size.Width / 2 + 48 * x, size.Height / 2 + 48 * y);
                if (rgb != -1 && Math.Abs((rgb & 255) - red) <= 18 &&
                    Math.Abs(((rgb >> 8) & 255) - green) <= 18 && Math.Abs(((rgb >> 16) & 255) - blue) <= 18)
                    matched++;
            }
            return matched >= 7;
        }
        finally { ReleaseDC(handle, dc); }
    }

    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr window);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr window, IntPtr dc);
    [DllImport("gdi32.dll")] private static extern int GetPixel(IntPtr dc, int x, int y);
}

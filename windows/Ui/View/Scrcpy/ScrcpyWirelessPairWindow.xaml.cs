// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using _1RM.Service.Scrcpy.Adb;

namespace _1RM.View.Scrcpy;

public partial class ScrcpyWirelessPairWindow : Window
{
    public string? PairedHost { get; private set; }
    public bool RequestedCreateProfile { get; private set; }

    public ScrcpyWirelessPairWindow()
    {
        InitializeComponent();
    }

    private async void BtnPair_Click(object sender, RoutedEventArgs e)
    {
        var raw = (TxtPairEndpoint.Text ?? string.Empty).Trim();
        var code = (TxtPairCode.Text ?? string.Empty).Trim();
        var idx = raw.LastIndexOf(':');
        if (idx <= 0 || idx >= raw.Length - 1 ||
            !int.TryParse(raw[(idx + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var port) ||
            port is < 1 or > 65535)
        {
            ShowResult("请输入正确的配对地址，例如 192.168.1.50:37123", isError: true);
            return;
        }
        if (code.Length < 4)
        {
            ShowResult("请输入手机显示的 6 位无线配对码。", isError: true);
            return;
        }

        var host = raw[..idx].Trim('[', ']');
        BtnPair.IsEnabled = false;
        ShowResult($"正在配对 {host}:{port} ...", isError: false);
        try
        {
            var bridge = new AdbHostBridgeClient();
            var output = await bridge.PairWirelessAsync(host, port, code);
            PairedHost = host;
            BtnCreateProfile.Visibility = Visibility.Visible;
            ShowResult($"配对成功：{output}", isError: false);
        }
        catch (Exception ex)
        {
            ShowResult($"配对失败：{ex.Message}", isError: true);
        }
        finally
        {
            BtnPair.IsEnabled = true;
        }
    }

    private void BtnCreateProfile_Click(object sender, RoutedEventArgs e)
    {
        RequestedCreateProfile = true;
        DialogResult = true;
    }

    private void ShowResult(string message, bool isError)
    {
        TxtResult.Visibility = Visibility.Visible;
        TxtResult.Text = message;
        TxtResult.SetResourceReference(ForegroundProperty, isError ? "RsDangerBrush" : "RsPrimaryBrush");
    }
}

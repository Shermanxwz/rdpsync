// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Globalization;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace _1RM.Service.Ssh;

/// <summary>Modal first-use trust review. Nothing is saved by the dialog itself.</summary>
internal static class SshFingerprintDialog
{
    internal static Task<string?> AskAsync(Window owner, SshHostKeyChallenge challenge, CancellationToken ct) =>
        owner.Dispatcher.InvokeAsync(() => Show(owner, challenge, ct), DispatcherPriority.Normal, ct).Task;

    private static string? Show(Window owner, SshHostKeyChallenge challenge, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!owner.IsVisible) return null;
        var zh = string.Equals(CultureInfo.CurrentUICulture.TwoLetterISOLanguageName, "zh", StringComparison.Ordinal);
        string Loc(string en, string chinese) => zh ? chinese : en;
        var dialog = new Window
        {
            Owner = owner, WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false,
            ResizeMode = ResizeMode.NoResize, SizeToContent = SizeToContent.Height, Width = 480,
            Title = Loc("Verify SSH host key", "核验 SSH 主机指纹")
        };
        dialog.SetResourceReference(Control.BackgroundProperty, SystemColors.WindowBrushKey);
        dialog.SetResourceReference(Control.ForegroundProperty, SystemColors.WindowTextBrushKey);
        var rows = new StackPanel { Margin = new Thickness(22) };
        var host = new TextBlock { Text = challenge.Endpoint.Label, TextWrapping = TextWrapping.Wrap,
            FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 10) };
        rows.Children.Add(host);
        rows.Children.Add(new TextBlock { Text = Loc(
            "Compare the presented fingerprint with one supplied separately by your server administrator.",
            "请向服务器管理员独立核实指纹，不要直接使用此窗口显示的值。"),
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) });
        rows.Children.Add(new TextBlock { Text = challenge.Algorithm + "\n" + challenge.Fingerprint,
            FontFamily = new FontFamily("Consolas"), TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 14) });
        var label = new Label { Content = Loc("_Verified fingerprint", "从可信来源取得的指纹") };
        var input = new TextBox { MaxLength = 64, FontFamily = new FontFamily("Consolas"), MinHeight = 30 };
        label.Target = input;
        rows.Children.Add(label);
        rows.Children.Add(input);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 16, 0, 0) };
        var cancel = new Button { Content = Loc("Cancel", "取消"), IsCancel = true, MinWidth = 90, MinHeight = 30 };
        var accept = new Button { Content = Loc("Verify and continue", "核验并继续"), IsDefault = true,
            IsEnabled = false, MinWidth = 110, MinHeight = 30, Margin = new Thickness(8, 0, 0, 0) };
        input.TextChanged += (_, _) => accept.IsEnabled = IsVerified(input.Text, challenge.Fingerprint);
        accept.Click += (_, _) =>
        {
            if (!ct.IsCancellationRequested && IsVerified(input.Text, challenge.Fingerprint)) dialog.DialogResult = true;
        };
        dialog.Loaded += (_, _) => input.Focus();
        buttons.Children.Add(cancel);
        buttons.Children.Add(accept);
        rows.Children.Add(buttons);
        dialog.Content = rows;
        using var registration = ct.Register(() =>
        {
            _ = owner.Dispatcher.BeginInvoke(DispatcherPriority.Send, new Action(() =>
            {
                if (dialog.IsVisible) dialog.Close();
            }));
        });
        ct.ThrowIfCancellationRequested();
        var accepted = dialog.ShowDialog() == true;
        ct.ThrowIfCancellationRequested();
        return accepted ? input.Text.Trim() : null;
    }

    private static bool IsVerified(string typed, string shown)
    {
        Span<byte> input = stackalloc byte[32];
        Span<byte> server = stackalloc byte[32];
        return SshHostFingerprint.TryDecode(typed.Trim(), input) &&
            SshHostFingerprint.TryDecode(shown, server) && CryptographicOperations.FixedTimeEquals(input, server);
    }
}

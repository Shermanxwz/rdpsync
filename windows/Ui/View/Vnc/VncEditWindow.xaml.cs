// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using _1RM.Service.Sync;
using _1RM.Service.Vnc;

namespace _1RM.View.Vnc;

public partial class VncEditWindow : Window
{
    private static readonly string[] Systems = ["generic", "ios", "macos", "linux"];
    private static readonly string[] Scales = ["fit", "fill", "original"];
    private static readonly string[] Qualities = ["auto", "balanced", "high", "low"];
    private static readonly string[] Inputs = ["touch", "trackpad"];
    private readonly VncProfile? _existing;
    private readonly IReadOnlyList<SshProfileWire> _jumps;
    private readonly Action<VncProfile, string?> _save;

    internal VncEditWindow(VncProfile? existing, IReadOnlyList<SshProfileWire> jumps, bool savedPassword,
        Action<VncProfile, string?> save)
    {
        _existing = existing;
        _jumps = jumps;
        _save = save;
        InitializeComponent();
        MaxHeight = Math.Max(MinHeight, SystemParameters.WorkArea.Height - 32);
        var p = existing ?? new VncProfile();
        Title = Heading.Text = existing == null ? "新建 VNC 设备" : "编辑 VNC 设备";
        DeviceName.Text = p.Name;
        Host.Text = p.Host;
        Port.Text = p.Port.ToString(CultureInfo.InvariantCulture);
        Jump.ItemsSource = jumps.Select(s => $"{s.Name}   ·   {s.Username}@{s.Host}:{s.Port}").ToList();
        Jump.SelectedIndex = jumps.ToList().FindIndex(s => s.Id == p.SshProfileId);
        if (p.Tunneled && Jump.SelectedIndex < 0)
        {
            Jump.ItemsSource = new[] { "未找到关联主机，请同步 SSH 列表" };
            Jump.SelectedIndex = 0;
        }
        User.Text = p.Username;
        GroupName.Text = p.Group;
        Tags.Text = string.Join(", ", p.Tags);
        ReadOnlyMode.IsChecked = p.ViewOnly;
        SyncClipboard.IsChecked = p.ClipboardSync;
        Select(Target, Systems, p.TargetOs, "通用", "iPhone · TrollVNC", "macOS", "Linux");
        Select(Scale, Scales, p.ScaleMode, "适应屏幕", "铺满", "1:1 原尺寸");
        Select(Quality, Qualities, p.QualityPreset, "自动", "均衡", "高清", "省流");
        Select(Input, Inputs, p.InputMode, "直触", "触控板");
        if (savedPassword) PasswordHint.Text = "密码 · 留空保留已存密码";
        Forget.Visibility = savedPassword ? Visibility.Visible : Visibility.Collapsed;
        Mode.IsEnabled = Endpoint.IsEnabled = User.IsEnabled = existing == null;
        PortChoices.Visibility = existing == null ? Visibility.Visible : Visibility.Collapsed;
        if (p.Tunneled) Tunnel.IsChecked = true;
        else Direct.IsChecked = true;
        Closed += (_, _) => Secret.Clear();
    }

    private static void Select(ComboBox box, string[] keys, string value, params string[] labels)
    {
        box.ItemsSource = labels;
        box.SelectedIndex = Array.IndexOf(keys, value);
    }

    private void OnModeChanged(object sender, RoutedEventArgs e)
    {
        bool ssh = Tunnel.IsChecked == true;
        SshPicker.Visibility = ssh ? Visibility.Visible : Visibility.Collapsed;
        HostLabel.Text = ssh ? "目标主机（从跳板机访问）" : "目标主机";
        if (ssh && string.IsNullOrWhiteSpace(Host.Text)) Host.Text = "127.0.0.1";
        Hint.Text = _existing != null ? "端点和用户名与设备标识绑定。更换目标或账号时请新建设备。"
            : ssh ? "SSH 主机密钥将在建立隧道前验证。此处的密码用于 VNC 登录。"
            : "传统 VNC 直连不加密屏幕和输入。跨网络访问建议选择 SSH 隧道或使用 VeNCrypt。";
    }

    private void OnDefaultPort(object sender, RoutedEventArgs e) => Port.Text = "5900";
    private void OnPhonePort(object sender, RoutedEventArgs e)
    {
        Port.Text = "5901";
        Target.SelectedIndex = 1;
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        try
        {
            bool ssh = Tunnel.IsChecked == true;
            if (!int.TryParse(Port.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port is < 1 or > 65535)
                throw new FormatException("请输入 1 到 65535 之间的端口。");
            if (_existing == null && ssh && Jump.SelectedIndex < 0) throw new FormatException("请先选择 SSH 跳板主机。");
            var original = _existing ?? new VncProfile();
            string host = Host.Text.Trim();
            if (host.StartsWith('[') && host.EndsWith(']')) host = host[1..^1];
            var p = original with
            {
                Name = DeviceName.Text.Trim(),
                ConnectionMode = ssh ? "ssh_tunnel" : "direct",
                SshProfileId = ssh ? original.SshProfileId ?? _jumps[Jump.SelectedIndex].Id : null,
                Host = host, Port = port, Username = _existing?.Username ?? User.Text.Trim(),
                TargetOs = Systems[Target.SelectedIndex], QualityPreset = Qualities[Quality.SelectedIndex],
                ScaleMode = Scales[Scale.SelectedIndex], InputMode = Inputs[Input.SelectedIndex],
                ViewOnly = ReadOnlyMode.IsChecked == true, ClipboardSync = SyncClipboard.IsChecked == true,
                Group = GroupName.Text.Trim(),
                Tags = Tags.Text == string.Join(", ", original.Tags) ? original.Tags :
                    Tags.Text.Split([',', '，'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            };
            p.Validate();
            var value = Secret.Password;
            if (Encoding.UTF8.GetByteCount(value) > 4096) throw new FormatException("密码超过 4096 字节。");
            if (value.Length != 0 && Forget.IsChecked == true) throw new FormatException("输入新密码时请取消删除密码选项。");
            _save(p, Forget.IsChecked == true ? "" : value.Length == 0 ? null : value);
            DialogResult = true;
        }
        catch (Exception ex) { Error.Text = ex.Message; }
    }
}

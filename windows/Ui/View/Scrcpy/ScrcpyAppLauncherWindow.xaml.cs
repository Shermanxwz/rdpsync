// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.Versioning;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using _1RM.Service.Scrcpy.Media;
using _1RM.Service.Scrcpy.Protocol;

namespace _1RM.View.Scrcpy;

[SupportedOSPlatform("windows")]
public partial class ScrcpyAppLauncherWindow : Window
{
    private sealed record AppRow(string Name, string PackageName, bool IsSystem)
    {
        public string Badge => IsSystem ? "系统" : "用户";
    }

    private readonly ScrcpySessionController _controller;
    private List<AppRow> _all = new();

    public ScrcpyAppLauncherWindow(ScrcpySessionController controller, string? deviceName = null)
    {
        InitializeComponent();
        _controller = controller;
        Title = string.IsNullOrWhiteSpace(deviceName) ? "远程应用启动器" : $"远程应用启动器 · {deviceName}";
        Loaded += async (_, _) =>
        {
            TxtStatus.Text = "正在获取远程应用列表...";
            try
            {
                var apps = await _controller.QueryAppsAsync();
                _all = apps.Select(a => new AppRow(a.Name, a.PackageName, a.IsSystem)).ToList();
                ApplyFilter();
                TxtStatus.Text = $"共 {_all.Count} 个应用 · 双击启动";
            }
            catch (Exception ex)
            {
                TxtStatus.Text = $"获取应用列表失败：{ex.Message}";
            }
        };
    }

    private void ApplyFilter()
    {
        if (AppListBox is null) return;
        var q = (TxtSearch?.Text ?? string.Empty).Trim();
        var filtered = _all.Where(a =>
        {
            if (RbUser?.IsChecked == true && a.IsSystem) return false;
            if (RbSystem?.IsChecked == true && !a.IsSystem) return false;
            if (string.IsNullOrEmpty(q)) return true;
            return a.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
                || a.PackageName.Contains(q, StringComparison.OrdinalIgnoreCase);
        }).ToList();
        AppListBox.ItemsSource = filtered;
    }

    private void TxtSearch_TextChanged(object sender, TextChangedEventArgs e) => ApplyFilter();
    private void FilterChanged(object sender, RoutedEventArgs e) => ApplyFilter();

    private void LaunchSelected()
    {
        if (AppListBox.SelectedItem is not AppRow row) return;
        try
        {
            _controller.StartApp(row.PackageName);
            TxtStatus.Text = $"已启动：{row.Name}";
        }
        catch (Exception ex)
        {
            TxtStatus.Text = $"启动失败：{ex.Message}";
        }
    }

    private void AppListBox_MouseDoubleClick(object sender, MouseButtonEventArgs e) => LaunchSelected();
    private void BtnLaunch_Click(object sender, RoutedEventArgs e) => LaunchSelected();
}

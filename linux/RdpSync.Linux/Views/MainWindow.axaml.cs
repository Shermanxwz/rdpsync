// SPDX-License-Identifier: GPL-3.0-only
using System;
using Avalonia.Controls;
using Avalonia.Input;
using RdpSync.Linux.ViewModels;

namespace RdpSync.Linux.Views;

public partial class MainWindow : Window
{
    public bool AllowImmediateExit { get; set; }
    public bool IsUiSelfTestMode { get; set; }

    public MainWindow()
    {
        InitializeComponent();
        SizeChanged += OnWindowSizeChanged;
        Opened += (_, _) =>
        {
            if (DataContext is MainWindowViewModel vm)
                vm.UpdateViewportWidth(Bounds.Width);
        };
    }

    public Border CaptureSurface => RootSurface;

    private void OnWindowSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (DataContext is MainWindowViewModel vm)
            vm.UpdateViewportWidth(e.NewSize.Width);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key == Key.Escape && DataContext is MainWindowViewModel vm)
        {
            if (vm.IsWebDavMenuOpen)
            {
                vm.IsWebDavMenuOpen = false;
                e.Handled = true;
            }
            else if (vm.IsWebDavModalOpen || vm.IsRdpModalOpen || vm.IsSshModalOpen
                || vm.IsVncModalOpen || vm.IsScrcpyModalOpen || vm.IsWirelessModalOpen || vm.IsConfirmModalOpen)
            {
                vm.CloseAllModals();
                e.Handled = true;
            }
            else if (vm.IsSettingsPageOpen)
            {
                vm.IsSettingsPageOpen = false;
                e.Handled = true;
            }
        }
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (!AllowImmediateExit
            && !IsUiSelfTestMode
            && DataContext is MainWindowViewModel vm
            && vm.CloseButtonBehaviorIndex == 1)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        base.OnClosing(e);
    }
}

// SPDX-License-Identifier: GPL-3.0-only
using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using Avalonia.Threading;
using RdpSync.Linux.Core.Platform;
using RdpSync.Linux.Core.Sync;
using RdpSync.Linux.SelfTest;
using RdpSync.Linux.Services;
using RdpSync.Linux.ViewModels;
using RdpSync.Linux.Views;

namespace RdpSync.Linux;

public partial class App : Application
{
    public static CliOptions StartupOptions { get; set; } = new();
    private TrayIcon? _trayIcon;
    private MainWindow? _mainWindow;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        var paths = RdpSyncPaths.Create(StartupOptions.DataDirOverride);
        var workspace = new RdpSyncWorkspace(paths);
        var desktopLauncher = new LinuxDesktopSessionLauncher(workspace);
        workspace.SessionLauncher = desktopLauncher;

        ThemeService.ApplyTheme(this, workspace.ConfigService.Current.ThemeName);

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var vm = new MainWindowViewModel(workspace)
            {
                ThemeApplyCallback = theme => ThemeService.ApplyTheme(this, theme),
            };

            _mainWindow = new MainWindow
            {
                DataContext = vm,
                IsUiSelfTestMode = !string.IsNullOrWhiteSpace(StartupOptions.UiSelfTestReportDir) || !string.IsNullOrWhiteSpace(StartupOptions.M2E2EReportDir) || !string.IsNullOrWhiteSpace(StartupOptions.M3E2EReportDir) || !string.IsNullOrWhiteSpace(StartupOptions.M4E2EReportDir),
            };
            desktop.MainWindow = _mainWindow;

            InitializeTrayIcon(desktop, workspace);

            if (!string.IsNullOrWhiteSpace(StartupOptions.UiSelfTestReportDir))
            {
                var reportDir = StartupOptions.UiSelfTestReportDir!;
                _mainWindow.Opened += async (_, _) =>
                {
                    var code = await LinuxUiSelfTestRunner.RunAsync(_mainWindow, vm, reportDir);
                    _mainWindow.AllowImmediateExit = true;
                    Dispatcher.UIThread.Post(() => { desktop.Shutdown(code); Environment.Exit(code); });
                };
            }
            else if (!string.IsNullOrWhiteSpace(StartupOptions.M2E2EReportDir))
            {
                var m2Dir = StartupOptions.M2E2EReportDir!;
                _mainWindow.Opened += async (_, _) =>
                {
                    var code = await LinuxM2LiveE2ERunner.RunStandaloneAsync(_mainWindow, vm, m2Dir);
                    _mainWindow.AllowImmediateExit = true;
                    Dispatcher.UIThread.Post(() => { desktop.Shutdown(code); Environment.Exit(code); });
                };
            }
            else if (!string.IsNullOrWhiteSpace(StartupOptions.M3E2EReportDir))
            {
                var m3Dir = StartupOptions.M3E2EReportDir!;
                _mainWindow.Opened += async (_, _) =>
                {
                    var code = await LinuxM3LiveE2ERunner.RunStandaloneAsync(_mainWindow, vm, m3Dir);
                    _mainWindow.AllowImmediateExit = true;
                    Dispatcher.UIThread.Post(() => { desktop.Shutdown(code); Environment.Exit(code); });
                };
            }
            else if (!string.IsNullOrWhiteSpace(StartupOptions.M4E2EReportDir))
            {
                var m4Dir = StartupOptions.M4E2EReportDir!;
                _mainWindow.Opened += async (_, _) =>
                {
                    var code = await LinuxM4LiveE2ERunner.RunStandaloneAsync(_mainWindow, vm, m4Dir);
                    _mainWindow.AllowImmediateExit = true;
                    Dispatcher.UIThread.Post(() => { desktop.Shutdown(code); Environment.Exit(code); });
                };
            }
        }

        base.OnFrameworkInitializationCompleted();
    }

    private void InitializeTrayIcon(IClassicDesktopStyleApplicationLifetime desktop, RdpSyncWorkspace workspace)
    {
        try
        {
            using var iconStream = AssetLoader.Open(new Uri("avares://rdpsync-linux/Assets/logo64.png"));
            var icon = new WindowIcon(iconStream);

            var showItem = new NativeMenuItem("显示主窗口");
            showItem.Click += (_, _) => ShowMainWindow();

            var exitItem = new NativeMenuItem("退出 RdpSync");
            exitItem.Click += (_, _) =>
            {
                if (_mainWindow != null)
                    _mainWindow.AllowImmediateExit = true;
                desktop.Shutdown(0);
            };

            var menu = new NativeMenu();
            menu.Items.Add(showItem);
            menu.Items.Add(new NativeMenuItemSeparator());
            menu.Items.Add(exitItem);

            _trayIcon = new TrayIcon
            {
                Icon = icon,
                ToolTipText = "RdpSync Linux",
                Menu = menu,
                IsVisible = true,
            };
            _trayIcon.Clicked += (_, _) => ShowMainWindow();

            var icons = new TrayIcons { _trayIcon };
            TrayIcon.SetIcons(this, icons);
        }
        catch (Exception ex)
        {
            workspace.Logger.Warn("Tray", $"System tray unavailable in current session: {ex.Message}");
        }
    }

    private void ShowMainWindow()
    {
        if (_mainWindow == null) return;
        if (!_mainWindow.IsVisible)
            _mainWindow.Show();
        if (_mainWindow.WindowState == WindowState.Minimized)
            _mainWindow.WindowState = WindowState.Normal;
        _mainWindow.Activate();
    }
}

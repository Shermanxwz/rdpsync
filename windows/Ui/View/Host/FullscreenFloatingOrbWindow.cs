// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using _1RM.Service;
using _1RM.Utils;

namespace _1RM.View.Host;

/// <summary>
/// Independent top-level transparent WPF floating orb for true fullscreen sessions.
/// Because it owns its own HWND, it never suffers from Win32 ActiveX/WebView2 HwndHost airspace occlusion.
/// </summary>
public sealed class FullscreenFloatingOrbWindow : Window
{
    private const double WindowBoxSize = 52;
    private const double OrbDiameter = 38;
    private const double EdgeMargin = 8;
    private const double IdleOpacity = 0.42;
    private const double ActiveOpacity = 1.0;
    private const double DragThreshold = 4.0;

    private readonly Window _ownerWindow;
    private readonly Action _onExitFullscreen;
    private readonly Action? _onReconnect;
    private readonly Action? _onSendCtrlAltDel;
    private readonly IReadOnlyList<(string Label, Action Action)>? _extraActions;
    private readonly Action _onDisconnectAndClose;

    private readonly Border _orbVisual;
    private readonly ContextMenu _menu;
    private readonly DispatcherTimer _idleTimer;
    private readonly DispatcherTimer _focusCheckTimer;

    private bool _isDragging;
    private bool _dragMoved;
    private bool _menuOpen;
    private bool _detached;
    private Point _dragStartScreen;
    private double _dragStartLeft;
    private double _dragStartTop;

    public FullscreenFloatingOrbWindow(
        Window ownerWindow,
        Action onExitFullscreen,
        Action? onReconnect,
        Action? onSendCtrlAltDel,
        Action onDisconnectAndClose,
        IReadOnlyList<(string Label, Action Action)>? extraActions = null)
    {
        _ownerWindow = ownerWindow;
        _onExitFullscreen = onExitFullscreen;
        _onReconnect = onReconnect;
        _onSendCtrlAltDel = onSendCtrlAltDel;
        _extraActions = extraActions;
        _onDisconnectAndClose = onDisconnectAndClose;

        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;
        Topmost = true;
        ShowActivated = false;
        Width = WindowBoxSize;
        Height = WindowBoxSize;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Owner = ownerWindow;

        var orbFill = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#D80F172A"));
        var orbBorder = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#10B981"));
        var iconBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#E2E8F0"));

        var iconPath = new Path
        {
            Width = 16,
            Height = 16,
            Stretch = Stretch.Uniform,
            Fill = iconBrush,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Data = Geometry.Parse("M 2,2 L 7,2 L 7,4 L 4,4 L 4,7 L 2,7 Z M 13,2 L 18,2 L 18,7 L 16,7 L 16,4 L 13,4 Z M 2,13 L 4,13 L 4,16 L 7,16 L 7,18 L 2,18 Z M 16,13 L 18,13 L 18,18 L 13,18 L 13,16 L 16,16 Z M 8,8 L 12,8 L 12,12 L 8,12 Z")
        };

        _orbVisual = new Border
        {
            Width = OrbDiameter,
            Height = OrbDiameter,
            CornerRadius = new CornerRadius(OrbDiameter / 2.0),
            Background = orbFill,
            BorderBrush = orbBorder,
            BorderThickness = new Thickness(1.2),
            Cursor = Cursors.Hand,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = "点击打开全屏控制菜单，拖动可吸附至屏幕边缘",
            Child = iconPath,
            Effect = new DropShadowEffect
            {
                Color = Colors.Black,
                BlurRadius = 10,
                ShadowDepth = 2,
                Opacity = 0.45
            }
        };

        Content = _orbVisual;
        _menu = BuildMenu();
        _orbVisual.ContextMenu = _menu;

        _idleTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _idleTimer.Tick += (_, _) =>
        {
            _idleTimer.Stop();
            if (!_menuOpen && !IsMouseOver && !_isDragging)
                AnimateOpacity(IdleOpacity);
        };

        _focusCheckTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(90) };
        _focusCheckTimer.Tick += (_, _) =>
        {
            _focusCheckTimer.Stop();
            SyncVisibilityWithOwner();
        };

        MouseEnter += (_, _) =>
        {
            _idleTimer.Stop();
            AnimateOpacity(ActiveOpacity);
        };
        MouseLeave += (_, _) =>
        {
            if (!_menuOpen && !_isDragging)
                RestartIdleTimer();
        };

        _orbVisual.MouseLeftButtonDown += OnOrbMouseDown;
        _orbVisual.MouseMove += OnOrbMouseMove;
        _orbVisual.MouseLeftButtonUp += OnOrbMouseUp;
        _orbVisual.MouseRightButtonUp += (_, e) =>
        {
            e.Handled = true;
            OpenOrbMenu();
        };

        _ownerWindow.Activated += OnOwnerActivated;
        _ownerWindow.Deactivated += OnOwnerDeactivated;
        _ownerWindow.StateChanged += OnOwnerStateChanged;
        _ownerWindow.IsVisibleChanged += OnOwnerVisibleChanged;
        _ownerWindow.LocationChanged += OnOwnerBoundsChanged;
        _ownerWindow.SizeChanged += OnOwnerBoundsChanged;
        _ownerWindow.Closed += OnOwnerClosed;

        RestoreEdgePosition();
        RestartIdleTimer();
    }

    private ContextMenu BuildMenu()
    {
        var menuBg = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#F00F172A"));
        var menuBorder = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#334155"));
        var emerald = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#10B981"));
        var textPrimary = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#F1F5F9"));
        var alertRed = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#F87171"));

        var menu = new ContextMenu
        {
            Background = menuBg,
            BorderBrush = menuBorder,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(4),
            HasDropShadow = true
        };

        var style = new Style(typeof(MenuItem));
        style.Setters.Add(new Setter(ForegroundProperty, textPrimary));
        style.Setters.Add(new Setter(BackgroundProperty, Brushes.Transparent));
        style.Setters.Add(new Setter(FontSizeProperty, 13.0));
        style.Setters.Add(new Setter(PaddingProperty, new Thickness(12, 8, 16, 8)));
        menu.ItemContainerStyle = style;

        // Only 4 curated items: Exit Fullscreen, Reconnect, Ctrl+Alt+Del (RDP only), Disconnect & Close
        var exitItem = new MenuItem
        {
            Header = "退出全屏",
            Foreground = emerald,
            FontWeight = FontWeights.SemiBold
        };
        exitItem.Click += (_, _) => _onExitFullscreen();
        menu.Items.Add(exitItem);

        if (_onReconnect != null)
        {
            var reconnItem = new MenuItem { Header = "重新连接" };
            reconnItem.Click += (_, _) => _onReconnect();
            menu.Items.Add(reconnItem);
        }

        if (_onSendCtrlAltDel != null)
        {
            var cadItem = new MenuItem { Header = "发送 Ctrl+Alt+Del" };
            cadItem.Click += (_, _) => _onSendCtrlAltDel();
            menu.Items.Add(cadItem);
        }

        if (_extraActions != null)
        {
            foreach (var (label, action) in _extraActions)
            {
                var item = new MenuItem { Header = label };
                var captured = action;
                item.Click += (_, _) => captured();
                menu.Items.Add(item);
            }
        }

        menu.Items.Add(new Separator { Background = menuBorder, Margin = new Thickness(6, 3, 6, 3) });

        var closeItem = new MenuItem
        {
            Header = "断开并关闭",
            Foreground = alertRed,
            FontWeight = FontWeights.Medium
        };
        closeItem.Click += (_, _) => _onDisconnectAndClose();
        menu.Items.Add(closeItem);

        menu.Opened += (_, _) =>
        {
            _menuOpen = true;
            _idleTimer.Stop();
            AnimateOpacity(ActiveOpacity);
        };
        menu.Closed += (_, _) =>
        {
            _menuOpen = false;
            RestartIdleTimer();
        };

        return menu;
    }

    public void OpenOrbMenu()
    {
        if (_detached) return;
        _idleTimer.Stop();
        AnimateOpacity(ActiveOpacity);
        _menu.PlacementTarget = _orbVisual;
        _menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Left;
        var bounds = GetOwnerBoundsDip();
        if (Left - bounds.Left < bounds.Width / 2.0)
            _menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Right;
        _menu.IsOpen = true;
    }

    public void AttachAndShow()
    {
        if (_detached) return;
        RestoreEdgePosition();
        if (!IsVisible) Show();
        Topmost = true;
        RestartIdleTimer();
    }

    public void DetachAndClose()
    {
        if (_detached) return;
        _detached = true;
        _idleTimer.Stop();
        _focusCheckTimer.Stop();
        try { _menu.IsOpen = false; } catch { }
        _ownerWindow.Activated -= OnOwnerActivated;
        _ownerWindow.Deactivated -= OnOwnerDeactivated;
        _ownerWindow.StateChanged -= OnOwnerStateChanged;
        _ownerWindow.IsVisibleChanged -= OnOwnerVisibleChanged;
        _ownerWindow.LocationChanged -= OnOwnerBoundsChanged;
        _ownerWindow.SizeChanged -= OnOwnerBoundsChanged;
        _ownerWindow.Closed -= OnOwnerClosed;
        try { Close(); } catch { }
    }

    private void OnOrbMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        _isDragging = true;
        _dragMoved = false;
        _idleTimer.Stop();
        AnimateOpacity(ActiveOpacity);
        _dragStartScreen = PointToScreen(e.GetPosition(this));
        _dragStartLeft = Left;
        _dragStartTop = Top;
        _orbVisual.CaptureMouse();
        e.Handled = true;
    }

    private void OnOrbMouseMove(object sender, MouseEventArgs e)
    {
        if (!_isDragging) return;
        var currentScreen = PointToScreen(e.GetPosition(this));
        var dpiScale = GetDpiScale();
        var dx = (currentScreen.X - _dragStartScreen.X) / dpiScale.X;
        var dy = (currentScreen.Y - _dragStartScreen.Y) / dpiScale.Y;
        if (!_dragMoved && (Math.Abs(dx) >= DragThreshold || Math.Abs(dy) >= DragThreshold))
            _dragMoved = true;

        if (_dragMoved)
        {
            var bounds = GetOwnerBoundsDip();
            Left = Math.Clamp(_dragStartLeft + dx, bounds.Left, bounds.Right - Width);
            Top = Math.Clamp(_dragStartTop + dy, bounds.Top, bounds.Bottom - Height);
        }
    }

    private void OnOrbMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDragging) return;
        _isDragging = false;
        if (_orbVisual.IsMouseCaptured) _orbVisual.ReleaseMouseCapture();
        e.Handled = true;

        if (_dragMoved)
        {
            SnapToNearestEdgeAndPersist();
            RestartIdleTimer();
        }
        else
        {
            OpenOrbMenu();
        }
    }

    private void SnapToNearestEdgeAndPersist()
    {
        var bounds = GetOwnerBoundsDip();
        var centerX = Left + Width / 2.0;
        var centerY = Top + Height / 2.0;

        var dLeft = Math.Max(0, centerX - bounds.Left);
        var dRight = Math.Max(0, bounds.Right - centerX);
        var dTop = Math.Max(0, centerY - bounds.Top);
        var dBottom = Math.Max(0, bounds.Bottom - centerY);

        var min = Math.Min(Math.Min(dLeft, dRight), Math.Min(dTop, dBottom));
        string edge;
        double ratio;

        if (min == dLeft)
        {
            edge = "Left";
            Left = bounds.Left + EdgeMargin;
            ratio = bounds.Height > 0 ? (Top - bounds.Top) / Math.Max(1, bounds.Height - Height) : 0.28;
        }
        else if (min == dRight)
        {
            edge = "Right";
            Left = bounds.Right - Width - EdgeMargin;
            ratio = bounds.Height > 0 ? (Top - bounds.Top) / Math.Max(1, bounds.Height - Height) : 0.28;
        }
        else if (min == dTop)
        {
            edge = "Top";
            Top = bounds.Top + EdgeMargin;
            ratio = bounds.Width > 0 ? (Left - bounds.Left) / Math.Max(1, bounds.Width - Width) : 0.5;
        }
        else
        {
            edge = "Bottom";
            Top = bounds.Bottom - Height - EdgeMargin;
            ratio = bounds.Width > 0 ? (Left - bounds.Left) / Math.Max(1, bounds.Width - Width) : 0.5;
        }

        ratio = Math.Clamp(ratio, 0.04, 0.96);
        try
        {
            var cfg = IoC.TryGet<ConfigurationService>();
            if (cfg != null)
            {
                cfg.General.FullscreenOrbEdge = edge;
                cfg.General.FullscreenOrbRatio = ratio;
                cfg.Save();
            }
        }
        catch { }
    }

    private void RestoreEdgePosition()
    {
        var bounds = GetOwnerBoundsDip();
        var cfg = IoC.TryGet<ConfigurationService>();
        var edge = cfg?.General.FullscreenOrbEdge ?? "Right";
        var ratio = Math.Clamp(cfg?.General.FullscreenOrbRatio ?? 0.28, 0.04, 0.96);

        switch (edge)
        {
            case "Left":
                Left = bounds.Left + EdgeMargin;
                Top = bounds.Top + ratio * Math.Max(0, bounds.Height - Height);
                break;
            case "Top":
                Left = bounds.Left + ratio * Math.Max(0, bounds.Width - Width);
                Top = bounds.Top + EdgeMargin;
                break;
            case "Bottom":
                Left = bounds.Left + ratio * Math.Max(0, bounds.Width - Width);
                Top = bounds.Bottom - Height - EdgeMargin;
                break;
            default: // Right
                Left = bounds.Right - Width - EdgeMargin;
                Top = bounds.Top + ratio * Math.Max(0, bounds.Height - Height);
                break;
        }
    }

    private Rect GetOwnerBoundsDip()
    {
        if (_ownerWindow.ActualWidth > 100 && _ownerWindow.ActualHeight > 100)
            return new Rect(_ownerWindow.Left, _ownerWindow.Top, _ownerWindow.ActualWidth, _ownerWindow.ActualHeight);
        if (_ownerWindow.Width > 100 && _ownerWindow.Height > 100)
            return new Rect(_ownerWindow.Left, _ownerWindow.Top, _ownerWindow.Width, _ownerWindow.Height);
        return new Rect(0, 0, SystemParameters.PrimaryScreenWidth, SystemParameters.PrimaryScreenHeight);
    }

    private Point GetDpiScale()
    {
        var source = PresentationSource.FromVisual(this);
        if (source?.CompositionTarget != null)
            return new Point(source.CompositionTarget.TransformToDevice.M11, source.CompositionTarget.TransformToDevice.M22);
        return new Point(1.0, 1.0);
    }

    private void OnOwnerActivated(object? sender, EventArgs e)
    {
        if (_detached) return;
        _focusCheckTimer.Stop();
        if (_ownerWindow.IsVisible && _ownerWindow.WindowState != WindowState.Minimized)
        {
            if (!IsVisible) Show();
            Topmost = true;
        }
    }

    private void OnOwnerDeactivated(object? sender, EventArgs e)
    {
        if (_detached) return;
        _focusCheckTimer.Stop();
        _focusCheckTimer.Start();
    }

    private void OnOwnerStateChanged(object? sender, EventArgs e) => SyncVisibilityWithOwner();
    private void OnOwnerVisibleChanged(object sender, DependencyPropertyChangedEventArgs e) => SyncVisibilityWithOwner();
    private void OnOwnerBoundsChanged(object? sender, EventArgs e)
    {
        if (!_detached && !_isDragging)
            RestoreEdgePosition();
    }

    private void OnOwnerClosed(object? sender, EventArgs e) => DetachAndClose();

    private void SyncVisibilityWithOwner()
    {
        if (_detached) return;
        if (!_ownerWindow.IsVisible || _ownerWindow.WindowState == WindowState.Minimized)
        {
            Topmost = false;
            Hide();
            return;
        }
        if (!_ownerWindow.IsActive && !IsActive && !_menuOpen)
        {
            Topmost = false;
            Hide();
            return;
        }
        if (!IsVisible) Show();
        Topmost = true;
    }

    private void RestartIdleTimer()
    {
        _idleTimer.Stop();
        _idleTimer.Start();
    }

    private void AnimateOpacity(double target)
    {
        try
        {
            var anim = new DoubleAnimation(target, TimeSpan.FromMilliseconds(180));
            _orbVisual.BeginAnimation(OpacityProperty, anim);
        }
        catch
        {
            _orbVisual.Opacity = target;
        }
    }

    /// <summary>Builds a deterministic single-window visual preview of the orb + 4-item menu for GUI self-test capture.</summary>
    public static Grid BuildPreviewCanvas()
    {
        var root = new Grid
        {
            Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#080E1A"))
        };

        var sessionHint = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        sessionHint.Children.Add(new TextBlock
        {
            Text = "RDP · 192.168.1.20:3389 · 全屏无边框模式",
            FontSize = 18,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#E2E8F0")),
            HorizontalAlignment = HorizontalAlignment.Center
        });
        sessionHint.Children.Add(new TextBlock
        {
            Text = "无系统蓝色连接栏 · 磁吸悬浮球独立顶层渲染（免 HwndHost Airspace 遮挡）",
            FontSize = 12.5,
            Margin = new Thickness(0, 8, 0, 0),
            Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#94A3B8")),
            HorizontalAlignment = HorizontalAlignment.Center
        });
        root.Children.Add(sessionHint);

        // Right-edge snapped 38x38 orb + open 4-item frosted dark menu
        var dock = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 120, 12, 0)
        };

        var menuCard = new Border
        {
            Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#F00F172A")),
            BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#334155")),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(6),
            Margin = new Thickness(0, 0, 10, 0),
            Width = 188,
            Effect = new DropShadowEffect { Color = Colors.Black, BlurRadius = 18, ShadowDepth = 4, Opacity = 0.5 }
        };
        var menuStack = new StackPanel();
        Border MenuRow(string text, string hexColor, bool bold = false, string? bgHex = null) => new()
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 8, 12, 8),
            Background = bgHex != null ? new SolidColorBrush((Color)ColorConverter.ConvertFromString(bgHex)) : Brushes.Transparent,
            Child = new TextBlock
            {
                Text = text,
                FontSize = 13,
                FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hexColor))
            }
        };
        menuStack.Children.Add(MenuRow("退出全屏", "#10B981", bold: true, bgHex: "#1F10B981"));
        menuStack.Children.Add(MenuRow("重新连接", "#F1F5F9"));
        menuStack.Children.Add(MenuRow("发送 Ctrl+Alt+Del", "#F1F5F9"));
        menuStack.Children.Add(new Border { Height = 1, Margin = new Thickness(8, 4, 8, 4), Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#334155")) });
        menuStack.Children.Add(MenuRow("断开并关闭", "#F87171", bold: true));
        menuCard.Child = menuStack;

        var orb = new Border
        {
            Width = OrbDiameter,
            Height = OrbDiameter,
            CornerRadius = new CornerRadius(OrbDiameter / 2.0),
            Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#D80F172A")),
            BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#10B981")),
            BorderThickness = new Thickness(1.2),
            VerticalAlignment = VerticalAlignment.Top,
            Child = new Path
            {
                Width = 16,
                Height = 16,
                Stretch = Stretch.Uniform,
                Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#E2E8F0")),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Data = Geometry.Parse("M 2,2 L 7,2 L 7,4 L 4,4 L 4,7 L 2,7 Z M 13,2 L 18,2 L 18,7 L 16,7 L 16,4 L 13,4 Z M 2,13 L 4,13 L 4,16 L 7,16 L 7,18 L 2,18 Z M 16,13 L 18,13 L 18,18 L 13,18 L 13,16 L 16,16 Z M 8,8 L 12,8 L 12,12 L 8,12 Z")
            },
            Effect = new DropShadowEffect { Color = Colors.Black, BlurRadius = 10, ShadowDepth = 2, Opacity = 0.45 }
        };

        dock.Children.Add(menuCard);
        dock.Children.Add(orb);
        root.Children.Add(dock);
        return root;
    }

    /// <summary>Builds a deterministic single-window visual preview of Scrcpy fullscreen + curated orb menu for GUI self-test capture.</summary>
    public static Grid BuildScrcpyPreviewCanvas(UIElement backgroundContent)
    {
        var root = new Grid
        {
            Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#090D12"))
        };
        root.Children.Add(backgroundContent);

        var dock = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 120, 14, 0)
        };

        var menuCard = new Border
        {
            Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#F00F172A")),
            BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#334155")),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(6),
            Margin = new Thickness(0, 0, 10, 0),
            Width = 196,
            Effect = new DropShadowEffect { Color = Colors.Black, BlurRadius = 18, ShadowDepth = 4, Opacity = 0.5 }
        };
        var menuStack = new StackPanel();
        Border MenuRow(string text, string hexColor, bool bold = false, string? bgHex = null) => new()
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 8, 12, 8),
            Background = bgHex != null ? new SolidColorBrush((Color)ColorConverter.ConvertFromString(bgHex)) : Brushes.Transparent,
            Child = new TextBlock
            {
                Text = text,
                FontSize = 13,
                FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hexColor))
            }
        };
        menuStack.Children.Add(MenuRow("退出全屏", "#10B981", bold: true, bgHex: "#1F10B981"));
        menuStack.Children.Add(MenuRow("重新连接", "#F1F5F9"));
        menuStack.Children.Add(MenuRow("电源 / 息屏", "#F1F5F9"));
        menuStack.Children.Add(MenuRow("无损 PNG 截图", "#F1F5F9"));
        menuStack.Children.Add(MenuRow("远程文件管理", "#F1F5F9"));
        menuStack.Children.Add(new Border { Height = 1, Margin = new Thickness(8, 4, 8, 4), Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#334155")) });
        menuStack.Children.Add(MenuRow("断开并关闭", "#F87171", bold: true));
        menuCard.Child = menuStack;

        var orb = new Border
        {
            Width = OrbDiameter,
            Height = OrbDiameter,
            CornerRadius = new CornerRadius(OrbDiameter / 2.0),
            Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#D80F172A")),
            BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#10B981")),
            BorderThickness = new Thickness(1.2),
            VerticalAlignment = VerticalAlignment.Top,
            Child = new Path
            {
                Width = 16,
                Height = 16,
                Stretch = Stretch.Uniform,
                Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#E2E8F0")),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Data = Geometry.Parse("M 2,2 L 7,2 L 7,4 L 4,4 L 4,7 L 2,7 Z M 13,2 L 18,2 L 18,7 L 16,7 L 16,4 L 13,4 Z M 2,13 L 4,13 L 4,16 L 7,16 L 7,18 L 2,18 Z M 16,13 L 18,13 L 18,18 L 13,18 L 13,16 L 16,16 Z M 8,8 L 12,8 L 12,12 L 8,12 Z")
            },
            Effect = new DropShadowEffect { Color = Colors.Black, BlurRadius = 10, ShadowDepth = 2, Opacity = 0.45 }
        };

        dock.Children.Add(menuCard);
        dock.Children.Add(orb);
        root.Children.Add(dock);
        return root;
    }
}

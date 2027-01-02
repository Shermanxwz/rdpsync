// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using RdpSync.Linux.Core.Config;

namespace RdpSync.Linux.Views.Hosts;

/// <summary>
/// Independent top-level borderless transparent floating orb window for fullscreen sessions (1:1 Windows alignment).
/// Supports drag-and-snap to Left/Right/Top/Bottom screen edges, persisting FullscreenOrbEdge & FullscreenOrbRatio,
/// and opening the dark emerald control menu.
/// </summary>
public sealed class FullscreenFloatingOrbWindow : Window
{
    public const double WindowBoxSize = 52;
    public const double OrbDiameter = 38;
    public const double EdgeMargin = 8;
    private const double IdleOpacity = 0.48;
    private const double ActiveOpacity = 1.0;
    private const double DragThreshold = 4.0;

    private readonly Window _ownerWindow;
    private readonly ConfigurationService _configService;
    private readonly Action _onExitFullscreen;
    private readonly Func<Action?> _getReconnect;
    private readonly Func<Action?> _getSendCtrlAltDel;
    private readonly Func<IReadOnlyList<(string Label, Action Action)>> _getExtraActions;
    private readonly Action _onDisconnectAndClose;

    private readonly Border _orbVisual;
    private readonly ContextMenu _contextMenu;
    private readonly DispatcherTimer _idleTimer;

    private bool _isDragging;
    private bool _dragMoved;
    private bool _menuOpen;
    private bool _detached;
    private PixelPoint _dragStartWindowPos;
    private Point _dragStartPointerScreen;

    public Action<bool>? MenuVisibilityMirrorCallback { get; set; }

    public FullscreenFloatingOrbWindow(
        Window ownerWindow,
        ConfigurationService configService,
        Action onExitFullscreen,
        Func<Action?> getReconnect,
        Func<Action?> getSendCtrlAltDel,
        Func<IReadOnlyList<(string Label, Action Action)>> getExtraActions,
        Action onDisconnectAndClose)
    {
        _ownerWindow = ownerWindow;
        _configService = configService;
        _onExitFullscreen = onExitFullscreen;
        _getReconnect = getReconnect;
        _getSendCtrlAltDel = getSendCtrlAltDel;
        _getExtraActions = getExtraActions;
        _onDisconnectAndClose = onDisconnectAndClose;

        SystemDecorations = SystemDecorations.None;
        TransparencyLevelHint = [WindowTransparencyLevel.Transparent];
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        CanResize = false;
        Topmost = true;
        ShowActivated = false;
        Width = WindowBoxSize;
        Height = WindowBoxSize;
        WindowStartupLocation = WindowStartupLocation.Manual;

        var orbFill = new SolidColorBrush(Color.Parse("#D80F172A"));
        var orbBorder = new SolidColorBrush(Color.Parse("#FF10B981"));
        var iconBrush = new SolidColorBrush(Color.Parse("#FFE2E8F0"));

        var iconText = new TextBlock
        {
            Text = "⊞",
            FontSize = 16,
            FontWeight = FontWeight.Bold,
            Foreground = iconBrush,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };

        _orbVisual = new Border
        {
            Width = OrbDiameter,
            Height = OrbDiameter,
            CornerRadius = new CornerRadius(OrbDiameter / 2.0),
            Background = orbFill,
            BorderBrush = orbBorder,
            BorderThickness = new Thickness(1.4),
            Cursor = new Cursor(StandardCursorType.Hand),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Child = iconText,
        };
        ToolTip.SetTip(_orbVisual, "点击打开全屏控制菜单，拖动可吸附至屏幕四边");

        Content = _orbVisual;
        _idleTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _idleTimer.Tick += (_, _) =>
        {
            _idleTimer.Stop();
            if (!_menuOpen && !IsPointerOver && !_isDragging)
                Opacity = IdleOpacity;
        };

        _contextMenu = new ContextMenu
        {
            Background = new SolidColorBrush(Color.Parse("#F20F172A")),
            BorderBrush = new SolidColorBrush(Color.Parse("#FF334155")),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(4),
        };
        _contextMenu.Opened += (_, _) =>
        {
            _menuOpen = true;
            _idleTimer.Stop();
            Opacity = ActiveOpacity;
            MenuVisibilityMirrorCallback?.Invoke(true);
        };
        _contextMenu.Closed += (_, _) =>
        {
            _menuOpen = false;
            MenuVisibilityMirrorCallback?.Invoke(false);
            RestartIdleTimer();
        };
        _orbVisual.ContextMenu = _contextMenu;


        PointerEntered += (_, _) =>
        {
            _idleTimer.Stop();
            Opacity = ActiveOpacity;
        };
        PointerExited += (_, _) =>
        {
            if (!_menuOpen && !_isDragging)
                RestartIdleTimer();
        };

        _orbVisual.PointerPressed += OnOrbPointerPressed;
        _orbVisual.PointerMoved += OnOrbPointerMoved;
        _orbVisual.PointerReleased += OnOrbPointerReleased;

        _ownerWindow.PositionChanged += OnOwnerBoundsChanged;
        _ownerWindow.SizeChanged += OnOwnerSizeChanged;
        _ownerWindow.Closed += OnOwnerClosed;
    }

    public IReadOnlyList<(string Label, string AccentHex, Action Action, bool IsSeparatorAfter)> BuildMenuSpecs()
    {
        var list = new List<(string Label, string AccentHex, Action Action, bool IsSeparatorAfter)>
        {
            ("退出全屏", "#FF10B981", _onExitFullscreen, false),
        };

        if (_getReconnect() is { } reconn)
            list.Add(("重新连接", "#FFF1F5F9", reconn, false));

        if (_getSendCtrlAltDel() is { } cad)
            list.Add(("发送 Ctrl+Alt+Del", "#FFF1F5F9", cad, false));

        foreach (var (label, action) in _getExtraActions())
            list.Add((label, "#FFF1F5F9", action, false));

        if (list.Count > 0)
        {
            var last = list[^1];
            list[^1] = (last.Label, last.AccentHex, last.Action, true);
        }

        list.Add(("断开并关闭", "#FFF87171", _onDisconnectAndClose, false));
        return list;
    }

    private void RebuildNativeContextMenu()
    {
        _contextMenu.Items.Clear();
        foreach (var spec in BuildMenuSpecs())
        {
            var item = new MenuItem
            {
                Header = spec.Label,
                Foreground = new SolidColorBrush(Color.Parse(spec.AccentHex)),
                FontSize = 13,
                Padding = new Thickness(12, 7, 16, 7),
            };
            var captured = spec.Action;
            item.Click += (_, _) =>
            {
                _contextMenu.Close();
                captured();
            };
            _contextMenu.Items.Add(item);
            if (spec.IsSeparatorAfter)
            {
                _contextMenu.Items.Add(new Separator
                {
                    Background = new SolidColorBrush(Color.Parse("#FF334155")),
                    Margin = new Thickness(6, 3),
                });
            }
        }
    }

    public void OpenOrbMenu()
    {
        if (_detached) return;
        _idleTimer.Stop();
        Opacity = ActiveOpacity;
        RebuildNativeContextMenu();
        _contextMenu.Open(_orbVisual);
        MenuVisibilityMirrorCallback?.Invoke(true);
    }

    public void AttachAndShow()
    {
        if (_detached) return;
        RestoreEdgePosition();
        if (!IsVisible)
            Show(_ownerWindow);
        Topmost = true;
        Opacity = ActiveOpacity;
        RestartIdleTimer();
    }

    public void DetachAndClose()
    {
        if (_detached) return;
        _detached = true;
        _idleTimer.Stop();
        try { _contextMenu.Close(); } catch { }
        MenuVisibilityMirrorCallback?.Invoke(false);
        _ownerWindow.PositionChanged -= OnOwnerBoundsChanged;
        _ownerWindow.SizeChanged -= OnOwnerSizeChanged;
        _ownerWindow.Closed -= OnOwnerClosed;
        try { Close(); } catch { }
    }

    public (double LocalX, double LocalY) ComputeOwnerLocalOrbPosition(double ownerWidth, double ownerHeight)
    {
        double w = Math.Max(320, ownerWidth);
        double h = Math.Max(240, ownerHeight);
        var cfg = _configService.Current;
        var ratio = Math.Clamp(cfg.FullscreenOrbRatio, 0.06, 0.94);
        var edge = cfg.FullscreenOrbEdge ?? "Right";

        return edge switch
        {
            "Left" => (EdgeMargin, Math.Clamp(ratio * (h - WindowBoxSize), EdgeMargin, h - WindowBoxSize - EdgeMargin)),
            "Top" => (Math.Clamp(ratio * (w - WindowBoxSize), EdgeMargin, w - WindowBoxSize - EdgeMargin), EdgeMargin),
            "Bottom" => (Math.Clamp(ratio * (w - WindowBoxSize), EdgeMargin, w - WindowBoxSize - EdgeMargin), h - WindowBoxSize - EdgeMargin),
            _ => (w - WindowBoxSize - EdgeMargin, Math.Clamp(ratio * (h - WindowBoxSize), EdgeMargin, h - WindowBoxSize - EdgeMargin)),
        };
    }

    public void RestoreEdgePosition()
    {
        double ow = _ownerWindow.Bounds.Width > 0 ? _ownerWindow.Bounds.Width : _ownerWindow.Width;
        double oh = _ownerWindow.Bounds.Height > 0 ? _ownerWindow.Bounds.Height : _ownerWindow.Height;
        var (lx, ly) = ComputeOwnerLocalOrbPosition(ow, oh);
        Position = new PixelPoint(_ownerWindow.Position.X + (int)Math.Round(lx), _ownerWindow.Position.Y + (int)Math.Round(ly));
    }

    public void SnapLocalCoordinatesAndPersist(double localX, double localY, double ownerWidth, double ownerHeight)
    {
        double w = Math.Max(320, ownerWidth);
        double h = Math.Max(240, ownerHeight);
        double distLeft = Math.Abs(localX);
        double distRight = Math.Abs((w - WindowBoxSize) - localX);
        double distTop = Math.Abs(localY);
        double distBottom = Math.Abs((h - WindowBoxSize) - localY);

        double min = Math.Min(Math.Min(distLeft, distRight), Math.Min(distTop, distBottom));
        var cfg = _configService.Current;
        if (min == distLeft)
        {
            cfg.FullscreenOrbEdge = "Left";
            cfg.FullscreenOrbRatio = Math.Clamp(localY / Math.Max(1, h - WindowBoxSize), 0.06, 0.94);
        }
        else if (min == distRight)
        {
            cfg.FullscreenOrbEdge = "Right";
            cfg.FullscreenOrbRatio = Math.Clamp(localY / Math.Max(1, h - WindowBoxSize), 0.06, 0.94);
        }
        else if (min == distTop)
        {
            cfg.FullscreenOrbEdge = "Top";
            cfg.FullscreenOrbRatio = Math.Clamp(localX / Math.Max(1, w - WindowBoxSize), 0.06, 0.94);
        }
        else
        {
            cfg.FullscreenOrbEdge = "Bottom";
            cfg.FullscreenOrbRatio = Math.Clamp(localX / Math.Max(1, w - WindowBoxSize), 0.06, 0.94);
        }
        _configService.Save();
        RestoreEdgePosition();
    }

    private void OnOrbPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        var props = e.GetCurrentPoint(this).Properties;
        if (props.IsRightButtonPressed)
        {
            e.Handled = true;
            OpenOrbMenu();
            return;
        }
        if (!props.IsLeftButtonPressed) return;

        _isDragging = true;
        _dragMoved = false;
        _idleTimer.Stop();
        Opacity = ActiveOpacity;
        var pt = this.PointToScreen(e.GetPosition(this));
        _dragStartPointerScreen = new Point(pt.X, pt.Y);
        _dragStartWindowPos = Position;
        e.Pointer.Capture(_orbVisual);
        e.Handled = true;
    }

    private void OnOrbPointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_isDragging) return;
        var pt = this.PointToScreen(e.GetPosition(this));
        double dx = pt.X - _dragStartPointerScreen.X;
        double dy = pt.Y - _dragStartPointerScreen.Y;
        if (!_dragMoved && (Math.Abs(dx) >= DragThreshold || Math.Abs(dy) >= DragThreshold))
            _dragMoved = true;

        if (_dragMoved)
        {
            Position = new PixelPoint(_dragStartWindowPos.X + (int)Math.Round(dx), _dragStartWindowPos.Y + (int)Math.Round(dy));
        }
    }

    private void OnOrbPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_isDragging) return;
        _isDragging = false;
        e.Pointer.Capture(null);
        e.Handled = true;

        if (_dragMoved)
        {
            double ow = _ownerWindow.Bounds.Width > 0 ? _ownerWindow.Bounds.Width : _ownerWindow.Width;
            double oh = _ownerWindow.Bounds.Height > 0 ? _ownerWindow.Bounds.Height : _ownerWindow.Height;
            double localX = Position.X - _ownerWindow.Position.X;
            double localY = Position.Y - _ownerWindow.Position.Y;
            SnapLocalCoordinatesAndPersist(localX, localY, ow, oh);
            RestartIdleTimer();
        }
        else
        {
            OpenOrbMenu();
        }
    }

    private void OnOwnerBoundsChanged(object? sender, PixelPointEventArgs e)
    {
        if (!_detached && !_isDragging)
            RestoreEdgePosition();
    }

    private void OnOwnerSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (!_detached && !_isDragging)
            RestoreEdgePosition();
    }

    private void OnOwnerClosed(object? sender, EventArgs e) => DetachAndClose();

    private void RestartIdleTimer()
    {
        _idleTimer.Stop();
        _idleTimer.Start();
    }
}

// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Shell;
using Microsoft.Win32;
using Screen = System.Windows.Forms.Screen;
using PixelPoint = System.Drawing.Point;
using PixelRect = System.Drawing.Rectangle;

namespace RdpSync.Platform;

public class AppWindow : Window
{
    public bool IsClosing { get; private set; }
    public bool IsClosed { get; private set; }

    [StructLayout(LayoutKind.Sequential)]
    private struct FlashInfo
    {
        public uint Size;
        public nint Handle;
        public uint Flags;
        public uint Count;
        public uint Timeout;
    }
    [DllImport("user32.dll")] private static extern bool FlashWindowEx(ref FlashInfo info);
    private void Notify(uint flags)
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == 0) return;
        var info = new FlashInfo { Size = (uint)Marshal.SizeOf<FlashInfo>(), Handle = handle, Flags = flags, Count = 3 };
        FlashWindowEx(ref info);
    }

    public void FlashIfNotActive() { if (!IsActive && !IsClosing) Notify(2); }
    public void StopFlashingWindow() => Notify(0);

    protected override void OnClosing(CancelEventArgs e)
    {
        IsClosing = true;
        base.OnClosing(e);
        if (e.Cancel) IsClosing = false;
    }

    protected override void OnClosed(EventArgs e)
    {
        IsClosing = true;
        IsClosed = true;
        base.OnClosed(e);
    }
}

public class AppChromeWindow : AppWindow
{
    public event Action? OnDragEnd;
    private Point? _press;

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        if (WindowChrome.GetWindowChrome(this) != null || AllowsTransparency || ResizeMode is ResizeMode.NoResize or ResizeMode.CanMinimize) return;
        WindowChrome.SetWindowChrome(this, new WindowChrome
        {
            CaptionHeight = 0,
            ResizeBorderThickness = SystemParameters.WindowResizeBorderThickness,
            CornerRadius = new CornerRadius(0),
            GlassFrameThickness = new Thickness(0),
            UseAeroCaptionButtons = false
        });
    }

    public virtual void WinTitleBar_OnPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        _press = null;
        if (e.ChangedButton != MouseButton.Left || e.Handled) return;
        if (e.OriginalSource is DependencyObject item &&
            (Visuals.VisualUpwardSearch<ButtonBase>(item) != null ||
             Visuals.VisualUpwardSearch<TextBoxBase>(item) != null ||
             Visuals.VisualUpwardSearch<ComboBox>(item) != null)) return;
        if (e.ClickCount == 2 && ResizeMode is ResizeMode.CanResize or ResizeMode.CanResizeWithGrip)
        {
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
            e.Handled = true;
            return;
        }
        _press = e.GetPosition(this);
    }

    public virtual void WinTitleBar_OnPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) _press = null;
        if (_press is not Point origin || e.Handled) return;
        var delta = e.GetPosition(this) - origin;
        if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        _press = null;
        if (WindowState == WindowState.Maximized)
        {
            var location = PointToScreen(e.GetPosition(this));
            double fraction = Math.Clamp(origin.X / Math.Max(1, ActualWidth), 0, 1);
            var device = PresentationSource.FromVisual(this)?.CompositionTarget?.TransformFromDevice;
            var desktop = device?.Transform(location) ?? location;
            WindowState = WindowState.Normal;
            Left = desktop.X - ActualWidth * fraction;
            Top = desktop.Y - origin.Y;
        }
        if (IsVisible && Mouse.LeftButton == MouseButtonState.Pressed)
        {
            DragMove();
            OnDragEnd?.Invoke();
        }
    }
}

internal sealed class DisplayChanges : IDisposable
{
    public event Action? OnDesktopResolutionChanged;
    public DisplayChanges() => SystemEvents.DisplaySettingsChanged += Changed;
    private void Changed(object? sender, EventArgs e)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is { HasShutdownStarted: false })
            dispatcher.BeginInvoke(new Action(() => OnDesktopResolutionChanged?.Invoke()));
    }
    public void Dispose() => SystemEvents.DisplaySettingsChanged -= Changed;
}

internal sealed class DisplayArea
{
    [DllImport("user32.dll")] private static extern nint MonitorFromPoint(PixelPoint point, uint flags);
    [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(nint monitor, int type, out uint x, out uint y);

    public int Index { get; }
    public double ScaleFactor { get; }
    public Rect VirtualWorkingArea { get; }
    public Point VirtualWorkingAreaCenter => new(VirtualWorkingArea.X + VirtualWorkingArea.Width / 2,
        VirtualWorkingArea.Y + VirtualWorkingArea.Height / 2);

    public DisplayArea(Screen? screen)
    {
        screen ??= Screen.PrimaryScreen ?? Screen.AllScreens.First();
        Index = Math.Max(0, Array.FindIndex(Screen.AllScreens, s => s.DeviceName == screen.DeviceName));
        var monitor = MonitorFromPoint(screen.Bounds.Location, 2);
        ScaleFactor = monitor != 0 && GetDpiForMonitor(monitor, 0, out var dpi, out _) == 0 && dpi > 0 ? dpi / 96.0 : 1.0;
        var area = screen.WorkingArea;
        VirtualWorkingArea = new Rect(area.X / ScaleFactor, area.Y / ScaleFactor,
            area.Width / ScaleFactor, area.Height / ScaleFactor);
    }

    public static uint GetPrimaryScreenScaleFactor() => (uint)Math.Round(new DisplayArea(Screen.PrimaryScreen).ScaleFactor * 100);
    public static DisplayArea GetCurrentScreen(Window? window) =>
        window == null ? GetCurrentScreenBySystemPosition(GetMouseSystemPosition()) :
            new DisplayArea(Screen.FromHandle(new WindowInteropHelper(window).Handle));
    public static DisplayArea GetCurrentScreen(int index) => new(Screen.AllScreens.ElementAtOrDefault(index));
    public static DisplayArea GetCurrentScreenBySystemPosition(PixelPoint point) => new(Screen.FromPoint(point));
    public static PixelPoint GetMouseSystemPosition() => System.Windows.Forms.Cursor.Position;
    public static PixelRect GetAllScreensSize() => Screen.AllScreens.Select(s => s.Bounds).Aggregate(PixelRect.Union);
}

internal sealed class DesktopHotKeys
{
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(nint window, int id, uint modifiers, uint key);
    [DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(nint window, int id);

    internal enum RetCode { Success, ERROR_HOTKEY_NOT_REGISTERED, ERROR_HOTKEY_ALREADY_REGISTERED }
    internal static DesktopHotKeys Instance { get; } = new();
    private readonly Dictionary<int, (Window? Window, Action Command)> _bindings = new();
    private DesktopHotKeys() => ComponentDispatcher.ThreadPreprocessMessage += OnMessage;
    private void OnMessage(ref MSG message, ref bool handled)
    {
        if (!handled && message.message == 0x0312 && _bindings.TryGetValue((int)message.wParam, out var binding))
        {
            handled = true;
            binding.Command();
        }
    }

    public (RetCode, string, int) Register(Window? owner, uint modifiers, Key key, Action command)
    {
        int id = Enumerable.Range(0x2000, 0x2000).First(i => !_bindings.ContainsKey(i));
        if (!RegisterHotKey(0, id, modifiers | 0x4000u, (uint)KeyInterop.VirtualKeyFromKey(key)))
        {
            int code = Marshal.GetLastWin32Error();
            return (code == 1409 ? RetCode.ERROR_HOTKEY_ALREADY_REGISTERED : RetCode.ERROR_HOTKEY_NOT_REGISTERED,
                new Win32Exception(code).Message, 0);
        }
        _bindings.Add(id, (owner, command));
        if (owner != null) owner.Closed += Closed;
        return (RetCode.Success, key.ToString(), id);
    }

    private void Closed(object? sender, EventArgs e) { if (sender is Window window) Unregist(window); }

    public void Unregist(int id)
    {
        if (!_bindings.Remove(id, out var previous)) return;
        if (previous.Window != null) previous.Window.Closed -= Closed;
        UnregisterHotKey(0, id);
    }

    public void Unregist(Window owner)
    {
        foreach (int id in _bindings.Where(b => b.Value.Window == owner).Select(b => b.Key).ToArray()) Unregist(id);
    }
}

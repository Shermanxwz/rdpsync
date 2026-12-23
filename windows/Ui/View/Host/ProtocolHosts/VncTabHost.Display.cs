// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using _1RM.Service.Vnc;

namespace _1RM.View.Host.ProtocolHosts;

public sealed partial class VncTabHost
{
    private readonly DispatcherTimer _viewportTimer = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private readonly Image _cursorImage = new()
    {
        Stretch = Stretch.Fill, IsHitTestVisible = false, Visibility = Visibility.Collapsed
    };
    private readonly RectangleGeometry _cursorClip = new();
    private int _hotX, _hotY;
    private string _quality = "auto";
    private bool _resize;
    private bool CanResizeRemote => !_viewOnly && Profile.TargetOs != "ios" && _stats?.Resize != VncResize.Refused;

    private void InitializeDisplay()
    {
        _quality = Profile.QualityPreset;
        _resize = VncDisplay.DefaultEnabled(Profile.TargetOs);
        _cursorImage.Clip = _cursorClip;
        _canvas.Children.Add(_cursorImage);
        _canvas.MouseEnter += (_, _) => UpdateCursor();
        _canvas.MouseLeave += (_, _) => HideCursor();
        _toolbar.MouseEnter += (_, _) => HideCursor();
        _canvas.SizeChanged += (_, _) => { UpdateGeometry(); ScheduleViewport(); };
        _viewportTimer.Tick += (_, _) =>
        {
            _viewportTimer.Stop();
            if (!IsVisible || !_resize || !CanResizeRemote || Status != ProtocolHostStatus.Connected) return;
            var dpi = VisualTreeHelper.GetDpi(_canvas);
            var width = (int)Math.Round(_canvas.ActualWidth * dpi.DpiScaleX);
            var height = (int)Math.Round(_canvas.ActualHeight * dpi.DpiScaleY);
            if (width > 0 && height > 0) Enqueue(c => c.SetViewport(width, height, true));
        };
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        UpdateGeometry();
        ScheduleViewport();
    }

    private void ScheduleViewport()
    {
        _viewportTimer.Stop();
        if (_resize && CanResizeRemote && IsVisible && Status == ProtocolHostStatus.Connected) _viewportTimer.Start();
    }

    private void SetRemoteCursor(VncCursor? shape)
    {
        if (shape == null)
        {
            _cursorImage.Source = null;
            HideCursor();
            return;
        }
        var source = BitmapSource.Create(shape.Width, shape.Height, 96, 96, PixelFormats.Pbgra32, null,
            shape.ArgbPixels, shape.Width * 4);
        source.Freeze();
        _cursorImage.Source = source;
        _hotX = shape.HotX;
        _hotY = shape.HotY;
        UpdateCursor();
    }

    private void HideCursor()
    {
        _cursorImage.Visibility = Visibility.Collapsed;
        _canvas.Cursor = _panning ? Cursors.Hand : Cursors.Arrow;
    }

    private void UpdateCursor(Point? position = null)
    {
        if (!Writable || _panning || !_canvas.IsMouseOver || _toolbar.IsMouseOver ||
            _cursorImage.Source is not BitmapSource cursor || Frame is not { } frame || !(_screen.Width > 0))
        {
            HideCursor();
            return;
        }

        var point = position ?? Mouse.GetPosition(_canvas);
        double x = Canvas.GetLeft(_screen), y = Canvas.GetTop(_screen);
        if (!(point.X >= x && point.X < x + _screen.Width && point.Y >= y && point.Y < y + _screen.Height &&
              point.X >= 0 && point.X < _canvas.ActualWidth && point.Y >= 0 && point.Y < _canvas.ActualHeight))
        {
            HideCursor();
            return;
        }

        double scale = _screen.Width / frame.PixelWidth;
        double left = point.X - _hotX * scale, top = point.Y - _hotY * scale;
        _cursorImage.Width = cursor.PixelWidth * scale;
        _cursorImage.Height = cursor.PixelHeight * scale;
        Canvas.SetLeft(_cursorImage, left);
        Canvas.SetTop(_cursorImage, top);
        _cursorClip.Rect = new Rect(x - left, y - top, _screen.Width, _screen.Height);
        _cursorImage.Visibility = Visibility.Visible;
        _canvas.Cursor = Cursors.None;
    }
}

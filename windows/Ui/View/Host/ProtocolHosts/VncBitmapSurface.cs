// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using _1RM.Service.Vnc;

namespace _1RM.View.Host.ProtocolHosts;

// The decoder owns the back buffer only between Begin and End. Lock, unlock and
// publishing run on the Dispatcher. A reconnect always receives a new surface.
internal sealed class VncBitmapSurface(Dispatcher dispatcher, Action<WriteableBitmap> resized) : IRfbSurface
{
    private WriteableBitmap _bitmap = null!;
    private IntPtr _buffer;
    private Int32Rect _dirty;
    public int Width { get; private set; }
    public int Height { get; private set; }
    public unsafe Span<int> Pixels => _buffer == IntPtr.Zero
        ? throw new InvalidOperationException()
        : new Span<int>((void*)_buffer, checked(Width * Height));

    public void Resize(int width, int height)
    {
        RfbDecoder.CheckSize(width, height);
        dispatcher.Invoke(() =>
        {
            if (_buffer != IntPtr.Zero) throw new InvalidOperationException();
            _bitmap = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgra32, null);
            if (_bitmap.BackBufferStride != width * sizeof(int)) throw new InvalidOperationException();
            Width = width;
            Height = height;
            resized(_bitmap);
        });
    }

    public void Begin() => dispatcher.Invoke(() =>
    {
        _bitmap.Lock();
        _buffer = _bitmap.BackBuffer;
        _dirty = Int32Rect.Empty;
    });

    public void Changed(int x, int y, int w, int h)
    {
        var left = _dirty.IsEmpty ? x : Math.Min(_dirty.X, x);
        var top = _dirty.IsEmpty ? y : Math.Min(_dirty.Y, y);
        _dirty = new Int32Rect(left, top, Math.Max(x + w, _dirty.X + _dirty.Width) - left,
            Math.Max(y + h, _dirty.Y + _dirty.Height) - top);
    }

    public void End(bool publish) => dispatcher.Invoke(() =>
    {
        _buffer = IntPtr.Zero;
        try { if (publish && !_dirty.IsEmpty) _bitmap.AddDirtyRect(_dirty); }
        finally { _bitmap.Unlock(); }
    });
}

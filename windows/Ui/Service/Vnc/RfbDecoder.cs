// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using static _1RM.Service.Vnc.RfbWire;

namespace _1RM.Service.Vnc;

internal sealed record VncCursor(int Width, int Height, int HotX, int HotY, int[] ArgbPixels);

internal interface IRfbSurface
{
    int Width { get; }
    int Height { get; }
    Span<int> Pixels { get; }
    void Resize(int width, int height);
    void Begin();
    void Changed(int x, int y, int w, int h) { }
    void End(bool publish);
}

internal sealed class RfbDecoder(IRfbSurface frame) : IDisposable
{
    private readonly RfbInflate[] _streams = Enumerable.Range(0, 6).Select(_ => new RfbInflate()).ToArray();
    private readonly int[] _palette = new int[256];
    private readonly byte[] _scan = new byte[16384 * 4];
    private const int Alpha = unchecked((int)0xff000000);

    public void Dispose()
    {
        foreach (var stream in _streams) stream.Dispose();
    }

    internal static void CheckSize(int w, int h) =>
        Require(w is > 0 and <= 16384 && h is > 0 and <= 16384 && (long)w * h <= 16_777_216);

    private void CheckRect(int x, int y, int w, int h) =>
        Require(x >= 0 && y >= 0 && w > 0 && h > 0 && x <= frame.Width - w && y <= frame.Height - h);

    private static int Rgb(int r, int g, int b) => Alpha | r << 16 | g << 8 | b;
    private static int TightColor(RfbWire src) => Rgb(src.Byte(), src.Byte(), src.Byte());
    private static int Bgr(RfbWire src, bool padding = false)
    {
        int b = src.Byte(), g = src.Byte(), r = src.Byte();
        if (padding) src.Byte();
        return Rgb(r, g, b);
    }

    // Cursor coordinates are hotspot offsets, independent of the desktop bounds.
    internal VncCursor? Cursor(RfbWire src, int x, int y, int w, int h)
    {
        Require(w is >= 0 and <= 256 && h is >= 0 and <= 256);
        if (w == 0 || h == 0) return null;
        Require(x >= 0 && x < w && y >= 0 && y < h);
        var pixels = new int[w * h];
        for (int i = 0; i < pixels.Length; ++i) pixels[i] = Bgr(src, true);
        int stride = (w + 7) / 8;
        for (int row = 0; row < h; ++row)
        {
            src.Stream.ReadExactly(_scan.AsSpan(0, stride));
            for (int col = 0; col < w; ++col)
                if ((_scan[col / 8] & (0x80 >> (col % 8))) == 0) pixels[row * w + col] = 0;
        }
        return new VncCursor(w, h, x, y, pixels);
    }

    private void Fill(int x, int y, int w, int h, int color)
    {
        var pixels = frame.Pixels;
        for (int row = y; row < y + h; ++row) pixels.Slice(row * frame.Width + x, w).Fill(color);
    }

    internal void Decode(RfbWire src, int x, int y, int w, int h, int encoding)
    {
        CheckRect(x, y, w, h);
        switch (encoding)
        {
            case 0: Raw(src, x, y, w, h); break;
            case 1:
                int sx = src.U16(), sy = src.U16();
                CheckRect(sx, sy, w, h);
                var pixels = frame.Pixels;
                for (int r = 0; r < h; r++)
                {
                    var i = sy < y ? h - r - 1 : r;
                    pixels.Slice((sy + i) * frame.Width + sx, w).CopyTo(pixels.Slice((y + i) * frame.Width + x, w));
                }
                break;
            case 5: Hextile(src, x, y, w, h); break;
            case 6:
                Raw(_streams[4].Begin(src, src.I32()), x, y, w, h);
                _streams[4].Finish();
                break;
            case 16:
                Zrle(_streams[5].Begin(src, src.I32()), x, y, w, h);
                _streams[5].Finish();
                break;
            case 7:
            case -260: Tight(src, x, y, w, h); break;
            default: throw new InvalidDataException("不支持的 RFB 编码。");
        }
    }

    private void Raw(RfbWire src, int x, int y, int w, int h, bool compact = false)
    {
        var pixels = frame.Pixels;
        for (int row = y; row < y + h; ++row)
        {
            var dest = pixels.Slice(row * frame.Width + x, w);
            if (compact)
            {
                src.Stream.ReadExactly(_scan.AsSpan(0, w * 3));
                for (int i = 0, p = 0; i < w; ++i, p += 3) dest[i] = Rgb(_scan[p + 2], _scan[p + 1], _scan[p]);
            }
            else
            {
                src.Stream.ReadExactly(MemoryMarshal.AsBytes(dest));
                for (int i = 0; i < w; ++i) dest[i] |= Alpha;
            }
        }
    }

    private void Hextile(RfbWire src, int x, int y, int w, int h)
    {
        int? bg = null, fg = null;
        for (int ty = y; ty < y + h; ty += 16)
        for (int tx = x; tx < x + w; tx += 16)
        {
            int tw = Math.Min(16, x + w - tx), th = Math.Min(16, y + h - ty);
            var mask = src.Byte();
            if ((mask & 1) != 0) { Raw(src, tx, ty, tw, th); continue; }
            Require(mask < 32);
            if ((mask & 2) != 0) bg = Bgr(src, true);
            if ((mask & 4) != 0) fg = Bgr(src, true);
            Fill(tx, ty, tw, th, bg ?? throw new InvalidDataException());
            if ((mask & 8) == 0) continue;
            for (int n = src.Byte(); n > 0; --n)
            {
                int color = (mask & 16) != 0 ? Bgr(src, true) : fg ?? throw new InvalidDataException();
                int xy = src.Byte(), wh = src.Byte();
                int dx = xy >> 4, dy = xy & 15, sw = (wh >> 4) + 1, sh = (wh & 15) + 1;
                Require(dx + sw <= tw && dy + sh <= th);
                Fill(tx + dx, ty + dy, sw, sh, color);
            }
        }
    }

    private void Indexed(RfbWire src, int x, int y, int w, int h, int colors, int bits)
    {
        var pixels = frame.Pixels;
        for (int row = y; row < y + h; ++row)
        {
            int value = 0, offset = row * frame.Width + x;
            for (int i = 0; i < w; ++i)
            {
                var shift = i * bits % 8;
                if (shift == 0) value = src.Byte();
                var index = value >> (8 - shift - bits) & ((1 << bits) - 1);
                Require(index < colors);
                pixels[offset++] = _palette[index];
            }
        }
    }

    private void Zrle(RfbWire src, int x, int y, int w, int h)
    {
        var pixels = frame.Pixels;
        for (int ty = y; ty < y + h; ty += 64)
        for (int tx = x; tx < x + w; tx += 64)
        {
            int tw = Math.Min(64, x + w - tx), th = Math.Min(64, y + h - ty);
            int mode = src.Byte(), n = mode & 127;
            Require(mode is <= 16 or 128 or >= 130);
            for (int i = 0; i < n; ++i) _palette[i] = Bgr(src);
            if (mode == 0) Raw(src, tx, ty, tw, th, true);
            else if (mode == 1) Fill(tx, ty, tw, th, _palette[0]);
            else if (mode <= 16) Indexed(src, tx, ty, tw, th, n, n == 2 ? 1 : n <= 4 ? 2 : 4);
            else
            {
                int pos = 0;
                while (pos < tw * th)
                {
                    var code = n == 0 ? 128 : src.Byte();
                    Require(n == 0 || (code & 127) < n);
                    var color = n == 0 ? Bgr(src) : _palette[code & 127];
                    int length = 1, b;
                    if (code >= 128) do
                    {
                        b = src.Byte();
                        length += b;
                        Require(length <= tw * th - pos);
                    } while (b == 255);
                    for (int i = 0; i < length; ++i, ++pos)
                        pixels[(ty + pos / tw) * frame.Width + tx + pos % tw] = color;
                }
            }
        }
    }

    private static int CompactLength(RfbWire src)
    {
        int a = src.Byte();
        if (a < 128) return a;
        int b = src.Byte();
        return (a & 127) | ((b & 127) << 7) | (b >= 128 ? src.Byte() << 14 : 0);
    }

    private static int Channel(int sample, int left, int up, int corner, int shift)
    {
        int Part(int c) => c >> shift & 255;
        return (Part(sample) + Math.Clamp(Part(left) + Part(up) - Part(corner), 0, 255)) & 255;
    }

    private void Tight(RfbWire src, int x, int y, int w, int h)
    {
        int control = src.Byte(), kind = control >> 4;
        for (var i = 0; i < 4; i++) if ((control & (1 << i)) != 0) _streams[i].Reset();
        if (kind == 8) { Fill(x, y, w, h, TightColor(src)); return; }
        if (kind is 9 or 10)
        {
            DrawImage(src.Bytes(CompactLength(src), 4_194_303), kind == 10, x, y, w, h);
            return;
        }
        Require(kind <= 7);
        int filter = (kind & 4) != 0 ? src.Byte() : 0;
        Require(filter <= 2);
        int colors = filter == 1 ? src.Byte() + 1 : 0;
        for (int i = 0; i < colors; ++i) _palette[i] = TightColor(src);
        int bits = colors == 0 ? 24 : colors <= 2 ? 1 : 8;
        int bytes = h * ((w * bits + 7) / 8);
        var stream = _streams[kind & 3];
        var data = bytes < 12 ? src : stream.Begin(src, CompactLength(src));
        if (colors > 0) Indexed(data, x, y, w, h, colors, bits);
        else
        {
            var pixels = frame.Pixels;
            for (int r = 0; r < h; ++r)
            {
                data.Stream.ReadExactly(_scan.AsSpan(0, 3 * w));
                int i = (y + r) * frame.Width + x;
                for (int c = 0, p = 0; c < w; ++c, p += 3, ++i)
                {
                    int sample = Rgb(_scan[p], _scan[p + 1], _scan[p + 2]);
                    if (filter == 0) pixels[i] = sample;
                    else
                    {
                        int left = c > 0 ? pixels[i - 1] : 0, up = r > 0 ? pixels[i - frame.Width] : 0;
                        int corner = c > 0 && r > 0 ? pixels[i - frame.Width - 1] : 0;
                        pixels[i] = Rgb(Channel(sample, left, up, corner, 16), Channel(sample, left, up, corner, 8),
                            Channel(sample, left, up, corner, 0));
                    }
                }
            }
        }
        if (bytes >= 12) stream.Finish();
    }

    private unsafe void DrawImage(byte[] bytes, bool png, int x, int y, int w, int h)
    {
        using var data = new MemoryStream(bytes, false);
        const BitmapCreateOptions options = BitmapCreateOptions.IgnoreColorProfile | BitmapCreateOptions.DelayCreation;
        BitmapDecoder decoder = png ? new PngBitmapDecoder(data, options, BitmapCacheOption.None) :
            new JpegBitmapDecoder(data, options, BitmapCacheOption.None);
        var bitmap = decoder.Frames[0];
        Require(bitmap.PixelWidth == w && bitmap.PixelHeight == h);
        var bgra = new FormatConvertedBitmap(bitmap, PixelFormats.Bgra32, null, 0);
        var destination = frame.Pixels[(y * frame.Width + x)..];
        fixed (int* start = destination)
            bgra.CopyPixels(System.Windows.Int32Rect.Empty, (IntPtr)start, destination.Length * 4, frame.Width * 4);
    }
}

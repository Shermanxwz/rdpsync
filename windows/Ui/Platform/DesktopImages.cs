// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Bitmap = System.Drawing.Bitmap;
using Rectangle = System.Drawing.Rectangle;

namespace RdpSync.Platform;

internal static class DesktopImages
{
    private const int MaxBytes = 16 * 1024 * 1024;

    internal static BitmapSource ReadImgFile(string path)
    {
        using var stream = File.OpenRead(path);
        if (stream.Length is 0 or > MaxBytes) throw new InvalidDataException("Unexpected image size.");
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes.BitmapFromBytes();
    }

    public static BitmapSource BitmapFromBytes(this byte[] bytes)
    {
        if (bytes.Length is 0 or > MaxBytes) throw new InvalidDataException("Unexpected image size.");
        using var input = new MemoryStream(bytes, writable: false);
        var frame = BitmapDecoder.Create(input, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnDemand).Frames[0];
        if ((long)frame.PixelWidth * frame.PixelHeight > 16_777_216) throw new InvalidDataException("Image is too large.");
        // Materialize and detach the result before releasing the input. Standardize the crop stride to BGRA32.
        var result = new WriteableBitmap(new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0));
        result.Freeze();
        return result;
    }

    public static BitmapSource ToBitmapSource(this Bitmap bitmap)
    {
        using var stream = new MemoryStream();
        bitmap.Save(stream, System.Drawing.Imaging.ImageFormat.Png);
        return stream.ToArray().BitmapFromBytes();
    }

    public static BitmapSource Resize(this BitmapSource source, double x, double y)
    {
        if (!(x > 0 && y > 0) || (x * source.PixelWidth) * (y * source.PixelHeight) > 16_777_216)
            throw new ArgumentOutOfRangeException(nameof(x));
        var scaled = new TransformedBitmap(source, new ScaleTransform(x, y));
        scaled.Freeze();
        return scaled;
    }

    public static BitmapSource Roi(this BitmapSource source, Rectangle area)
    {
        var crop = new CroppedBitmap(source, new Int32Rect(area.X, area.Y, area.Width, area.Height));
        crop.Freeze();
        return crop;
    }

    private static byte[] Png(BitmapSource source)
    {
        using var stream = new MemoryStream();
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(source));
        encoder.Save(stream);
        return stream.ToArray();
    }

    public static string ToBase64(this BitmapSource source) => Convert.ToBase64String(Png(source));
    public static Bitmap ToBitmap(this BitmapSource source)
    {
        using var stream = new MemoryStream(Png(source), writable: false);
        using var image = new Bitmap(stream);
        return new Bitmap(image);
    }
}

internal static class ShellIcons
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Info
    {
        internal IntPtr Icon;
        internal int Index;
        internal uint Attributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] internal string Display;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] internal string Type;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SHGetFileInfo(string path, uint attributes, out Info info, uint size, uint flags);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr icon);

    public static BitmapSource GetIcon(string extension, bool isFile = false, bool isDir = false)
    {
        // Query a made-up filename by type, never a remote path.
        string suffix = extension is { Length: > 0 and <= 16 } && extension[0] == '.' &&
            extension.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 ? extension : ".file";
        var result = SHGetFileInfo(isDir ? "Folder" : "Document" + suffix, isDir ? 0x10u : 0x80u,
            out var info, (uint)Marshal.SizeOf<Info>(), 0x100 | 0x10 | 1);
        bool owned = result != IntPtr.Zero && info.Icon != IntPtr.Zero;
        try
        {
            var icon = owned ? info.Icon : System.Drawing.SystemIcons.Application.Handle;
            var bitmap = Imaging.CreateBitmapSourceFromHIcon(icon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            bitmap.Freeze();
            return bitmap;
        }
        finally { if (owned) DestroyIcon(info.Icon); }
    }
}

// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Threading;

namespace _1RM.Service.Scrcpy.Protocol;

/// <summary>
/// Big-endian control message serializer for <c>scrcpy-server v5.1</c> with the RdpSync video tuning extension.
/// Exposes static <c>Encode*</c> builders and <see cref="WriteRawBatch"/> for single-thread coalescing dispatch.
/// </summary>
public sealed class ScrcpyControlWriter
{
    public const byte TypeInjectKeycode = 0;
    public const byte TypeInjectText = 1;
    public const byte TypeInjectTouchEvent = 2;
    public const byte TypeInjectScrollEvent = 3;
    public const byte TypeBackOrScreenOn = 4;
    public const byte TypeExpandNotificationPanel = 5;
    public const byte TypeExpandSettingsPanel = 6;
    public const byte TypeCollapsePanels = 7;
    public const byte TypeGetClipboard = 8;
    public const byte TypeSetClipboard = 9;
    public const byte TypeSetDisplayPower = 10;
    public const byte TypeRotateDevice = 11;
    public const byte TypeUhidCreate = 12;
    public const byte TypeUhidInput = 13;
    public const byte TypeUhidDestroy = 14;
    public const byte TypeStartApp = 16;
    public const byte TypeResetVideo = 17;
    public const byte TypeCameraSetTorch = 18;
    public const byte TypeCameraZoomIn = 19;
    public const byte TypeCameraZoomOut = 20;
    public const byte TypeResizeDisplay = 21;
    public const byte TypeScanFile = 22;
    public const byte TypeVideoTune = 0x70;

    public const int CopyKeyNone = 0;
    public const int CopyKeyCopy = 1;
    public const int CopyKeyCut = 2;

    public const int MaxInjectTextBytes = 300;
    public const int MaxClipboardBytes = 256 * 1024 - 14;
    public const float ScrollUnitsScale = 16f;

    private readonly Stream _output;
    private readonly object _writeLock = new();
    private long _clipboardSeq;

    public ScrcpyControlWriter(Stream output)
    {
        _output = output ?? throw new ArgumentNullException(nameof(output));
    }

    public long NextClipboardSequence() => Interlocked.Increment(ref _clipboardSeq);

    public void WriteRawBatch(byte[] buffer, int offset, int count)
    {
        if (buffer is null) throw new ArgumentNullException(nameof(buffer));
        if (count <= 0) return;
        lock (_writeLock)
        {
            _output.Write(buffer, offset, count);
            _output.Flush();
        }
    }

    public void InjectKeycode(int action, int keycode, int repeat = 0, int metastate = 0) =>
        Send(EncodeInjectKeycode(action, keycode, repeat, metastate));

    public void InjectText(string text) => Send(EncodeInjectText(text));

    /// <summary>
    /// Routes pure printable ASCII to <c>INJECT_TEXT</c> and any Unicode/Chinese/Emoji string
    /// to <c>SET_CLIPBOARD(paste = true)</c>. Returns <c>true</c> if routed via clipboard paste.
    /// </summary>
    public bool InjectTextOrUnicode(string text, long? sequence = null)
    {
        if (CanInjectText(text))
        {
            InjectText(text);
            return false;
        }
        var seq = sequence ?? NextClipboardSequence();
        SetClipboard(seq, text, paste: true);
        return true;
    }

    public void InjectTouchEvent(
        int action,
        long pointerId,
        int x,
        int y,
        int screenWidth,
        int screenHeight,
        float pressure = 1.0f,
        int actionButton = 0,
        int buttons = 0) =>
        Send(EncodeInjectTouchEvent(action, pointerId, x, y, screenWidth, screenHeight, pressure, actionButton, buttons));

    /// <summary>
    /// Encodes scroll deltas in natural <c>[-16f, 16f]</c> units scaled by <c>/ 16f</c> into signed 16-bit fixed point.
    /// </summary>
    public void InjectScrollEvent(
        int x,
        int y,
        int screenWidth,
        int screenHeight,
        float hScroll,
        float vScroll,
        int buttons = 0) =>
        Send(EncodeInjectScrollEvent(x, y, screenWidth, screenHeight, hScroll, vScroll, buttons));

    public void BackOrScreenOn(int action) => Send(EncodeBackOrScreenOn(action));
    public void ExpandNotificationPanel() => Send(EncodeExpandNotificationPanel());
    public void ExpandSettingsPanel() => Send(EncodeExpandSettingsPanel());
    public void CollapsePanels() => Send(EncodeCollapsePanels());
    public void GetClipboard(int copyKey = CopyKeyNone) => Send(EncodeGetClipboard(copyKey));
    public void SetClipboard(long sequence, string text, bool paste = false) => Send(EncodeSetClipboard(sequence, text, paste));
    public void SetDisplayPower(bool on) => Send(EncodeSetDisplayPower(on));
    public void RotateDevice() => Send(EncodeRotateDevice());
    public void UhidCreate(int id, int vendorId, int productId, string name, byte[] reportDesc) => Send(EncodeUhidCreate(id, vendorId, productId, name, reportDesc));
    public void UhidInput(int id, byte[] data) => Send(EncodeUhidInput(id, data));
    public void UhidDestroy(int id) => Send(EncodeUhidDestroy(id));
    public void StartApp(string name) => Send(EncodeStartApp(name));
    public void ResetVideo() => Send(EncodeResetVideo());
    public void CameraSetTorch(bool enabled) => Send(EncodeCameraSetTorch(enabled));
    public void CameraZoomIn() => Send(EncodeCameraZoomIn());
    public void CameraZoomOut() => Send(EncodeCameraZoomOut());

    /// <summary>
    /// <c>scrcpy-server v5.1</c> <c>TYPE_RESIZE_DISPLAY</c>: strictly 5 bytes (<c>1B type + 2B uint16 width + 2B uint16 height</c>).
    /// </summary>
    public void ResizeDisplay(int width, int height) => Send(EncodeResizeDisplay(width, height));

    public void ScanFile(string path) => Send(EncodeScanFile(path));

    // --- Pure static encoders for non-blocking coalescing dispatch ---

    public static byte[] EncodeInjectKeycode(int action, int keycode, int repeat = 0, int metastate = 0)
    {
        var buf = new byte[14];
        buf[0] = TypeInjectKeycode;
        buf[1] = unchecked((byte)action);
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(2, 4), keycode);
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(6, 4), repeat);
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(10, 4), metastate);
        return buf;
    }

    public static byte[] EncodeInjectText(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        if (bytes.Length > MaxInjectTextBytes)
            throw new ArgumentException($"Text too long for INJECT_TEXT: {bytes.Length} bytes.", nameof(text));
        var buf = new byte[5 + bytes.Length];
        buf[0] = TypeInjectText;
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(1, 4), bytes.Length);
        Buffer.BlockCopy(bytes, 0, buf, 5, bytes.Length);
        return buf;
    }

    public static byte[] EncodeInjectTouchEvent(
        int action,
        long pointerId,
        int x,
        int y,
        int screenWidth,
        int screenHeight,
        float pressure = 1.0f,
        int actionButton = 0,
        int buttons = 0)
    {
        var clampedPressure = Math.Clamp(pressure, 0f, 1f);
        var u16Pressure = (ushort)Math.Clamp((int)MathF.Round(clampedPressure * 65535f), 0, 65535);
        var buf = new byte[32];
        buf[0] = TypeInjectTouchEvent;
        buf[1] = unchecked((byte)action);
        BinaryPrimitives.WriteInt64BigEndian(buf.AsSpan(2, 8), pointerId);
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(10, 4), x);
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(14, 4), y);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(18, 2), unchecked((ushort)screenWidth));
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(20, 2), unchecked((ushort)screenHeight));
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(22, 2), u16Pressure);
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(24, 4), actionButton);
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(28, 4), buttons);
        return buf;
    }

    public static byte[] EncodeInjectScrollEvent(
        int x,
        int y,
        int screenWidth,
        int screenHeight,
        float hScroll,
        float vScroll,
        int buttons = 0)
    {
        var hFixed = FloatToSignedFixed16(Math.Clamp(hScroll / ScrollUnitsScale, -1f, 1f));
        var vFixed = FloatToSignedFixed16(Math.Clamp(vScroll / ScrollUnitsScale, -1f, 1f));
        var buf = new byte[21];
        buf[0] = TypeInjectScrollEvent;
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(1, 4), x);
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(5, 4), y);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(9, 2), unchecked((ushort)screenWidth));
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(11, 2), unchecked((ushort)screenHeight));
        BinaryPrimitives.WriteInt16BigEndian(buf.AsSpan(13, 2), hFixed);
        BinaryPrimitives.WriteInt16BigEndian(buf.AsSpan(15, 2), vFixed);
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(17, 4), buttons);
        return buf;
    }

    public static byte[] EncodeBackOrScreenOn(int action) => new[] { TypeBackOrScreenOn, unchecked((byte)action) };
    public static byte[] EncodeExpandNotificationPanel() => new[] { TypeExpandNotificationPanel };
    public static byte[] EncodeExpandSettingsPanel() => new[] { TypeExpandSettingsPanel };
    public static byte[] EncodeCollapsePanels() => new[] { TypeCollapsePanels };
    public static byte[] EncodeGetClipboard(int copyKey = CopyKeyNone) => new[] { TypeGetClipboard, unchecked((byte)copyKey) };

    public static byte[] EncodeSetClipboard(long sequence, string text, bool paste = false)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        if (bytes.Length > MaxClipboardBytes)
            throw new ArgumentException($"Clipboard payload too large: {bytes.Length} bytes.", nameof(text));
        var buf = new byte[14 + bytes.Length];
        buf[0] = TypeSetClipboard;
        BinaryPrimitives.WriteInt64BigEndian(buf.AsSpan(1, 8), sequence);
        buf[9] = paste ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(10, 4), bytes.Length);
        Buffer.BlockCopy(bytes, 0, buf, 14, bytes.Length);
        return buf;
    }

    public static byte[] EncodeSetDisplayPower(bool on) => new[] { TypeSetDisplayPower, on ? (byte)1 : (byte)0 };
    public static byte[] EncodeRotateDevice() => new[] { TypeRotateDevice };

    public static byte[] EncodeUhidCreate(int id, int vendorId, int productId, string name, byte[] reportDesc)
    {
        var nameBytes = Encoding.UTF8.GetBytes(name);
        if (nameBytes.Length > 127) throw new ArgumentException("UHID name exceeds 127 bytes.", nameof(name));
        if (reportDesc.Length > 4096) throw new ArgumentException("UHID report descriptor too large.", nameof(reportDesc));

        var buf = new byte[1 + 2 + 2 + 2 + 1 + nameBytes.Length + 2 + reportDesc.Length];
        var offset = 0;
        buf[offset++] = TypeUhidCreate;
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(offset, 2), unchecked((ushort)id)); offset += 2;
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(offset, 2), unchecked((ushort)vendorId)); offset += 2;
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(offset, 2), unchecked((ushort)productId)); offset += 2;
        buf[offset++] = (byte)nameBytes.Length;
        Buffer.BlockCopy(nameBytes, 0, buf, offset, nameBytes.Length); offset += nameBytes.Length;
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(offset, 2), unchecked((ushort)reportDesc.Length)); offset += 2;
        Buffer.BlockCopy(reportDesc, 0, buf, offset, reportDesc.Length);
        return buf;
    }

    public static byte[] EncodeUhidInput(int id, byte[] data)
    {
        if (data.Length > 4096) throw new ArgumentException("UHID input payload too large.", nameof(data));
        var buf = new byte[5 + data.Length];
        buf[0] = TypeUhidInput;
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(1, 2), unchecked((ushort)id));
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(3, 2), unchecked((ushort)data.Length));
        Buffer.BlockCopy(data, 0, buf, 5, data.Length);
        return buf;
    }

    public static byte[] EncodeUhidDestroy(int id)
    {
        var buf = new byte[3];
        buf[0] = TypeUhidDestroy;
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(1, 2), unchecked((ushort)id));
        return buf;
    }

    public static byte[] EncodeStartApp(string name)
    {
        var bytes = Encoding.UTF8.GetBytes(name);
        if (bytes.Length > 255) throw new ArgumentException($"App name too long: {bytes.Length} bytes.", nameof(name));
        var buf = new byte[2 + bytes.Length];
        buf[0] = TypeStartApp;
        buf[1] = (byte)bytes.Length;
        Buffer.BlockCopy(bytes, 0, buf, 2, bytes.Length);
        return buf;
    }

    public static byte[] EncodeResetVideo() => new[] { TypeResetVideo };
    public static byte[] EncodeCameraSetTorch(bool enabled) => new[] { TypeCameraSetTorch, enabled ? (byte)1 : (byte)0 };
    public static byte[] EncodeCameraZoomIn() => new[] { TypeCameraZoomIn };
    public static byte[] EncodeCameraZoomOut() => new[] { TypeCameraZoomOut };

    public static byte[] EncodeKeyboardPolicy(bool local) => new[] { (byte)(local ? 0x71 : 0x72) };

    // RdpSync 5.1-r2. Zero size and fps leave the running encoder in place.
    public static byte[] EncodeVideoTune(int bitRate, int maxSize = 0, int maxFps = 0)
    {
        if (bitRate is < 100_000 or > 50_000_000) throw new ArgumentOutOfRangeException(nameof(bitRate));
        if ((maxSize != 0 || maxFps != 0) && (maxSize is < 256 or > 4096 || maxFps is < 5 or > 120))
            throw new ArgumentException("Invalid video limits.");
        var packet = new byte[8];
        packet[0] = TypeVideoTune;
        BinaryPrimitives.WriteInt32BigEndian(packet.AsSpan(1), bitRate);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(5), (ushort)maxSize);
        packet[7] = (byte)maxFps;
        return packet;
    }

    public static byte[] EncodeResizeDisplay(int width, int height)
    {
        if (width is < 1 or > 65535 || height is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(width), "Display resize requires 1..65535 dimensions.");
        var buf = new byte[5];
        buf[0] = TypeResizeDisplay;
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(1, 2), (ushort)width);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(3, 2), (ushort)height);
        return buf;
    }

    public static byte[] EncodeScanFile(string path)
    {
        var bytes = Encoding.UTF8.GetBytes(path);
        if (bytes.Length > 4096) throw new ArgumentException("Scan file path too long.", nameof(path));
        var buf = new byte[5 + bytes.Length];
        buf[0] = TypeScanFile;
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(1, 4), bytes.Length);
        Buffer.BlockCopy(bytes, 0, buf, 5, bytes.Length);
        return buf;
    }

    private void Send(byte[] bytes) => WriteRawBatch(bytes, 0, bytes.Length);

    public static bool CanInjectText(string text) =>
        text.Length <= MaxInjectTextBytes && IsPurePrintableAscii(text);

    public static bool FitsClipboard(string text) =>
        text.Length <= MaxClipboardBytes && Encoding.UTF8.GetByteCount(text) <= MaxClipboardBytes;

    public static bool IsPurePrintableAscii(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        foreach (var ch in text)
        {
            if (ch < 0x20 || ch > 0x7E) return false;
        }
        return true;
    }

    internal static short FloatToSignedFixed16(float value)
    {
        var clamped = Math.Clamp(value, -1f, 1f);
        var scaled = (int)MathF.Round(clamped * 32768f);
        return (short)Math.Clamp(scaled, short.MinValue, short.MaxValue);
    }
}

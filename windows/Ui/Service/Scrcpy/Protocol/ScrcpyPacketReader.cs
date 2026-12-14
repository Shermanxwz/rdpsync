// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Threading;
using _1RM.Service.Scrcpy.Adb;

namespace _1RM.Service.Scrcpy.Protocol;

public static class ScrcpyCodecIds
{
    // Video
    public const int H264 = 0x68323634; // "h264"
    public const int H265 = 0x68323635; // "h265"
    public const int Av1 = 0x00617631;  // "\0av1"

    // Audio
    public const int Opus = 0x6f707573; // "opus"
    public const int Aac = 0x00616163;  // "\0aac"
    public const int Flac = 0x666c6163; // "flac"
    public const int Raw = 0x00726177;  // "\0raw"

    // Special status codes
    public const int Disabled = 0;
    public const int Error = 1;

    public static string NameOf(int codecId) => codecId switch
    {
        H264 => "h264",
        H265 => "h265",
        Av1 => "av1",
        Opus => "opus",
        Aac => "aac",
        Flac => "flac",
        Raw => "raw",
        Disabled => "disabled",
        Error => "error",
        _ => $"0x{(uint)codecId:x8}",
    };
}

public abstract record ScrcpyPacket
{
    /// <summary>
    /// <c>scrcpy-server v5.1</c> Session Change Header (12 bytes total, NO trailing payload):
    /// <c>int32 flags</c> (bit 31 = PACKET_FLAG_SESSION; bit 0 = isClientResize) + <c>int32 width</c> + <c>int32 height</c>.
    /// </summary>
    public sealed record Session(int Flags, bool IsClientResize, int Width, int Height) : ScrcpyPacket;

    public sealed record Config(byte[] Data) : ScrcpyPacket;

    public sealed record Frame(long PtsUs, bool IsKeyFrame, byte[] Data) : ScrcpyPacket;
}

/// <summary>
/// Parses <c>scrcpy-server v5.1</c> 12-byte big-endian session/config/frame headers and payloads.
/// </summary>
public sealed class ScrcpyPacketReader
{
    public const ulong PacketFlagSession = 1UL << 63;
    public const ulong PacketFlagConfig = 1UL << 62;
    public const ulong PacketFlagKeyFrame = 1UL << 61;
    public const ulong FlagsMask = 7UL << 61;
    public const int SessionFlagClientResize = 1;
    public const int MaxPacketBytes = 16 * 1024 * 1024;

    private readonly Stream _input;
    private readonly byte[] _headerBuf = new byte[12];

    public ScrcpyPacketReader(Stream input)
    {
        _input = input ?? throw new ArgumentNullException(nameof(input));
    }

    public ScrcpyPacket? ReadNext()
    {
        if (!ReadFullyOrEof(_headerBuf))
            return null;

        var ptsAndFlags = BinaryPrimitives.ReadUInt64BigEndian(_headerBuf.AsSpan(0, 8));
        var sizeOrHeight = BinaryPrimitives.ReadInt32BigEndian(_headerBuf.AsSpan(8, 4));

        if ((ptsAndFlags & PacketFlagSession) != 0UL)
        {
            // v5.1: NO payload! Reinterpret the 12 header bytes as (int32 flags, int32 width, int32 height).
            var flags = BinaryPrimitives.ReadInt32BigEndian(_headerBuf.AsSpan(0, 4));
            var width = BinaryPrimitives.ReadInt32BigEndian(_headerBuf.AsSpan(4, 4));
            var height = sizeOrHeight;
            var isClientResize = (flags & SessionFlagClientResize) != 0;
            return new ScrcpyPacket.Session(flags, isClientResize, width, height);
        }

        if (sizeOrHeight < 0 || sizeOrHeight > MaxPacketBytes)
            throw new IOException($"Invalid scrcpy packet size: {sizeOrHeight}");

        var payload = new byte[sizeOrHeight];
        ReadFullyExact(payload);

        if ((ptsAndFlags & PacketFlagConfig) != 0UL)
            return new ScrcpyPacket.Config(payload);

        var isKeyFrame = (ptsAndFlags & PacketFlagKeyFrame) != 0UL;
        var ptsUs = (long)(ptsAndFlags & ~FlagsMask);
        return new ScrcpyPacket.Frame(ptsUs, isKeyFrame, payload);
    }

    private bool ReadFullyOrEof(byte[] buf)
    {
        var pos = 0;
        while (pos < buf.Length)
        {
            var n = _input.Read(buf, pos, buf.Length - pos);
            if (n <= 0)
            {
                if (pos == 0) return false;
                throw new EndOfStreamException($"Truncated scrcpy packet header ({pos}/{buf.Length} bytes).");
            }
            pos += n;
        }
        return true;
    }

    private void ReadFullyExact(byte[] buf)
    {
        var pos = 0;
        while (pos < buf.Length)
        {
            var n = _input.Read(buf, pos, buf.Length - pos);
            if (n <= 0)
                throw new EndOfStreamException($"Truncated scrcpy packet payload ({pos}/{buf.Length} bytes).");
            pos += n;
        }
    }
}

/// <summary>
/// Active <c>scrcpy-server v5.1</c> wire session managing the server shell process and
/// Video / Audio / Control <c>localabstract:scrcpy_&lt;scid&gt;</c> sockets.
/// </summary>
public sealed class ScrcpyProtocolSession : IDisposable
{
    public const int DeviceNameBytes = 64;

    private readonly AdbStream _serverShellStream;
    public string Scid { get; }
    public string DeviceName { get; }
    public int VideoCodecId { get; }
    public int AudioCodecId { get; }
    public bool AudioDegraded { get; }

    public AdbStream VideoStream { get; }
    public AdbStream? AudioStream { get; }
    public AdbStream? ControlStream { get; }

    public ScrcpyPacketReader VideoReader { get; }
    public ScrcpyPacketReader? AudioReader { get; }
    public ScrcpyControlWriter? ControlWriter { get; }
    public ScrcpyDeviceMessageReader? DeviceMessageReader { get; }

    private ScrcpyProtocolSession(
        string scid,
        string deviceName,
        int videoCodecId,
        int audioCodecId,
        bool audioDegraded,
        AdbStream serverShellStream,
        AdbStream videoStream,
        AdbStream? audioStream,
        AdbStream? controlStream)
    {
        Scid = scid;
        DeviceName = deviceName;
        VideoCodecId = videoCodecId;
        AudioCodecId = audioCodecId;
        AudioDegraded = audioDegraded;
        _serverShellStream = serverShellStream;
        VideoStream = videoStream;
        AudioStream = audioStream;
        ControlStream = controlStream;

        VideoReader = new ScrcpyPacketReader(videoStream.InputStream);
        AudioReader = audioStream is null ? null : new ScrcpyPacketReader(audioStream.InputStream);
        ControlWriter = controlStream is null ? null : new ScrcpyControlWriter(controlStream.OutputStream);
        DeviceMessageReader = controlStream is null ? null : new ScrcpyDeviceMessageReader(controlStream.InputStream);
    }

    public static ScrcpyProtocolSession Start(
        AdbClient adbClient,
        ScrcpyProfile profile,
        string? scid = null,
        bool controlEnabled = true,
        int connectTimeoutMs = 4_000,
        string serverPath = ScrcpyServerOptions.RemoteServerPath)
    {
        var effectiveScid = scid ?? ScrcpyServerOptions.GenerateScid();
        var launchCmd = ScrcpyServerOptions.BuildLaunchCommand(profile, effectiveScid, controlEnabled, serverPath);
        var shellStream = adbClient.OpenShell(launchCmd);

        AdbStream? videoStream = null;
        AdbStream? audioStream = null;
        AdbStream? controlStream = null;
        try
        {
            var socketName = $"scrcpy_{effectiveScid}";

            // 1. Connect Video socket and consume the 1-byte tunnel_forward dummy byte
            videoStream = ConnectWithBackoff(adbClient, socketName, connectTimeoutMs);
            var dummy = videoStream.InputStream.ReadByte();
            if (dummy != 0)
                throw new IOException($"Expected scrcpy dummy byte 0x00, got {dummy}.");

            // 2. Connect Audio socket (if enabled) before reading device/codec metadata
            if (profile.AudioEnabled)
            {
                audioStream = ConnectWithBackoff(adbClient, socketName, connectTimeoutMs);
            }

            // 3. Connect Control socket (if enabled) in both DISPLAY and CAMERA modes
            if (controlEnabled)
            {
                controlStream = ConnectWithBackoff(adbClient, socketName, connectTimeoutMs);
            }

            // 4. Read 64-byte device name + 4-byte Video codec header on the first socket
            var nameBytes = new byte[DeviceNameBytes];
            videoStream.ReadFully(nameBytes);
            var deviceName = DecodeNullPaddedUtf8(nameBytes);
            var videoCodecId = ReadInt32BE(videoStream.InputStream);
            if (videoCodecId == ScrcpyCodecIds.Disabled || videoCodecId == ScrcpyCodecIds.Error)
                throw new IOException($"scrcpy video stream failed to initialize (codecId={videoCodecId}).");

            // 5. Read 4-byte Audio codec header; codecId == 0 degrades cleanly to video-only!
            var audioCodecId = ScrcpyCodecIds.Disabled;
            var audioDegraded = false;
            if (audioStream is not null)
            {
                audioCodecId = ReadInt32BE(audioStream.InputStream);
                if (audioCodecId == ScrcpyCodecIds.Disabled)
                {
                    audioDegraded = true;
                    try { audioStream.Dispose(); } catch { }
                    audioStream = null;
                }
                else if (audioCodecId == ScrcpyCodecIds.Error)
                {
                    try { audioStream.Dispose(); } catch { }
                    audioStream = null;
                    throw new IOException("scrcpy audio encoder reported fatal error (codecId=1).");
                }
            }

            return new ScrcpyProtocolSession(
                effectiveScid,
                deviceName,
                videoCodecId,
                audioCodecId,
                audioDegraded,
                shellStream,
                videoStream,
                audioStream,
                controlStream);
        }
        catch
        {
            try { controlStream?.Dispose(); } catch { }
            try { audioStream?.Dispose(); } catch { }
            try { videoStream?.Dispose(); } catch { }
            try { shellStream.Dispose(); } catch { }
            throw;
        }
    }

    private static AdbStream ConnectWithBackoff(AdbClient adbClient, string socketName, int timeoutMs)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        var delayMs = 50;
        Exception? lastError = null;
        while (true)
        {
            try
            {
                return adbClient.OpenLocalAbstract(socketName);
            }
            catch (Exception ex)
            {
                lastError = ex;
                if (Environment.TickCount64 >= deadline)
                    throw new IOException($"Timed out connecting to localabstract:{socketName}.", lastError);
                Thread.Sleep(delayMs);
                delayMs = Math.Min(delayMs + 50, 200);
            }
        }
    }

    private static int ReadInt32BE(Stream input)
    {
        var buf = new byte[4];
        var pos = 0;
        while (pos < 4)
        {
            var n = input.Read(buf, pos, 4 - pos);
            if (n <= 0) throw new EndOfStreamException("Stream closed reading 4-byte codec header.");
            pos += n;
        }
        return BinaryPrimitives.ReadInt32BigEndian(buf);
    }

    private static string DecodeNullPaddedUtf8(byte[] bytes)
    {
        var end = Array.IndexOf(bytes, (byte)0);
        if (end < 0) end = bytes.Length;
        return Encoding.UTF8.GetString(bytes, 0, end);
    }

    public void Dispose()
    {
        try { ControlStream?.Dispose(); } catch { }
        try { AudioStream?.Dispose(); } catch { }
        try { VideoStream.Dispose(); } catch { }
        try { _serverShellStream.Dispose(); } catch { }
    }
}

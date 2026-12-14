// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Buffers.Binary;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using _1RM.Service.Scrcpy.Adb;

namespace _1RM.Service.Scrcpy.Protocol;

public static class ScrcpyCodecIds
{
    public const int H264 = 0x68323634; // "h264"
    public const int H265 = 0x68323635; // "h265"
    public const int Av1 = 0x00617631;  // "\0av1"
    public const int Opus = 0x6f707573; // "opus"
    public const int Aac = 0x00616163;  // "\0aac"
    public const int Raw = 0x00726177;  // "\0raw"
    public const int Disabled = 0;
    public const int Error = 1;

    public static string NameOf(int codecId) => codecId switch
    {
        H264 => "H.264",
        H265 => "H.265",
        Av1 => "AV1",
        Opus => "Opus",
        Aac => "AAC",
        Raw => "RAW",
        Disabled => "Disabled",
        Error => "Error",
        _ => $"0x{(uint)codecId:X8}",
    };
}

public abstract record ScrcpyPacket
{
    /// <summary>
    /// <c>scrcpy-server v5.1</c> session packet: 12B header (<c>pts=-1, size=0xFFFFFFFF</c>)
    /// followed by 12B metadata (<c>4B codecId + 4B width + 4B height</c>). No payload follows.
    /// </summary>
    public sealed record Session(int CodecId, int Width, int Height) : ScrcpyPacket;

    public sealed record Config(byte[] Data) : ScrcpyPacket;

    public sealed record Frame(long PtsUs, bool IsKeyFrame, byte[] Data) : ScrcpyPacket;
}

/// <summary>
/// Byte-exact reader for <c>scrcpy-server v5.1</c> video/audio elementary packet streams.
/// </summary>
public sealed class ScrcpyPacketReader
{
    public const long ConfigFlag = unchecked((long)(1UL << 63));
    public const long KeyFrameFlag = 1L << 62;
    public const long PtsMask = ~(ConfigFlag | KeyFrameFlag);
    public const int SessionSizeSentinel = -1; // 0xFFFFFFFF
    public const int MaxPacketBytes = 32 * 1024 * 1024;

    private readonly Stream _input;
    private readonly byte[] _headerBuf = new byte[12];
    private readonly byte[] _sessionBuf = new byte[12];

    public ScrcpyPacketReader(Stream input)
    {
        _input = input ?? throw new ArgumentNullException(nameof(input));
    }

    public ScrcpyPacket? ReadNext()
    {
        if (!TryReadExact(_headerBuf, 0, 12))
            return null;

        var ptsAndFlags = BinaryPrimitives.ReadInt64BigEndian(_headerBuf.AsSpan(0, 8));
        var packetSize = BinaryPrimitives.ReadInt32BigEndian(_headerBuf.AsSpan(8, 4));

        // scrcpy v5.1 Session Packet: pts == -1 && packetSize == 0xFFFFFFFF -> 12B (codecId, width, height), NO payload!
        if (ptsAndFlags == -1L && packetSize == SessionSizeSentinel)
        {
            ReadExactOrThrow(_sessionBuf, 0, 12);
            var codecId = BinaryPrimitives.ReadInt32BigEndian(_sessionBuf.AsSpan(0, 4));
            var width = BinaryPrimitives.ReadInt32BigEndian(_sessionBuf.AsSpan(4, 4));
            var height = BinaryPrimitives.ReadInt32BigEndian(_sessionBuf.AsSpan(8, 4));
            return new ScrcpyPacket.Session(codecId, width, height);
        }

        if (packetSize < 0 || packetSize > MaxPacketBytes)
            throw new IOException($"Invalid scrcpy packet size: {packetSize}.");

        var payload = packetSize == 0 ? Array.Empty<byte>() : new byte[packetSize];
        if (packetSize > 0)
            ReadExactOrThrow(payload, 0, packetSize);

        var isConfig = (ptsAndFlags & ConfigFlag) != 0;
        if (isConfig)
            return new ScrcpyPacket.Config(payload);

        var isKeyFrame = (ptsAndFlags & KeyFrameFlag) != 0;
        var ptsUs = ptsAndFlags & PtsMask;
        return new ScrcpyPacket.Frame(ptsUs, isKeyFrame, payload);
    }

    private bool TryReadExact(byte[] buffer, int offset, int count)
    {
        var readTotal = 0;
        while (readTotal < count)
        {
            var n = _input.Read(buffer, offset + readTotal, count - readTotal);
            if (n <= 0)
            {
                if (readTotal == 0) return false;
                throw new EndOfStreamException($"Scrcpy stream truncated after {readTotal}/{count} bytes.");
            }
            readTotal += n;
        }
        return true;
    }

    private void ReadExactOrThrow(byte[] buffer, int offset, int count)
    {
        var readTotal = 0;
        while (readTotal < count)
        {
            var n = _input.Read(buffer, offset + readTotal, count - readTotal);
            if (n <= 0)
                throw new EndOfStreamException($"Scrcpy stream closed after {readTotal}/{count} bytes.");
            readTotal += n;
        }
    }
}

/// <summary>
/// Manages an active <c>scrcpy-server v5.1</c> protocol session over ADB (direct TCP/SSH <see cref="AdbClient"/>
/// or USB <see cref="AdbHostBridgeClient"/> smart-socket):
/// launches <c>app_process</c>, connects Video/Audio/Control <c>localabstract:scrcpy_&lt;scid&gt;</c>
/// sockets with exponential backoff, consumes the <c>tunnel_forward</c> dummy byte, reads the
/// 64-byte device name and 4-byte codec headers, and gracefully degrades audio when <c>audioCodecId == 0</c>.
/// </summary>
public sealed class ScrcpyProtocolSession : IDisposable
{
    public const int DeviceNameBytes = 64;

    private readonly IDisposable _serverShellResource;
    private readonly IDisposable _videoResource;
    private readonly IDisposable? _audioResource;
    private readonly IDisposable? _controlResource;

    public string Scid { get; }
    public string DeviceName { get; }
    public int VideoCodecId { get; }
    public int AudioCodecId { get; }
    public bool AudioDegraded { get; }

    public bool HasAudio => AudioReader is not null;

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
        IDisposable serverShellResource,
        IDisposable videoResource,
        Stream videoInput,
        IDisposable? audioResource,
        Stream? audioInput,
        IDisposable? controlResource,
        Stream? controlInput,
        Stream? controlOutput)
    {
        Scid = scid;
        DeviceName = deviceName;
        VideoCodecId = videoCodecId;
        AudioCodecId = audioCodecId;
        AudioDegraded = audioDegraded;
        _serverShellResource = serverShellResource;
        _videoResource = videoResource;
        _audioResource = audioResource;
        _controlResource = controlResource;

        VideoReader = new ScrcpyPacketReader(videoInput);
        AudioReader = audioInput is null ? null : new ScrcpyPacketReader(audioInput);
        ControlWriter = controlOutput is null ? null : new ScrcpyControlWriter(controlOutput);
        DeviceMessageReader = controlInput is null ? null : new ScrcpyDeviceMessageReader(controlInput);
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
            videoStream = ConnectWithBackoff(() => adbClient.OpenLocalAbstract(socketName), socketName, connectTimeoutMs);
            var dummy = videoStream.InputStream.ReadByte();
            if (dummy != 0)
                throw new IOException($"Expected scrcpy dummy byte 0x00, got {dummy}.");

            // 2. Connect Audio socket (if enabled) before reading device/codec metadata
            if (profile.AudioEnabled)
            {
                audioStream = ConnectWithBackoff(() => adbClient.OpenLocalAbstract(socketName), socketName, connectTimeoutMs);
            }

            // 3. Connect Control socket (if enabled) in both DISPLAY and CAMERA modes
            if (controlEnabled)
            {
                controlStream = ConnectWithBackoff(() => adbClient.OpenLocalAbstract(socketName), socketName, connectTimeoutMs);
            }

            // 4. Read 64-byte device name + 4-byte Video codec header on the first socket
            var nameBytes = new byte[DeviceNameBytes];
            ReadExact(videoStream.InputStream, nameBytes);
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
                videoStream.InputStream,
                audioStream,
                audioStream?.InputStream,
                controlStream,
                controlStream?.InputStream,
                controlStream?.OutputStream);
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

    /// <summary>
    /// Starts a <c>scrcpy-server v5.1</c> session over the local ADB host daemon smart-socket
    /// (<c>127.0.0.1:5037</c>, <c>host:transport:&lt;serial&gt;</c>) for USB-connected Android devices.
    /// </summary>
    public static ScrcpyProtocolSession StartUsb(
        AdbHostBridgeClient bridge,
        string serial,
        ScrcpyProfile profile,
        string? scid = null,
        bool controlEnabled = true,
        int connectTimeoutMs = 4_000,
        string serverPath = ScrcpyServerOptions.RemoteServerPath,
        CancellationToken ct = default)
    {
        if (bridge is null) throw new ArgumentNullException(nameof(bridge));
        if (string.IsNullOrWhiteSpace(serial)) throw new ArgumentException("USB serial is required.", nameof(serial));

        var effectiveScid = scid ?? ScrcpyServerOptions.GenerateScid();
        var launchCmd = ScrcpyServerOptions.BuildLaunchCommand(profile, effectiveScid, controlEnabled, serverPath);
        var shellTcp = bridge.OpenServerServiceAsync(serial, $"shell:{launchCmd}", ct).GetAwaiter().GetResult();

        TcpClient? videoTcp = null;
        TcpClient? audioTcp = null;
        TcpClient? controlTcp = null;
        try
        {
            var socketName = $"scrcpy_{effectiveScid}";
            var service = $"localabstract:{socketName}";

            videoTcp = ConnectWithBackoff(() => bridge.OpenServerServiceAsync(serial, service, ct).GetAwaiter().GetResult(), socketName, connectTimeoutMs);
            var videoStream = videoTcp.GetStream();
            var dummy = videoStream.ReadByte();
            if (dummy != 0)
                throw new IOException($"Expected scrcpy dummy byte 0x00, got {dummy}.");

            NetworkStream? audioStream = null;
            if (profile.AudioEnabled)
            {
                audioTcp = ConnectWithBackoff(() => bridge.OpenServerServiceAsync(serial, service, ct).GetAwaiter().GetResult(), socketName, connectTimeoutMs);
                audioStream = audioTcp.GetStream();
            }

            NetworkStream? controlStream = null;
            if (controlEnabled)
            {
                controlTcp = ConnectWithBackoff(() => bridge.OpenServerServiceAsync(serial, service, ct).GetAwaiter().GetResult(), socketName, connectTimeoutMs);
                controlStream = controlTcp.GetStream();
            }

            var nameBytes = new byte[DeviceNameBytes];
            ReadExact(videoStream, nameBytes);
            var deviceName = DecodeNullPaddedUtf8(nameBytes);
            var videoCodecId = ReadInt32BE(videoStream);
            if (videoCodecId == ScrcpyCodecIds.Disabled || videoCodecId == ScrcpyCodecIds.Error)
                throw new IOException($"scrcpy video stream failed to initialize (codecId={videoCodecId}).");

            var audioCodecId = ScrcpyCodecIds.Disabled;
            var audioDegraded = false;
            if (audioStream is not null)
            {
                audioCodecId = ReadInt32BE(audioStream);
                if (audioCodecId == ScrcpyCodecIds.Disabled)
                {
                    audioDegraded = true;
                    try { audioTcp?.Dispose(); } catch { }
                    audioTcp = null;
                    audioStream = null;
                }
                else if (audioCodecId == ScrcpyCodecIds.Error)
                {
                    try { audioTcp?.Dispose(); } catch { }
                    audioTcp = null;
                    throw new IOException("scrcpy audio encoder reported fatal error (codecId=1).");
                }
            }

            return new ScrcpyProtocolSession(
                effectiveScid,
                deviceName,
                videoCodecId,
                audioCodecId,
                audioDegraded,
                shellTcp,
                videoTcp,
                videoStream,
                audioTcp,
                audioStream,
                controlTcp,
                controlStream,
                controlStream);
        }
        catch
        {
            try { controlTcp?.Dispose(); } catch { }
            try { audioTcp?.Dispose(); } catch { }
            try { videoTcp?.Dispose(); } catch { }
            try { shellTcp.Dispose(); } catch { }
            throw;
        }
    }

    private static T ConnectWithBackoff<T>(Func<T> connect, string socketName, int timeoutMs)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        var delayMs = 50;
        Exception? lastError = null;
        while (true)
        {
            try
            {
                return connect();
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

    private static void ReadExact(Stream input, byte[] buffer)
    {
        var pos = 0;
        while (pos < buffer.Length)
        {
            var n = input.Read(buffer, pos, buffer.Length - pos);
            if (n <= 0) throw new EndOfStreamException($"Stream closed after {pos}/{buffer.Length} bytes.");
            pos += n;
        }
    }

    private static int ReadInt32BE(Stream input)
    {
        var buf = new byte[4];
        ReadExact(input, buf);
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
        try { _controlResource?.Dispose(); } catch { }
        try { _audioResource?.Dispose(); } catch { }
        try { _videoResource.Dispose(); } catch { }
        try { _serverShellResource.Dispose(); } catch { }
    }
}

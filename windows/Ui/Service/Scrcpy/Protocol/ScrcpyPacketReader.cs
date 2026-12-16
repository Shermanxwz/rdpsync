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
/// Manages an active <c>scrcpy-server v5.1</c> protocol session over ADB (direct TCP/SSH <see cref="AdbClient"/>
/// or USB <see cref="AdbHostBridgeClient"/> smart-socket):
/// launches <c>app_process</c>, drains the server shell stdout/stderr stream in a background thread so
/// <c>scrcpy-server</c> never stalls on pipe backpressure, connects Video/Audio/Control
/// <c>localabstract:scrcpy_&lt;scid&gt;</c> sockets with exponential backoff, consumes the <c>tunnel_forward</c>
/// dummy byte, reads the 64-byte device name and 4-byte codec headers, and gracefully degrades audio.
/// </summary>
public sealed class ScrcpyProtocolSession : IDisposable
{
    public const int DeviceNameBytes = 64;
    private const int ShellLogCapacity = 4096;

    private readonly IDisposable _serverShellResource;
    private readonly IDisposable _videoResource;
    private readonly IDisposable? _audioResource;
    private readonly IDisposable? _controlResource;
    private readonly object _logLock = new();
    private readonly byte[] _shellLogRing = new byte[ShellLogCapacity];
    private int _shellLogPos;
    private int _shellLogLen;
    private int _disposed;

    public string Scid { get; }
    public string DeviceName { get; }
    public int VideoCodecId { get; }
    public int AudioCodecId { get; }
    public bool AudioDegraded { get; }

    public bool HasAudio => AudioReader is not null;

    public ScrcpyStreamPressure Pressure { get; } = new();
    public ScrcpyPacketReader VideoReader { get; }
    public ScrcpyPacketReader? AudioReader { get; }
    public ScrcpyControlWriter? ControlWriter { get; }
    public ScrcpyDeviceMessageReader? DeviceMessageReader { get; }
    internal AdbStream? VideoAdbStream => _videoResource as AdbStream;
    public AdbStream? ControlAdbStream { get; }

    private ScrcpyProtocolSession(
        string scid,
        string deviceName,
        int videoCodecId,
        int audioCodecId,
        bool audioDegraded,
        IDisposable serverShellResource,
        Stream? serverShellInput,
        IDisposable videoResource,
        Stream videoInput,
        IDisposable? audioResource,
        Stream? audioInput,
        IDisposable? controlResource,
        Stream? controlInput,
        Stream? controlOutput,
        AdbStream? controlAdbStream)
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
        ControlAdbStream = controlAdbStream;

        VideoReader = new ScrcpyPacketReader(videoInput);
        AudioReader = audioInput is null ? null : new ScrcpyPacketReader(audioInput);
        ControlWriter = controlOutput is null ? null : new ScrcpyControlWriter(controlOutput);
        DeviceMessageReader = controlInput is null ? null : new ScrcpyDeviceMessageReader(controlInput);

        if (serverShellInput is not null)
            StartShellDrainThread(serverShellInput);
    }

    public string RecentServerLog()
    {
        lock (_logLock)
        {
            if (_shellLogLen == 0) return string.Empty;
            var outBuf = new byte[_shellLogLen];
            var start = (_shellLogPos - _shellLogLen + ShellLogCapacity) % ShellLogCapacity;
            var first = Math.Min(_shellLogLen, ShellLogCapacity - start);
            Buffer.BlockCopy(_shellLogRing, start, outBuf, 0, first);
            if (_shellLogLen > first)
                Buffer.BlockCopy(_shellLogRing, 0, outBuf, first, _shellLogLen - first);
            return Encoding.UTF8.GetString(outBuf);
        }
    }

    private void StartShellDrainThread(Stream shellInput)
    {
        var thread = new Thread(() =>
        {
            var buf = new byte[1024];
            try
            {
                while (Volatile.Read(ref _disposed) == 0)
                {
                    var n = shellInput.Read(buf, 0, buf.Length);
                    if (n <= 0) break;
                    lock (_logLock)
                    {
                        for (var i = 0; i < n; i++)
                        {
                            _shellLogRing[_shellLogPos] = buf[i];
                            _shellLogPos = (_shellLogPos + 1) % ShellLogCapacity;
                            if (_shellLogLen < ShellLogCapacity) _shellLogLen++;
                        }
                    }
                }
            }
            catch
            {
                // Expected on session close
            }
        })
        {
            IsBackground = true,
            Name = "rdpsync-scrcpy-shell-drain",
        };
        thread.Start();
    }

    private sealed class AudioEncoderFatalException : IOException
    {
        public AudioEncoderFatalException() : base("scrcpy audio encoder reported fatal error (codecId=1).") { }
    }

    public static ScrcpyProtocolSession Start(
        AdbClient adbClient,
        ScrcpyProfile profile,
        string? scid = null,
        bool controlEnabled = true,
        int connectTimeoutMs = 4_000,
        string serverPath = ScrcpyServerOptions.RemoteServerPath, ScrcpyVideoBudget? budget = null)
    {
        try
        {
            return StartOnce(adbClient, profile, scid, controlEnabled, connectTimeoutMs, serverPath, budget, forceAudioDegraded: false);
        }
        catch (AudioEncoderFatalException) when (profile.AudioEnabled)
        {
            if (profile.AudioCodec != ScrcpyAudioCodec.Raw)
            {
                try
                {
                    return StartOnce(
                        adbClient,
                        profile with { AudioCodec = ScrcpyAudioCodec.Raw },
                        scid: null,
                        controlEnabled,
                        connectTimeoutMs,
                        serverPath,
                        budget, forceAudioDegraded: false);
                }
                catch (AudioEncoderFatalException)
                {
                    // Fall through to video-only mode
                }
            }

            return StartOnce(
                adbClient,
                profile with { AudioEnabled = false },
                scid: null,
                controlEnabled,
                connectTimeoutMs,
                serverPath,
                budget, forceAudioDegraded: true);
        }
    }

    private static ScrcpyProtocolSession StartOnce(
        AdbClient adbClient,
        ScrcpyProfile profile,
        string? scid,
        bool controlEnabled,
        int connectTimeoutMs,
        string serverPath,
        ScrcpyVideoBudget? budget,
        bool forceAudioDegraded)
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
            var credit = ScrcpyStreamPressure.VideoCredit(ScrcpyServerOptions.EffectiveVideoBitRate(profile), adbClient.LastOpenRttMs);
            var opening = budget?.Opening ?? ScrcpyStreamPressure.OpeningVideoCredit(credit,
                serverPath != ScrcpyServerOptions.RemoteServerPath, profile.ConnectionMode == ScrcpyConnectionMode.SshTunnel);
            videoStream = ConnectWithBackoff(() => adbClient.OpenStream($"localabstract:{socketName}", connectTimeoutMs,
                receiveCredit: opening), socketName, connectTimeoutMs);
            videoStream.LimitVideoCredit(budget?.Current ?? credit);
            videoStream.ReadTimeoutMs = Math.Max(8_000, connectTimeoutMs);
            var dummy = videoStream.InputStream.ReadByte();
            if (dummy != 0)
                throw new IOException($"Expected scrcpy dummy byte 0x00, got {dummy}.");

            // 2. Connect Audio socket (if enabled) before reading device/codec metadata
            if (profile.AudioEnabled)
            {
                var audioCredit = profile.AudioCodec == ScrcpyAudioCodec.Raw ? 96 * 1024
                    : ScrcpyStreamPressure.AudioCredit(profile.AudioBitRate, adbClient.LastOpenRttMs);
                audioStream = ConnectWithBackoff(() => adbClient.OpenStream($"localabstract:{socketName}", connectTimeoutMs,
                    receiveCredit: audioCredit), socketName, connectTimeoutMs);
            }

            // 3. Connect Control socket (if enabled) with pipelinedWrites enabled for WAN responsiveness
            if (controlEnabled)
            {
                controlStream = ConnectWithBackoff(
                    () => adbClient.OpenStream($"localabstract:{socketName}", connectTimeoutMs, pipelinedWrites: true),
                    socketName,
                    connectTimeoutMs);
            }

            // 4. Read 64-byte device name + 4-byte Video codec header on the first socket
            var nameBytes = new byte[DeviceNameBytes];
            ReadExact(videoStream.InputStream, nameBytes);
            var deviceName = DecodeNullPaddedUtf8(nameBytes);
            var videoCodecId = ReadInt32BE(videoStream.InputStream);
            if (videoCodecId == ScrcpyCodecIds.Disabled || videoCodecId == ScrcpyCodecIds.Error)
                throw new IOException($"scrcpy video stream failed to initialize (codecId={videoCodecId}).");

            // 5. Read 4-byte Audio codec header; codecId == 0 degrades cleanly, codecId == 1 triggers RAW/video-only retry.
            var audioCodecId = ScrcpyCodecIds.Disabled;
            var audioDegraded = forceAudioDegraded;
            if (audioStream is not null)
            {
                audioStream.ReadTimeoutMs = Math.Max(8_000, connectTimeoutMs);
                audioCodecId = ReadInt32BE(audioStream.InputStream);
                audioStream.ReadTimeoutMs = 0;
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
                    throw new AudioEncoderFatalException();
                }
            }

            videoStream.ReadTimeoutMs = 0;
            return new ScrcpyProtocolSession(
                effectiveScid,
                deviceName,
                videoCodecId,
                audioCodecId,
                audioDegraded,
                shellStream,
                shellStream.InputStream,
                videoStream,
                videoStream.InputStream,
                audioStream,
                audioStream?.InputStream,
                controlStream,
                controlStream?.InputStream,
                controlStream?.OutputStream,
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
        try
        {
            return StartUsbOnce(bridge, serial, profile, scid, controlEnabled, connectTimeoutMs, serverPath, forceAudioDegraded: false, ct);
        }
        catch (AudioEncoderFatalException) when (profile.AudioEnabled)
        {
            if (profile.AudioCodec != ScrcpyAudioCodec.Raw)
            {
                try
                {
                    return StartUsbOnce(
                        bridge,
                        serial,
                        profile with { AudioCodec = ScrcpyAudioCodec.Raw },
                        scid: null,
                        controlEnabled,
                        connectTimeoutMs,
                        serverPath,
                        forceAudioDegraded: false,
                        ct);
                }
                catch (AudioEncoderFatalException)
                {
                    // Fall through to video-only mode
                }
            }

            return StartUsbOnce(
                bridge,
                serial,
                profile with { AudioEnabled = false },
                scid: null,
                controlEnabled,
                connectTimeoutMs,
                serverPath,
                forceAudioDegraded: true,
                ct);
        }
    }

    private static ScrcpyProtocolSession StartUsbOnce(
        AdbHostBridgeClient bridge,
        string serial,
        ScrcpyProfile profile,
        string? scid,
        bool controlEnabled,
        int connectTimeoutMs,
        string serverPath,
        bool forceAudioDegraded,
        CancellationToken ct)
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
            videoStream.ReadTimeout = Math.Max(8_000, connectTimeoutMs);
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
            var audioDegraded = forceAudioDegraded;
            if (audioStream is not null)
            {
                audioStream.ReadTimeout = Math.Max(8_000, connectTimeoutMs);
                audioCodecId = ReadInt32BE(audioStream);
                audioStream.ReadTimeout = -1;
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
                    throw new AudioEncoderFatalException();
                }
            }

            videoStream.ReadTimeout = -1;
            return new ScrcpyProtocolSession(
                effectiveScid,
                deviceName,
                videoCodecId,
                audioCodecId,
                audioDegraded,
                shellTcp,
                shellTcp.GetStream(),
                videoTcp,
                videoStream,
                audioTcp,
                audioStream,
                controlTcp,
                controlStream,
                controlStream,
                controlAdbStream: null);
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
        Interlocked.Exchange(ref _disposed, 1);
        try { _controlResource?.Dispose(); } catch { }
        try { _audioResource?.Dispose(); } catch { }
        try { _videoResource.Dispose(); } catch { }
        try { _serverShellResource.Dispose(); } catch { }
    }
}

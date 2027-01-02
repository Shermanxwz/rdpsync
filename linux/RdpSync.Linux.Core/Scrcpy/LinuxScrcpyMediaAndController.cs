// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Concentus;
using RdpSync.Linux.Core.Platform;
using RdpSync.Linux.Core.Security;

namespace RdpSync.Linux.Core.Scrcpy;

public sealed record ScrcpyMediaTelemetry(
    int Width,
    int Height,
    double Fps,
    long FramesDecoded,
    double LastDecodeLatencyMs,
    string CodecName,
    bool UsingFallbackHint);

public sealed record DecodedVideoFrame(
    int Width,
    int Height,
    int Stride,
    long PtsUs,
    byte[] Bgra32Buffer);

/// <summary>
/// Dynamic loader for system FFmpeg shared libraries (libavcodec.so.58..62 + libavutil.so.56..60)
/// providing sub-millisecond zero-fork H.264 / H.265 / AV1 Annex-B packet decoding on Linux.
/// </summary>
internal static unsafe class LibAvCodecInterop
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct AVFrameHead
    {
        public IntPtr Data0, Data1, Data2, Data3, Data4, Data5, Data6, Data7;
        public int Linesize0, Linesize1, Linesize2, Linesize3, Linesize4, Linesize5, Linesize6, Linesize7;
        public IntPtr ExtendedData;
        public int Width;
        public int Height;
        public int NbSamples;
        public int Format;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct AVPacketHead
    {
        public IntPtr Buf;
        public long Pts;
        public long Dts;
        public IntPtr Data;
        public int Size;
    }

    private static readonly object InitLock = new();
    private static bool _probed;
    private static bool _available;

    internal static delegate* unmanaged[Cdecl]<byte*, IntPtr> FindDecoderByName;
    internal static delegate* unmanaged[Cdecl]<IntPtr, IntPtr> AllocContext3;
    internal static delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, int> Open2;
    internal static delegate* unmanaged[Cdecl]<IntPtr*, void> FreeContext;
    internal static delegate* unmanaged[Cdecl]<IntPtr, void> FlushBuffers;
    internal static delegate* unmanaged[Cdecl]<IntPtr> PacketAlloc;
    internal static delegate* unmanaged[Cdecl]<IntPtr*, void> PacketFree;
    internal static delegate* unmanaged[Cdecl]<IntPtr, int, int> NewPacket;
    internal static delegate* unmanaged[Cdecl]<IntPtr, void> PacketUnref;
    internal static delegate* unmanaged[Cdecl]<IntPtr, IntPtr, int> SendPacket;
    internal static delegate* unmanaged[Cdecl]<IntPtr, IntPtr, int> ReceiveFrame;
    internal static delegate* unmanaged[Cdecl]<IntPtr> FrameAlloc;
    internal static delegate* unmanaged[Cdecl]<IntPtr*, void> FrameFree;
    internal static delegate* unmanaged[Cdecl]<IntPtr, void> FrameUnref;

    internal static bool EnsureLoaded()
    {
        lock (InitLock)
        {
            if (_probed) return _available;
            _probed = true;

            IntPtr avc = TryLoadAny(["libavcodec.so.62", "libavcodec.so.61", "libavcodec.so.60", "libavcodec.so.59", "libavcodec.so.58", "libavcodec.so"]);
            IntPtr avu = TryLoadAny(["libavutil.so.60", "libavutil.so.59", "libavutil.so.58", "libavutil.so.57", "libavutil.so.56", "libavutil.so"]);
            if (avc == IntPtr.Zero || avu == IntPtr.Zero)
                return false;

            if (!NativeLibrary.TryGetExport(avc, "avcodec_find_decoder_by_name", out var pFind)
                || !NativeLibrary.TryGetExport(avc, "avcodec_alloc_context3", out var pAllocCtx)
                || !NativeLibrary.TryGetExport(avc, "avcodec_open2", out var pOpen2)
                || !NativeLibrary.TryGetExport(avc, "avcodec_free_context", out var pFreeCtx)
                || !NativeLibrary.TryGetExport(avc, "avcodec_flush_buffers", out var pFlush)
                || !NativeLibrary.TryGetExport(avc, "av_packet_alloc", out var pPktAlloc)
                || !NativeLibrary.TryGetExport(avc, "av_packet_free", out var pPktFree)
                || !NativeLibrary.TryGetExport(avc, "av_new_packet", out var pNewPkt)
                || !NativeLibrary.TryGetExport(avc, "av_packet_unref", out var pPktUnref)
                || !NativeLibrary.TryGetExport(avc, "avcodec_send_packet", out var pSend)
                || !NativeLibrary.TryGetExport(avc, "avcodec_receive_frame", out var pRecv)
                || !NativeLibrary.TryGetExport(avu, "av_frame_alloc", out var pFrmAlloc)
                || !NativeLibrary.TryGetExport(avu, "av_frame_free", out var pFrmFree)
                || !NativeLibrary.TryGetExport(avu, "av_frame_unref", out var pFrmUnref))
            {
                return false;
            }

            FindDecoderByName = (delegate* unmanaged[Cdecl]<byte*, IntPtr>)pFind;
            AllocContext3 = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr>)pAllocCtx;
            Open2 = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, int>)pOpen2;
            FreeContext = (delegate* unmanaged[Cdecl]<IntPtr*, void>)pFreeCtx;
            FlushBuffers = (delegate* unmanaged[Cdecl]<IntPtr, void>)pFlush;
            PacketAlloc = (delegate* unmanaged[Cdecl]<IntPtr>)pPktAlloc;
            PacketFree = (delegate* unmanaged[Cdecl]<IntPtr*, void>)pPktFree;
            NewPacket = (delegate* unmanaged[Cdecl]<IntPtr, int, int>)pNewPkt;
            PacketUnref = (delegate* unmanaged[Cdecl]<IntPtr, void>)pPktUnref;
            SendPacket = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr, int>)pSend;
            ReceiveFrame = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr, int>)pRecv;
            FrameAlloc = (delegate* unmanaged[Cdecl]<IntPtr>)pFrmAlloc;
            FrameFree = (delegate* unmanaged[Cdecl]<IntPtr*, void>)pFrmFree;
            FrameUnref = (delegate* unmanaged[Cdecl]<IntPtr, void>)pFrmUnref;

            _available = true;
            return true;
        }
    }

    internal static IntPtr FindDecoder(params string[] names)
    {
        if (!EnsureLoaded()) return IntPtr.Zero;
        foreach (var name in names)
        {
            var utf8 = System.Text.Encoding.ASCII.GetBytes(name + "\0");
            fixed (byte* p = utf8)
            {
                var codec = FindDecoderByName(p);
                if (codec != IntPtr.Zero) return codec;
            }
        }
        return IntPtr.Zero;
    }

    private static IntPtr TryLoadAny(string[] names)
    {
        foreach (var name in names)
        {
            if (NativeLibrary.TryLoad(name, out var handle) && handle != IntPtr.Zero)
                return handle;
        }
        return IntPtr.Zero;
    }
}

/// <summary>
/// Linux native FFmpeg H.264 / H.265 / AV1 Annex-B streaming video decoder outputting BGRA32 frames
/// directly compatible with Avalonia WriteableBitmap(Bgra8888), handling SPS/PPS config packets,
/// dynamic screen rotation / resolution changes, and live FPS/latency telemetry.
/// </summary>
public sealed class FfmpegLinuxVideoDecoder : IDisposable
{
    private const int AvPixFmtYuv420P = 0;
    private const int AvPixFmtYuvj420P = 12;
    private const int AvPixFmtNv12 = 23;
    private const int CliFrameDecodeTimeoutMs = 4_000;

    // Annex-B / OBU end-of-AU flush sequences forcing FFmpeg's raw stream parser to emit each frame immediately without 1-frame lookahead lag.
    private static readonly byte[] H264AuFlushDelimiter = [0x00, 0x00, 0x00, 0x01, 0x0A, 0x00, 0x00, 0x00, 0x01, 0x09, 0xF0];
    private static readonly byte[] HevcAuFlushDelimiter = [0x00, 0x00, 0x00, 0x01, 0x48, 0x01, 0x00, 0x00, 0x00, 0x01, 0x46, 0x01, 0x50];
    private static readonly byte[] Av1AuFlushDelimiter = [0x12, 0x00];

    private readonly object _gate = new();
    private readonly bool _forceCliFallback;
    private IntPtr _codecCtx = IntPtr.Zero;
    private IntPtr _packet = IntPtr.Zero;
    private IntPtr _frame = IntPtr.Zero;
    private Process? _activeCliProc;
    private int _cliProcCodecId;
    private int _cliProcWidth;
    private int _cliProcHeight;
    private bool _usingCliFallback;
    private bool _disposed;
    private volatile bool _rebuildOnSession;

    private int _codecId = ScrcpyCodecIds.H264;
    private int _width = 1080;
    private int _height = 1920;
    private byte[]? _lastConfig;
    private readonly byte[][] _bgraBuffers = [Array.Empty<byte>(), Array.Empty<byte>()];
    private int _bgraBufferIndex;

    // Telemetry
    private long _framesDecoded;
    private long _lastDecodedTicks;
    private long _fpsWindowStartTicks = Stopwatch.GetTimestamp();
    private int _fpsWindowFrames;
    private double _currentFps;
    private double _lastDecodeLatencyMs;
    private double _smoothedDecodeMs;

    internal double SmoothedDecodeMs => Volatile.Read(ref _smoothedDecodeMs);
    internal static double SmoothLatency(double mean, double ms) =>
        mean <= 0 ? ms : mean + (ms - mean) / 8.0;

    public FfmpegLinuxVideoDecoder()
        : this(forceCliFallback: false)
    {
    }

    internal FfmpegLinuxVideoDecoder(bool forceCliFallback)
    {
        _forceCliFallback = forceCliFallback;
    }

    internal bool IsUsingCliFallback
    {
        get
        {
            lock (_gate) return _usingCliFallback;
        }
    }

    internal int? ActiveCliProcessId
    {
        get
        {
            lock (_gate)
            {
                try
                {
                    return _activeCliProc is { HasExited: false } p ? p.Id : null;
                }
                catch
                {
                    return null;
                }
            }
        }
    }

    public int Width => _width;
    public int Height => _height;
    public int CodecId => _codecId;
    public bool HevcFallbackHint { get; private set; }

    public ScrcpyMediaTelemetry Telemetry => new(
        Width: _width,
        Height: _height,
        Fps: Stopwatch.GetTimestamp() - Interlocked.Read(ref _lastDecodedTicks) > Stopwatch.Frequency * 1.5 ? 0 : _currentFps,
        FramesDecoded: Interlocked.Read(ref _framesDecoded),
        LastDecodeLatencyMs: _lastDecodeLatencyMs,
        CodecName: ScrcpyCodecIds.NameOf(_codecId),
        UsingFallbackHint: HevcFallbackHint);

    public event Action<DecodedVideoFrame>? FrameDecoded;

    public static bool IsHevcDecoderAvailable() =>
        LibAvCodecInterop.FindDecoder("hevc") != IntPtr.Zero || ResolveFfmpegExecutable() != null;

    internal static bool HasHardwareHevcDecoder() => false;

    public static string? ResolveFfmpegExecutable()
    {
        foreach (var path in new[] { "/usr/bin/ffmpeg", "/usr/local/bin/ffmpeg" })
        {
            if (File.Exists(path)) return path;
        }
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var p = Path.Combine(dir, "ffmpeg");
            if (File.Exists(p)) return p;
        }
        return null;
    }

    public void Initialize(int codecId, int width = 1080, int height = 1920, bool awaitSession = false)
    {
        lock (_gate)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(FfmpegLinuxVideoDecoder));
            _codecId = codecId;
            _width = Math.Max(16, width);
            _height = Math.Max(16, height);
            _lastConfig = null;
            HevcFallbackHint = false;
            _smoothedDecodeMs = 0;

            if (!awaitSession)
                RebuildContextLocked();
        }
    }

    public void HandleSessionChange(int width, int height)
    {
        if (width <= 0 || height <= 0) return;
        lock (_gate)
        {
            if (_disposed) return;
            var changed = width != _width || height != _height;
            _lastConfig = null;
            _width = width;
            _height = height;

            if (changed || (_codecCtx == IntPtr.Zero && !_usingCliFallback) || _rebuildOnSession)
            {
                _rebuildOnSession = false;
                RebuildContextLocked();
            }
            else if (_codecCtx != IntPtr.Zero)
            {
                unsafe { LibAvCodecInterop.FlushBuffers(_codecCtx); }
            }
            else if (_usingCliFallback)
            {
                TearDownCliProcessLocked();
            }
        }
    }

    public void InvalidateDecoder() => _rebuildOnSession = true;

    public void HandleConfig(byte[] configData)
    {
        if (configData is null || configData.Length == 0) return;
        lock (_gate)
        {
            if (_disposed) return;
            _lastConfig = (byte[])configData.Clone();
        }
    }

    public bool DecodeFrame(ScrcpyPacket.Frame frame)
    {
        if (frame is null || frame.Data.Length == 0) return false;
        var sw = Stopwatch.StartNew();
        lock (_gate)
        {
            if (_disposed) return false;
            if (_codecCtx == IntPtr.Zero && !_usingCliFallback)
                RebuildContextLocked();

            byte[] accessUnit;
            if (frame.IsKeyFrame && _lastConfig is { Length: > 0 })
            {
                accessUnit = new byte[_lastConfig.Length + frame.Data.Length];
                Buffer.BlockCopy(_lastConfig, 0, accessUnit, 0, _lastConfig.Length);
                Buffer.BlockCopy(frame.Data, 0, accessUnit, _lastConfig.Length, frame.Data.Length);
            }
            else
            {
                accessUnit = frame.Data;
            }

            if (_usingCliFallback)
                return DecodeViaFfmpegCliLocked(accessUnit, frame.PtsUs, sw);

            return DecodeViaLibAvCodecLocked(accessUnit, frame.PtsUs, sw);
        }
    }

    private unsafe void RebuildContextLocked()
    {
        ReleaseContextLocked();

        IntPtr codec = _forceCliFallback
            ? IntPtr.Zero
            : _codecId switch
            {
                ScrcpyCodecIds.H264 => LibAvCodecInterop.FindDecoder("h264"),
                ScrcpyCodecIds.H265 => LibAvCodecInterop.FindDecoder("hevc"),
                ScrcpyCodecIds.Av1 => LibAvCodecInterop.FindDecoder("libdav1d", "av1"),
                _ => throw new NotSupportedException($"不支持的视频编解码器 '{ScrcpyCodecIds.NameOf(_codecId)}'。"),
            };

        if (_forceCliFallback && _codecId is not (ScrcpyCodecIds.H264 or ScrcpyCodecIds.H265 or ScrcpyCodecIds.Av1))
            throw new NotSupportedException($"不支持的视频编解码器 '{ScrcpyCodecIds.NameOf(_codecId)}'。");

        if (codec == IntPtr.Zero)
        {
            if (ResolveFfmpegExecutable() != null)
            {
                _usingCliFallback = true;
                return;
            }
            if (_codecId == ScrcpyCodecIds.H265)
                HevcFallbackHint = true;
            throw new NotSupportedException($"当前 Linux 系统未安装 FFmpeg / libavcodec {ScrcpyCodecIds.NameOf(_codecId)} 解码器。");
        }

        _usingCliFallback = false;
        var ctx = LibAvCodecInterop.AllocContext3(codec);
        if (ctx == IntPtr.Zero)
            throw new OutOfMemoryException("avcodec_alloc_context3 failed.");

        var openRc = LibAvCodecInterop.Open2(ctx, codec, IntPtr.Zero);
        if (openRc < 0)
        {
            LibAvCodecInterop.FreeContext(&ctx);
            if (_codecId == ScrcpyCodecIds.H265)
                HevcFallbackHint = true;
            throw new IOException($"avcodec_open2 failed (rc={openRc}) for {ScrcpyCodecIds.NameOf(_codecId)}.");
        }

        var pkt = LibAvCodecInterop.PacketAlloc();
        var frm = LibAvCodecInterop.FrameAlloc();
        if (pkt == IntPtr.Zero || frm == IntPtr.Zero)
        {
            if (pkt != IntPtr.Zero) LibAvCodecInterop.PacketFree(&pkt);
            if (frm != IntPtr.Zero) LibAvCodecInterop.FrameFree(&frm);
            LibAvCodecInterop.FreeContext(&ctx);
            throw new OutOfMemoryException("av_packet_alloc / av_frame_alloc failed.");
        }

        _codecCtx = ctx;
        _packet = pkt;
        _frame = frm;
    }

    private unsafe bool DecodeViaLibAvCodecLocked(byte[] accessUnit, long ptsUs, Stopwatch sw)
    {
        if (_codecCtx == IntPtr.Zero || _packet == IntPtr.Zero || _frame == IntPtr.Zero)
            return false;

        var allocRc = LibAvCodecInterop.NewPacket(_packet, accessUnit.Length);
        if (allocRc < 0)
            throw new IOException($"av_new_packet failed ({allocRc}).");

        int sendRc;
        try
        {
            var pktHead = (LibAvCodecInterop.AVPacketHead*)_packet;
            pktHead->Pts = ptsUs;
            pktHead->Dts = ptsUs;
            Marshal.Copy(accessUnit, 0, pktHead->Data, accessUnit.Length);
            sendRc = LibAvCodecInterop.SendPacket(_codecCtx, _packet);
        }
        finally
        {
            LibAvCodecInterop.PacketUnref(_packet);
        }

        if (sendRc < 0)
            throw new IOException($"avcodec_send_packet failed ({sendRc}).");

        bool produced = false;
        while (true)
        {
            var recvRc = LibAvCodecInterop.ReceiveFrame(_codecCtx, _frame);
            if (recvRc != 0)
                break;

            try
            {
                var fh = (LibAvCodecInterop.AVFrameHead*)_frame;
                int w = fh->Width > 0 ? fh->Width : _width;
                int h = fh->Height > 0 ? fh->Height : _height;
                if (w <= 0 || h <= 0) continue;

                _width = w;
                _height = h;

                var targetBgra = NextBgraBufferLocked(w, h);
                lock (targetBgra)
                {
                    if (fh->Format == AvPixFmtNv12 && fh->Data0 != IntPtr.Zero && fh->Data1 != IntPtr.Zero)
                    {
                        ConvertNv12PlanesToBgra32(
                            (byte*)fh->Data0, fh->Linesize0,
                            (byte*)fh->Data1, fh->Linesize1,
                            w, h, targetBgra);
                    }
                    else if (fh->Data0 != IntPtr.Zero && fh->Data1 != IntPtr.Zero && fh->Data2 != IntPtr.Zero)
                    {
                        ConvertYuv420pPlanesToBgra32(
                            (byte*)fh->Data0, fh->Linesize0,
                            (byte*)fh->Data1, fh->Linesize1,
                            (byte*)fh->Data2, fh->Linesize2,
                            w, h, targetBgra,
                            fullRange: fh->Format == AvPixFmtYuvj420P);
                    }
                    else
                    {
                        continue;
                    }
                }

                RecordDecodedTelemetryAndEmitLocked(w, h, ptsUs, targetBgra, sw);
                produced = true;
            }
            finally
            {
                LibAvCodecInterop.FrameUnref(_frame);
            }
        }

        return produced;
    }

    private bool DecodeViaFfmpegCliLocked(byte[] accessUnit, long ptsUs, Stopwatch sw)
    {
        var proc = EnsureCliProcessLocked();
        if (proc == null) return false;

        var delimiter = _codecId switch
        {
            ScrcpyCodecIds.H265 => HevcAuFlushDelimiter,
            ScrcpyCodecIds.Av1 => Av1AuFlushDelimiter,
            _ => H264AuFlushDelimiter,
        };

        var expected = checked(_width * _height * 4);
        var targetBgra = NextBgraBufferLocked(_width, _height);
        bool decodedOk = false;

        try
        {
            using var cts = new CancellationTokenSource(CliFrameDecodeTimeoutMs);
            var stdin = proc.StandardInput.BaseStream;
            var stdout = proc.StandardOutput.BaseStream;

            var readTask = ReadExactStreamAsync(stdout, targetBgra, expected, cts.Token);
            var writeTask = WriteAccessUnitAsync(stdin, accessUnit, delimiter, cts.Token);

            Task.WhenAll(writeTask, readTask).GetAwaiter().GetResult();
            decodedOk = readTask.GetAwaiter().GetResult() == expected;
        }
        catch
        {
            decodedOk = false;
        }

        if (!decodedOk)
        {
            TearDownCliProcessLocked();
            return false;
        }

        RecordDecodedTelemetryAndEmitLocked(_width, _height, ptsUs, targetBgra, sw);
        return true;
    }

    private Process? EnsureCliProcessLocked()
    {
        if (_activeCliProc is { } existing)
        {
            bool alive = false;
            try
            {
                alive = !existing.HasExited
                    && _cliProcCodecId == _codecId
                    && _cliProcWidth == _width
                    && _cliProcHeight == _height;
            }
            catch
            {
                alive = false;
            }

            if (alive)
                return existing;

            TearDownCliProcessLocked();
        }

        var exe = ResolveFfmpegExecutable();
        if (exe == null) return null;

        var fmt = _codecId switch
        {
            ScrcpyCodecIds.H265 => "hevc",
            ScrcpyCodecIds.Av1 => "obu",
            _ => "h264",
        };

        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var arg in new[]
        {
            "-hide_banner", "-loglevel", "error",
            "-threads", "1", "-thread_type", "slice", "-flags", "+low_delay",
            "-probesize", "32", "-analyzeduration", "0", "-max_probe_packets", "1",
            "-raw_packet_size", "1", "-f", fmt, "-i", "pipe:0",
            "-threads", "1", "-fps_mode", "passthrough",
            "-an", "-sn", "-pix_fmt", "bgra", "-f", "rawvideo", "pipe:1",
        })
        {
            psi.ArgumentList.Add(arg);
        }

        var proc = Process.Start(psi);
        if (proc == null) return null;

        // Drain stderr asynchronously so unexpected codec warnings never block the child process.
        _ = DrainStreamDiscardAsync(proc.StandardError.BaseStream);

        _activeCliProc = proc;
        _cliProcCodecId = _codecId;
        _cliProcWidth = _width;
        _cliProcHeight = _height;
        return proc;
    }

    private static async Task WriteAccessUnitAsync(Stream stdin, byte[] accessUnit, byte[] delimiter, CancellationToken ct)
    {
        await stdin.WriteAsync(accessUnit.AsMemory(0, accessUnit.Length), ct).ConfigureAwait(false);
        if (delimiter.Length > 0)
            await stdin.WriteAsync(delimiter.AsMemory(0, delimiter.Length), ct).ConfigureAwait(false);
        await stdin.FlushAsync(ct).ConfigureAwait(false);
    }

    private static async Task<int> ReadExactStreamAsync(Stream stdout, byte[] buffer, int expected, CancellationToken ct)
    {
        int offset = 0;
        while (offset < expected)
        {
            int n = await stdout.ReadAsync(buffer.AsMemory(offset, expected - offset), ct).ConfigureAwait(false);
            if (n <= 0)
                break;
            offset += n;
        }
        return offset;
    }

    private static async Task DrainStreamDiscardAsync(Stream stderr)
    {
        var scratch = new byte[1024];
        try
        {
            while (await stderr.ReadAsync(scratch.AsMemory(0, scratch.Length)).ConfigureAwait(false) > 0)
            {
            }
        }
        catch
        {
        }
    }

    private void TearDownCliProcessLocked()
    {
        if (_activeCliProc is not { } cliProc)
            return;

        _activeCliProc = null;
        _cliProcCodecId = 0;
        _cliProcWidth = 0;
        _cliProcHeight = 0;

        try { cliProc.StandardInput.Close(); } catch { }
        try
        {
            if (!cliProc.HasExited)
                cliProc.Kill(entireProcessTree: true);
        }
        catch { }
        try { cliProc.WaitForExit(1000); } catch { }
        try { cliProc.Dispose(); } catch { }
    }

    private byte[] NextBgraBufferLocked(int w, int h)
    {
        var required = checked(w * h * 4);
        _bgraBufferIndex ^= 1;
        var target = _bgraBuffers[_bgraBufferIndex];
        if (target.Length != required)
        {
            target = new byte[required];
            _bgraBuffers[_bgraBufferIndex] = target;
        }
        return target;
    }

    private void RecordDecodedTelemetryAndEmitLocked(int w, int h, long ptsUs, byte[] targetBgra, Stopwatch sw)
    {
        sw.Stop();
        Interlocked.Increment(ref _framesDecoded);
        _fpsWindowFrames++;
        _lastDecodeLatencyMs = sw.Elapsed.TotalMilliseconds;
        Volatile.Write(ref _smoothedDecodeMs, SmoothLatency(_smoothedDecodeMs, _lastDecodeLatencyMs));
        var nowTicks = Stopwatch.GetTimestamp();
        Interlocked.Exchange(ref _lastDecodedTicks, nowTicks);
        var elapsedSec = (nowTicks - _fpsWindowStartTicks) / (double)Stopwatch.Frequency;
        if (elapsedSec >= 1.0)
        {
            _currentFps = _fpsWindowFrames / elapsedSec;
            _fpsWindowFrames = 0;
            _fpsWindowStartTicks = nowTicks;
        }

        FrameDecoded?.Invoke(new DecodedVideoFrame(w, h, w * 4, ptsUs, targetBgra));
    }

    public static unsafe void ConvertYuv420pPlanesToBgra32(
        byte* yPlane, int yStride,
        byte* uPlane, int uStride,
        byte* vPlane, int vStride,
        int width, int height,
        Span<byte> bgra32,
        bool fullRange = false)
    {
        if (width <= 0 || height <= 0)
            throw new ArgumentOutOfRangeException(nameof(width));
        if (bgra32.Length < checked(width * height * 4))
            throw new ArgumentException("BGRA32 destination buffer too small.", nameof(bgra32));

        fixed (byte* dstBase = bgra32)
        {
            for (int y = 0; y < height; y++)
            {
                byte* yRow = yPlane + y * yStride;
                byte* uRow = uPlane + (y >> 1) * uStride;
                byte* vRow = vPlane + (y >> 1) * vStride;
                byte* dstRow = dstBase + y * width * 4;

                for (int x = 0; x < width; x++)
                {
                    int u = uRow[x >> 1] - 128;
                    int v = vRow[x >> 1] - 128;
                    int r, g, b;

                    if (fullRange)
                    {
                        int c = yRow[x] << 8;
                        r = (c + 359 * v + 128) >> 8;
                        g = (c - 88 * u - 183 * v + 128) >> 8;
                        b = (c + 454 * u + 128) >> 8;
                    }
                    else
                    {
                        int yVal = yRow[x] - 16;
                        if (yVal < 0) yVal = 0;
                        int c = 298 * yVal;
                        r = (c + 409 * v + 128) >> 8;
                        g = (c - 100 * u - 208 * v + 128) >> 8;
                        b = (c + 516 * u + 128) >> 8;
                    }

                    if (r < 0) r = 0; else if (r > 255) r = 255;
                    if (g < 0) g = 0; else if (g > 255) g = 255;
                    if (b < 0) b = 0; else if (b > 255) b = 255;

                    byte* px = dstRow + (x << 2);
                    px[0] = (byte)b;
                    px[1] = (byte)g;
                    px[2] = (byte)r;
                    px[3] = 255;
                }
            }
        }
    }

    public static unsafe void ConvertNv12PlanesToBgra32(
        byte* yPlane, int yStride,
        byte* uvPlane, int uvStride,
        int width, int height,
        Span<byte> bgra32)
    {
        fixed (byte* dstBase = bgra32)
        {
            for (int y = 0; y < height; y++)
            {
                byte* yRow = yPlane + y * yStride;
                byte* uvRow = uvPlane + (y >> 1) * uvStride;
                byte* dstRow = dstBase + y * width * 4;

                for (int x = 0; x < width; x++)
                {
                    int yVal = yRow[x] - 16;
                    if (yVal < 0) yVal = 0;
                    int uvIdx = x & ~1;
                    int u = uvRow[uvIdx] - 128;
                    int v = uvRow[uvIdx + 1] - 128;

                    int c = 298 * yVal;
                    int r = (c + 409 * v + 128) >> 8;
                    int g = (c - 100 * u - 208 * v + 128) >> 8;
                    int b = (c + 516 * u + 128) >> 8;

                    if (r < 0) r = 0; else if (r > 255) r = 255;
                    if (g < 0) g = 0; else if (g > 255) g = 255;
                    if (b < 0) b = 0; else if (b > 255) b = 255;

                    byte* px = dstRow + (x << 2);
                    px[0] = (byte)b;
                    px[1] = (byte)g;
                    px[2] = (byte)r;
                    px[3] = 255;
                }
            }
        }
    }

    private unsafe void ReleaseContextLocked()
    {
        if (_frame != IntPtr.Zero)
        {
            var f = _frame;
            _frame = IntPtr.Zero;
            LibAvCodecInterop.FrameFree(&f);
        }
        if (_packet != IntPtr.Zero)
        {
            var p = _packet;
            _packet = IntPtr.Zero;
            LibAvCodecInterop.PacketFree(&p);
        }
        if (_codecCtx != IntPtr.Zero)
        {
            var c = _codecCtx;
            _codecCtx = IntPtr.Zero;
            LibAvCodecInterop.FreeContext(&c);
        }
        TearDownCliProcessLocked();
        _usingCliFallback = false;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            ReleaseContextLocked();
        }
    }
}

/// <summary>
/// Linux 48 kHz 16-bit stereo PCM audio player integrating Concentus Opus decoding
/// and libpulse-simple.so.0 low-latency playback, with silent zero-crash degradation
/// on headless Xvfb / CI environments without an active PulseAudio or PipeWire daemon.
/// </summary>
public sealed class LinuxPulseAudioPlayer : IDisposable
{
    public const int DefaultSampleRate = 48_000;
    public const short DefaultChannels = 2;
    public const short DefaultBitsPerSample = 16;
    private const int PaStreamPlayback = 1;
    private const int PaSampleS16Le = 3;

    [StructLayout(LayoutKind.Sequential)]
    private struct PaSampleSpec
    {
        public int Format;
        public uint Rate;
        public byte Channels;
    }

    private static unsafe class PulseSimpleInterop
    {
        private static readonly object Gate = new();
        private static bool _probed;
        private static bool _loaded;

        internal static delegate* unmanaged[Cdecl]<byte*, byte*, int, byte*, byte*, PaSampleSpec*, IntPtr, IntPtr, int*, IntPtr> SimpleNew;
        internal static delegate* unmanaged[Cdecl]<IntPtr, byte*, nuint, int*, int> SimpleWrite;
        internal static delegate* unmanaged[Cdecl]<IntPtr, void> SimpleFree;

        internal static bool EnsureLoaded()
        {
            lock (Gate)
            {
                if (_probed) return _loaded;
                _probed = true;
                if (!NativeLibrary.TryLoad("libpulse-simple.so.0", out var handle) || handle == IntPtr.Zero)
                    return false;
                if (!NativeLibrary.TryGetExport(handle, "pa_simple_new", out var pNew)
                    || !NativeLibrary.TryGetExport(handle, "pa_simple_write", out var pWrite)
                    || !NativeLibrary.TryGetExport(handle, "pa_simple_free", out var pFree))
                {
                    return false;
                }
                SimpleNew = (delegate* unmanaged[Cdecl]<byte*, byte*, int, byte*, byte*, PaSampleSpec*, IntPtr, IntPtr, int*, IntPtr>)pNew;
                SimpleWrite = (delegate* unmanaged[Cdecl]<IntPtr, byte*, nuint, int*, int>)pWrite;
                SimpleFree = (delegate* unmanaged[Cdecl]<IntPtr, void>)pFree;
                _loaded = true;
                return true;
            }
        }
    }

    private readonly object _gate = new();
    private IntPtr _paSimple = IntPtr.Zero;
    private IOpusDecoder? _opus;
    private bool _disposed;
    private volatile bool _muted;
    private long _packetsProcessed;
    private long _decodedPcmBytes;

    public bool IsMuted
    {
        get => _muted;
        set => _muted = value;
    }

    public bool IsDeviceOpen { get; private set; }
    public bool IsHeadlessFallback { get; private set; }
    public int AudioCodecId { get; private set; } = ScrcpyCodecIds.Raw;
    public long PacketsProcessed => Interlocked.Read(ref _packetsProcessed);
    public long DecodedPcmBytes => Interlocked.Read(ref _decodedPcmBytes);

    public unsafe bool Start(
        int audioCodecId = ScrcpyCodecIds.Raw,
        int sampleRate = DefaultSampleRate,
        short channels = DefaultChannels,
        bool forceHeadless = false)
    {
        lock (_gate)
        {
            if (_disposed) return false;
            StopLocked();
            AudioCodecId = audioCodecId;

            if (audioCodecId == ScrcpyCodecIds.Opus)
                _opus = OpusCodecFactory.CreateDecoder(sampleRate, channels);

            if (forceHeadless || !HasActivePulseServerHint() || !PulseSimpleInterop.EnsureLoaded())
            {
                IsDeviceOpen = false;
                IsHeadlessFallback = true;
                return false;
            }

            var spec = new PaSampleSpec
            {
                Format = PaSampleS16Le,
                Rate = (uint)sampleRate,
                Channels = (byte)channels,
            };
            var appName = System.Text.Encoding.UTF8.GetBytes("RdpSync\0");
            var streamName = System.Text.Encoding.UTF8.GetBytes("Scrcpy Audio\0");
            int err = 0;
            IntPtr handle;
            fixed (byte* pApp = appName)
            fixed (byte* pStream = streamName)
            {
                handle = PulseSimpleInterop.SimpleNew(null, pApp, PaStreamPlayback, null, pStream, &spec, IntPtr.Zero, IntPtr.Zero, &err);
            }

            if (handle == IntPtr.Zero)
            {
                IsDeviceOpen = false;
                IsHeadlessFallback = true;
                return false;
            }

            _paSimple = handle;
            IsDeviceOpen = true;
            IsHeadlessFallback = false;
            return true;
        }
    }

    private static bool HasActivePulseServerHint()
    {
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("PULSE_SERVER")))
            return true;
        var xdgRuntime = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        if (!string.IsNullOrWhiteSpace(xdgRuntime) && File.Exists(Path.Combine(xdgRuntime, "pulse", "native")))
            return true;
        return false;
    }

    public void WriteAudioPacket(ScrcpyPacket.Frame frame)
    {
        if (frame is null || frame.Data.Length == 0) return;
        lock (_gate)
        {
            if (_disposed) return;
            byte[] pcm;
            if (AudioCodecId == ScrcpyCodecIds.Raw)
                pcm = frame.Data;
            else if (_opus != null)
                pcm = DecodeOpus(_opus, frame.Data);
            else
                return;

            Interlocked.Increment(ref _packetsProcessed);
            Interlocked.Add(ref _decodedPcmBytes, pcm.Length);
            WritePcm16Locked(pcm);
        }
    }

    public static byte[] DecodeOpus(IOpusDecoder decoder, ReadOnlySpan<byte> packet)
    {
        const int maxSamples = DefaultSampleRate * 120 / 1000;
        Span<short> pcm = stackalloc short[maxSamples * DefaultChannels];
        var samples = decoder.Decode(packet, pcm, maxSamples);
        return samples <= 0 ? Array.Empty<byte>() : MemoryMarshal.AsBytes(pcm[..(samples * DefaultChannels)]).ToArray();
    }

    public void WritePcm16(byte[] pcmBytes)
    {
        if (pcmBytes is null || pcmBytes.Length == 0) return;
        lock (_gate)
        {
            if (_disposed) return;
            WritePcm16Locked(pcmBytes);
        }
    }

    private unsafe void WritePcm16Locked(byte[] pcmBytes)
    {
        if (_muted || _paSimple == IntPtr.Zero || pcmBytes.Length == 0) return;
        int err = 0;
        fixed (byte* p = pcmBytes)
        {
            var rc = PulseSimpleInterop.SimpleWrite(_paSimple, p, (nuint)pcmBytes.Length, &err);
            if (rc < 0)
            {
                // Audio daemon disconnected mid-session: degrade cleanly without crashing video/control
                PulseSimpleInterop.SimpleFree(_paSimple);
                _paSimple = IntPtr.Zero;
                IsDeviceOpen = false;
                IsHeadlessFallback = true;
            }
        }
    }

    private unsafe void StopLocked()
    {
        _opus?.Dispose();
        _opus = null;
        if (_paSimple != IntPtr.Zero)
        {
            PulseSimpleInterop.SimpleFree(_paSimple);
            _paSimple = IntPtr.Zero;
        }
        IsDeviceOpen = false;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            StopLocked();
        }
    }
}

public enum ScrcpySessionState
{
    Disconnected,
    Connecting,
    AwaitingDeviceAuth,
    DeployingServer,
    Connected,
    Error,
    RetryingAvc,
}

/// <summary>
/// Full-lifecycle Linux Scrcpy 5.1 session orchestrator (TCP / SSH.NET tunnel / USB host-bridge).
/// </summary>
public sealed class ScrcpySessionController : IDisposable
{
    private const int ActionMove = 2;
    private const long InteractiveActiveWindowMs = 2_000L;

    private readonly AdbKeyStore _keyStore;
    private readonly Func<byte[]>? _loadServerBytes;
    private readonly RdpSyncPaths? _paths;
    private readonly object _gate = new();

    private IAdbTransport? _transport;
    private AdbKeyPair? _keyPair;
    private static readonly ScrcpyCodecTrial.History CodecHistory = new();
    private ScrcpyCodecTrial.Target? _codecTarget;
    private ScrcpyCodecTrial.Target? _automaticHevc;
    private long _lastPicture;
    private static readonly ScrcpyReconnectHints ReconnectHints = new();
    private ScrcpyHardwareKeyboard? _hardwareKeys;
    private AdbClient? _adbClient;
    private AdbSyncClient? _syncClient;
    private AdbHostBridgeClient? _usbBridge;
    private string? _usbSerial;
    private ScrcpyProtocolSession? _protocol;
    private volatile ScrcpyControlDispatcher? _controlDispatcher;
    private int _touching;
    private FfmpegLinuxVideoDecoder? _videoDecoder;
    private LinuxPulseAudioPlayer? _audioPlayer;
    private ScrcpyMp4Recorder? _recorder;
    private CancellationTokenSource? _sessionCts;
    private CancellationTokenSource? _streamCts;
    private Task? _videoLoop;
    private Task? _audioLoop;
    private Task? _controlLoop;
    private Task? _adaptiveLoop;

    private ScrcpyProfile? _baseProfile;
    private ScrcpyProfile? _activeEffectiveProfile;
    private ScrcpyServerOptions.ServerAsset? _activeServerAsset;
    private ScrcpyDeviceProbe? _deviceProbe;
    private ScrcpyRuntimeAdaptiveMonitor? _adaptiveMonitor;
    private ScrcpyVideoBudget? _videoBudget;
    private int _clientViewportWidthPx;
    private int _clientViewportHeightPx;
    private int _lastAppliedResW;
    private int _lastAppliedResH;
    private readonly HashSet<long> _activePointers = new();
    private long _videoFramesInWindow;
    private volatile bool _composing;
    private long _lastEditingTicks;
    private long _lastUserInteractionTicks;

    public ScrcpySessionState State { get; private set; } = ScrcpySessionState.Disconnected;
    public string DeviceName => _protocol?.DeviceName ?? string.Empty;
    public bool AudioDegraded => _protocol?.AudioDegraded ?? false;
    public bool UhidAvailable => _deviceProbe?.UhidAvailable ?? false;
    public bool UhidDegraded { get; private set; }
    public ScrcpyDeviceProbe? DeviceProbe => _deviceProbe;
    public ScrcpyAdaptiveDecision? AdaptiveDecision { get; private set; }
    public bool IsRecording => _recorder?.IsRecording ?? false;
    public bool IsMuted
    {
        get => _audioPlayer?.IsMuted ?? false;
        set { if (_audioPlayer is not null) _audioPlayer.IsMuted = value; }
    }
    public ScrcpyMediaTelemetry? Telemetry => _videoDecoder?.Telemetry;
    public long ControlRttMs => _protocol?.ControlAdbStream?.EwmaWriteRttMs ?? -1L;
    public long VideoBacklogMs => _protocol?.Pressure.BacklogMs(Environment.TickCount64) ?? 0L;
    public long WaitingForAckMs => _protocol?.ControlAdbStream?.OldestPendingWriteMs ?? 0L;

    public event Action<ScrcpySessionState, string?>? StateChanged;
    public event Action<DecodedVideoFrame>? VideoFrameReady;
    public event Action<ScrcpyMediaTelemetry>? TelemetryUpdated;
    public event Action<string>? RemoteClipboardReceived;
    public event Action<string>? NoticeRaised;

    public ScrcpySessionController(AdbKeyStore keyStore, RdpSyncPaths? paths = null, Func<byte[]>? loadServerBytes = null)
    {
        _keyStore = keyStore ?? throw new ArgumentNullException(nameof(keyStore));
        _paths = paths;
        _loadServerBytes = loadServerBytes;
    }

    public ScrcpySessionController(RdpSyncPaths paths, LinuxSecretProtector protector, Func<byte[]>? loadServerBytes = null)
        : this(new AdbKeyStore(paths, protector), paths, loadServerBytes)
    {
    }

    public void SetClientViewportHint(int widthPx, int heightPx)
    {
        if (widthPx > 0 && heightPx > 0)
        {
            _clientViewportWidthPx = widthPx;
            _clientViewportHeightPx = heightPx;
        }
    }

    private byte[] LoadServerAssetBytes(ScrcpyServerOptions.ServerAsset server)
    {
        if (_loadServerBytes != null)
            return _loadServerBytes();

        var candidates = new List<string> { server.BundledPath };
        if (_paths != null)
            candidates.Add(Path.Combine(_paths.DataDir, "scrcpy", server.FileName));

        foreach (var path in candidates)
        {
            if (File.Exists(path))
                return File.ReadAllBytes(path);
        }

        throw new FileNotFoundException(
            $"未找到本地 {server.FileName} 服务端组件。请先运行 python3 scripts/restore-scrcpy-server.py 恢复资产。",
            server.FileName);
    }

    private bool HasLocalServerAsset(ScrcpyServerOptions.ServerAsset server)
    {
        if (_loadServerBytes != null) return true;
        if (File.Exists(server.BundledPath)) return true;
        if (_paths != null && File.Exists(Path.Combine(_paths.DataDir, "scrcpy", server.FileName))) return true;
        return false;
    }

    public async Task ConnectAsync(
        ScrcpyProfile profile,
        Func<CancellationToken, Task<IAdbTransport>> openTransport,
        bool enableVideoDecoder = true,
        bool enableAudioPlayer = true,
        CancellationToken ct = default,
        bool allowAutomaticHevc = true)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(openTransport);
        profile.Validate();

        Disconnect();
        _baseProfile = profile;
        UhidDegraded = false;
        SetState(ScrcpySessionState.Connecting, $"正在连接 {profile.Name}...");

        try
        {
            _transport = await openTransport(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            _keyPair = _keyStore.GetOrCreate();
            _adbClient = new AdbClient(_transport, _keyPair);
            await Task.Run(() => _adbClient.Connect(onAwaitingDeviceAuth: () =>
                SetState(ScrcpySessionState.AwaitingDeviceAuth, "请在 Android 设备上点击允许 USB 调试授权。")), ct)
                .ConfigureAwait(false);

            _syncClient = new AdbSyncClient(_adbClient);

            if (!enableVideoDecoder && !enableAudioPlayer)
            {
                // Standalone file explorer / sync-only mode does not need scrcpy-server video stream
                SetState(ScrcpySessionState.Connected, _adbClient.DeviceBanner);
                return;
            }

            SetState(ScrcpySessionState.DeployingServer, "正在校验 scrcpy-server v5.1...");
            var preferredServer = ScrcpyServerOptions.ServerFor(profile);
            var activeServer = preferredServer;

            await Task.Run(() =>
            {
                try
                {
                    ScrcpyServerOptions.EnsureServerDeployed(
                        _adbClient, _syncClient,
                        () => LoadServerAssetBytes(preferredServer),
                        preferredServer.Sha256, preferredServer.Size, preferredServer.RemotePath);
                }
                catch (FileNotFoundException) when (preferredServer.RemotePath != ScrcpyServerOptions.RemoteServerPath)
                {
                    // Fallback to stock scrcpy-server.jar when custom adaptive jar is neither on device nor bundled locally
                    var stock = ScrcpyServerOptions.ServerFor(profile with { QualityPreset = ScrcpyQualityPreset.Balanced1080p });
                    if (!HasLocalServerAsset(stock))
                        throw;
                    activeServer = stock;
                    ScrcpyServerOptions.EnsureServerDeployed(
                        _adbClient, _syncClient,
                        () => LoadServerAssetBytes(stock),
                        stock.Sha256, stock.Size, stock.RemotePath);
                }
            }, ct).ConfigureAwait(false);

            _activeServerAsset = activeServer;

            var adaptiveDecision = await ProbeAndResolveAdaptiveAsync(profile, ct).ConfigureAwait(false);
            AdaptiveDecision = adaptiveDecision;
            var effectiveProfile = await ApplyInitialAdaptiveResolutionAsync(adaptiveDecision.EffectiveProfile, ct).ConfigureAwait(false);
            var launchProfile = BuildLaunchProfile(effectiveProfile, enableAudioPlayer);
            _videoBudget = adaptiveDecision.IsAdaptiveApplied
                ? new ScrcpyVideoBudget(launchProfile.VideoBitRate, adaptiveDecision.RttMs,
                    profile.ConnectionMode == ScrcpyConnectionMode.SshTunnel, adaptiveDecision.RecentPressure, adaptiveDecision.ProvenRate)
                : null;
            effectiveProfile = await OpenVideoAsync(profile, launchProfile, enableVideoDecoder && allowAutomaticHevc,
                options => ScrcpyProtocolSession.Start(_adbClient, options, controlEnabled: true,
                    serverPath: activeServer.RemotePath, budget: _videoBudget), ct).ConfigureAwait(false);

            ct.ThrowIfCancellationRequested();
            StartMediaAndLoops(effectiveProfile, enableVideoDecoder, enableAudioPlayer);
            ct.ThrowIfCancellationRequested();
        }
        catch (Exception ex)
        {
            Disconnect();
            ct.ThrowIfCancellationRequested();
            SetState(ScrcpySessionState.Error, ex.Message);
            throw;
        }
    }

    public async Task ConnectUsbAsync(
        ScrcpyProfile profile,
        AdbHostBridgeClient? bridge = null,
        bool enableVideoDecoder = true,
        bool enableAudioPlayer = true,
        CancellationToken ct = default,
        bool allowAutomaticHevc = true)
    {
        ArgumentNullException.ThrowIfNull(profile);
        profile.Validate();

        Disconnect();
        _baseProfile = profile;
        UhidDegraded = false;
        SetState(ScrcpySessionState.Connecting, $"正在连接 USB 设备 {profile.Name}...");

        try
        {
            var hostBridge = bridge ?? new AdbHostBridgeClient();
            await hostBridge.EnsureServerStartedAsync(ct).ConfigureAwait(false);

            var serial = profile.UsbSerial;
            if (string.IsNullOrWhiteSpace(serial))
            {
                var devices = await hostBridge.ListDevicesAsync(ct).ConfigureAwait(false);
                var online = devices.FirstOrDefault(d => string.Equals(d.State, "device", StringComparison.OrdinalIgnoreCase));
                if (online is null)
                {
                    if (devices.Any(d => string.Equals(d.State, "unauthorized", StringComparison.OrdinalIgnoreCase)))
                    {
                        SetState(ScrcpySessionState.AwaitingDeviceAuth, "请在 Android 设备上点击允许 USB 调试授权。");
                        throw new IOException("USB 设备未授权调试，请在手机上确认 USB 调试弹窗后重试。");
                    }
                    throw new IOException("未检测到已授权的 USB Android 设备。");
                }
                serial = online.Serial;
            }

            _usbBridge = hostBridge;
            _usbSerial = serial;

            if (!enableVideoDecoder && !enableAudioPlayer)
            {
                SetState(ScrcpySessionState.Connected, serial);
                return;
            }

            SetState(ScrcpySessionState.DeployingServer, "正在通过 USB 部署 scrcpy-server v5.1...");
            var server = ScrcpyServerOptions.ServerFor(profile);
            if (!HasLocalServerAsset(server) && server.RemotePath != ScrcpyServerOptions.RemoteServerPath)
            {
                var stock = ScrcpyServerOptions.ServerFor(profile with { QualityPreset = ScrcpyQualityPreset.Balanced1080p });
                if (HasLocalServerAsset(stock))
                    server = stock;
            }
            _activeServerAsset = server;
            await EnsureUsbServerDeployedAsync(hostBridge, serial, server, ct).ConfigureAwait(false);

            var adaptiveDecision = await ProbeAndResolveAdaptiveAsync(profile, ct).ConfigureAwait(false);
            AdaptiveDecision = adaptiveDecision;
            var effectiveProfile = await ApplyInitialAdaptiveResolutionAsync(adaptiveDecision.EffectiveProfile, ct).ConfigureAwait(false);
            var launchProfile = BuildLaunchProfile(effectiveProfile, enableAudioPlayer);
            effectiveProfile = await OpenVideoAsync(profile, launchProfile, enableVideoDecoder && allowAutomaticHevc,
                options => ScrcpyProtocolSession.StartUsb(hostBridge, serial, options, controlEnabled: true,
                    serverPath: server.RemotePath, ct: ct), ct).ConfigureAwait(false);

            ct.ThrowIfCancellationRequested();
            StartMediaAndLoops(effectiveProfile, enableVideoDecoder, enableAudioPlayer);
            ct.ThrowIfCancellationRequested();
        }
        catch (Exception ex)
        {
            Disconnect();
            ct.ThrowIfCancellationRequested();
            SetState(ScrcpySessionState.Error, ex.Message);
            throw;
        }
    }

    private async Task<ScrcpyProfile> OpenVideoAsync(ScrcpyProfile profile, ScrcpyProfile launch, bool allowAuto,
        Func<ScrcpyProfile, ScrcpyProtocolSession> open, CancellationToken ct)
    {
        _codecTarget = allowAuto && _deviceProbe != null
            ? ScrcpyCodecTrial.GetTarget(profile, _deviceProbe, launch) : null;
        var selected = _codecTarget is { } target && CodecHistory.Approved(target, Environment.TickCount64)
            ? target : null;
        var effective = selected != null ? launch with { VideoCodec = ScrcpyVideoCodec.H265 } : launch;
        try
        {
            _protocol = await Task.Run(() => open(effective), ct).ConfigureAwait(false);
        }
        catch (IOException) when (selected != null && !ct.IsCancellationRequested)
        {
            CodecHistory.Reject(selected, Environment.TickCount64);
            effective = launch;
            selected = null;
            _protocol = await Task.Run(() => open(launch), ct).ConfigureAwait(false);
        }
        _automaticHevc = selected;
        _activeEffectiveProfile = effective;
        if (AdaptiveDecision is { } decision)
            AdaptiveDecision = decision with { EffectiveProfile = effective };
        return effective;
    }

    private static ScrcpyProfile BuildLaunchProfile(ScrcpyProfile effectiveProfile, bool enableAudioPlayer) =>
        (enableAudioPlayer && effectiveProfile.AudioEnabled && effectiveProfile.AudioCodec is not (ScrcpyAudioCodec.Raw or ScrcpyAudioCodec.Opus))
            ? effectiveProfile with { AudioCodec = ScrcpyAudioCodec.Raw }
            : effectiveProfile;

    private void StartMediaAndLoops(ScrcpyProfile profile, bool enableVideoDecoder, bool enableAudioPlayer)
    {
        if (_protocol is not { } session) return;
        var health = new ScrcpyPlaybackHealth();
        health.SessionChanged();

        if (AdaptiveDecision is { IsAdaptiveApplied: true } decision && !string.IsNullOrWhiteSpace(decision.NoticeText))
            NoticeRaised?.Invoke(decision.NoticeText);

        if (profile.InputMode == ScrcpyInputMode.Uhid && !UhidAvailable)
        {
            UhidDegraded = true;
            NoticeRaised?.Invoke("远端设备无 /dev/uhid 权限，已自动降级为 Inject 输入模式。");
        }

        if (_protocol.AudioDegraded)
            NoticeRaised?.Invoke("远端设备不支持音频采集，已自动降级为纯画面模式。");

        var peerMaxData = _adbClient?.PeerMaxData ?? ScrcpyControlDispatcher.DefaultMaxBatchBytes;
        if (_protocol.ControlWriter is not null)
        {
            _controlDispatcher?.Dispose();
            var controlAdbStream = _protocol.ControlAdbStream;
            Func<long>? rttProvider = controlAdbStream is null ? null : () => controlAdbStream.EwmaWriteRttMs;
            _controlDispatcher = new ScrcpyControlDispatcher(
                _protocol.ControlWriter,
                peerMaxData,
                ScrcpyControlDispatcher.DefaultMoveMinIntervalMs,
                rttProvider);
            _controlDispatcher.DispatchError += ex => ControlClosed(session, ex);
            if (profile.VideoSource == ScrcpyVideoSource.Display && profile.InputMode == ScrcpyInputMode.Uhid && UhidAvailable)
                _hardwareKeys = new ScrcpyHardwareKeyboard(_controlDispatcher.EnqueueControl);
        }

        if (enableVideoDecoder)
        {
            _videoDecoder?.Dispose();
            var decoder = new FfmpegLinuxVideoDecoder();
            _videoDecoder = decoder;
            decoder.FrameDecoded += frame =>
            {
                if (!ReferenceEquals(_protocol, session)) return;
                Interlocked.Exchange(ref _lastPicture, Environment.TickCount64);
                health.Presented();
                Interlocked.Increment(ref _videoFramesInWindow);
                VideoFrameReady?.Invoke(frame);
                TelemetryUpdated?.Invoke(decoder.Telemetry);
            };
            decoder.Initialize(session.VideoCodecId, awaitSession: true);
        }

        _audioPlayer?.Dispose();
        _audioPlayer = null;
        if (enableAudioPlayer && _protocol.HasAudio)
        {
            _audioPlayer = new LinuxPulseAudioPlayer();
            _audioPlayer.Start(_protocol.AudioCodecId);
        }

        _streamCts?.Cancel();
        _streamCts?.Dispose();
        _streamCts = new CancellationTokenSource();
        var streamToken = _streamCts.Token;

        _sessionCts = new CancellationTokenSource();
        if (_baseProfile is { QualityPreset: ScrcpyQualityPreset.Auto, VideoSource: ScrcpyVideoSource.Display }
            && AdaptiveDecision is { IsAdaptiveApplied: true, TierCount: > 1 } ad)
        {
            _adaptiveMonitor = new ScrcpyRuntimeAdaptiveMonitor(ad.TierIndex, ad.TierCount,
                ScrcpyAdaptivePolicy.GetLadder(_deviceProbe!), ad.RecentPressure);
            var sessionToken = _sessionCts.Token;
            _adaptiveLoop = Task.Run(() => RunAdaptiveMonitorLoop(sessionToken), sessionToken);
        }

        SetState(ScrcpySessionState.Connected, _protocol.DeviceName);

        if (profile.TurnScreenOff && profile.VideoSource == ScrcpyVideoSource.Display)
        {
            try { SetDisplayPower(false); } catch { }
        }

        var videoDecoder = _videoDecoder;
        _videoLoop = Task.Run(() => RunVideoLoop(session, videoDecoder, health, streamToken), streamToken);
        if (session.AudioReader is not null)
            _audioLoop = Task.Run(() => RunAudioLoop(session, streamToken), streamToken);
        if (session.DeviceMessageReader is not null)
            _controlLoop = Task.Run(() => RunControlLoop(session, streamToken), streamToken);
        _ = MonitorPlaybackAsync(session, videoDecoder, health, streamToken);
    }

    private async Task<ScrcpyAdaptiveDecision> ProbeAndResolveAdaptiveAsync(ScrcpyProfile profile, CancellationToken ct)
    {
        if (profile.VideoSource != ScrcpyVideoSource.Display)
        {
            _deviceProbe = new ScrcpyDeviceProbe(string.Empty, false, 0, Array.Empty<string>(), 0);
            return new ScrcpyAdaptiveDecision(profile, false, false, 0, string.Empty, 0, 1, _deviceProbe);
        }

        var probeSw = Stopwatch.StartNew();
        var probeOutput = string.Empty;
        try
        {
            probeOutput = await ExecShellViaActiveLinkAsync(ScrcpyAdaptivePolicy.ProbeCommand, ct).ConfigureAwait(false);
        }
        catch { }
        probeSw.Stop();

        var openRtt = _adbClient?.LastOpenRttMs ?? 0L;
        var measuredRtt = openRtt > 0 ? openRtt : Math.Max(1L, probeSw.ElapsedMilliseconds);

        var probe = ScrcpyAdaptivePolicy.ParseProbeOutput(probeOutput, measuredRtt);
        _deviceProbe = probe;
        return ReconnectHints.Resolve(profile, probe, Environment.TickCount64);
    }

    private Task<ScrcpyProfile> ApplyInitialAdaptiveResolutionAsync(ScrcpyProfile effectiveProfile, CancellationToken ct)
    {
        if (!effectiveProfile.AdaptiveResolution || effectiveProfile.VideoSource != ScrcpyVideoSource.Display)
            return Task.FromResult(effectiveProfile);
        if (_clientViewportWidthPx <= 0 || _clientViewportHeightPx <= 0 || _deviceProbe is null)
            return Task.FromResult(effectiveProfile);

        var tierMax = ScrcpyServerOptions.EffectiveMaxSize(effectiveProfile);
        var plan = ScrcpyResolutionPlanner.Plan(
            _clientViewportWidthPx,
            _clientViewportHeightPx,
            _deviceProbe,
            tierMax,
            _deviceProbe.DisplayMetrics,
            useVirtualDisplay: true);

        if (plan is null) return Task.FromResult(effectiveProfile);

        _lastAppliedResW = plan.Width;
        _lastAppliedResH = plan.Height;
        NoticeRaised?.Invoke($"自适配虚拟屏：{plan.Width}×{plan.Height} @ {plan.Dpi}dpi");
        return Task.FromResult(effectiveProfile with
        {
            NewDisplayEnabled = true,
            NewDisplaySpec = plan.Spec,
        });
    }

    public Task OnClientViewportChangedAsync(int widthPx, int heightPx)
    {
        if (widthPx <= 0 || heightPx <= 0 || State != ScrcpySessionState.Connected) return Task.CompletedTask;
        _clientViewportWidthPx = widthPx;
        _clientViewportHeightPx = heightPx;

        var profile = _activeEffectiveProfile ?? _baseProfile;
        if (profile is null || profile.VideoSource != ScrcpyVideoSource.Display) return Task.CompletedTask;
        if (!profile.AdaptiveResolution && (!profile.NewDisplayEnabled || !string.IsNullOrWhiteSpace(profile.NewDisplaySpec)))
            return Task.CompletedTask;

        var probe = _deviceProbe ?? new ScrcpyDeviceProbe(string.Empty, false, 0, Array.Empty<string>(), 0);
        var tierMax = ScrcpyServerOptions.EffectiveMaxSize(profile);
        var plan = ScrcpyResolutionPlanner.Plan(widthPx, heightPx, probe, tierMax, probe.DisplayMetrics, useVirtualDisplay: true);
        if (plan is null) return Task.CompletedTask;

        if (Math.Abs(plan.Width - _lastAppliedResW) < 16 && Math.Abs(plan.Height - _lastAppliedResH) < 16)
            return Task.CompletedTask;

        _lastAppliedResW = plan.Width;
        _lastAppliedResH = plan.Height;
        ResizeDisplay(plan.Width, plan.Height);
        return Task.CompletedTask;
    }

    private async Task RunAdaptiveMonitorLoop(CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var budget = _videoBudget;
        AdbStream? lastStream = null;
        long lastAck = 0, lastWindow = 0;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay((int)ScrcpyRuntimeAdaptiveMonitor.EvalIntervalMs, ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested || State != ScrcpySessionState.Connected) break;

                var monitor = _adaptiveMonitor;
                var probe = _deviceProbe;
                var baseProfile = _baseProfile;
                var activeProfile = _activeEffectiveProfile;
                if (monitor is null || probe is null || baseProfile is null || activeProfile is null)
                    continue;

                var frames = Interlocked.Exchange(ref _videoFramesInWindow, 0);
                var session = _protocol;
                if (session == null) continue;
                var now = sw.ElapsedMilliseconds;
                var elapsed = Math.Max(1, now - lastWindow);
                lastWindow = now;
                var fps = frames * 1000.0 / elapsed;
                var traffic = session.Pressure.Sample(elapsed);
                var stream = session.ControlAdbStream;
                if (lastStream != stream)
                {
                    lastStream = stream;
                    lastAck = 0;
                }
                var ack = stream?.AcknowledgedWrites ?? 0;
                var controlRtt = ack != lastAck ? stream!.EwmaWriteRttMs : 0;
                lastAck = ack;
                if (IsRecording)
                {
                    monitor.Reset(monitor.CurrentTierIndex, now, activeProfile.VideoBitRate);
                    continue;
                }
                var decodeLatencyMs = _videoDecoder?.SmoothedDecodeMs ?? 0.0;

                var lastInteraction = Interlocked.Read(ref _lastUserInteractionTicks);
                var sinceInput = lastInteraction > 0
                    ? (Stopwatch.GetTimestamp() - lastInteraction) * 1000.0 / Stopwatch.Frequency
                    : double.MaxValue;
                var ladder = ScrcpyAdaptivePolicy.GetLadder(probe);
                var currentTierMaxRtt = ladder[Math.Clamp(monitor.CurrentTierIndex, 0, ladder.Count - 1)].MaxControlRttMs;

                var sample = new AdaptiveSample(
                    TimestampMs: now,
                    VideoFps: fps,
                    TargetFps: activeProfile.MaxFps,
                    ControlRttMs: controlRtt,
                    DecodeLatencyMs: decodeLatencyMs,
                    BytesPerSec: traffic.ReceivedBps / 8,
                    IsStaticScreen: traffic.Frames == 0,
                    IsInteractiveActive: Volatile.Read(ref _touching) != 0 || sinceInput < 180 || Editing,
                    RecentInput: sinceInput < InteractiveActiveWindowMs,
                    PendingMs: stream?.OldestPendingWriteMs ?? 0,
                    Traffic: traffic,
                    CurrentTierMaxRttMs: currentTierMaxRtt);

                var decision = monitor.Evaluate(sample);
                if (budget != null)
                {
                    var oldCredit = budget.Current;
                    var oldBand = budget.Proven / 1_000_000;
                    var oldWeak = budget.Weak;
                    var limit = budget.Observe(now, monitor.BitRate, controlRtt, sample.PendingMs, traffic);
                    if (session.VideoAdbStream is { UseDelayedAck: true } video && oldCredit != limit)
                        video.LimitVideoCredit(limit);
                    if (oldBand != budget.Proven / 1_000_000 || oldWeak != budget.Weak)
                        ReconnectHints.Remember(baseProfile, probe, AdaptiveDecision?.TierIndex ?? monitor.CurrentTierIndex,
                            Environment.TickCount64, budget.Proven, budget.Weak);
                }
                if (decision.Action == AdaptiveActionKind.Hold && monitor.BitRate == activeProfile.VideoBitRate)
                    continue;
                lock (_gate)
                {
                    if (_sessionCts?.Token != ct || ct.IsCancellationRequested || _protocol != session ||
                        _controlDispatcher is not { } dispatcher || AdaptiveDecision is not { } previous) return;
                    var last = Interlocked.Read(ref _lastUserInteractionTicks);
                    if (IsRecording || (decision.Action != AdaptiveActionKind.Hold &&
                        (Volatile.Read(ref _touching) != 0 || Editing ||
                         (last > 0 && Stopwatch.GetTimestamp() - last < Stopwatch.Frequency * 0.18))))
                    {
                        monitor.Reset(previous.TierIndex, now, activeProfile.VideoBitRate);
                        continue;
                    }
                    var next = ScrcpyAdaptivePolicy.ResolveTier(activeProfile,
                        probe with { RttMs = controlRtt > 0 ? controlRtt : previous.RttMs },
                        monitor.CurrentTierIndex, monitor.BitRate,
                        activeProfile.NewDisplayEnabled || activeProfile.AdaptiveResolution ? activeProfile.MaxSize : null);
                    var effective = next.EffectiveProfile;
                    var format = effective.MaxFps != activeProfile.MaxFps || effective.MaxSize != activeProfile.MaxSize;
                    // Only send TypeVideoTune (0x70) when connected to the live-adaptive server
                    bool supportsLiveTune = _activeServerAsset?.RemotePath != ScrcpyServerOptions.RemoteServerPath;
                    if (supportsLiveTune && (format || effective.VideoBitRate != activeProfile.VideoBitRate) &&
                        !dispatcher.EnqueueControl(ScrcpyControlWriter.EncodeVideoTune(effective.VideoBitRate,
                            format ? effective.MaxSize : 0, format ? effective.MaxFps : 0))) return;
                    _activeEffectiveProfile = effective;
                    AdaptiveDecision = next;
                    if (decision.Action != AdaptiveActionKind.Hold)
                        ReconnectHints.Remember(baseProfile, probe, monitor.CurrentTierIndex, Environment.TickCount64,
                            budget?.Proven ?? 0, budget?.Weak ?? false);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception) when (ct.IsCancellationRequested) { }
        catch (Exception)
        {
            NoticeRaised?.Invoke("画质自适应已暂停，连接保持当前画质。");
        }
    }

    private async Task EnsureUsbServerDeployedAsync(AdbHostBridgeClient bridge, string serial,
        ScrcpyServerOptions.ServerAsset server, CancellationToken ct)
    {
        var hashOut = string.Empty;
        try
        {
            hashOut = await ExecShellViaActiveLinkAsync(
                $"sha256sum {server.RemotePath} 2>/dev/null || toybox sha256sum {server.RemotePath} 2>/dev/null",
                ct).ConfigureAwait(false);
        }
        catch { }

        if (hashOut.Trim().StartsWith(server.Sha256, StringComparison.OrdinalIgnoreCase))
            return;

        var tmpPath = Path.Combine(Path.GetTempPath(), $"rdpsync-scrcpy-server-{Guid.NewGuid():N}.jar");
        try
        {
            var data = LoadServerAssetBytes(server);
            ScrcpyServerOptions.VerifyServer(data, server.Sha256, server.Size);
            await File.WriteAllBytesAsync(tmpPath, data, ct).ConfigureAwait(false);
            await RunUsbAdbPushAsync(bridge, serial, tmpPath, server.RemotePath, ct).ConfigureAwait(false);
        }
        finally
        {
            try { File.Delete(tmpPath); } catch { }
        }
    }

    private static async Task RunUsbAdbPushAsync(AdbHostBridgeClient bridge, string serial, string localPath, string remotePath, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = bridge.AdbExecutablePath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("-s");
        psi.ArgumentList.Add(serial);
        psi.ArgumentList.Add("push");
        psi.ArgumentList.Add(localPath);
        psi.ArgumentList.Add(remotePath);
        using var proc = Process.Start(psi) ?? throw new IOException("Failed to start adb push.");
        var stderr = await proc.StandardError.ReadToEndAsync(ct).ConfigureAwait(false);
        await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        if (proc.ExitCode != 0)
            throw new IOException($"USB adb push failed (exit {proc.ExitCode}): {stderr.Trim()}");
    }

    public async Task<string> ExecShellViaActiveLinkAsync(string command, CancellationToken ct = default)
    {
        if (_adbClient is not null)
            return await Task.Run(() => _adbClient.ExecShell(command), ct).ConfigureAwait(false);

        if (_usbBridge is not null && !string.IsNullOrWhiteSpace(_usbSerial))
        {
            using var tcp = await _usbBridge.OpenServerServiceAsync(_usbSerial, $"shell:{command}", ct).ConfigureAwait(false);
            using var sr = new StreamReader(tcp.GetStream(), System.Text.Encoding.UTF8, leaveOpen: true);
            return await sr.ReadToEndAsync(ct).ConfigureAwait(false);
        }

        throw new InvalidOperationException("ADB client is not connected.");
    }

    public void SetImeComposing(bool active)
    {
        if (active || _composing) Interlocked.Exchange(ref _lastEditingTicks, Stopwatch.GetTimestamp());
        _composing = active;
    }

    private bool Editing => _composing ||
        Stopwatch.GetElapsedTime(Interlocked.Read(ref _lastEditingTicks)).TotalMilliseconds < 1200;

    private void MarkUserInteraction() =>
        Interlocked.Exchange(ref _lastUserInteractionTicks, Stopwatch.GetTimestamp());

    public static string QuotePosixArg(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
    }

    private void DispatchControl(byte[] payload) => _controlDispatcher?.EnqueueControl(payload);

    public bool FlushPendingControls(int timeoutMs = 1500) => _controlDispatcher?.Flush(timeoutMs) ?? false;

    public void SendTouch(int action, long pointerId, int x, int y, int width, int height, float pressure = 1f, int actionButton = 0, int buttons = 0)
    {
        var dispatcher = _controlDispatcher;
        if (dispatcher is null) return;
        MarkUserInteraction();
        if (action != ActionMove)
        {
            lock (_activePointers)
            {
                if (action == 0) _activePointers.Add(pointerId);
                else _activePointers.Remove(pointerId);
                Volatile.Write(ref _touching, _activePointers.Count);
            }
        }
        var payload = ScrcpyControlWriter.EncodeInjectTouchEvent(action, pointerId, x, y, width, height, pressure, actionButton, buttons);
        if (action == ActionMove)
            dispatcher.EnqueueTouchMove(pointerId, payload);
        else
            dispatcher.EnqueueControl(payload);
    }

    public void SendScroll(int x, int y, int width, int height, float hScroll, float vScroll, int buttons = 0)
    {
        MarkUserInteraction();
        DispatchControl(ScrcpyControlWriter.EncodeInjectScrollEvent(x, y, width, height, hScroll, vScroll, buttons));
    }

    public void SendKeycode(int action, int keycode, int repeat = 0, int metastate = 0)
    {
        MarkUserInteraction();
        if (_hardwareKeys?.Send(action, keycode, metastate) == true) return;
        DispatchControl(ScrcpyControlWriter.EncodeInjectKeycode(action, keycode, repeat, metastate));
    }

    public bool SendTextOrUnicode(string text)
    {
        Interlocked.Exchange(ref _lastEditingTicks, Stopwatch.GetTimestamp());
        MarkUserInteraction();
        if (ScrcpyControlWriter.CanInjectText(text))
        {
            DispatchControl(ScrcpyControlWriter.EncodeInjectText(text));
            return false;
        }
        var seq = _protocol?.ControlWriter?.NextClipboardSequence() ?? DateTime.UtcNow.Ticks;
        SetClipboard(seq, text, paste: true);
        return true;
    }

    public void SetClipboard(long sequence, string text, bool paste = false)
    {
        if (!ScrcpyControlWriter.FitsClipboard(text))
        {
            if (paste) NoticeRaised?.Invoke("内容超出 256 KB 剪贴板上限，请分段粘贴。");
            return;
        }
        if (paste) MarkUserInteraction();
        DispatchControl(ScrcpyControlWriter.EncodeSetClipboard(sequence, text, paste));
    }

    public void ResizeDisplay(int width, int height) =>
        DispatchControl(ScrcpyControlWriter.EncodeResizeDisplay(width, height));

    public void BackOrScreenOn(int action) => DispatchControl(ScrcpyControlWriter.EncodeBackOrScreenOn(action));
    public void ExpandSettingsPanel() => DispatchControl(ScrcpyControlWriter.EncodeExpandSettingsPanel());
    public void ExpandNotificationPanel() => DispatchControl(ScrcpyControlWriter.EncodeExpandNotificationPanel());
    public void CollapsePanels() => DispatchControl(ScrcpyControlWriter.EncodeCollapsePanels());
    public void SetDisplayPower(bool on) => DispatchControl(ScrcpyControlWriter.EncodeSetDisplayPower(on));
    public void RotateDevice() => DispatchControl(ScrcpyControlWriter.EncodeRotateDevice());
    public void ResetVideo() => DispatchControl(ScrcpyControlWriter.EncodeResetVideo());
    public void CameraSetTorch(bool enabled) => DispatchControl(ScrcpyControlWriter.EncodeCameraSetTorch(enabled));
    public void CameraZoomIn() => DispatchControl(ScrcpyControlWriter.EncodeCameraZoomIn());
    public void CameraZoomOut() => DispatchControl(ScrcpyControlWriter.EncodeCameraZoomOut());
    public void StartApp(string name) => DispatchControl(ScrcpyControlWriter.EncodeStartApp(name));
    public void ScanFile(string path) => DispatchControl(ScrcpyControlWriter.EncodeScanFile(path));

    public void UhidCreate(int id, int vendorId, int productId, string name, byte[] reportDesc)
    {
        if (_deviceProbe is { UhidAvailable: false })
        {
            UhidDegraded = true;
            return;
        }
        DispatchControl(ScrcpyControlWriter.EncodeUhidCreate(id, vendorId, productId, name, reportDesc));
    }

    public void UhidInput(int id, byte[] data)
    {
        if (UhidDegraded) return;
        DispatchControl(ScrcpyControlWriter.EncodeUhidInput(id, data));
    }

    public void UhidDestroy(int id)
    {
        if (UhidDegraded) return;
        DispatchControl(ScrcpyControlWriter.EncodeUhidDestroy(id));
    }

    public string StartRecording(string? outputPath = null)
    {
        lock (_gate)
        {
            if (_protocol is null) throw new InvalidOperationException("Not connected.");
            if (_recorder is { IsRecording: true }) return _recorder.OutputPath;
            var baseDir = _paths != null ? Path.Combine(_paths.DataDir, "recordings") : null;
            var target = outputPath ?? ScrcpyMp4Recorder.BuildDefaultRecordingPath(_protocol.DeviceName, baseDir);
            var w = _videoDecoder?.Width ?? 1080;
            var h = _videoDecoder?.Height ?? 1920;
            _recorder = new ScrcpyMp4Recorder(target, w, h, _protocol.VideoCodecId);
            _recorder.Start();
            return target;
        }
    }

    public string? StopRecording()
    {
        lock (_gate)
        {
            if (_recorder is null) return null;
            var path = _recorder.OutputPath;
            _recorder.Finish();
            _recorder = null;
            return path;
        }
    }

    public Task<IReadOnlyList<AdbDirEntry>> ListFilesAsync(string remotePath, CancellationToken ct = default) =>
        Task.Run(() => EnsureSyncClient().List(remotePath), ct);

    public Task<long> PushFileAsync(string remotePath, Stream input, long totalBytes = -1L, Action<long, long>? onProgress = null, CancellationToken ct = default) =>
        Task.Run(() => EnsureSyncClient().Push(remotePath, input, totalBytes: totalBytes, onProgress: onProgress), ct);

    public Task<long> PullFileAsync(string remotePath, Stream output, Action<long>? onProgress = null, CancellationToken ct = default) =>
        Task.Run(() => EnsureSyncClient().Pull(remotePath, output, onProgress), ct);

    public Task<ApkInstallResult> InstallApkAsync(Stream apkStream, long size = -1L, Action<long, long>? onProgress = null, CancellationToken ct = default) =>
        Task.Run(() => EnsureSyncClient().InstallApk(apkStream, size, onProgress), ct);

    public async Task MkdirAsync(string remotePath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(remotePath)) throw new ArgumentException("Remote path is required.", nameof(remotePath));
        var output = await ExecShellViaActiveLinkAsync($"mkdir -p -- {QuotePosixArg(remotePath)}", ct).ConfigureAwait(false);
        if (output.Contains("Permission denied", StringComparison.OrdinalIgnoreCase) ||
            output.Contains("Read-only file system", StringComparison.OrdinalIgnoreCase))
            throw new IOException(output.Trim());
    }

    public async Task RenameAsync(string oldPath, string newPath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(oldPath)) throw new ArgumentException("Old path is required.", nameof(oldPath));
        if (string.IsNullOrWhiteSpace(newPath)) throw new ArgumentException("New path is required.", nameof(newPath));
        var output = await ExecShellViaActiveLinkAsync($"mv -- {QuotePosixArg(oldPath)} {QuotePosixArg(newPath)}", ct).ConfigureAwait(false);
        if (output.Contains("No such file", StringComparison.OrdinalIgnoreCase) ||
            output.Contains("Permission denied", StringComparison.OrdinalIgnoreCase))
            throw new IOException(output.Trim());
    }

    public async Task DeleteAsync(string remotePath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(remotePath) || remotePath.Trim() == "/")
            throw new ArgumentException("Refusing to delete empty or root path.", nameof(remotePath));
        var output = await ExecShellViaActiveLinkAsync($"rm -rf -- {QuotePosixArg(remotePath)}", ct).ConfigureAwait(false);
        if (output.Contains("Permission denied", StringComparison.OrdinalIgnoreCase) ||
            output.Contains("Read-only file system", StringComparison.OrdinalIgnoreCase))
            throw new IOException(output.Trim());
    }

    public async Task<IReadOnlyList<ScrcpyAppInfo>> QueryAppsAsync(CancellationToken ct = default)
    {
        var serverPath = _activeServerAsset?.RemotePath ?? ScrcpyServerOptions.RemoteServerPath;
        try
        {
            var output = await ExecShellViaActiveLinkAsync(ScrcpyServerOptions.BuildQueryCommand("list_apps", serverPath), ct).ConfigureAwait(false);
            var parsed = ScrcpyInfoParsers.ParseApps(output);
            if (parsed.Count > 0) return parsed;
        }
        catch { }

        var pmOut = await ExecShellViaActiveLinkAsync("pm list packages", ct).ConfigureAwait(false);
        return ScrcpyInfoParsers.ParseApps(pmOut);
    }

    public async Task<IReadOnlyList<ScrcpyCameraInfo>> QueryCamerasAsync(CancellationToken ct = default)
    {
        var serverPath = _activeServerAsset?.RemotePath ?? ScrcpyServerOptions.RemoteServerPath;
        var output = await ExecShellViaActiveLinkAsync(ScrcpyServerOptions.BuildQueryCommand("list_cameras", serverPath), ct).ConfigureAwait(false);
        return ScrcpyInfoParsers.ParseCameras(output);
    }

    public async Task<IReadOnlyList<ScrcpyDisplayInfo>> QueryDisplaysAsync(CancellationToken ct = default)
    {
        var serverPath = _activeServerAsset?.RemotePath ?? ScrcpyServerOptions.RemoteServerPath;
        var output = await ExecShellViaActiveLinkAsync(ScrcpyServerOptions.BuildQueryCommand("list_displays", serverPath), ct).ConfigureAwait(false);
        return ScrcpyInfoParsers.ParseDisplays(output);
    }

    public void Disconnect()
    {
        CancellationTokenSource? sessionCts;
        CancellationTokenSource? streamCts;
        ScrcpyControlDispatcher? controlDispatcher;
        ScrcpyMp4Recorder? recorder;
        ScrcpyProtocolSession? protocol;
        LinuxPulseAudioPlayer? audioPlayer;
        FfmpegLinuxVideoDecoder? videoDecoder;
        AdbClient? adbClient;
        IAdbTransport? transport;
        AdbKeyPair? keyPair;

        lock (_gate)
        {
            _hardwareKeys = null;
            sessionCts = _sessionCts;
            _sessionCts = null;
            streamCts = _streamCts;
            _streamCts = null;
            controlDispatcher = _controlDispatcher;
            _controlDispatcher = null;
            recorder = _recorder;
            _recorder = null;
            protocol = _protocol;
            _protocol = null;
            audioPlayer = _audioPlayer;
            _audioPlayer = null;
            videoDecoder = _videoDecoder;
            _videoDecoder = null;

            adbClient = _adbClient;
            _adbClient = null;
            _syncClient = null;
            _usbBridge = null;
            _usbSerial = null;
            transport = _transport;
            _transport = null;
            keyPair = _keyPair;
            _keyPair = null;
            _adaptiveMonitor = null;
            _codecTarget = null;
            _automaticHevc = null;
            Interlocked.Exchange(ref _lastPicture, 0);
            _videoBudget = null;
            lock (_activePointers) _activePointers.Clear();
            Volatile.Write(ref _touching, 0);
            Interlocked.Exchange(ref _lastUserInteractionTicks, 0L);
            _composing = false;
            Interlocked.Exchange(ref _lastEditingTicks, 0L);
            _lastAppliedResW = 0;
            _lastAppliedResH = 0;
        }

        try { sessionCts?.Cancel(); } catch { }
        try { streamCts?.Cancel(); } catch { }
        SetState(ScrcpySessionState.Disconnected, null);

        var hasResources = controlDispatcher is not null ||
            recorder is not null ||
            protocol is not null ||
            audioPlayer is not null ||
            videoDecoder is not null ||
            adbClient is not null ||
            transport is not null ||
            keyPair is not null ||
            streamCts is not null ||
            sessionCts is not null;

        if (!hasResources) return;

        _ = Task.Run(() =>
        {
            try { controlDispatcher?.Dispose(); } catch { }
            try { recorder?.Finish(); } catch { }
            try { protocol?.Dispose(); } catch { }
            try { audioPlayer?.Dispose(); } catch { }
            try { videoDecoder?.Dispose(); } catch { }
            try { adbClient?.Dispose(); } catch { }
            try { transport?.Dispose(); } catch { }
            try { keyPair?.Dispose(); } catch { }
            try { streamCts?.Dispose(); } catch { }
            try { sessionCts?.Dispose(); } catch { }
        });
    }

    private void ControlClosed(ScrcpyProtocolSession session, Exception cause) =>
        StreamFailed(session, cause.Message, videoError: Interlocked.Read(ref _lastPicture) == 0);

    private void StreamFailed(ScrcpyProtocolSession session, string error, bool videoError = false)
    {
        ScrcpyCodecTrial.Target? retryHevcTarget = null;
        lock (_gate)
        {
            if (!ReferenceEquals(_protocol, session) || _streamCts?.IsCancellationRequested == true) return;
            if (videoError && _automaticHevc is { } selected)
                retryHevcTarget = selected;
        }
        if (retryHevcTarget is { } rejected)
        {
            CodecHistory.Reject(rejected, Environment.TickCount64);
            Disconnect();
            SetState(ScrcpySessionState.RetryingAvc, null);
            return;
        }
        Disconnect();
        SetState(ScrcpySessionState.Error, error);
    }

    private async Task MonitorPlaybackAsync(ScrcpyProtocolSession session, FfmpegLinuxVideoDecoder? decoder,
        ScrcpyPlaybackHealth health, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && ReferenceEquals(_protocol, session))
            {
                await Task.Delay(250, ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested || !ReferenceEquals(_protocol, session)) return;
                if (session.ControlAdbStream is { } control && session.Pressure.ControlTimedOut(
                        Environment.TickCount64, control.OldestPendingWriteMs, control.AcknowledgedWrites))
                {
                    StreamFailed(session, "控制通道长时间没有响应，请重新连接。");
                    return;
                }
                var action = health.Evaluate(Environment.TickCount64, decoder != null && session.ControlWriter != null);
                if (action == ScrcpyPlaybackHealth.Action.ResetVideo)
                {
                    decoder?.InvalidateDecoder();
                    ResetVideo();
                }
                else if (action == ScrcpyPlaybackHealth.Action.RetryConnection)
                {
                    StreamFailed(session, "视频解码无响应，请重新连接。", videoError: true);
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { StreamFailed(session, ex.Message); }
    }

    private void RunVideoLoop(ScrcpyProtocolSession session, FfmpegLinuxVideoDecoder? decoder,
        ScrcpyPlaybackHealth health, CancellationToken ct)
    {
        try
        {
            var reader = session.VideoReader;
            var awaitSession = false;
            while (!ct.IsCancellationRequested)
            {
                var packet = reader.ReadNext() ?? throw new EndOfStreamException("视频通道已关闭。");
                if (ct.IsCancellationRequested || !ReferenceEquals(session, _protocol)) return;
                switch (packet)
                {
                    case ScrcpyPacket.Session s:
                        session.Pressure.ResetVideo();
                        health.SessionChanged();
                        awaitSession = false;
                        decoder?.HandleSessionChange(s.Width, s.Height);
                        lock (_gate) { _recorder?.UpdateDimensions(s.Width, s.Height); }
                        break;
                    case ScrcpyPacket.Config c:
                        decoder?.HandleConfig(c.Data);
                        lock (_gate) { _recorder?.WriteConfig(c.Data); }
                        break;
                    case ScrcpyPacket.Frame f:
                        session.Pressure.Received(Environment.TickCount64, f.PtsUs, f.Data.Length);
                        lock (_gate) { _recorder?.WriteFrame(f); }
                        if (decoder is null || awaitSession) break;
                        health.Received(Environment.TickCount64);
                        try
                        {
                            decoder.DecodeFrame(f);
                        }
                        catch (IOException) when (_automaticHevc == null)
                        {
                            awaitSession = true;
                            health.ReferencesLost();
                        }
                        break;
                }
            }
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
                StreamFailed(session, ex.Message, videoError: ex is not IOException || Interlocked.Read(ref _lastPicture) == 0);
        }
    }

    private void RunAudioLoop(ScrcpyProtocolSession session, CancellationToken ct)
    {
        try
        {
            var reader = session.AudioReader;
            if (reader is null) return;
            while (!ct.IsCancellationRequested)
            {
                var packet = reader.ReadNext();
                if (packet is null || ct.IsCancellationRequested || !ReferenceEquals(session, _protocol)) break;
                if (packet is ScrcpyPacket.Frame f)
                    _audioPlayer?.WriteAudioPacket(f);
            }
        }
        catch (Exception) when (ct.IsCancellationRequested || !ReferenceEquals(session, _protocol)) { }
        catch (Exception)
        {
            NoticeRaised?.Invoke("音频播放已中断，画面和操作不受影响。");
        }
    }

    private void RunControlLoop(ScrcpyProtocolSession session, CancellationToken ct)
    {
        try
        {
            var reader = session.DeviceMessageReader;
            if (reader is null) return;
            while (!ct.IsCancellationRequested)
            {
                var msg = reader.ReadNext();
                if (msg is null) throw new EndOfStreamException("控制通道已关闭。");
                if (ct.IsCancellationRequested || !ReferenceEquals(session, _protocol)) return;
                if (msg is ScrcpyDeviceMessage.Clipboard clip)
                    RemoteClipboardReceived?.Invoke(clip.Text);
            }
        }
        catch (Exception ex) { if (!ct.IsCancellationRequested) ControlClosed(session, ex); }
    }

    private AdbSyncClient EnsureSyncClient() =>
        _syncClient ?? throw new InvalidOperationException("ADB sync client is not connected.");

    private void SetState(ScrcpySessionState state, string? detail)
    {
        State = state;
        StateChanged?.Invoke(state, detail);
    }

    public void Dispose() => Disconnect();
}

// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using _1RM.Service.Scrcpy.Protocol;

namespace _1RM.Service.Scrcpy.Media;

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
/// Windows native Media Foundation (<c>mfplat.dll</c> / <c>IMFTransform</c>) H.264 / H.265 video decoder
/// with dynamic <c>Session(w, h)</c> and <c>Config</c> (SPS/PPS) re-initialization and fast
/// <c>NV12 -&gt; BGRA32</c> conversion ready for WPF <c>WriteableBitmap</c> BackBuffer.
/// Zero GPL or FFmpeg dependencies.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class MediaFoundationVideoDecoder : IDisposable
{
    // Well-known Media Foundation GUIDs
    private static readonly Guid ClsidMsH264DecoderMft = new("62CE7E72-4C71-4D20-B15D-452831A87D9D");
    private static readonly Guid MftCategoryVideoDecoder = new("D6C02D4B-6833-45B4-971A-05A4B04BAB91");
    private static readonly Guid MfMediaTypeVideo = new("73646976-0000-0010-8000-00AA00389B71");
    private static readonly Guid MfVideoFormatH264 = new("34363248-0000-0010-8000-00AA00389B71");
    private static readonly Guid MfVideoFormatHevc = new("43564548-0000-0010-8000-00AA00389B71");
    private static readonly Guid MfVideoFormatNv12 = new("3231564E-0000-0010-8000-00AA00389B71");

    private static readonly Guid MfMtMajorType = new("48EBA18E-F8C9-4687-BF11-0A74C9F96A8F");
    private static readonly Guid MfMtSubtype = new("F7E34C9A-42E8-4714-B74B-CB29D72C35E5");
    private static readonly Guid MfMtFrameSize = new("1652C33D-D6B2-4012-B834-72030849A37D");
    private static readonly Guid MfMtDefaultStride = new("644B4E48-1E02-4516-B0EB-C01CA9D49AC6");
    private static readonly Guid MfMtMinimumDisplayAperture = new("D7388766-18FE-48C6-A177-EE894867C8C4");
    private static readonly Guid MfMtInterlaceMode = new("E2724BB8-E676-4806-B4B2-A8D6EFB44CCD");
    private static readonly Guid CodecApiAvLowLatencyMode = new("9C27891A-ED7A-40E1-88E8-B22727A024EE");

    private const uint MfVersion = 0x00020070;
    private const uint MfStartupNosocket = 1;
    private const uint MftEnumFlagSyncMft = 0x00000001;
    private const uint MftEnumFlagAsyncMft = 0x00000002;
    private const uint MftEnumFlagHardware = 0x00000004;
    private const uint MftEnumFlagLocalMft = 0x00000010;
    private const uint MftEnumFlagSortAndFilter = 0x00000040;

    private const uint MftMessageCommandFlush = 0x00000000;
    private const uint MftMessageNotifyBeginStreaming = 0x10000000;
    private const uint MftMessageNotifyStartOfStream = 0x10000003;
    private const int MfENotAccepting = unchecked((int)0xC00D36B5);
    private const int MfETransformNeedMoreInput = unchecked((int)0xC00D6D72);
    private const int MfETransformStreamChange = unchecked((int)0xC00D6D61);

    private readonly object _gate = new();
    private IMFTransform? _decoder;
    private bool _mfStarted;
    private bool _disposed;
    private int _codecId = ScrcpyCodecIds.H264;
    private int _width = 1080;
    private int _height = 1920;
    private bool _hasAuthoritativeSessionSize;
    private int _codedWidth = 1080;
    private int _codedHeight = 1920;
    private int _nv12Stride = 1080;
    private byte[]? _lastConfig;
    private readonly byte[][] _bgraBuffers = { Array.Empty<byte>(), Array.Empty<byte>() };
    private int _bgraBufferIndex;

    // Telemetry
    private long _framesDecoded;
    private long _lastDecodedTicks;
    private long _fpsWindowStartTicks = Stopwatch.GetTimestamp();
    private int _fpsWindowFrames;
    private double _currentFps;
    private double _lastDecodeLatencyMs;
    private double _smoothedDecodeMs;
    // Keep telemetry's instantaneous value for diagnostics. Sample every decoded
    // frame, not just whichever frame happens to coincide with a monitor tick.
    internal double SmoothedDecodeMs => System.Threading.Volatile.Read(ref _smoothedDecodeMs);
    internal static double SmoothLatency(double mean, double ms) =>
        mean <= 0 ? ms : mean + (ms - mean) / 8.0;


    public int Width => _width;
    public int Height => _height;
    public int CodecId => _codecId;
    public bool HevcFallbackHint { get; private set; }

    public ScrcpyMediaTelemetry Telemetry => new(
        Width: _width,
        Height: _height,
        Fps: Stopwatch.GetTimestamp() - System.Threading.Interlocked.Read(ref _lastDecodedTicks) >
            Stopwatch.Frequency * 1.5 ? 0 : _currentFps,
        FramesDecoded: _framesDecoded,
        LastDecodeLatencyMs: _lastDecodeLatencyMs,
        CodecName: ScrcpyCodecIds.NameOf(_codecId),
        UsingFallbackHint: HevcFallbackHint);

    public event Action<DecodedVideoFrame>? FrameDecoded;

    /// <summary>
    /// Probes whether Windows has an installed HEVC/H.265 Media Foundation decoder MFT.
    /// </summary>
    public static bool IsHevcDecoderAvailable() => HasHevcDecoder(false);

    // A hardware MFT alone does not prove the synchronous playback path is fast.
    // Require hardware capability AND actual output timings from that exact path.
    internal static bool HasHardwareHevcDecoder() => HasHevcDecoder(true);
    private static bool HasHevcDecoder(bool hardwareOnly)
    {
        if (!OperatingSystem.IsWindows()) return false;
        var started = MFStartup(MfVersion, MfStartupNosocket) == 0;
        try
        {
            var inputType = new MftRegisterTypeInfo
            {
                GuidMajorType = MfMediaTypeVideo,
                GuidSubtype = MfVideoFormatHevc,
            };
            var hr = MFTEnumEx(
                MftCategoryVideoDecoder,
                hardwareOnly ? MftEnumFlagHardware | MftEnumFlagSortAndFilter :
                    MftEnumFlagSyncMft | MftEnumFlagAsyncMft | MftEnumFlagHardware | MftEnumFlagLocalMft | MftEnumFlagSortAndFilter,
                ref inputType,
                IntPtr.Zero,
                out var activatesPtr,
                out var count);
            if (hr != 0 || count == 0 || activatesPtr == IntPtr.Zero)
                return false;

            try
            {
                for (var i = 0; i < count; i++)
                {
                    var unk = Marshal.ReadIntPtr(activatesPtr, i * IntPtr.Size);
                    if (unk != IntPtr.Zero) Marshal.Release(unk);
                }
            }
            finally
            {
                Marshal.FreeCoTaskMem(activatesPtr);
            }
            return count > 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (started) MFShutdown();
        }
    }

    public void Initialize(int codecId, int width = 1080, int height = 1920, bool awaitSession = false)
    {
        lock (_gate)
        {
            _codecId = codecId;
            _width = Math.Max(16, width);
            _height = Math.Max(16, height);
            _lastConfig = null;
            _hasAuthoritativeSessionSize = false;
            _codedWidth = _width;
            _codedHeight = _height;
            _nv12Stride = _width;
            HevcFallbackHint = false;
            _smoothedDecodeMs = 0;

            if (!_mfStarted)
            {
                var hr = MFStartup(MfVersion, MfStartupNosocket);
                if (hr != 0)
                    Marshal.ThrowExceptionForHR(hr);
                _mfStarted = true;
            }

            if (!awaitSession) RebuildTransformLocked();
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
            _hasAuthoritativeSessionSize = true;
            if (changed || _decoder is null || _rebuildOnSession)
            {
                _codedWidth = width;
                _codedHeight = height;
                _nv12Stride = width;
                _rebuildOnSession = false;
                RebuildTransformLocked();
            }
            else
            {
                Marshal.ThrowExceptionForHR(_decoder.ProcessMessage(MftMessageCommandFlush, IntPtr.Zero));
                Marshal.ThrowExceptionForHR(_decoder.ProcessMessage(MftMessageNotifyStartOfStream, IntPtr.Zero));
            }
        }
    }

    private volatile bool _rebuildOnSession;
    public void InvalidateDecoder() => _rebuildOnSession = true;

    public void HandleConfig(byte[] configData)
    {
        if (configData is null || configData.Length == 0) return;
        lock (_gate)
        {
            if (_disposed) return;
            // SPS/PPS belongs in the first complete access unit. A separate,
            // timestamp-zero sample may be mistaken for another picture.
            _lastConfig = (byte[])configData.Clone();
        }
    }

    public bool DecodeFrame(ScrcpyPacket.Frame frame)
    {
        if (frame is null || frame.Data.Length == 0) return false;
        var sw = Stopwatch.StartNew();
        lock (_gate)
        {
            if (_disposed || _decoder is null) return false;

            if (frame.IsKeyFrame && _lastConfig is { Length: > 0 })
            {
                var combined = new byte[_lastConfig.Length + frame.Data.Length];
                Buffer.BlockCopy(_lastConfig, 0, combined, 0, _lastConfig.Length);
                Buffer.BlockCopy(frame.Data, 0, combined, _lastConfig.Length, frame.Data.Length);
                FeedSampleLocked(combined, frame.PtsUs, sw);
            }
            else
            {
                FeedSampleLocked(frame.Data, frame.PtsUs, sw);
            }

            var produced = DrainOutputLocked(frame.PtsUs, sw);
            return produced;
        }
    }

    private void RebuildTransformLocked()
    {
        ReleaseTransformLocked();

        if (_codecId == ScrcpyCodecIds.H265)
        {
            _decoder = TryCreateHevcTransform();
            if (_decoder is null)
            {
                HevcFallbackHint = true;
                throw new NotSupportedException(
                    "Windows HEVC Video Extension (H.265 MFT) is not installed. Switch the profile video codec to H.264.");
            }
        }
        else if (_codecId == ScrcpyCodecIds.H264)
        {
            var type = Type.GetTypeFromCLSID(ClsidMsH264DecoderMft)
                ?? throw new NotSupportedException("Windows H.264 Media Foundation Decoder MFT is unavailable.");
            _decoder = (IMFTransform)(Activator.CreateInstance(type)
                ?? throw new NotSupportedException("Failed to instantiate Windows H.264 Decoder MFT."));
        }
        else
        {
            throw new NotSupportedException(
                $"Video codec '{ScrcpyCodecIds.NameOf(_codecId)}' is not supported by the native Windows Media Foundation decoder. Use H.264 or H.265.");
        }

        TryEnableLowLatencyLocked(_decoder);
        ConfigureTypesLocked(_decoder);
        _decoder.ProcessMessage(MftMessageNotifyBeginStreaming, IntPtr.Zero);
        _decoder.ProcessMessage(MftMessageNotifyStartOfStream, IntPtr.Zero);
    }

    private static void TryEnableLowLatencyLocked(IMFTransform decoder)
    {
        try
        {
            if (decoder.GetAttributes(out var attrs) == 0 && attrs is not null)
            {
                try
                {
                    attrs.SetUINT32(CodecApiAvLowLatencyMode, 1u);
                }
                finally
                {
                    Marshal.ReleaseComObject(attrs);
                }
            }
        }
        catch
        {
            // Optional MFT low-latency attribute; safely ignore if unsupported by the driver/MFT
        }
    }

    private static IMFTransform? TryCreateHevcTransform()
    {
        var inputType = new MftRegisterTypeInfo
        {
            GuidMajorType = MfMediaTypeVideo,
            GuidSubtype = MfVideoFormatHevc,
        };
        var hr = MFTEnumEx(
            MftCategoryVideoDecoder,
            MftEnumFlagSyncMft | MftEnumFlagLocalMft | MftEnumFlagSortAndFilter,
            ref inputType,
            IntPtr.Zero,
            out var activatesPtr,
            out var count);
        if (hr != 0 || count == 0 || activatesPtr == IntPtr.Zero) return null;

        try
        {
            for (var i = 0; i < count; i++)
            {
                var unk = Marshal.ReadIntPtr(activatesPtr, i * IntPtr.Size);
                if (unk == IntPtr.Zero) continue;
                var activate = (IMFActivate)Marshal.GetObjectForIUnknown(unk);
                try
                {
                    var iidTransform = typeof(IMFTransform).GUID;
                    if (activate.ActivateObject(ref iidTransform, out var obj) == 0 && obj is IMFTransform mft)
                        return mft;
                }
                catch { }
                finally
                {
                    Marshal.ReleaseComObject(activate);
                }
            }
            return null;
        }
        finally
        {
            // MFTEnumEx returns one owned reference per element, including untried
            // activations after a successful early return.
            for (var i = 0; i < count; i++)
            {
                var unk = Marshal.ReadIntPtr(activatesPtr, i * IntPtr.Size);
                if (unk != IntPtr.Zero) Marshal.Release(unk);
            }
            Marshal.FreeCoTaskMem(activatesPtr);
        }
    }

    private void ConfigureTypesLocked(IMFTransform decoder)
    {
        Marshal.ThrowExceptionForHR(MFCreateMediaType(out var inputType));
        try
        {
            Marshal.ThrowExceptionForHR(inputType.SetGUID(MfMtMajorType, MfMediaTypeVideo));
            var subtype = _codecId == ScrcpyCodecIds.H265 ? MfVideoFormatHevc : MfVideoFormatH264;
            Marshal.ThrowExceptionForHR(inputType.SetGUID(MfMtSubtype, subtype));
            Marshal.ThrowExceptionForHR(inputType.SetUINT64(MfMtFrameSize, PackSize((uint)_width, (uint)_height)));
            Marshal.ThrowExceptionForHR(inputType.SetUINT32(MfMtInterlaceMode, 2)); // MFVideoInterlace_Progressive
            Marshal.ThrowExceptionForHR(decoder.SetInputType(0, inputType, 0));
        }
        finally
        {
            Marshal.ReleaseComObject(inputType);
        }

        ConfigureOutputNv12Locked(decoder);
    }

    private void ConfigureOutputNv12Locked(IMFTransform decoder)
    {
        for (uint idx = 0; idx < 32; idx++)
        {
            var hr = decoder.GetOutputAvailableType(0, idx, out var outType);
            if (hr != 0 || outType is null) break;
            try
            {
                if (outType.GetGUID(MfMtSubtype, out var sub) == 0 && sub == MfVideoFormatNv12)
                {
                    Marshal.ThrowExceptionForHR(decoder.SetOutputType(0, outType, 0));
                    if (outType.GetUINT64(MfMtFrameSize, out var packed) == 0)
                    {
                        var (w, h) = UnpackSize(packed);
                        if (w > 0 && h > 0)
                        {
                            _codedWidth = (int)w;
                            _codedHeight = (int)h;
                            if (!_hasAuthoritativeSessionSize)
                            {
                                var apertureW = 0;
                                var apertureH = 0;
                                var blob = new byte[16];
                                if (outType.GetBlob(MfMtMinimumDisplayAperture, blob, (uint)blob.Length, out var blobSize) == 0
                                    && blobSize >= 16)
                                {
                                    apertureW = BitConverter.ToInt32(blob, 8);
                                    apertureH = BitConverter.ToInt32(blob, 12);
                                }
                                _width = apertureW > 0 && apertureW <= (int)w ? apertureW : (int)w;
                                _height = apertureH > 0 && apertureH <= (int)h ? apertureH : (int)h;
                            }
                        }
                    }
                    if (outType.GetUINT32(MfMtDefaultStride, out var rawStride) == 0 && rawStride != 0)
                    {
                        var absStride = Math.Abs(unchecked((int)rawStride));
                        _nv12Stride = Math.Max(absStride, Math.Max(_codedWidth, _width));
                    }
                    else
                    {
                        _nv12Stride = Math.Max(_codedWidth, _width);
                    }
                    return;
                }
            }
            finally
            {
                Marshal.ReleaseComObject(outType);
            }
        }
        throw new NotSupportedException("The decoder did not offer NV12 video output.");
    }

    private void FeedSampleLocked(byte[] payload, long ptsUs, Stopwatch sw)
    {
        if (_decoder is null) return;
        Marshal.ThrowExceptionForHR(MFCreateSample(out var sample));
        try
        {
            Marshal.ThrowExceptionForHR(MFCreateMemoryBuffer((uint)payload.Length, out var buffer));
            try
            {
                Marshal.ThrowExceptionForHR(buffer.Lock(out var ptr, out _, out _));
                try
                {
                    Marshal.Copy(payload, 0, ptr, payload.Length);
                }
                finally
                {
                    buffer.Unlock();
                }
                Marshal.ThrowExceptionForHR(buffer.SetCurrentLength((uint)payload.Length));
                Marshal.ThrowExceptionForHR(sample.AddBuffer(buffer));
                Marshal.ThrowExceptionForHR(sample.SetSampleTime(ptsUs * 10L)); // 100ns units
                var hr = _decoder.ProcessInput(0, sample, 0);
                if (hr == MfENotAccepting)
                {
                    // Drain before retrying the SAME compressed sample. Dropping even
                    // one reference here corrupts every following dependent frame.
                    DrainOutputLocked(ptsUs, sw);
                    hr = _decoder.ProcessInput(0, sample, 0);
                }
                Marshal.ThrowExceptionForHR(hr);
            }
            finally
            {
                Marshal.ReleaseComObject(buffer);
            }
        }
        finally
        {
            Marshal.ReleaseComObject(sample);
        }
    }

    private bool DrainOutputLocked(long ptsUs, Stopwatch sw)
    {
        if (_decoder is null) return false;
        var produced = false;

        for (var guard = 0; guard < 8; guard++)
        {
            Marshal.ThrowExceptionForHR(_decoder.GetOutputStreamInfo(0, out var streamInfo));
            IMFSample? outSample = null;
            var allocBuffer = (streamInfo.dwFlags & 0x100) == 0; // MFT_OUTPUT_STREAM_PROVIDES_SAMPLES
            if (allocBuffer)
            {
                var allocW = Math.Max(_nv12Stride, Math.Max(_codedWidth, _width));
                var allocH = Math.Max(_codedHeight, _height);
                var size = Math.Max(streamInfo.cbSize, (uint)(allocW * allocH * 3 / 2));
                Marshal.ThrowExceptionForHR(MFCreateSample(out outSample));
                Marshal.ThrowExceptionForHR(MFCreateMemoryBuffer(size, out var memBuf));
                try
                {
                    Marshal.ThrowExceptionForHR(outSample.AddBuffer(memBuf));
                }
                finally
                {
                    Marshal.ReleaseComObject(memBuf);
                }
            }

            // IMFTransform takes a native MFT_OUTPUT_DATA_BUFFER*, never a COM
            // SAFEARRAY. We negotiate one output stream and pass one struct by ref.
            var output = new MftOutputDataBuffer
            {
                dwStreamID = 0,
                pSample = outSample is null ? IntPtr.Zero : Marshal.GetComInterfaceForObject(outSample, typeof(IMFSample)),
            };
            try
            {
                var hr = _decoder.ProcessOutput(0, 1, ref output, out _);
                if (hr == MfETransformNeedMoreInput)
                    break;
                if (hr == MfETransformStreamChange)
                {
                    ConfigureOutputNv12Locked(_decoder);
                    continue;
                }
                Marshal.ThrowExceptionForHR(hr);

                var samplePtr = output.pSample;
                if (outSample is not null)
                {
                    EmitNv12SampleLocked(outSample, ptsUs, sw);
                    produced = true;
                }
                else if (samplePtr != IntPtr.Zero)
                {
                    var sampleObj = (IMFSample)Marshal.GetObjectForIUnknown(samplePtr);
                    try
                    {
                        EmitNv12SampleLocked(sampleObj, ptsUs, sw);
                        produced = true;
                    }
                    finally
                    {
                        Marshal.ReleaseComObject(sampleObj);
                    }
                }
            }
            finally
            {
                if (output.pSample != IntPtr.Zero) Marshal.Release(output.pSample);
                if (output.pEvents != IntPtr.Zero) Marshal.Release(output.pEvents);
                if (outSample is not null) Marshal.ReleaseComObject(outSample);
            }
        }
        return produced;
    }

    private void EmitNv12SampleLocked(IMFSample sample, long ptsUs, Stopwatch sw)
    {
        Marshal.ThrowExceptionForHR(sample.ConvertToContiguousBuffer(out var mediaBuffer));
        try
        {
            Marshal.ThrowExceptionForHR(mediaBuffer.Lock(out var srcPtr, out _, out var currentLen));
            try
            {
                var requiredBgra = checked(_width * _height * 4);
                _bgraBufferIndex ^= 1;
                var targetBgra = _bgraBuffers[_bgraBufferIndex];
                if (targetBgra.Length != requiredBgra)
                {
                    targetBgra = new byte[requiredBgra];
                    _bgraBuffers[_bgraBufferIndex] = targetBgra;
                }

                var yStride = Math.Max(_nv12Stride, Math.Max(_codedWidth, _width));
                var uvPlaneHeight = Math.Max(_codedHeight, _height);
                var neededPadded = yStride * uvPlaneHeight + yStride * ((_height + 1) / 2);
                if (currentLen < neededPadded)
                {
                    uvPlaneHeight = _height;
                    var neededStrideOnly = yStride * uvPlaneHeight + yStride * ((_height + 1) / 2);
                    if (currentLen < neededStrideOnly)
                    {
                        yStride = _width;
                    }
                }

                unsafe
                {
                    var nv12Span = new ReadOnlySpan<byte>(srcPtr.ToPointer(), (int)currentLen);
                    lock (targetBgra)
                        ConvertNv12ToBgra32(nv12Span, _width, _height, yStride, targetBgra, uvPlaneHeight);
                }

                sw.Stop();
                _framesDecoded++;
                _fpsWindowFrames++;
                _lastDecodeLatencyMs = sw.Elapsed.TotalMilliseconds;
                System.Threading.Volatile.Write(ref _smoothedDecodeMs, SmoothLatency(_smoothedDecodeMs, _lastDecodeLatencyMs));
                var nowTicks = Stopwatch.GetTimestamp();
                System.Threading.Interlocked.Exchange(ref _lastDecodedTicks, nowTicks);
                var elapsedSec = (nowTicks - _fpsWindowStartTicks) / (double)Stopwatch.Frequency;
                if (elapsedSec >= 1.0)
                {
                    _currentFps = _fpsWindowFrames / elapsedSec;
                    _fpsWindowFrames = 0;
                    _fpsWindowStartTicks = nowTicks;
                }

                if (sample.GetSampleTime(out var sampleTime) == 0) ptsUs = sampleTime / 10L;
                FrameDecoded?.Invoke(new DecodedVideoFrame(_width, _height, _width * 4, ptsUs, targetBgra));
            }
            finally
            {
                mediaBuffer.Unlock();
            }
        }
        finally
        {
            Marshal.ReleaseComObject(mediaBuffer);
        }
    }

    /// <summary>
    /// Fast BT.601 studio-swing <c>NV12 -&gt; BGRA32</c> color-space conversion ready for WPF
    /// <c>WriteableBitmap</c> BackBuffer. Pure managed + <c>unsafe</c> pointer inner loop, zero allocations.
    /// </summary>
    public static unsafe void ConvertNv12ToBgra32(
        ReadOnlySpan<byte> nv12,
        int width,
        int height,
        int yStride,
        Span<byte> bgra32,
        int uvPlaneHeight = 0)
    {
        if (width <= 0 || height <= 0)
            throw new ArgumentOutOfRangeException(nameof(width), "Frame dimensions must be positive.");
        if (yStride < width + (width & 1))
            throw new ArgumentOutOfRangeException(nameof(yStride), "Y stride must be >= width.");
        var effectivePlaneHeight = uvPlaneHeight > 0 ? Math.Max(uvPlaneHeight, height) : height;
        var uvOffset = checked(yStride * effectivePlaneHeight);
        var minNv12Bytes = checked(uvOffset + yStride * ((height + 1) / 2));
        if (nv12.Length < minNv12Bytes)
            throw new ArgumentException($"NV12 buffer too small: need {minNv12Bytes}, got {nv12.Length}.", nameof(nv12));
        if (bgra32.Length < checked(width * height * 4))
            throw new ArgumentException($"BGRA32 buffer too small: need {width * height * 4}, got {bgra32.Length}.", nameof(bgra32));

        fixed (byte* srcBase = nv12)
        fixed (byte* dstBase = bgra32)
        {
            var uvBase = srcBase + uvOffset;
            for (var y = 0; y < height; y++)
            {
                var yRow = srcBase + y * yStride;
                var uvRow = uvBase + (y >> 1) * yStride;
                var dstRow = dstBase + y * width * 4;

                for (var x = 0; x < width; x++)
                {
                    var yVal = yRow[x] - 16;
                    if (yVal < 0) yVal = 0;
                    var uvIndex = (x & ~1);
                    var u = uvRow[uvIndex] - 128;
                    var v = uvRow[uvIndex + 1] - 128;

                    var c = 298 * yVal;
                    var r = (c + 409 * v + 128) >> 8;
                    var g = (c - 100 * u - 208 * v + 128) >> 8;
                    var b = (c + 516 * u + 128) >> 8;

                    if (r < 0) r = 0; else if (r > 255) r = 255;
                    if (g < 0) g = 0; else if (g > 255) g = 255;
                    if (b < 0) b = 0; else if (b > 255) b = 255;

                    var px = dstRow + (x << 2);
                    px[0] = (byte)b;
                    px[1] = (byte)g;
                    px[2] = (byte)r;
                    px[3] = 255;
                }
            }
        }
    }

    private static ulong PackSize(uint width, uint height) => ((ulong)width << 32) | height;
    private static (uint Width, uint Height) UnpackSize(ulong packed) => ((uint)(packed >> 32), (uint)(packed & 0xFFFFFFFFUL));

    private void ReleaseTransformLocked()
    {
        if (_decoder is not null)
        {
            try { Marshal.ReleaseComObject(_decoder); } catch { }
            _decoder = null;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            ReleaseTransformLocked();
            if (_mfStarted)
            {
                _mfStarted = false;
                try { MFShutdown(); } catch { }
            }
        }
    }

    #region Media Foundation P/Invoke & COM Interop

    [StructLayout(LayoutKind.Sequential)]
    private struct MftRegisterTypeInfo
    {
        public Guid GuidMajorType;
        public Guid GuidSubtype;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MftOutputStreamInfo
    {
        public uint dwFlags;
        public uint cbSize;
        public uint cbAlignment;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MftOutputDataBuffer
    {
        public uint dwStreamID;
        public IntPtr pSample;
        public uint dwStatus;
        public IntPtr pEvents;
    }

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFStartup(uint version, uint dwFlags);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFShutdown();

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFCreateMediaType(out IMFMediaType ppMFType);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFCreateSample(out IMFSample ppIMFSample);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFCreateMemoryBuffer(uint cbMaxLength, out IMFMediaBuffer ppBuffer);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFTEnumEx(
        Guid guidCategory,
        uint flags,
        ref MftRegisterTypeInfo pInputType,
        IntPtr pOutputType,
        out IntPtr pppMFTActivate,
        out int pnumMFTActivate);

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("2CD2D921-C447-44A7-A13C-4ADABFC247E3")]
    private interface IMFAttributes
    {
        [PreserveSig] int GetItem(in Guid guidKey, IntPtr pValue);
        [PreserveSig] int GetItemType(in Guid guidKey, out int pType);
        [PreserveSig] int CompareItem(in Guid guidKey, IntPtr value, out bool pbResult);
        [PreserveSig] int Compare(IMFAttributes pTheirs, int matchType, out bool pbResult);
        [PreserveSig] int GetUINT32(in Guid guidKey, out uint punValue);
        [PreserveSig] int GetUINT64(in Guid guidKey, out ulong punValue);
        [PreserveSig] int GetDouble(in Guid guidKey, out double pfValue);
        [PreserveSig] int GetGUID(in Guid guidKey, out Guid pguidValue);
        [PreserveSig] int GetStringLength(in Guid guidKey, out uint pcchLength);
        [PreserveSig] int GetString(in Guid guidKey, IntPtr pwszValue, uint cchBufSize, out uint pcchLength);
        [PreserveSig] int GetAllocatedString(in Guid guidKey, out IntPtr ppwszValue, out uint pcchLength);
        [PreserveSig] int GetBlobSize(in Guid guidKey, out uint pcbBlobSize);
        [PreserveSig] int GetBlob(in Guid guidKey, [Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 2)] byte[] pBuf, uint cbBufSize, out uint pcbBlobSize);
        [PreserveSig] int GetAllocatedBlob(in Guid guidKey, out IntPtr ppBuf, out uint pcbSize);
        [PreserveSig] int GetUnknown(in Guid guidKey, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int SetItem(in Guid guidKey, IntPtr value);
        [PreserveSig] int DeleteItem(in Guid guidKey);
        [PreserveSig] int DeleteAllItems();
        [PreserveSig] int SetUINT32(in Guid guidKey, uint unValue);
        [PreserveSig] int SetUINT64(in Guid guidKey, ulong unValue);
        [PreserveSig] int SetDouble(in Guid guidKey, double fValue);
        [PreserveSig] int SetGUID(in Guid guidKey, in Guid guidValue);
        [PreserveSig] int SetString(in Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string wszValue);
        [PreserveSig] int SetBlob(in Guid guidKey, [In] byte[] pBuf, uint cbBufSize);
        [PreserveSig] int SetUnknown(in Guid guidKey, [MarshalAs(UnmanagedType.IUnknown)] object pUnknown);
        [PreserveSig] int LockStore();
        [PreserveSig] int UnlockStore();
        [PreserveSig] int GetCount(out uint pcItems);
        [PreserveSig] int GetItemByIndex(uint unIndex, out Guid pguidKey, IntPtr pValue);
        [PreserveSig] int CopyAllItems(IMFAttributes pDest);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("44AE0FA8-EA31-4109-8D2E-4CAE4997C555")]
    private interface IMFMediaType : IMFAttributes
    {
        [PreserveSig] new int GetItem(in Guid guidKey, IntPtr pValue);
        [PreserveSig] new int GetItemType(in Guid guidKey, out int pType);
        [PreserveSig] new int CompareItem(in Guid guidKey, IntPtr value, out bool pbResult);
        [PreserveSig] new int Compare(IMFAttributes pTheirs, int matchType, out bool pbResult);
        [PreserveSig] new int GetUINT32(in Guid guidKey, out uint punValue);
        [PreserveSig] new int GetUINT64(in Guid guidKey, out ulong punValue);
        [PreserveSig] new int GetDouble(in Guid guidKey, out double pfValue);
        [PreserveSig] new int GetGUID(in Guid guidKey, out Guid pguidValue);
        [PreserveSig] new int GetStringLength(in Guid guidKey, out uint pcchLength);
        [PreserveSig] new int GetString(in Guid guidKey, IntPtr pwszValue, uint cchBufSize, out uint pcchLength);
        [PreserveSig] new int GetAllocatedString(in Guid guidKey, out IntPtr ppwszValue, out uint pcchLength);
        [PreserveSig] new int GetBlobSize(in Guid guidKey, out uint pcbBlobSize);
        [PreserveSig] new int GetBlob(in Guid guidKey, [Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 2)] byte[] pBuf, uint cbBufSize, out uint pcbBlobSize);
        [PreserveSig] new int GetAllocatedBlob(in Guid guidKey, out IntPtr ppBuf, out uint pcbSize);
        [PreserveSig] new int GetUnknown(in Guid guidKey, ref Guid riid, out IntPtr ppv);
        [PreserveSig] new int SetItem(in Guid guidKey, IntPtr value);
        [PreserveSig] new int DeleteItem(in Guid guidKey);
        [PreserveSig] new int DeleteAllItems();
        [PreserveSig] new int SetUINT32(in Guid guidKey, uint unValue);
        [PreserveSig] new int SetUINT64(in Guid guidKey, ulong unValue);
        [PreserveSig] new int SetDouble(in Guid guidKey, double fValue);
        [PreserveSig] new int SetGUID(in Guid guidKey, in Guid guidValue);
        [PreserveSig] new int SetString(in Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string wszValue);
        [PreserveSig] new int SetBlob(in Guid guidKey, [In] byte[] pBuf, uint cbBufSize);
        [PreserveSig] new int SetUnknown(in Guid guidKey, [MarshalAs(UnmanagedType.IUnknown)] object pUnknown);
        [PreserveSig] new int LockStore();
        [PreserveSig] new int UnlockStore();
        [PreserveSig] new int GetCount(out uint pcItems);
        [PreserveSig] new int GetItemByIndex(uint unIndex, out Guid pguidKey, IntPtr pValue);
        [PreserveSig] new int CopyAllItems(IMFAttributes pDest);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("7FEE9E9A-4A89-47A6-899C-B6A53A70FB67")]
    private interface IMFActivate : IMFAttributes
    {
        [PreserveSig] new int GetItem(in Guid guidKey, IntPtr pValue);
        [PreserveSig] new int GetItemType(in Guid guidKey, out int pType);
        [PreserveSig] new int CompareItem(in Guid guidKey, IntPtr value, out bool pbResult);
        [PreserveSig] new int Compare(IMFAttributes pTheirs, int matchType, out bool pbResult);
        [PreserveSig] new int GetUINT32(in Guid guidKey, out uint punValue);
        [PreserveSig] new int GetUINT64(in Guid guidKey, out ulong punValue);
        [PreserveSig] new int GetDouble(in Guid guidKey, out double pfValue);
        [PreserveSig] new int GetGUID(in Guid guidKey, out Guid pguidValue);
        [PreserveSig] new int GetStringLength(in Guid guidKey, out uint pcchLength);
        [PreserveSig] new int GetString(in Guid guidKey, IntPtr pwszValue, uint cchBufSize, out uint pcchLength);
        [PreserveSig] new int GetAllocatedString(in Guid guidKey, out IntPtr ppwszValue, out uint pcchLength);
        [PreserveSig] new int GetBlobSize(in Guid guidKey, out uint pcbBlobSize);
        [PreserveSig] new int GetBlob(in Guid guidKey, [Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 2)] byte[] pBuf, uint cbBufSize, out uint pcbBlobSize);
        [PreserveSig] new int GetAllocatedBlob(in Guid guidKey, out IntPtr ppBuf, out uint pcbSize);
        [PreserveSig] new int GetUnknown(in Guid guidKey, ref Guid riid, out IntPtr ppv);
        [PreserveSig] new int SetItem(in Guid guidKey, IntPtr value);
        [PreserveSig] new int DeleteItem(in Guid guidKey);
        [PreserveSig] new int DeleteAllItems();
        [PreserveSig] new int SetUINT32(in Guid guidKey, uint unValue);
        [PreserveSig] new int SetUINT64(in Guid guidKey, ulong unValue);
        [PreserveSig] new int SetDouble(in Guid guidKey, double fValue);
        [PreserveSig] new int SetGUID(in Guid guidKey, in Guid guidValue);
        [PreserveSig] new int SetString(in Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string wszValue);
        [PreserveSig] new int SetBlob(in Guid guidKey, [In] byte[] pBuf, uint cbBufSize);
        [PreserveSig] new int SetUnknown(in Guid guidKey, [MarshalAs(UnmanagedType.IUnknown)] object pUnknown);
        [PreserveSig] new int LockStore();
        [PreserveSig] new int UnlockStore();
        [PreserveSig] new int GetCount(out uint pcItems);
        [PreserveSig] new int GetItemByIndex(uint unIndex, out Guid pguidKey, IntPtr pValue);
        [PreserveSig] new int CopyAllItems(IMFAttributes pDest);
        [PreserveSig] int ActivateObject(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
        [PreserveSig] int ShutdownObject();
        [PreserveSig] int DetachObject();
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("045FA593-8799-42B8-BC8D-8968C6453507")]
    private interface IMFMediaBuffer
    {
        [PreserveSig] int Lock(out IntPtr ppbBuffer, out uint pcbMaxLength, out uint pcbCurrentLength);
        [PreserveSig] int Unlock();
        [PreserveSig] int GetCurrentLength(out uint pcbCurrentLength);
        [PreserveSig] int SetCurrentLength(uint cbCurrentLength);
        [PreserveSig] int GetMaxLength(out uint pcbMaxLength);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("C40A00F2-B93A-4D80-AE8C-5A1C634F58E4")]
    private interface IMFSample : IMFAttributes
    {
        [PreserveSig] new int GetItem(in Guid guidKey, IntPtr pValue);
        [PreserveSig] new int GetItemType(in Guid guidKey, out int pType);
        [PreserveSig] new int CompareItem(in Guid guidKey, IntPtr value, out bool pbResult);
        [PreserveSig] new int Compare(IMFAttributes pTheirs, int matchType, out bool pbResult);
        [PreserveSig] new int GetUINT32(in Guid guidKey, out uint punValue);
        [PreserveSig] new int GetUINT64(in Guid guidKey, out ulong punValue);
        [PreserveSig] new int GetDouble(in Guid guidKey, out double pfValue);
        [PreserveSig] new int GetGUID(in Guid guidKey, out Guid pguidValue);
        [PreserveSig] new int GetStringLength(in Guid guidKey, out uint pcchLength);
        [PreserveSig] new int GetString(in Guid guidKey, IntPtr pwszValue, uint cchBufSize, out uint pcchLength);
        [PreserveSig] new int GetAllocatedString(in Guid guidKey, out IntPtr ppwszValue, out uint pcchLength);
        [PreserveSig] new int GetBlobSize(in Guid guidKey, out uint pcbBlobSize);
        [PreserveSig] new int GetBlob(in Guid guidKey, [Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 2)] byte[] pBuf, uint cbBufSize, out uint pcbBlobSize);
        [PreserveSig] new int GetAllocatedBlob(in Guid guidKey, out IntPtr ppBuf, out uint pcbSize);
        [PreserveSig] new int GetUnknown(in Guid guidKey, ref Guid riid, out IntPtr ppv);
        [PreserveSig] new int SetItem(in Guid guidKey, IntPtr value);
        [PreserveSig] new int DeleteItem(in Guid guidKey);
        [PreserveSig] new int DeleteAllItems();
        [PreserveSig] new int SetUINT32(in Guid guidKey, uint unValue);
        [PreserveSig] new int SetUINT64(in Guid guidKey, ulong unValue);
        [PreserveSig] new int SetDouble(in Guid guidKey, double fValue);
        [PreserveSig] new int SetGUID(in Guid guidKey, in Guid guidValue);
        [PreserveSig] new int SetString(in Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string wszValue);
        [PreserveSig] new int SetBlob(in Guid guidKey, [In] byte[] pBuf, uint cbBufSize);
        [PreserveSig] new int SetUnknown(in Guid guidKey, [MarshalAs(UnmanagedType.IUnknown)] object pUnknown);
        [PreserveSig] new int LockStore();
        [PreserveSig] new int UnlockStore();
        [PreserveSig] new int GetCount(out uint pcItems);
        [PreserveSig] new int GetItemByIndex(uint unIndex, out Guid pguidKey, IntPtr pValue);
        [PreserveSig] new int CopyAllItems(IMFAttributes pDest);
        [PreserveSig] int GetSampleFlags(out uint pdwSampleFlags);
        [PreserveSig] int SetSampleFlags(uint dwSampleFlags);
        [PreserveSig] int GetSampleTime(out long phnsSampleTime);
        [PreserveSig] int SetSampleTime(long hnsSampleTime);
        [PreserveSig] int GetSampleDuration(out long phnsSampleDuration);
        [PreserveSig] int SetSampleDuration(long hnsSampleDuration);
        [PreserveSig] int GetBufferCount(out uint pdwBufferCount);
        [PreserveSig] int GetBufferByIndex(uint dwIndex, out IMFMediaBuffer ppBuffer);
        [PreserveSig] int ConvertToContiguousBuffer(out IMFMediaBuffer ppBuffer);
        [PreserveSig] int AddBuffer(IMFMediaBuffer pBuffer);
        [PreserveSig] int RemoveBufferByIndex(uint dwIndex);
        [PreserveSig] int RemoveAllBuffers();
        [PreserveSig] int GetTotalLength(out uint pcbTotalLength);
        [PreserveSig] int CopyToBuffer(IMFMediaBuffer pBuffer);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("BF94C121-5B05-4E6F-8000-BA598961414D")]
    private interface IMFTransform
    {
        [PreserveSig] int GetStreamLimits(out uint pdwInputMinimum, out uint pdwInputMaximum, out uint pdwOutputMinimum, out uint pdwOutputMaximum);
        [PreserveSig] int GetStreamCount(out uint pcInputStreams, out uint pcOutputStreams);
        [PreserveSig] int GetStreamIDs(uint dwInputIDArraySize, [Out] uint[] pdwInputIDs, uint dwOutputIDArraySize, [Out] uint[] pdwOutputIDs);
        [PreserveSig] int GetInputStreamInfo(uint dwInputStreamID, out MftOutputStreamInfo pStreamInfo);
        [PreserveSig] int GetOutputStreamInfo(uint dwOutputStreamID, out MftOutputStreamInfo pStreamInfo);
        [PreserveSig] int GetAttributes(out IMFAttributes pAttributes);
        [PreserveSig] int GetInputStreamAttributes(uint dwInputStreamID, out IMFAttributes pAttributes);
        [PreserveSig] int GetOutputStreamAttributes(uint dwOutputStreamID, out IMFAttributes pAttributes);
        [PreserveSig] int DeleteInputStream(uint dwStreamID);
        [PreserveSig] int AddInputStreams(uint cStreams, [In] uint[] adwStreamIDs);
        [PreserveSig] int GetInputAvailableType(uint dwInputStreamID, uint dwTypeIndex, out IMFMediaType ppType);
        [PreserveSig] int GetOutputAvailableType(uint dwOutputStreamID, uint dwTypeIndex, out IMFMediaType ppType);
        [PreserveSig] int SetInputType(uint dwInputStreamID, IMFMediaType pType, uint dwFlags);
        [PreserveSig] int SetOutputType(uint dwOutputStreamID, IMFMediaType pType, uint dwFlags);
        [PreserveSig] int GetInputCurrentType(uint dwInputStreamID, out IMFMediaType ppType);
        [PreserveSig] int GetOutputCurrentType(uint dwOutputStreamID, out IMFMediaType ppType);
        [PreserveSig] int GetInputStatus(uint dwInputStreamID, out uint pdwFlags);
        [PreserveSig] int GetOutputStatus(out uint pdwFlags);
        [PreserveSig] int SetOutputBounds(long hnsLowerBound, long hnsUpperBound);
        [PreserveSig] int ProcessEvent(uint dwInputStreamID, IntPtr pEvent);
        [PreserveSig] int ProcessMessage(uint eMessage, IntPtr ulParam);
        [PreserveSig] int ProcessInput(uint dwInputStreamID, IMFSample pSample, uint dwFlags);
        [PreserveSig] int ProcessOutput(uint dwFlags, uint cOutputBufferCount, ref MftOutputDataBuffer pOutputSamples, out uint pdwStatus);
    }

    #endregion
}

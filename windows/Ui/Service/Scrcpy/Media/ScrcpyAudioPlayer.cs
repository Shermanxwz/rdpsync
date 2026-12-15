// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Concentus;
using _1RM.Service.Scrcpy.Protocol;

namespace _1RM.Service.Scrcpy.Media;

/// <summary>
/// Low-latency Windows native <c>winmm.dll</c> (<c>waveOut</c>) 48 kHz 16-bit stereo PCM audio player
/// with ring-buffer queuing, mute/unmute toggle, and clean degradation on headless systems without audio devices.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class ScrcpyAudioPlayer : IDisposable
{
    public const int DefaultSampleRate = 48_000;
    public const short DefaultChannels = 2;
    public const short DefaultBitsPerSample = 16;
    private const uint WaveMapper = 0xFFFFFFFF;
    private const uint WhdrDone = 0x00000001;
    private const int MaxQueuedBuffers = 12;

    private readonly object _gate = new();
    private readonly Queue<PinnedWaveBuffer> _activeBuffers = new();
    private IntPtr _waveOut = IntPtr.Zero;
    private IOpusDecoder? _opus;
    private bool _disposed;
    private volatile bool _muted;

    public bool IsMuted
    {
        get => _muted;
        set => _muted = value;
    }

    public bool IsDeviceOpen { get; private set; }
    public int AudioCodecId { get; private set; } = ScrcpyCodecIds.Raw;

    public bool Start(int audioCodecId = ScrcpyCodecIds.Raw, int sampleRate = DefaultSampleRate, short channels = DefaultChannels)
    {
        lock (_gate)
        {
            if (_disposed) return false;
            StopLocked();
            AudioCodecId = audioCodecId;

            if (audioCodecId == ScrcpyCodecIds.Opus)
                _opus = OpusCodecFactory.CreateDecoder(sampleRate, channels);

            var format = new WaveFormatEx
            {
                wFormatTag = 1, // WAVE_FORMAT_PCM
                nChannels = channels,
                nSamplesPerSec = sampleRate,
                wBitsPerSample = DefaultBitsPerSample,
                nBlockAlign = (short)(channels * (DefaultBitsPerSample / 8)),
                nAvgBytesPerSec = sampleRate * channels * (DefaultBitsPerSample / 8),
                cbSize = 0,
            };

            var res = waveOutOpen(out var handle, WaveMapper, ref format, IntPtr.Zero, IntPtr.Zero, 0);
            if (res != 0)
            {
                IsDeviceOpen = false;
                return false;
            }

            _waveOut = handle;
            IsDeviceOpen = true;
            return true;
        }
    }

    public void WriteAudioPacket(ScrcpyPacket.Frame frame)
    {
        if (frame is null || frame.Data.Length == 0) return;
        lock (_gate)
        {
            if (_disposed || _waveOut == IntPtr.Zero) return;
            if (AudioCodecId == ScrcpyCodecIds.Raw) WritePcm16(frame.Data);
            else if (_opus != null) WritePcm16(DecodeOpus(_opus, frame.Data));
        }
    }

    // 120 ms is the maximum duration of an Opus packet. Decode even when muted
    // so restoring volume does not resume with a stale codec prediction state.
    internal static byte[] DecodeOpus(IOpusDecoder decoder, ReadOnlySpan<byte> packet)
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
            if (_disposed || _waveOut == IntPtr.Zero) return;
            ReclaimCompletedLocked();

            if (_muted) return;
            if (_activeBuffers.Count >= MaxQueuedBuffers)
            {
                // Drop oldest frame latency spike rather than building audio lag.
                return;
            }

            var copy = new byte[pcmBytes.Length];
            Buffer.BlockCopy(pcmBytes, 0, copy, 0, pcmBytes.Length);
            var pinned = new PinnedWaveBuffer(copy);
            var headerSize = Marshal.SizeOf<WaveHdr>();
            if (waveOutPrepareHeader(_waveOut, pinned.HeaderPtr, headerSize) != 0)
            {
                pinned.Dispose();
                return;
            }
            if (waveOutWrite(_waveOut, pinned.HeaderPtr, headerSize) != 0)
            {
                waveOutUnprepareHeader(_waveOut, pinned.HeaderPtr, headerSize);
                pinned.Dispose();
                return;
            }
            _activeBuffers.Enqueue(pinned);
        }
    }

    private void ReclaimCompletedLocked()
    {
        var headerSize = Marshal.SizeOf<WaveHdr>();
        while (_activeBuffers.Count > 0)
        {
            var head = _activeBuffers.Peek();
            var hdr = Marshal.PtrToStructure<WaveHdr>(head.HeaderPtr);
            if ((hdr.dwFlags & WhdrDone) == 0) break;
            _activeBuffers.Dequeue();
            waveOutUnprepareHeader(_waveOut, head.HeaderPtr, headerSize);
            head.Dispose();
        }
    }

    private void StopLocked()
    {
        _opus?.Dispose();
        _opus = null;
        if (_waveOut != IntPtr.Zero)
        {
            waveOutReset(_waveOut);
            var headerSize = Marshal.SizeOf<WaveHdr>();
            while (_activeBuffers.Count > 0)
            {
                var item = _activeBuffers.Dequeue();
                waveOutUnprepareHeader(_waveOut, item.HeaderPtr, headerSize);
                item.Dispose();
            }
            waveOutClose(_waveOut);
            _waveOut = IntPtr.Zero;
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

    private sealed class PinnedWaveBuffer : IDisposable
    {
        private GCHandle _dataHandle;
        private GCHandle _headerHandle;
        public IntPtr HeaderPtr => _headerHandle.AddrOfPinnedObject();

        public PinnedWaveBuffer(byte[] data)
        {
            _dataHandle = GCHandle.Alloc(data, GCHandleType.Pinned);
            var hdr = new WaveHdr
            {
                lpData = _dataHandle.AddrOfPinnedObject(),
                dwBufferLength = data.Length,
            };
            _headerHandle = GCHandle.Alloc(hdr, GCHandleType.Pinned);
        }

        public void Dispose()
        {
            if (_headerHandle.IsAllocated) _headerHandle.Free();
            if (_dataHandle.IsAllocated) _dataHandle.Free();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WaveFormatEx
    {
        public short wFormatTag;
        public short nChannels;
        public int nSamplesPerSec;
        public int nAvgBytesPerSec;
        public short nBlockAlign;
        public short wBitsPerSample;
        public short cbSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WaveHdr
    {
        public IntPtr lpData;
        public int dwBufferLength;
        public int dwBytesRecorded;
        public IntPtr dwUser;
        public uint dwFlags;
        public uint dwLoops;
        public IntPtr lpNext;
        public IntPtr reserved;
    }

    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern int waveOutOpen(
        out IntPtr hWaveOut,
        uint uDeviceID,
        ref WaveFormatEx lpFormat,
        IntPtr dwCallback,
        IntPtr dwInstance,
        uint dwFlags);

    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern int waveOutPrepareHeader(IntPtr hWaveOut, IntPtr lpWaveOutHdr, int uSize);

    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern int waveOutWrite(IntPtr hWaveOut, IntPtr lpWaveOutHdr, int uSize);

    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern int waveOutUnprepareHeader(IntPtr hWaveOut, IntPtr lpWaveOutHdr, int uSize);

    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern int waveOutReset(IntPtr hWaveOut);

    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern int waveOutClose(IntPtr hWaveOut);
}

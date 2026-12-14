// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;
using _1RM.Service.Scrcpy.Protocol;

namespace _1RM.Service.Scrcpy.Media;

/// <summary>
/// Zero-transcode pure C# ISO-BMFF (MP4) muxer converting Annex-B H.264/H.265 streams into
/// standard playable <c>.mp4</c> files (<c>ftyp</c> + <c>mdat</c> + <c>moov</c>) with zero FFmpeg dependencies.
/// </summary>
public sealed class ScrcpyMp4Recorder : IDisposable
{
    private const uint Timescale = 90_000;
    private const uint DefaultSampleDurationTicks = 1_500; // 60 fps fallback (90000 / 60)

    private readonly object _gate = new();
    private readonly string _outputPath;
    private readonly int _codecId;
    private readonly List<SampleEntry> _samples = new();

    private FileStream? _stream;
    private long _mdatHeaderPos;
    private long _mdatPayloadStart;
    private int _width;
    private int _height;
    private byte[]? _sps;
    private byte[]? _pps;
    private bool _finalized;

    private readonly record struct SampleEntry(
        uint Size,
        uint Offset,
        long PtsUs,
        bool IsSync);

    public string OutputPath => _outputPath;
    public int FrameCount => _samples.Count;
    public long BytesWritten { get; private set; }
    public bool IsRecording => _stream is not null && !_finalized;

    public ScrcpyMp4Recorder(string outputPath, int width, int height, int codecId = ScrcpyCodecIds.H264)
    {
        if (string.IsNullOrWhiteSpace(outputPath))
            throw new ArgumentException("Output path is required.", nameof(outputPath));
        _outputPath = outputPath;
        _width = Math.Max(16, width);
        _height = Math.Max(16, height);
        _codecId = codecId;
    }

    public static string BuildDefaultRecordingPath(string deviceName, string? baseDirectory = null)
    {
        var dir = string.IsNullOrWhiteSpace(baseDirectory)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "RdpSync")
            : baseDirectory;
        var safeName = SanitizeFileName(string.IsNullOrWhiteSpace(deviceName) ? "Android" : deviceName);
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        return Path.Combine(dir, $"RdpSync_{safeName}_{stamp}.mp4");
    }

    public void Start()
    {
        lock (_gate)
        {
            if (_stream is not null) return;
            var dir = Path.GetDirectoryName(_outputPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            _stream = new FileStream(_outputPath, FileMode.Create, FileAccess.ReadWrite, FileShare.Read);

            // 1. ftyp box (isom / iso2 / avc1 / mp41)
            WriteBox(_stream, "ftyp", ms =>
            {
                WriteFourCc(ms, "isom");
                WriteUInt32BE(ms, 0x00000200);
                WriteFourCc(ms, "isom");
                WriteFourCc(ms, "iso2");
                WriteFourCc(ms, _codecId == ScrcpyCodecIds.H265 ? "hvc1" : "avc1");
                WriteFourCc(ms, "mp41");
            });

            // 2. Placeholder mdat box (size patched on Finish)
            _mdatHeaderPos = _stream.Position;
            WriteUInt32BE(_stream, 8);
            WriteFourCc(_stream, "mdat");
            _mdatPayloadStart = _stream.Position;
        }
    }

    public void UpdateDimensions(int width, int height)
    {
        if (width <= 0 || height <= 0) return;
        lock (_gate)
        {
            _width = width;
            _height = height;
        }
    }

    public void WriteConfig(byte[] annexBConfig)
    {
        if (annexBConfig is null || annexBConfig.Length == 0) return;
        lock (_gate)
        {
            foreach (var nal in SplitAnnexBNalUnits(annexBConfig))
            {
                CaptureParameterSet(nal);
            }
        }
    }

    public void WriteFrame(ScrcpyPacket.Frame frame)
    {
        if (frame is null || frame.Data.Length == 0) return;
        lock (_gate)
        {
            if (_stream is null || _finalized) return;

            var nals = SplitAnnexBNalUnits(frame.Data);
            if (nals.Count == 0) return;

            var sampleStart = _stream.Position;
            uint sampleSize = 0;
            var lenBuf = new byte[4];

            foreach (var nal in nals)
            {
                if (nal.Length == 0) continue;
                CaptureParameterSet(nal);
                BinaryPrimitives.WriteUInt32BigEndian(lenBuf, (uint)nal.Length);
                _stream.Write(lenBuf, 0, 4);
                _stream.Write(nal, 0, nal.Length);
                sampleSize += (uint)(4 + nal.Length);
            }

            if (sampleSize == 0) return;
            _samples.Add(new SampleEntry(sampleSize, (uint)sampleStart, frame.PtsUs, frame.IsKeyFrame));
            BytesWritten += sampleSize;
        }
    }

    public void Finish()
    {
        lock (_gate)
        {
            if (_stream is null || _finalized) return;
            _finalized = true;

            try
            {
                var mdatEnd = _stream.Position;
                var mdatSize = mdatEnd - _mdatHeaderPos;
                if (mdatSize > uint.MaxValue)
                    throw new IOException("MP4 recording exceeded 4 GiB 32-bit mdat limit.");

                // Patch mdat box length
                _stream.Position = _mdatHeaderPos;
                WriteUInt32BE(_stream, (uint)mdatSize);
                _stream.Position = mdatEnd;

                // Append moov box
                var moov = BuildMoovBox();
                _stream.Write(moov, 0, moov.Length);
                _stream.Flush();
            }
            finally
            {
                _stream.Dispose();
                _stream = null;
            }
        }
    }

    public void Dispose() => Finish();

    private void CaptureParameterSet(byte[] nal)
    {
        if (nal.Length == 0) return;
        if (_codecId == ScrcpyCodecIds.H264)
        {
            var nalType = nal[0] & 0x1F;
            if (nalType == 7) _sps = nal;
            else if (nalType == 8) _pps = nal;
        }
    }

    /// <summary>
    /// Splits an Annex-B bitstream (<c>00 00 01</c> or <c>00 00 00 01</c> start codes) into raw NAL units.
    /// </summary>
    public static List<byte[]> SplitAnnexBNalUnits(byte[] data)
    {
        var result = new List<byte[]>();
        if (data.Length == 0) return result;

        var starts = new List<(int PrefixPos, int DataPos)>();
        var i = 0;
        while (i + 3 <= data.Length)
        {
            if (data[i] == 0 && data[i + 1] == 0)
            {
                if (data[i + 2] == 1)
                {
                    starts.Add((i, i + 3));
                    i += 3;
                    continue;
                }
                if (i + 3 < data.Length && data[i + 2] == 0 && data[i + 3] == 1)
                {
                    starts.Add((i, i + 4));
                    i += 4;
                    continue;
                }
            }
            i++;
        }

        if (starts.Count == 0)
        {
            result.Add(data);
            return result;
        }

        for (var idx = 0; idx < starts.Count; idx++)
        {
            var start = starts[idx].DataPos;
            var end = idx + 1 < starts.Count ? starts[idx + 1].PrefixPos : data.Length;
            if (end > start)
            {
                var nal = new byte[end - start];
                Buffer.BlockCopy(data, start, nal, 0, nal.Length);
                result.Add(nal);
            }
        }
        return result;
    }

    private byte[] BuildMoovBox()
    {
        var durations = ComputeSampleDurations();
        uint totalDuration = 0;
        foreach (var d in durations)
            totalDuration += d;
        if (totalDuration == 0) totalDuration = DefaultSampleDurationTicks;

        using var ms = new MemoryStream();
        WriteBox(ms, "moov", moov =>
        {
            // mvhd (version 0)
            WriteBox(moov, "mvhd", mvhd =>
            {
                WriteUInt32BE(mvhd, 0); // version + flags
                WriteUInt32BE(mvhd, 0); // creation_time
                WriteUInt32BE(mvhd, 0); // modification_time
                WriteUInt32BE(mvhd, Timescale);
                WriteUInt32BE(mvhd, totalDuration);
                WriteUInt32BE(mvhd, 0x00010000); // rate 1.0
                WriteUInt16BE(mvhd, 0x0100);     // volume 1.0
                WriteZeros(mvhd, 10);
                WriteIdentityMatrix(mvhd);
                WriteZeros(mvhd, 24);
                WriteUInt32BE(mvhd, 2); // next_track_ID
            });

            // trak
            WriteBox(moov, "trak", trak =>
            {
                WriteBox(trak, "tkhd", tkhd =>
                {
                    WriteUInt32BE(tkhd, 0x00000003); // version 0, flags: enabled | in_movie
                    WriteUInt32BE(tkhd, 0);
                    WriteUInt32BE(tkhd, 0);
                    WriteUInt32BE(tkhd, 1); // track_ID
                    WriteUInt32BE(tkhd, 0);
                    WriteUInt32BE(tkhd, totalDuration);
                    WriteZeros(tkhd, 8);
                    WriteUInt16BE(tkhd, 0); // layer
                    WriteUInt16BE(tkhd, 0); // alternate_group
                    WriteUInt16BE(tkhd, 0); // volume
                    WriteUInt16BE(tkhd, 0); // reserved
                    WriteIdentityMatrix(tkhd);
                    WriteUInt32BE(tkhd, (uint)_width << 16);
                    WriteUInt32BE(tkhd, (uint)_height << 16);
                });

                WriteBox(trak, "mdia", mdia =>
                {
                    WriteBox(mdia, "mdhd", mdhd =>
                    {
                        WriteUInt32BE(mdhd, 0);
                        WriteUInt32BE(mdhd, 0);
                        WriteUInt32BE(mdhd, 0);
                        WriteUInt32BE(mdhd, Timescale);
                        WriteUInt32BE(mdhd, totalDuration);
                        WriteUInt16BE(mdhd, 0x55C4); // "und"
                        WriteUInt16BE(mdhd, 0);
                    });

                    WriteBox(mdia, "hdlr", hdlr =>
                    {
                        WriteUInt32BE(hdlr, 0);
                        WriteUInt32BE(hdlr, 0);
                        WriteFourCc(hdlr, "vide");
                        WriteZeros(hdlr, 12);
                        var name = Encoding.ASCII.GetBytes("VideoHandler\0");
                        hdlr.Write(name, 0, name.Length);
                    });

                    WriteBox(mdia, "minf", minf =>
                    {
                        WriteBox(minf, "vmhd", vmhd =>
                        {
                            WriteUInt32BE(vmhd, 1);
                            WriteZeros(vmhd, 8);
                        });

                        WriteBox(minf, "dinf", dinf =>
                        {
                            WriteBox(dinf, "dref", dref =>
                            {
                                WriteUInt32BE(dref, 0);
                                WriteUInt32BE(dref, 1);
                                WriteBox(dref, "url ", url => WriteUInt32BE(url, 1));
                            });
                        });

                        WriteBox(minf, "stbl", stbl =>
                        {
                            // stsd
                            WriteBox(stbl, "stsd", stsd =>
                            {
                                WriteUInt32BE(stsd, 0);
                                WriteUInt32BE(stsd, 1);
                                var sampleBox = _codecId == ScrcpyCodecIds.H265 ? "hvc1" : "avc1";
                                WriteBox(stsd, sampleBox, entry =>
                                {
                                    WriteZeros(entry, 6);
                                    WriteUInt16BE(entry, 1); // data_reference_index
                                    WriteZeros(entry, 16);
                                    WriteUInt16BE(entry, (ushort)_width);
                                    WriteUInt16BE(entry, (ushort)_height);
                                    WriteUInt32BE(entry, 0x00480000); // horizresolution 72 dpi
                                    WriteUInt32BE(entry, 0x00480000); // vertresolution 72 dpi
                                    WriteUInt32BE(entry, 0);
                                    WriteUInt16BE(entry, 1); // frame_count
                                    WriteZeros(entry, 32);   // compressorname
                                    WriteUInt16BE(entry, 0x0018); // depth
                                    WriteUInt16BE(entry, 0xFFFF); // pre_defined

                                    if (_codecId == ScrcpyCodecIds.H264)
                                    {
                                        WriteBox(entry, "avcC", avcc =>
                                        {
                                            var sps = _sps ?? new byte[] { 0x67, 0x42, 0xC0, 0x1F };
                                            var pps = _pps ?? new byte[] { 0x68, 0xCE, 0x3C, 0x80 };
                                            avcc.WriteByte(1); // configurationVersion
                                            avcc.WriteByte(sps.Length > 1 ? sps[1] : (byte)0x42);
                                            avcc.WriteByte(sps.Length > 2 ? sps[2] : (byte)0xC0);
                                            avcc.WriteByte(sps.Length > 3 ? sps[3] : (byte)0x1F);
                                            avcc.WriteByte(0xFF); // 4-byte NAL length size
                                            avcc.WriteByte(0xE1); // 1 SPS
                                            WriteUInt16BE(avcc, (ushort)sps.Length);
                                            avcc.Write(sps, 0, sps.Length);
                                            avcc.WriteByte(1);    // 1 PPS
                                            WriteUInt16BE(avcc, (ushort)pps.Length);
                                            avcc.Write(pps, 0, pps.Length);
                                        });
                                    }
                                });
                            });

                            // stts
                            WriteBox(stbl, "stts", stts =>
                            {
                                WriteUInt32BE(stts, 0);
                                WriteUInt32BE(stts, (uint)durations.Count);
                                foreach (var d in durations)
                                {
                                    WriteUInt32BE(stts, 1);
                                    WriteUInt32BE(stts, d);
                                }
                            });

                            // stss (sync samples / keyframes)
                            var syncIndices = new List<uint>();
                            for (var i = 0; i < _samples.Count; i++)
                            {
                                if (_samples[i].IsSync) syncIndices.Add((uint)(i + 1));
                            }
                            if (syncIndices.Count > 0)
                            {
                                WriteBox(stbl, "stss", stss =>
                                {
                                    WriteUInt32BE(stss, 0);
                                    WriteUInt32BE(stss, (uint)syncIndices.Count);
                                    foreach (var idx in syncIndices)
                                        WriteUInt32BE(stss, idx);
                                });
                            }

                            // stsc (1 sample per chunk)
                            WriteBox(stbl, "stsc", stsc =>
                            {
                                WriteUInt32BE(stsc, 0);
                                WriteUInt32BE(stsc, 1);
                                WriteUInt32BE(stsc, 1); // first_chunk
                                WriteUInt32BE(stsc, 1); // samples_per_chunk
                                WriteUInt32BE(stsc, 1); // sample_description_index
                            });

                            // stsz
                            WriteBox(stbl, "stsz", stsz =>
                            {
                                WriteUInt32BE(stsz, 0);
                                WriteUInt32BE(stsz, 0);
                                WriteUInt32BE(stsz, (uint)_samples.Count);
                                foreach (var s in _samples)
                                    WriteUInt32BE(stsz, s.Size);
                            });

                            // stco
                            WriteBox(stbl, "stco", stco =>
                            {
                                WriteUInt32BE(stco, 0);
                                WriteUInt32BE(stco, (uint)_samples.Count);
                                foreach (var s in _samples)
                                    WriteUInt32BE(stco, s.Offset);
                            });
                        });
                    });
                });
            });
        });
        return ms.ToArray();
    }

    private List<uint> ComputeSampleDurations()
    {
        var result = new List<uint>(_samples.Count);
        for (var i = 0; i < _samples.Count; i++)
        {
            if (i + 1 < _samples.Count)
            {
                var deltaUs = _samples[i + 1].PtsUs - _samples[i].PtsUs;
                if (deltaUs > 0 && deltaUs < 5_000_000)
                {
                    result.Add((uint)Math.Max(1L, deltaUs * Timescale / 1_000_000L));
                    continue;
                }
            }
            result.Add(DefaultSampleDurationTicks);
        }
        return result;
    }

    private static void WriteBox(Stream target, string fourCc, Action<MemoryStream> writeBody)
    {
        using var body = new MemoryStream();
        writeBody(body);
        var bytes = body.ToArray();
        WriteUInt32BE(target, (uint)(8 + bytes.Length));
        WriteFourCc(target, fourCc);
        target.Write(bytes, 0, bytes.Length);
    }

    private static void WriteFourCc(Stream s, string fourCc)
    {
        var bytes = Encoding.ASCII.GetBytes(fourCc);
        if (bytes.Length != 4) throw new ArgumentException($"Invalid FourCC: {fourCc}");
        s.Write(bytes, 0, 4);
    }

    private static void WriteUInt32BE(Stream s, uint value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(buf, value);
        s.Write(buf);
    }

    private static void WriteUInt16BE(Stream s, ushort value)
    {
        Span<byte> buf = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(buf, value);
        s.Write(buf);
    }

    private static void WriteZeros(Stream s, int count)
    {
        for (var i = 0; i < count; i++) s.WriteByte(0);
    }

    private static void WriteIdentityMatrix(Stream s)
    {
        WriteUInt32BE(s, 0x00010000);
        WriteUInt32BE(s, 0);
        WriteUInt32BE(s, 0);
        WriteUInt32BE(s, 0);
        WriteUInt32BE(s, 0x00010000);
        WriteUInt32BE(s, 0);
        WriteUInt32BE(s, 0);
        WriteUInt32BE(s, 0);
        WriteUInt32BE(s, 0x40000000);
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(name.Length);
        foreach (var ch in name)
        {
            sb.Append(Array.IndexOf(invalid, ch) >= 0 ? '_' : ch);
        }
        return sb.ToString().Trim('_');
    }
}

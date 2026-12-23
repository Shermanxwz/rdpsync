// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.IO;
using System.IO.Compression;

namespace _1RM.Service.Vnc;

/// <summary>One persistent zlib dictionary. An RFB SYNC_FLUSH boundary is not end-of-stream.</summary>
internal sealed class RfbInflate : Stream
{
    private sealed class SegmentEnd : IOException { }
    private Stream? _source;
    private int _remaining;
    private ZLibStream? _zlib;
    private BufferedStream? _buffer;

    internal RfbWire Begin(RfbWire src, int length)
    {
        RfbWire.Require(length is > 0 and <= 67_108_864 && _remaining == 0);
        _source = src.Stream;
        _remaining = length;
        _zlib ??= new ZLibStream(this, CompressionMode.Decompress, true);
        _buffer ??= new BufferedStream(_zlib, 16384);
        return new RfbWire(_buffer);
    }

    internal void Finish()
    {
        try
        {
            // A complete zlib member may also be sent by a server. Start fresh for its next member.
            RfbWire.Require(_buffer!.ReadByte() < 0 && _remaining == 0);
            Reset();
        }
        catch (SegmentEnd) { RfbWire.Require(_remaining == 0); }
        _source = null;
    }

    internal void Reset()
    {
        _buffer?.Dispose();
        _buffer = null;
        _zlib = null;
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
    public override int Read(Span<byte> buffer)
    {
        if (buffer.Length == 0) return 0;
        if (_remaining == 0) throw new SegmentEnd();
        int n = _source!.Read(buffer[..Math.Min(buffer.Length, _remaining)]);
        if (n <= 0) throw new EndOfStreamException();
        _remaining -= n;
        return n;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) Reset();
        base.Dispose(disposing);
    }
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

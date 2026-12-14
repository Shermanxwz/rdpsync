// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace _1RM.Service.Scrcpy.Protocol;

public abstract record ScrcpyDeviceMessage
{
    public sealed record Clipboard(string Text) : ScrcpyDeviceMessage;
    public sealed record AckClipboard(long Sequence) : ScrcpyDeviceMessage;
    public sealed record UhidOutput(int Id, byte[] Data) : ScrcpyDeviceMessage;
}

/// <summary>
/// Reads device-to-client messages on the <c>scrcpy-server v5.1</c> control socket.
/// </summary>
public sealed class ScrcpyDeviceMessageReader
{
    public const int TypeClipboard = 0;
    public const int TypeAckClipboard = 1;
    public const int TypeUhidOutput = 2;
    public const int MaxMessageBytes = 1024 * 1024;

    private readonly Stream _input;

    public ScrcpyDeviceMessageReader(Stream input)
    {
        _input = input ?? throw new ArgumentNullException(nameof(input));
    }

    public ScrcpyDeviceMessage? ReadNext()
    {
        var type = _input.ReadByte();
        if (type < 0) return null;

        switch (type)
        {
            case TypeClipboard:
            {
                var len = ReadInt32BE();
                if (len < 0 || len > MaxMessageBytes)
                    throw new IOException($"Invalid clipboard length: {len}");
                var bytes = new byte[len];
                ReadFully(bytes);
                return new ScrcpyDeviceMessage.Clipboard(Encoding.UTF8.GetString(bytes));
            }
            case TypeAckClipboard:
                return new ScrcpyDeviceMessage.AckClipboard(ReadInt64BE());

            case TypeUhidOutput:
            {
                var id = ReadUInt16BE();
                var size = ReadUInt16BE();
                var data = new byte[size];
                ReadFully(data);
                return new ScrcpyDeviceMessage.UhidOutput(id, data);
            }
            default:
                throw new IOException($"Unknown scrcpy device message type: {type}");
        }
    }

    private int ReadUInt16BE()
    {
        var buf = new byte[2];
        ReadFully(buf);
        return BinaryPrimitives.ReadUInt16BigEndian(buf);
    }

    private int ReadInt32BE()
    {
        var buf = new byte[4];
        ReadFully(buf);
        return BinaryPrimitives.ReadInt32BigEndian(buf);
    }

    private long ReadInt64BE()
    {
        var buf = new byte[8];
        ReadFully(buf);
        return BinaryPrimitives.ReadInt64BigEndian(buf);
    }

    private void ReadFully(byte[] buf)
    {
        var pos = 0;
        while (pos < buf.Length)
        {
            var n = _input.Read(buf, pos, buf.Length - pos);
            if (n <= 0)
                throw new EndOfStreamException("scrcpy control socket closed mid-message.");
            pos += n;
        }
    }
}

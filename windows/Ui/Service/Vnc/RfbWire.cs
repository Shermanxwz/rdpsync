// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Buffers.Binary;
using System.IO;

namespace _1RM.Service.Vnc;

internal sealed class RfbWire(Stream stream)
{
    internal Stream Stream { get; } = stream;
    internal int Byte()
    {
        var b = Stream.ReadByte();
        return b < 0 ? throw new EndOfStreamException() : b;
    }
    internal int U16()
    {
        Span<byte> buffer = stackalloc byte[2];
        Stream.ReadExactly(buffer);
        return BinaryPrimitives.ReadUInt16BigEndian(buffer);
    }
    internal int I32()
    {
        Span<byte> buffer = stackalloc byte[4];
        Stream.ReadExactly(buffer);
        return BinaryPrimitives.ReadInt32BigEndian(buffer);
    }
    internal byte[] Bytes(int size, int limit = 1024 * 1024)
    {
        Require(size >= 0 && size <= limit);
        var data = new byte[size];
        Stream.ReadExactly(data);
        return data;
    }
    internal void Put(int value) => Stream.WriteByte(checked((byte)value));
    internal void Put16(int value)
    {
        Span<byte> buf = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(buf, checked((ushort)value));
        Stream.Write(buf);
    }
    internal void Put32(int value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(buf, value);
        Stream.Write(buf);
    }

    internal static void Require(bool ok)
    {
        if (!ok) throw new InvalidDataException("无效的 RFB 消息。");
    }
}

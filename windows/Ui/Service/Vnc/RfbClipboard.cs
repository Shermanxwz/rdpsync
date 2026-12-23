// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.IO;
using System.IO.Compression;
using System.Text;
using static _1RM.Service.Vnc.RfbWire;

namespace _1RM.Service.Vnc;

internal sealed class RfbClipboard(Action<int, byte[]> send, Action<string> receive)
{
    internal const int Limit = 1_048_576;
    private const int Text = 1, Caps = 1 << 24, Request = 1 << 25, Peek = 1 << 26, Notify = 1 << 27, Provide = 1 << 28;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private readonly object _gate = new();
    private int _actions, _max;
    private byte[]? _pending;

    internal void Clear() { lock (_gate) _pending = null; }
    internal bool Offer(string value)
    {
        if (value.Length > Limit) return false;
        var normalized = value.ReplaceLineEndings("\n").Split('\0', 2)[0];
        lock (_gate)
        {
            if ((_actions & (Provide | Text)) != (Provide | Text))
            {
                send(0, Encoding.Latin1.GetBytes(normalized));
                return true;
            }
            var data = Encoding.UTF8.GetBytes(normalized.Replace("\n", "\r\n") + '\0');
            if (data.Length > Limit) return false;
            _pending = data;
            if (data.Length <= _max || (_actions & Notify) == 0) SendText(data);
            else send(Notify | Text, []);
            return true;
        }
    }

    private void SendText(byte[] data)
    {
        using var target = new MemoryStream();
        using (var stream = new ZLibStream(target, CompressionLevel.Fastest, true))
        {
            new RfbWire(stream).Put32(data.Length);
            stream.Write(data);
        }
        send(Provide | Text, target.ToArray());
    }

    internal void Read(byte[] payload, bool extended, bool enabled, bool writable)
    {
        lock (_gate)
        {
            if (!extended)
            {
                if (enabled)
                {
                    string value;
                    try { value = StrictUtf8.GetString(payload); }
                    catch (DecoderFallbackException) { value = Encoding.Latin1.GetString(payload); }
                    _pending = null;
                    receive(value);
                }
                return;
            }
            using var buffer = new MemoryStream(payload, false);
            var source = new RfbWire(buffer);
            int flags = source.I32();
            bool text = (flags & Text) != 0;
            if ((flags & Caps) != 0)
            {
                Require(payload.Length == 4 + 4 * System.Numerics.BitOperations.PopCount((uint)(flags & 65535)));
                _actions = flags;
                _max = text ? Math.Max(0, source.I32()) : 0;
                send(Caps | Request | Peek | Notify | Provide | Text, new byte[4]);
                return;
            }
            switch (flags & unchecked((int)0xff000000))
            {
                case Request when text && writable && _pending != null: SendText(_pending); break;
                case Peek when writable: send(Notify | (_pending == null ? 0 : Text), []); break;
                case Notify when enabled:
                    _pending = null;
                    if (text && (_actions & Request) != 0) send(Request | Text, []);
                    break;
                case Provide when text && enabled:
                    using (var stream = new ZLibStream(buffer, CompressionMode.Decompress))
                    {
                        var input = new RfbWire(stream);
                        var data = input.Bytes(input.I32(), Limit);
                        Require(data.Length > 0 && data[^1] == 0);
                        _pending = null;
                        receive(StrictUtf8.GetString(data, 0, data.Length - 1).Replace("\r\n", "\n"));
                    }
                    break;
            }
        }
    }
}

internal static class VncKeys
{
    internal const int Shift = 0xffe1, Ctrl = 0xffe3, Meta = 0xffe7, Alt = 0xffe9, Super = 0xffeb;
    internal const int Esc = 0xff1b, Tab = 0xff09, Delete = 0xffff, Backspace = 0xff08, Return = 0xff0d;
    internal static int Symbol(int c) => c switch
    {
        8 => Backspace, 9 => Tab, 10 or 13 => Return, 27 => Esc, 127 => Delete,
        >= 32 and <= 126 or >= 160 and <= 255 => c, _ => 0x01000000 | c
    };
}

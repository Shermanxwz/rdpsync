// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using static _1RM.Service.Vnc.RfbWire;

namespace _1RM.Service.Vnc;

internal sealed record VncStats(string Security, string Encoding, int Width, int Height, int Fps, long? Rtt)
{
    public override string ToString() => $"{Security} · {Encoding} · {Width}×{Height} · {Fps} FPS · RTT {(Rtt is long r ? r + " ms" : "—")}";
}

internal sealed class VncClient : IDisposable
{
    private readonly VncProfile _profile;
    private readonly IRfbSurface _frame;
    private readonly RfbSecurity _security;
    private readonly RfbClipboard _clipboard;
    private readonly Action<VncStats> _onFrame;
    private readonly TcpClient _socket = new();
    private readonly object _writeLock = new();
    private RfbWire? _output;
    private RfbWire _src = null!;
    private volatile bool _closed, _viewOnly, _clipboardSync;
    private bool _continuous, _triedContinuous, _fence;
    private long _lastPing;
    private long? _rtt;
    private string _encoding = "—";

    internal VncClient(VncProfile profile, VncLogin login, IVncCertificateVerifier verifier, IRfbSurface frame,
        Action<VncStats> onFrame, Action<string> onClipboard)
    {
        _profile = profile;
        _frame = frame;
        _onFrame = onFrame;
        _security = new RfbSecurity(profile, login, verifier);
        _viewOnly = profile.ViewOnly;
        _clipboardSync = profile.ClipboardSync;
        _clipboard = new RfbClipboard((flags, data) => Send(w =>
        {
            w.Put(6); w.Put(0); w.Put16(0);
            w.Put32(flags == 0 ? data.Length : -(4 + data.Length));
            if (flags != 0) w.Put32(flags);
            w.Stream.Write(data);
        }), onClipboard);
    }

    internal bool ViewOnly { get => _viewOnly; set { _viewOnly = value; if (value) _clipboard.Clear(); } }
    internal bool ClipboardSync { get => _clipboardSync; set { _clipboardSync = value; if (!value) _clipboard.Clear(); } }
    public void Dispose()
    {
        _closed = true;
        _socket.Dispose();
    }

    internal void Run(string host, int port, CancellationToken ct)
    {
        using var cancel = ct.Register(Dispose);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        _socket.ConnectAsync(host, port, timeout.Token).AsTask().GetAwaiter().GetResult();
        _socket.NoDelay = true;
        _socket.ReceiveTimeout = 20_000;
        _socket.SendTimeout = 15_000;
        _socket.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
        using var transport = _security.Negotiate(_socket.GetStream());
        using var input = new BufferedStream(transport, 65536);
        _src = new RfbWire(input);
        int width = _src.U16(), height = _src.U16();
        _src.Bytes(16);
        _src.Bytes(_src.I32());
        RfbDecoder.CheckSize(width, height);
        _frame.Resize(width, height);
        _socket.ReceiveTimeout = 0;
        lock (_writeLock)
        {
            _output = new RfbWire(new BufferedStream(transport, 16384));
            Setup();
            Request(false);
        }
        using var decoder = new RfbDecoder(_frame);
        Loop(decoder);
    }

    private void Send(Action<RfbWire> action)
    {
        lock (_writeLock)
        {
            if (_closed || _output == null) return;
            action(_output);
            _output.Stream.Flush();
        }
    }

    private void Setup() => Send(w =>
    {
        w.Put32(0);
        w.Stream.Write([32, 24, 0, 1, 0, 255, 0, 255, 0, 255, 16, 8, 0, 0, 0, 0]);
        var (quality, level) = _profile.QualityPreset switch
        {
            "high" => (9, 2), "balanced" => (6, 5), "low" => (3, 8), _ => _profile.Tunneled ? (6, 6) : (8, 3)
        };
        int[] encodings = [1, 7, 16, 6, 5, 0, -260, -308, -223, -224, -312, -313, quality - 32, level - 256, unchecked((int)0xc0a1e5ce)];
        w.Put(2); w.Put(0); w.Put16(encodings.Length);
        foreach (var e in encodings) w.Put32(e);
    });

    private void Request(bool incremental, bool enable = false) => Send(w =>
    {
        w.Put(enable ? 150 : 3); w.Put(enable || incremental ? 1 : 0);
        w.Put32(0); w.Put16(_frame.Width); w.Put16(_frame.Height);
    });

    private void Loop(RfbDecoder decoder)
    {
        var timer = Stopwatch.StartNew();
        int frames = 0, fps = 0;
        while (!_closed)
        {
            switch (_src.Byte())
            {
                case 0:
                    var resized = Update(decoder);
                    if (!_continuous || resized) Request(!resized);
                    if (resized && _continuous) Request(false, true);
                    var now = Environment.TickCount64;
                    if (_fence && now - _lastPing >= 2000)
                    {
                        _lastPing = now;
                        var ping = new byte[8];
                        BinaryPrimitives.WriteInt64BigEndian(ping, now);
                        SendFence(int.MinValue, ping);
                    }
                    ++frames;
                    if (timer.ElapsedMilliseconds >= 1000)
                    {
                        fps = (int)(frames * 1000L / timer.ElapsedMilliseconds);
                        frames = 0;
                        timer.Restart();
                    }
                    _onFrame(new VncStats(_security.Name, _encoding, _frame.Width, _frame.Height, fps, _rtt));
                    break;
                case 1: _src.Bytes(3); _src.Bytes(_src.U16() * 6); break;
                case 2: break;
                case 3:
                    _src.Bytes(3);
                    int size = _src.I32();
                    Require(size != int.MinValue);
                    _clipboard.Read(_src.Bytes(Math.Abs(size), RfbClipboard.Limit + 8192), size < 0, ClipboardSync, !ViewOnly);
                    break;
                case 150:
                    if (!_triedContinuous) { _triedContinuous = _continuous = true; Request(false, true); }
                    else if (_continuous) { _continuous = false; Request(true); }
                    break;
                case 248:
                    _src.Bytes(3);
                    int flags = _src.I32();
                    var data = _src.Bytes(_src.Byte(), 64);
                    _fence = true;
                    if (flags < 0) SendFence(flags & 3, data);
                    else if (data.Length == 8 && BinaryPrimitives.ReadInt64BigEndian(data) == _lastPing)
                        _rtt = Environment.TickCount64 - _lastPing;
                    break;
                default: throw new InvalidDataException("服务器发送了未知的 RFB 消息。");
            }
        }
    }

    private void SendFence(int flags, byte[] data) => Send(w =>
    {
        w.Put(248); w.Put(0); w.Put16(0); w.Put32(flags); w.Put(data.Length); w.Stream.Write(data);
    });

    private bool Update(RfbDecoder decoder)
    {
        _src.Byte();
        int count = _src.U16();
        bool resized = false, complete = false, locked = false;
        long volume = 0;
        try
        {
            for (int n = 0; n < count; n++)
            {
                int x = _src.U16(), y = _src.U16(), w = _src.U16(), h = _src.U16(), encoding = _src.I32();
                if (encoding == -224) break;
                if (encoding is -223 or -308)
                {
                    if (encoding == -308)
                    {
                        int screens = _src.Byte();
                        _src.Bytes(3 + 16 * screens);
                        if (x == 1 && y != 0) continue;
                    }
                    if (w != _frame.Width || h != _frame.Height)
                    {
                        RfbDecoder.CheckSize(w, h);
                        Require((volume += (long)w * h) <= 67_108_864);
                        if (locked) { locked = false; _frame.End(false); }
                        _frame.Resize(w, h);
                        resized = true;
                    }
                    continue;
                }
                Require((volume += (long)w * h) <= 67_108_864);
                if (!locked) { _frame.Begin(); locked = true; }
                decoder.Decode(_src, x, y, w, h, encoding);
                _frame.Changed(x, y, w, h);
                _encoding = encoding switch { 0 => "Raw", 1 => "CopyRect", 5 => "Hextile", 6 => "Zlib", 16 => "ZRLE", _ => "Tight" };
            }
            complete = true;
            return resized;
        }
        finally { if (locked) _frame.End(complete); }
    }

    private static void KeyEvent(RfbWire w, int symbol, bool down)
    {
        w.Put(4); w.Put(down ? 1 : 0); w.Put16(0); w.Put32(symbol);
    }
    internal void Key(int symbol, bool down) { if (!ViewOnly) Send(w => KeyEvent(w, symbol, down)); }
    internal void Chord(params int[] symbols)
    {
        if (!ViewOnly) Send(w =>
        {
            foreach (int key in symbols) KeyEvent(w, key, true);
            for (int i = symbols.Length - 1; i >= 0; --i) KeyEvent(w, symbols[i], false);
        });
    }
    internal void Text(string text)
    {
        if (!ViewOnly) Send(w =>
        {
            foreach (var c in text.EnumerateRunes())
            {
                var sym = VncKeys.Symbol(c.Value);
                KeyEvent(w, sym, true); KeyEvent(w, sym, false);
            }
        });
    }
    internal void Pointer(int x, int y, int mask)
    {
        if (!ViewOnly) Send(w =>
        {
            w.Put(5); w.Put(mask);
            w.Put16(Math.Clamp(x, 0, _frame.Width - 1)); w.Put16(Math.Clamp(y, 0, _frame.Height - 1));
        });
    }
    internal bool SendClipboard(string text) => !ViewOnly && !_closed && _clipboard.Offer(text);

    // One input-worker action. Keep the Dispatcher and the socket write lock free during delivery.
    internal void PasteOnIos(string text)
    {
        if (_profile.TargetOs != "ios" || text.Length == 0 || text[0] == '\0' || !SendClipboard(text)) return;
        Thread.Sleep(60);
        Chord(VncKeys.Super, 'v');
    }
}

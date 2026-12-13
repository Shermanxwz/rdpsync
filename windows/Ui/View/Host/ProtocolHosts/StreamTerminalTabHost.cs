// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Ports;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using _1RM.Model.Protocol;
using _1RM.Model.Protocol.Base;

namespace _1RM.View.Host.ProtocolHosts;

/// <summary>Native WebView2 xterm.js terminal runner for Telnet (TCP + IAC) and Serial (COM) sessions.</summary>
internal sealed class StreamTerminalTabHost : HostBase
{
    private readonly WebView2SshTerminalRenderer _renderer;
    private CancellationTokenSource? _cts;
    private Stream? _activeStream;
    private TcpClient? _tcpClient;
    private SerialPort? _serialPort;
    private bool _closed;

    public StreamTerminalTabHost(ProtocolBase protocol) : base(protocol, canFullScreen: true)
    {
        _renderer = new WebView2SshTerminalRenderer((protocol.Protocol ?? "TERMINAL").ToUpperInvariant());
        _renderer.OnToggleFullscreen = () =>
        {
            if (ParentWindow is FullScreenWindowView)
                _1RM.Service.IoC.Get<_1RM.Service.SessionControlService>().MoveProtocolHostToTab(ConnectionId);
            else
                _1RM.Service.IoC.Get<_1RM.Service.SessionControlService>().MoveSessionToFullScreen(ConnectionId);
        };
        Content = _renderer.View;
        _renderer.Input += OnUserInput;
        _renderer.Failed += OnRendererFailed;
    }

    public override ProtocolHostType GetProtocolHostType() => ProtocolHostType.Native;
    public override IntPtr GetHostHwnd() => IntPtr.Zero;
    public override void FocusOnMe() => _renderer.Focus();

    public override void Conn()
    {
        Dispatcher.VerifyAccess();
        if (_closed) return;
        StopTransport();
        _cts = new CancellationTokenSource();
        Status = ProtocolHostStatus.Connecting;
        _renderer.ShowStatus($"正在连接 {ProtocolServer.Protocol}…");
        _ = RunAsync(_cts.Token);
    }

    public override void ReConn() => Conn();

    private void OnRendererFailed()
    {
        StopTransport();
        Status = ProtocolHostStatus.Disconnected;
        _renderer.ShowStatus("本地终端渲染器已停止，连接已断开。");
    }

    private void OnUserInput(ReadOnlyMemory<byte> bytes)
    {
        var stream = _activeStream;
        if (stream == null || bytes.IsEmpty) return;
        var copy = bytes.ToArray();
        _ = Task.Run(async () =>
        {
            try { await stream.WriteAsync(copy); await stream.FlushAsync(); }
            catch { }
        });
    }

    private async Task RunAsync(CancellationToken ct)
    {
        try
        {
            await _renderer.InitializeAsync(ct);
            if (ProtocolServer is Telnet telnet)
                await RunTelnetAsync(telnet, ct);
            else if (ProtocolServer is Serial serial)
                await RunSerialAsync(serial, ct);
            else
                _renderer.ShowStatus($"不支持的流式终端协议：{ProtocolServer.Protocol}");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Status = ProtocolHostStatus.Disconnected;
            _renderer.ShowStatus($"连接失败：{ex.Message}");
        }
    }

    private async Task RunTelnetAsync(Telnet telnet, CancellationToken ct)
    {
        var host = (telnet.Address ?? string.Empty).Trim();
        var port = int.TryParse(telnet.Port, NumberStyles.None, CultureInfo.InvariantCulture, out var p) && p is >= 1 and <= 65535 ? p : 23;
        var client = new TcpClient();
        _tcpClient = client;
        await client.ConnectAsync(host, port, ct);
        var stream = client.GetStream();
        _activeStream = stream;
        Status = ProtocolHostStatus.Connected;
        await _renderer.RenderBytesAsync(Encoding.UTF8.GetBytes($"\u001b[32m已连接到 Telnet {host}:{port}\u001b[0m\r\n"), ct);

        var buf = new byte[4096];
        var outBuf = new List<byte>(4096);
        while (!ct.IsCancellationRequested)
        {
            var n = await stream.ReadAsync(buf, ct);
            if (n <= 0) break;
            outBuf.Clear();
            await FilterTelnetIacAsync(buf, n, outBuf, stream, ct);
            if (outBuf.Count > 0)
                await _renderer.RenderBytesAsync(outBuf.ToArray(), ct);
        }
        Status = ProtocolHostStatus.Disconnected;
        await _renderer.RenderBytesAsync(Encoding.UTF8.GetBytes("\r\n\u001b[33m[Telnet 连接已关闭]\u001b[0m\r\n"), ct);
    }

    internal static async Task FilterTelnetIacAsync(byte[] buf, int count, List<byte> output, Stream? replyStream, CancellationToken ct)
    {
        for (int i = 0; i < count; i++)
        {
            if (buf[i] != 255) { output.Add(buf[i]); continue; }
            if (i + 1 >= count) break;
            byte cmd = buf[++i];
            if (cmd == 255) { output.Add(255); continue; }
            if (cmd is 251 or 252 or 253 or 254 && i + 1 < count)
            {
                byte opt = buf[++i];
                if (replyStream != null)
                {
                    byte reply = cmd == 253 ? (byte)252 : cmd == 251 ? (byte)254 : (byte)0;
                    if (reply != 0)
                        await replyStream.WriteAsync(new byte[] { 255, reply, opt }, ct);
                }
            }
            else if (cmd == 250) // SB ... IAC SE
            {
                while (i + 1 < count)
                {
                    i++;
                    if (buf[i] == 255 && i + 1 < count && buf[i + 1] == 240) { i++; break; }
                }
            }
        }
    }

    private async Task RunSerialAsync(Serial serial, CancellationToken ct)
    {
        var portName = string.IsNullOrWhiteSpace(serial.SerialPort) ? "COM1" : serial.SerialPort.Trim();
        var baud = int.TryParse(serial.BitRate, NumberStyles.None, CultureInfo.InvariantCulture, out var b) && b > 0 ? b : 9600;
        var dataBits = int.TryParse(serial.DataBits, NumberStyles.None, CultureInfo.InvariantCulture, out var db) && db is >= 5 and <= 8 ? db : 8;
        var parity = (serial.Parity ?? "NONE").Trim().ToUpperInvariant() switch
        {
            "ODD" => Parity.Odd,
            "EVEN" => Parity.Even,
            "MARK" => Parity.Mark,
            "SPACE" => Parity.Space,
            _ => Parity.None
        };
        var stopBits = (serial.StopBits ?? "1").Trim() switch
        {
            "1.5" => StopBits.OnePointFive,
            "2" => StopBits.Two,
            _ => StopBits.One
        };
        var sp = new SerialPort(portName, baud, parity, dataBits, stopBits) { ReadTimeout = 500, WriteTimeout = 500 };
        sp.Open();
        _serialPort = sp;
        _activeStream = sp.BaseStream;
        Status = ProtocolHostStatus.Connected;
        await _renderer.RenderBytesAsync(Encoding.UTF8.GetBytes($"\u001b[32m已打开串口 {portName} ({baud} bps)\u001b[0m\r\n"), ct);

        var buf = new byte[4096];
        while (!ct.IsCancellationRequested && sp.IsOpen)
        {
            try
            {
                var n = await sp.BaseStream.ReadAsync(buf, ct);
                if (n > 0)
                    await _renderer.RenderBytesAsync(buf.AsMemory(0, n), ct);
            }
            catch (TimeoutException) { }
        }
        Status = ProtocolHostStatus.Disconnected;
    }

    private void StopTransport()
    {
        try { _cts?.Cancel(); } catch { }
        try { _cts?.Dispose(); } catch { }
        _cts = null;
        _activeStream = null;
        try { _tcpClient?.Close(); _tcpClient?.Dispose(); } catch { }
        _tcpClient = null;
        try { if (_serialPort?.IsOpen == true) _serialPort.Close(); _serialPort?.Dispose(); } catch { }
        _serialPort = null;
    }

    public override void Close()
    {
        if (_closed) return;
        _closed = true;
        StopTransport();
        _renderer.Input -= OnUserInput;
        _renderer.Failed -= OnRendererFailed;
        try { _renderer.Dispose(); } catch { }
        base.Close();
    }
}

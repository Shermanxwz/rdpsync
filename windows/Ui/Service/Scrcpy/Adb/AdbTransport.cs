// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using _1RM.Service.Ssh;
using Renci.SshNet;

namespace _1RM.Service.Scrcpy.Adb;

public interface IAdbTransport : IDisposable
{
    AdbMessage ReadMessage();
    void WriteMessage(AdbMessage message);
}

/// <summary>
/// Framing ADB transport over any bidirectional <see cref="Stream"/>.
/// </summary>
public sealed class StreamAdbTransport : IAdbTransport
{
    private readonly Stream _input;
    private readonly Stream _output;
    private readonly Action? _onDispose;
    private readonly object _writeLock = new();
    private int _disposed;

    public StreamAdbTransport(Stream bidirectionalStream, Action? onDispose = null)
        : this(bidirectionalStream, bidirectionalStream, onDispose) { }

    public StreamAdbTransport(Stream input, Stream output, Action? onDispose = null)
    {
        _input = input ?? throw new ArgumentNullException(nameof(input));
        _output = output ?? throw new ArgumentNullException(nameof(output));
        _onDispose = onDispose;
    }

    public AdbMessage ReadMessage()
    {
        var headerBytes = new byte[AdbProtocol.HeaderBytes];
        ReadExact(_input, headerBytes);
        var hdr = AdbProtocol.ParseHeader(headerBytes);
        var data = hdr.DataLength == 0 ? Array.Empty<byte>() : new byte[hdr.DataLength];
        if (hdr.DataLength > 0)
            ReadExact(_input, data);
        return new AdbMessage(hdr.Command, hdr.Arg0, hdr.Arg1, data);
    }

    public void WriteMessage(AdbMessage message)
    {
        var header = message.EncodeHeader();
        lock (_writeLock)
        {
            _output.Write(header, 0, header.Length);
            if (message.Data.Length > 0)
                _output.Write(message.Data, 0, message.Data.Length);
            _output.Flush();
        }
    }

    internal static void ReadExact(Stream stream, byte[] buffer)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = stream.Read(buffer, offset, buffer.Length - offset);
            if (read <= 0)
                throw new EndOfStreamException($"ADB transport closed after {offset}/{buffer.Length} bytes.");
            offset += read;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _onDispose?.Invoke(); } catch { }
        try { _input.Dispose(); } catch { }
        if (!ReferenceEquals(_input, _output))
        {
            try { _output.Dispose(); } catch { }
        }
    }
}

/// <summary>
/// Direct TCP ADB transport (<c>NoDelay = true</c>, 256 KiB send/receive buffers).
/// </summary>
public sealed class TcpAdbTransport : IAdbTransport
{
    public const int SocketBufferBytes = 256 * 1024;
    private readonly TcpClient _tcp;
    private readonly StreamAdbTransport _inner;

    private TcpAdbTransport(TcpClient tcp)
    {
        _tcp = tcp;
        _inner = new StreamAdbTransport(tcp.GetStream(), () => tcp.Dispose());
    }

    public static async Task<TcpAdbTransport> ConnectAsync(
        string host,
        int port,
        int connectTimeoutMs = 15_000,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(host)) throw new ArgumentException("ADB host is required.", nameof(host));
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));

        var tcp = new TcpClient
        {
            NoDelay = true,
            ReceiveBufferSize = SocketBufferBytes,
            SendBufferSize = SocketBufferBytes,
        };
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(connectTimeoutMs);
        try
        {
            await tcp.ConnectAsync(host, port, cts.Token).ConfigureAwait(false);
            return new TcpAdbTransport(tcp);
        }
        catch
        {
            tcp.Dispose();
            throw;
        }
    }

    public AdbMessage ReadMessage() => _inner.ReadMessage();
    public void WriteMessage(AdbMessage message) => _inner.WriteMessage(message);
    public void Dispose() => _inner.Dispose();
}

/// <summary>
/// ADB transport tunneled over a verified <see cref="SshClient"/> local port forward
/// (<c>ForwardedPortLocal("127.0.0.1", 0, remoteAdbHost, (uint)remoteAdbPort)</c>).
/// Enforces existing <see cref="NativeSshSession.ConnectVerifiedAsync{T}"/> host-key fingerprint pinning.
/// </summary>
public sealed class SshTunneledAdbTransport : IAdbTransport
{
    private readonly SshClient _sshClient;
    private readonly PrivateKeyFile? _privateKeyFile;
    private readonly ForwardedPortLocal _forwardedPort;
    private readonly TcpAdbTransport _tcpTransport;
    private int _disposed;

    public uint LocalBoundPort => _forwardedPort.BoundPort;
    public string RemoteAdbHost { get; }
    public int RemoteAdbPort { get; }

    private SshTunneledAdbTransport(
        SshClient sshClient,
        PrivateKeyFile? privateKeyFile,
        ForwardedPortLocal forwardedPort,
        TcpAdbTransport tcpTransport,
        string remoteAdbHost,
        int remoteAdbPort)
    {
        _sshClient = sshClient;
        _privateKeyFile = privateKeyFile;
        _forwardedPort = forwardedPort;
        _tcpTransport = tcpTransport;
        RemoteAdbHost = remoteAdbHost;
        RemoteAdbPort = remoteAdbPort;
    }

    public static async Task<SshTunneledAdbTransport> ConnectAsync(
        string sshHost,
        int sshPort,
        string sshUsername,
        string? password,
        byte[]? privateKeyBytes,
        string? passphrase,
        string expectedHostFingerprint,
        string remoteAdbHost = "127.0.0.1",
        int remoteAdbPort = 5555,
        int connectTimeoutMs = 15_000,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(remoteAdbHost))
            throw new ArgumentException("Remote ADB host is required.", nameof(remoteAdbHost));
        if (remoteAdbPort is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(remoteAdbPort));

        PrivateKeyFile? keyFile = null;
        AuthenticationMethod auth;
        if (privateKeyBytes is { Length: > 0 })
        {
            using var ms = new MemoryStream(privateKeyBytes, writable: false);
            keyFile = new PrivateKeyFile(ms, passphrase);
            auth = new PrivateKeyAuthenticationMethod(sshUsername, keyFile);
        }
        else
        {
            auth = new PasswordAuthenticationMethod(sshUsername, password ?? string.Empty);
        }

        SshClient? client = null;
        ForwardedPortLocal? forward = null;
        try
        {
            client = await NativeSshSession.ConnectVerifiedAsync(
                sshHost,
                sshPort,
                sshUsername,
                auth,
                expectedHostFingerprint,
                info => new SshClient(info),
                ct).ConfigureAwait(false);

            forward = new ForwardedPortLocal("127.0.0.1", 0, remoteAdbHost, (uint)remoteAdbPort);
            client.AddForwardedPort(forward);
            forward.Start();

            var tcp = await TcpAdbTransport.ConnectAsync("127.0.0.1", (int)forward.BoundPort, connectTimeoutMs, ct)
                .ConfigureAwait(false);
            return new SshTunneledAdbTransport(client, keyFile, forward, tcp, remoteAdbHost, remoteAdbPort);
        }
        catch
        {
            try { forward?.Stop(); } catch { }
            try { forward?.Dispose(); } catch { }
            try { client?.Dispose(); } catch { }
            try { keyFile?.Dispose(); } catch { }
            throw;
        }
    }

    public AdbMessage ReadMessage() => _tcpTransport.ReadMessage();
    public void WriteMessage(AdbMessage message) => _tcpTransport.WriteMessage(message);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _tcpTransport.Dispose(); } catch { }
        try { _forwardedPort.Stop(); } catch { }
        try { _forwardedPort.Dispose(); } catch { }
        try { _sshClient.Dispose(); } catch { }
        try { _privateKeyFile?.Dispose(); } catch { }
    }
}

public sealed record AdbUsbDeviceInfo(
    string Serial,
    string State,
    string? Product,
    string? Model,
    string? Device,
    string? TransportId);

/// <summary>
/// Thin host-bridge wrapper around the bundled Apache-2.0 <c>scrcpy/adb.exe</c> binary
/// for Windows USB discovery (<c>adb devices -l</c>), USB-to-TCP promotion (<c>adb tcpip 5555</c>),
/// Android 11+ wireless pairing (<c>adb pair host:port code</c>), and ADB server smart-socket
/// (<c>127.0.0.1:5037</c>) multiplexing (<c>host:transport:&lt;serial&gt;</c>).
/// </summary>
public sealed class AdbHostBridgeClient
{
    public const int DefaultAdbServerPort = 5037;
    private static readonly Regex DeviceLineRegex = new(
        @"^(?<serial>\S+)\s+(?<state>device|offline|unauthorized|recovery|sideload|bootloader|host)(?<rest>.*)$",
        RegexOptions.Compiled);

    public string AdbExecutablePath { get; }
    public int ServerPort { get; }

    public AdbHostBridgeClient(string? adbExecutablePath = null, int serverPort = DefaultAdbServerPort)
    {
        AdbExecutablePath = string.IsNullOrWhiteSpace(adbExecutablePath)
            ? ResolveBundledAdbPath()
            : adbExecutablePath;
        ServerPort = serverPort;
    }

    public static string ResolveBundledAdbPath()
    {
        var baseDir = AppContext.BaseDirectory;
        return Path.Combine(baseDir, "scrcpy", "adb.exe");
    }

    public static string ResolveBundledServerJarPath()
    {
        var baseDir = AppContext.BaseDirectory;
        return Path.Combine(baseDir, "scrcpy", "scrcpy-server.jar");
    }

    public static IReadOnlyList<AdbUsbDeviceInfo> ParseDevicesOutput(string output)
    {
        var result = new List<AdbUsbDeviceInfo>();
        if (string.IsNullOrWhiteSpace(output)) return result;

        using var reader = new StringReader(output);
        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith("List of devices", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("*", StringComparison.Ordinal))
                continue;

            var match = DeviceLineRegex.Match(trimmed);
            if (!match.Success) continue;

            string? product = null, model = null, device = null, transportId = null;
            var rest = match.Groups["rest"].Value;
            foreach (var token in rest.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                var idx = token.IndexOf(':');
                if (idx <= 0 || idx >= token.Length - 1) continue;
                var key = token[..idx];
                var val = token[(idx + 1)..];
                switch (key)
                {
                    case "product": product = val; break;
                    case "model": model = val; break;
                    case "device": device = val; break;
                    case "transport_id": transportId = val; break;
                }
            }

            result.Add(new AdbUsbDeviceInfo(
                Serial: match.Groups["serial"].Value,
                State: match.Groups["state"].Value,
                Product: product,
                Model: model,
                Device: device,
                TransportId: transportId));
        }
        return result;
    }

    public async Task<IReadOnlyList<AdbUsbDeviceInfo>> ListDevicesAsync(CancellationToken ct = default)
    {
        var (exitCode, stdout, stderr) = await RunAdbCommandAsync(new[] { "devices", "-l" }, ct).ConfigureAwait(false);
        if (exitCode != 0)
            throw new IOException($"adb devices failed (exit {exitCode}): {stderr.Trim()}");
        return ParseDevicesOutput(stdout);
    }

    public async Task<string> EnableTcpIpAsync(string serial, int port = 5555, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(serial)) throw new ArgumentException("Serial is required.", nameof(serial));
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        var (exitCode, stdout, stderr) = await RunAdbCommandAsync(
            new[] { "-s", serial, "tcpip", port.ToString(CultureInfo.InvariantCulture) }, ct).ConfigureAwait(false);
        if (exitCode != 0)
            throw new IOException($"adb tcpip failed (exit {exitCode}): {stderr.Trim()}");
        return stdout.Trim();
    }

    public async Task<string> PairWirelessAsync(string host, int port, string pairingCode, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(host)) throw new ArgumentException("Host is required.", nameof(host));
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        if (string.IsNullOrWhiteSpace(pairingCode)) throw new ArgumentException("Pairing code is required.", nameof(pairingCode));
        var (exitCode, stdout, stderr) = await RunAdbCommandAsync(
            new[] { "pair", $"{host}:{port}", pairingCode.Trim() }, ct).ConfigureAwait(false);
        if (exitCode != 0)
            throw new IOException($"adb pair failed (exit {exitCode}): {stderr.Trim()}");
        return stdout.Trim();
    }

    public async Task EnsureServerStartedAsync(CancellationToken ct = default)
    {
        var (exitCode, _, stderr) = await RunAdbCommandAsync(new[] { "start-server" }, ct).ConfigureAwait(false);
        if (exitCode != 0)
            throw new IOException($"adb start-server failed (exit {exitCode}): {stderr.Trim()}");
    }

    /// <summary>
    /// Opens a direct service stream (<c>localabstract:...</c>, <c>shell:...</c>, <c>sync:</c>)
    /// through the local ADB host daemon (<c>127.0.0.1:5037</c>) bound to <paramref name="serial"/>.
    /// </summary>
    public async Task<TcpClient> OpenServerServiceAsync(string serial, string service, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(serial)) throw new ArgumentException("Serial is required.", nameof(serial));
        if (string.IsNullOrWhiteSpace(service)) throw new ArgumentException("Service is required.", nameof(service));

        var tcp = new TcpClient { NoDelay = true };
        try
        {
            await tcp.ConnectAsync(IPAddress.Loopback, ServerPort, ct).ConfigureAwait(false);
            var stream = tcp.GetStream();
            await SendSmartSocketCommandAsync(stream, $"host:transport:{serial}", ct).ConfigureAwait(false);
            await SendSmartSocketCommandAsync(stream, service, ct).ConfigureAwait(false);
            return tcp;
        }
        catch
        {
            tcp.Dispose();
            throw;
        }
    }

    public static byte[] FormatSmartSocketRequest(string command)
    {
        var payload = Encoding.UTF8.GetBytes(command);
        var header = Encoding.ASCII.GetBytes(payload.Length.ToString("X4", CultureInfo.InvariantCulture));
        var framed = new byte[4 + payload.Length];
        Buffer.BlockCopy(header, 0, framed, 0, 4);
        Buffer.BlockCopy(payload, 0, framed, 4, payload.Length);
        return framed;
    }

    private static async Task SendSmartSocketCommandAsync(Stream stream, string command, CancellationToken ct)
    {
        var framed = FormatSmartSocketRequest(command);
        await stream.WriteAsync(framed, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);

        var status = new byte[4];
        await ReadExactAsync(stream, status, ct).ConfigureAwait(false);
        var statusText = Encoding.ASCII.GetString(status);
        if (string.Equals(statusText, "OKAY", StringComparison.Ordinal))
            return;

        if (string.Equals(statusText, "FAIL", StringComparison.Ordinal))
        {
            var lenHex = new byte[4];
            await ReadExactAsync(stream, lenHex, ct).ConfigureAwait(false);
            var msgLen = int.Parse(Encoding.ASCII.GetString(lenHex), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            var msgBytes = new byte[Math.Clamp(msgLen, 0, 64 * 1024)];
            await ReadExactAsync(stream, msgBytes, ct).ConfigureAwait(false);
            throw new IOException($"ADB server rejected '{command}': {Encoding.UTF8.GetString(msgBytes)}");
        }
        throw new IOException($"Unexpected ADB server response '{statusText}' for '{command}'.");
    }

    private static async Task ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct).ConfigureAwait(false);
            if (n <= 0) throw new EndOfStreamException("ADB server socket closed unexpectedly.");
            offset += n;
        }
    }

    private async Task<(int ExitCode, string StdOut, string StdErr)> RunAdbCommandAsync(
        IReadOnlyList<string> args,
        CancellationToken ct)
    {
        if (!File.Exists(AdbExecutablePath))
            throw new FileNotFoundException($"Bundled adb.exe was not found at '{AdbExecutablePath}'.", AdbExecutablePath);

        var psi = new ProcessStartInfo
        {
            FileName = AdbExecutablePath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var arg in args)
            psi.ArgumentList.Add(arg);

        using var proc = Process.Start(psi) ?? throw new IOException("Failed to launch adb.exe.");
        var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = proc.StandardError.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        return (proc.ExitCode, await stdoutTask.ConfigureAwait(false), await stderrTask.ConfigureAwait(false));
    }
}

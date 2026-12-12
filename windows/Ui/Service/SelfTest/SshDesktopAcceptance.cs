// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using _1RM.Service.Ssh;
using _1RM.Service.Sync;
using _1RM.View.Host.ProtocolHosts;
using Newtonsoft.Json.Linq;

namespace _1RM.Service.SelfTest;

/// <summary>Used only by the disposable desktop acceptance process. The host is always loopback.</summary>
internal static class SshDesktopAcceptance
{
    internal static async Task<JObject> RunAsync(Window terminal, WebView2SshTerminalRenderer renderer,
        CancellationToken cancellation)
    {
        const string host = "127.0.0.1";
        var pin = Environment.GetEnvironmentVariable("RDPSYNC_FIXTURE_PIN");
        var secret = Environment.GetEnvironmentVariable("RDPSYNC_FIXTURE_LOGIN");
        Environment.SetEnvironmentVariable("RDPSYNC_FIXTURE_LOGIN", null);
        if (Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted" ||
            !int.TryParse(Environment.GetEnvironmentVariable("RDPSYNC_FIXTURE_PORT"), out int port) ||
            !Guid.TryParseExact(secret, "D", out _) || string.IsNullOrEmpty(pin)) throw new InvalidDataException();

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(25));
        var ct = timeout.Token;
        var root = Directory.CreateTempSubdirectory("rdpsync-ssh-");
        try
        {
            var endpoint = SshEndpoint.Parse(host, port);
            var row = new SshProfileWire(Guid.NewGuid().ToString("D"), "Desktop fixture", host, port, "fixture",
                "", Array.Empty<string>(), "", "", 0);
            var pins = new SshLocalHostPins(Path.Combine(root.FullName, "pins"));
            pins.SaveFirst(endpoint, pin);
            var store = new SshDeviceCredentials(Path.Combine(root.FullName, "login"), "desktop-fixture", row);
            int requests = 0;
            var client = new VerifiedNativeSsh(new SshTrustCoordinator(pins), terminal, row, (verified, token) =>
            {
                token.ThrowIfCancellationRequested();
                if (verified != pin) throw new InvalidDataException();
                return Task.FromResult(Interlocked.Increment(ref requests) == 1
                    ? new SshLogin(secret!, rememberOnSuccess: store) : store.Load(verified));
            });

            using var channel = await SshTerminalChannel.OpenVerifiedAsync(client.TerminalAsync, 96, 24, ct);
            var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var output = new StringBuilder();
            int acknowledged = 0;
            var reader = channel.ReadOutputAsync(async (frame, token) =>
            {
                if (output.Length + frame.Length > 1024) throw new InvalidDataException();
                await terminal.Dispatcher.InvokeAsync(() => renderer.RenderBytesAsync(frame, token)).Task.Unwrap();
                output.Append(Encoding.UTF8.GetString(frame.Span));
                acknowledged++;
                if (output.ToString().Contains("ready\r\n", StringComparison.Ordinal)) ready.TrySetResult(true);
            }, ct);
            if (await Task.WhenAny(ready.Task, reader).WaitAsync(ct) != ready.Task) throw new InvalidDataException();
            await channel.ResizeAsync(105, 36, ct);
            await channel.WriteInputAsync(Encoding.ASCII.GetBytes("abc"), ct);
            await reader.WaitAsync(ct);
            if (!output.ToString().Contains("fixture:abc\r\n", StringComparison.Ordinal) || acknowledged < 2 ||
                !store.Exists) throw new InvalidDataException();
            var list = await client.ListHomeAsync(ct);
            if (requests != 2 || list.Limited || !list.Items.Any(item =>
                    item.Name == "roundtrip.txt" && item.Bytes == 5 && !item.Link && !item.Directory))
                throw new InvalidDataException();

            store.Forget();
            return new JObject { ["step"] = "08-windows-ssh-loopback", ["ok"] = true,
                ["acknowledgedFrames"] = acknowledged, ["terminalResized"] = true,
                ["verifiedSftpEntry"] = true, ["usedSavedLogin"] = true };
        }
        finally { root.Delete(recursive: true); }
    }
}

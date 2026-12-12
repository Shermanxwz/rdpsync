// SPDX-License-Identifier: GPL-3.0-only
using System.Text;
using _1RM.Service.Ssh;
using _1RM.Service.Sync;
using Renci.SshNet;

// Only ephemeral secrets on stdin. No arbitrary targets, shell commands, file access or error text.
using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
var token = timeout.Token;
const string user = "fixture";
var stage = "input";
try
{
    var port = int.Parse((await Console.In.ReadLineAsync(token))!);
    var web = int.Parse((await Console.In.ReadLineAsync(token))!);
    var pin = (await Console.In.ReadLineAsync(token))!;
    var password = (await Console.In.ReadLineAsync(token))!;
    Require(Guid.TryParseExact(password, "D", out _) && web is >= 1024 and <= 65535 && port >= 1024);
    var endpoint = SshEndpoint.Parse("127.0.0.1", port);
    var url = $"http://127.0.0.1:{web}/shared/";
    stage = "read-android-rdp";
    var rdp = new WebDavSyncService();
    int count = await rdp.MergeCloudAsync(url, user, password, SyncFile.Profiles, rows =>
    {
        var records = RdpSyncWebDavManager.ParseRemoteRecords(rows, false);
        var first = records.Single();
        Require(first is { Name: "Android 远程", Port: 3390, Host: "desktop.invalid", Username: "fixture",
            Domain: "LAB", RdpServerName: "farm", PasswordProvided: false, Password: "" });
        stage = "write-windows-rdp";
        first.Name = "Windows 远程";
        first.Password = password; // Deliberate canary. The fixture rejects this in any PUT.
        first.SortOrder = 2;
        records.Add(new WebDavDeviceRecord { Name = "First", Username = user, Host = "added.invalid", SortOrder = 1 });
        return (RdpSyncWebDavManager.RecordsToJsonArray(records, false), records.Count);
    }, token);
    Require(count == 2);

    stage = "read-android-ssh";
    var dav = new SshProfileDav(url, user, password);
    var before = await dav.DownloadAsync(token);
    var row = before.Profiles.Single();
    Require(row is { Host: "shell.invalid", Username: "fixture", Port: 2222, Name: "Android 终端" }
        && row.Tags.SequenceEqual(new[] { "one", "两" }) && before.CanUpdate);
    stage = "write-windows-ssh";
    var changed = row with { Name = "Windows 终端", SortOrder = 9 };
    var merged = await new SshProfileSync(dav).ReconcileAsync(before.Profiles, new[] { changed }, token);
    Require(merged.Single().Name == changed.Name);
    stage = "conflicting-write";
    try { await dav.UploadAsync(before, before.Profiles, token); throw new InvalidDataException(); }
    catch (WebDavSyncException e) when (e.StatusCode == 412) { }

    stage = "verify-host";
    var trust = new SshTrustCoordinator(new Pins());
    var verified = await trust.ResolvePinAsync(endpoint, (presented, _) =>
        Task.FromResult<string?>(presented.Fingerprint == pin ? pin : null), token);
    Require(verified == pin);
    stage = "changed-key";
    try
    {
        using var wrong = await NativeSshSession.ConnectPasswordAsync(endpoint.Host, port, user, password,
            SshHostFingerprint.Calculate(new byte[32]), token);
        throw new InvalidDataException();
    }
    catch (SshFingerprintRequired e) { Require(e.Presented == pin); }

    stage = "ssh-pty";
    using (var channel = await SshTerminalChannel.OpenVerifiedAsync(
        ct => NativeSshSession.ConnectPasswordAsync(endpoint.Host, port, user, password, verified, ct), 80, 24, token))
    {
        await channel.ResizeAsync(105, 36, token);
        var output = new MemoryStream();
        var read = channel.ReadOutputAsync((bytes, _) =>
        {
            Require(output.Length + bytes.Length < 512);
            output.Write(bytes.Span);
            return Task.CompletedTask;
        }, token);
        await channel.WriteInputAsync("abc"u8.ToArray(), token);
        await read.WaitAsync(token);
        Require(Encoding.UTF8.GetString(output.ToArray()) == "fixture:abc\r\n");
    }

    stage = "read-only-sftp";
    using var auth = new PasswordAuthenticationMethod(user, password);
    var page = await ReadOnlySftp.HomeAsync(endpoint, user, verified, auth, token);
    Require(!page.Limited && page.Items.Single() is { Name: "roundtrip.txt", Bytes: 5, Link: false, Directory: false });
    Console.WriteLine("RDP_SSH_INTEROP_OK");
    return 0;
}
catch (Exception ex)
{
    Console.WriteLine($"Interop failed at {stage} ({ex.GetType().Name})");
    return 1;
}

static void Require(bool valid)
{
    if (!valid) throw new InvalidDataException();
}

sealed class Pins : ISshHostPins
{
    private string? _pin;
    public string? Read(SshEndpoint endpoint) => _pin;
    public void SaveFirst(SshEndpoint endpoint, string fingerprint)
    {
        if (_pin != null) throw new InvalidOperationException();
        _pin = fingerprint;
    }
}

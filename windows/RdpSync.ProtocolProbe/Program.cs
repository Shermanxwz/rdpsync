// SPDX-License-Identifier: GPL-3.0-only
using System.Text;
using _1RM.Service.Ssh;
using _1RM.Service.Vnc;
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

    stage = "vnc-interop";
    var vnc = new VncProfileDav(url, user, password);
    var screen = await vnc.DownloadAsync(token);
    var display = screen.Profiles.Single();
    Require(display is { Name: "Android 屏幕", TargetOs: "macos", ClipboardSync: true, InputMode: "trackpad" }
        && display.SshProfileId == row.Id && display.Tags.SequenceEqual(new[] { "🍎", "两" }));
    var screenDevices = await vnc.DownloadDevicesAsync(token);
    var screenSecret = screenDevices.Passwords[display.Id];
    Require(screenSecret.Length > 36 && screenSecret != password && screenSecret.EndsWith("  ", StringComparison.Ordinal));
    static byte[] Digest(string s) => System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(s));
    Require(Digest(VncProfileCodec.Encode(screen.Profiles)).SequenceEqual(screen.BodyHash!));
    Require(Digest(new VncDeviceDocument(screenDevices.Profiles, screenDevices.Passwords).Encode()).SequenceEqual(screenDevices.BodyHash!));
    var updatedDisplay = display with { Name = "Windows 屏幕", SortOrder = 12 };
    await vnc.UploadAsync(screen, [updatedDisplay], token);
    await vnc.UploadDevicesAsync(screenDevices, new VncDeviceDocument([updatedDisplay],
        new Dictionary<string, string> { [display.Id] = screenSecret + " 新 " }), token);

    stage = "read-android-credentials";
    var devices = await dav.DownloadDevicesAsync(token);
    Require(devices.Profiles.Count == 2 && devices.CanUpdate);
    var login = devices.Profiles.Single(p => p.Host == endpoint.Host && p.Port == port && p.Username == user);
    var keyLogin = devices.Profiles.Single(p => p.Host == "key.invalid" && p.Port == 2222 && p.Username == user);
    // These SSH credentials are obtained only through DAV. The stdin secret is a distinct DAV credential.
    var sshPassword = devices.Passwords[login.Id];
    Require(sshPassword.Length > 36 && sshPassword != password);
    var sshPrivateKey = devices.PrivateKeys[keyLogin.Id];
    Require(sshPrivateKey.Key.StartsWith("-----BEGIN OPENSSH PRIVATE KEY-----\n", StringComparison.Ordinal)
        && sshPrivateKey.Passphrase is { Length: > 36 } && sshPrivateKey.Passphrase != password);

    stage = "verify-host";
    var trust = new SshTrustCoordinator(new Pins());
    var verified = await trust.ResolvePinAsync(endpoint, (presented, _) =>
        Task.FromResult<string?>(presented.Fingerprint == pin ? pin : null), token);
    Require(verified == pin);
    // Simulate an old pin on another device. Approve only the key from the independent fixture.
    // The rejected handshake must not authenticate. Acceptance resumes the same terminal request once.
    var oldPin = SshHostFingerprint.Calculate(new byte[32]);
    var pins = new Pins();
    pins.SaveFirst(endpoint, oldPin);
    var returning = new SshTrustCoordinator(pins);
    int reviews = 0;
    stage = "changed-key-then-pty";
    using (var channel = await SshTerminalChannel.OpenVerifiedAsync(
        ct => returning.ConnectAfterTrustAsync(endpoint, (shown, _) =>
        {
            Require(++reviews == 1 && shown.Endpoint == endpoint && shown.PreviousFingerprint == oldPin &&
                shown.Fingerprint == pin && pins.Read(endpoint) == oldPin);
            return Task.FromResult<string?>(shown.Fingerprint);
        }, (approved, cancel) => NativeSshSession.ConnectPasswordAsync(
            endpoint.Host, port, user, sshPassword, approved, cancel), ct), 80, 24, token))
    {
        Require(reviews == 1 && pins.Read(endpoint) == pin);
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
    using var auth = new PasswordAuthenticationMethod(user, sshPassword);
    var page = await returning.ConnectAfterTrustAsync(endpoint,
        (_, _) => throw new InvalidDataException("Unexpected second approval."),
        (saved, ct) => ReadOnlySftp.HomeAsync(endpoint, user, saved, auth, ct), token);
    Require(!page.Limited && page.Items.Single() is { Name: "roundtrip.txt", Bytes: 5, Link: false, Directory: false });

    stage = "write-windows-credentials";
    var updated = new Dictionary<string, string> { [login.Id] = sshPassword + " 新 " };
    var updatedKeys = new Dictionary<string, SshPrivateKeyPayload>
    {
        [keyLogin.Id] = new(
            sshPrivateKey.Key.Replace("OPENSSH PRIVATE KEY", "PRIVATE KEY", StringComparison.Ordinal),
            sshPrivateKey.Passphrase + " 新 "),
    };
    await dav.UploadDevicesAsync(devices, new SshDeviceDocument(devices.Profiles, updated, updatedKeys), token);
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

sealed class Pins : IReplaceableSshHostPins
{
    private string? _pin;
    public string? Read(SshEndpoint endpoint) => _pin;
    public void Replace(SshEndpoint endpoint, string expected, string replacement)
    {
        if (_pin != expected) throw new InvalidOperationException();
        _pin = replacement;
    }
    public void SaveFirst(SshEndpoint endpoint, string fingerprint)
    {
        if (_pin != null) throw new InvalidOperationException();
        _pin = fingerprint;
    }
}

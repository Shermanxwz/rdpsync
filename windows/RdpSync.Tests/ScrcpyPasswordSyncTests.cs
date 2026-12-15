// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using _1RM.Service.Scrcpy;
using _1RM.Service.Sync;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace RdpSync.Tests;

[TestClass]
public sealed class ScrcpyPasswordSyncTests
{
    private static readonly string Id1 = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
    private static readonly string Id2 = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb";
    private static readonly string LinkedSshId = "cccccccc-cccc-cccc-cccc-cccccccccccc";

    private static ScrcpyProfile MakeSshProfile(string id, string name, string host = "10.0.0.10") => new()
    {
        Id = id,
        Name = name,
        ConnectionMode = ScrcpyConnectionMode.SshTunnel,
        SshHost = host,
        SshPort = 22,
        SshUsername = "root",
        RemoteAdbHost = "127.0.0.1",
        RemoteAdbPort = 5555,
    };

    [TestMethod]
    public void Merge_LocalPasswordWins_AndMissingRemoteNeverErasesLocal()
    {
        var p1 = MakeSshProfile(Id1, "Node A");
        var p2 = MakeSshProfile(Id2, "Node B");

        var local = new ScrcpyDeviceDocument(
            new[] { p1 },
            new Dictionary<string, string> { [Id1] = "local-secret" });

        var remote = new ScrcpyDeviceDocument(
            new[] { p1 with { Name = "Node A Remote" }, p2 },
            new Dictionary<string, string> { [Id2] = "remote-only-secret" });

        var merged = local.Combine(remote, ScrcpySyncMode.Merge);
        Assert.AreEqual(2, merged.Profiles.Count);
        Assert.AreEqual("Node A", merged.Profiles[0].Name);
        Assert.AreEqual("local-secret", merged.Passwords[Id1]);
        Assert.AreEqual("remote-only-secret", merged.Passwords[Id2]);

        var encoded = merged.Encode();
        var roundTrip = ScrcpyDeviceDocument.Decode(encoded);
        Assert.AreEqual("local-secret", roundTrip.Passwords[Id1]);
        Assert.AreEqual("remote-only-secret", roundTrip.Passwords[Id2]);
    }

    [TestMethod]
    public void DpapiCredentials_RoundTripAndLinkedSshResolution()
    {
        var dir = Path.Combine(Path.GetTempPath(), "rdpsync-scrcpy-cred-" + Guid.NewGuid().ToString("N"));
        try
        {
            var creds = new ScrcpyDeviceCredentials(dir);
            creds.SaveSshPassword(Id1, "s3cr3t-pw!");
            creds.SaveSshPrivateKey(Id1, Encoding.UTF8.GetBytes("FAKE-PRIVATE-KEY"), "passphrase-1");

            Assert.AreEqual("s3cr3t-pw!", creds.ReadSshPassword(Id1));
            var (keyBytes, passphrase) = creds.ReadSshPrivateKey(Id1);
            Assert.IsNotNull(keyBytes);
            Assert.AreEqual("FAKE-PRIVATE-KEY", Encoding.UTF8.GetString(keyBytes));
            Assert.AreEqual("passphrase-1", passphrase);

            // Linked SSH profile resolution
            var linkedProfile = new ScrcpyProfile
            {
                Id = Id2,
                Name = "Linked Tunnel",
                ConnectionMode = ScrcpyConnectionMode.SshTunnel,
                LinkedSshProfileId = LinkedSshId,
                RemoteAdbHost = "127.0.0.1",
                RemoteAdbPort = 5555,
            };
            var resolved = creds.ResolveTunnelCredential(
                linkedProfile,
                findLinkedSshProfile: id => id == LinkedSshId
                    ? new SshProfileWire(LinkedSshId, "JumpHost", "203.0.113.5", 2222, "admin", "Ops", Array.Empty<string>(), "", "", 0)
                    : null,
                readLinkedSshSecret: _ => ("linked-pw", null, null));

            Assert.IsTrue(resolved.FromLinkedSshProfile);
            Assert.AreEqual("203.0.113.5", resolved.Host);
            Assert.AreEqual(2222, resolved.Port);
            Assert.AreEqual("admin", resolved.Username);
            Assert.AreEqual("linked-pw", resolved.Password);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [TestMethod]
    public async Task PasswordSync_MockWebDav_UsesConditionalETagAndNeverUploadsPrivateKeys()
    {
        var dir = Path.Combine(Path.GetTempPath(), "rdpsync-scrcpy-dav-" + Guid.NewGuid().ToString("N"));
        try
        {
            var localProfiles = new LocalScrcpyProfiles(dir);
            var creds = new ScrcpyDeviceCredentials(dir);

            var p1 = MakeSshProfile(Id1, "Cloud A");
            var p2 = MakeSshProfile(Id2, "Cloud B");
            localProfiles.SaveAll(new[] { p1 });
            creds.SaveSshPassword(Id1, "pw-local-1");
            creds.SaveSshPrivateKey(Id1, Encoding.UTF8.GetBytes("SUPER-SECRET-PRIVATE-KEY"), "kp");

            var remoteDoc = new ScrcpyDeviceDocument(
                new[] { p2 },
                new Dictionary<string, string> { [Id2] = "pw-remote-2" });

            var handler = new InMemoryDavHandler(remoteDoc.Encode(), "\"etag-v1\"");
            using var http = new HttpClient(handler);
            var dav = new ScrcpyProfileDav("https://dav.example.com/rdpsync/", "user", "pass", http);
            var coordinator = new ScrcpySyncCoordinator(localProfiles, creds, dav);

            var result = await coordinator.SyncAsync(ScrcpySyncMode.Merge, includePasswords: true);
            Assert.AreEqual(2, result.ProfileCount);
            Assert.AreEqual(2, result.PasswordCount);
            Assert.IsTrue(result.Uploaded);
            Assert.AreEqual("\"etag-v1\"", handler.LastIfMatch);
            Assert.IsNotNull(handler.UploadedBody);
            Assert.IsFalse(handler.UploadedBody.Contains("SUPER-SECRET-PRIVATE-KEY", StringComparison.Ordinal));
            Assert.AreEqual("pw-local-1", creds.ReadSshPassword(Id1));
            Assert.AreEqual("pw-remote-2", creds.ReadSshPassword(Id2));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [TestMethod]
    public async Task RecoverOnlyDuplicatedTailThenVerifyPaddedUtf8Readback()
    {
        var doc = new ScrcpyDeviceDocument(new[] { MakeSshProfile(Id1, "测试手机") },
            new Dictionary<string, string> { [Id1] = "fixture-5" });
        var text = doc.Encode();
        var handler = new InMemoryDavHandler(text + text[^4..], "\"v1\"");
        using var http = new HttpClient(handler);
        var dav = new ScrcpyProfileDav("https://dav.example.com/", "u", "p", http);
        var snap = await dav.DownloadDevicesAsync();
        Assert.IsTrue(snap.NeedsRepair);
        Assert.AreEqual("fixture-5", snap.Passwords[Id1]);
        await dav.UploadDevicesAsync(snap, doc);
        Assert.AreEqual(text + "    ", handler.UploadedBody);
        Assert.AreEqual(2, handler.Reads);
        Assert.IsFalse((await dav.DownloadDevicesAsync()).NeedsRepair);
    }

    [TestMethod]
    public async Task RejectUnexpectedTailAndRefuseFalseSuccessWhenStorageIgnoresPut()
    {
        var doc = new ScrcpyDeviceDocument(new[] { MakeSshProfile(Id1, "Phone") });
        var handler = new InMemoryDavHandler(doc.Encode() + "unexpected", "\"v1\"") { IgnorePut = true };
        using var http = new HttpClient(handler);
        var dav = new ScrcpyProfileDav("https://dav.example.com/", "u", "p", http);
        await Assert.ThrowsExceptionAsync<FormatException>(() => dav.DownloadDevicesAsync());
        var snap = await dav.DownloadDevicesAsync(replaceDamaged: true);
        Assert.IsTrue(snap.NeedsRepair);
        await Assert.ThrowsExceptionAsync<_1RM.Service.Sync.WebDavSyncException>(() => dav.UploadDevicesAsync(snap, doc));
        Assert.AreEqual(5, handler.Reads);
    }

    [TestMethod]
    public async Task MissingTagRequiresFreshMatchingBodyBeforePut()
    {
        var doc = new ScrcpyDeviceDocument(new[] { MakeSshProfile(Id1, "Phone") });
        var handler = new InMemoryDavHandler(doc.Encode(), null);
        using var http = new HttpClient(handler);
        var dav = new ScrcpyProfileDav("https://dav.example.com/", "u", "p", http);
        var snap = await dav.DownloadDevicesAsync();
        handler.ChangeRemote(doc.Encode() + " ");
        await Assert.ThrowsExceptionAsync<_1RM.Service.Sync.WebDavSyncException>(() => dav.UploadDevicesAsync(snap, doc));
        Assert.IsNull(handler.UploadedBody);
    }

    private sealed class InMemoryDavHandler : HttpMessageHandler
    {
        public int Reads { get; private set; }
        public bool IgnorePut { get; init; }
        public void ChangeRemote(string body) => _body = body;
        private string? _body;
        private readonly string? _etag;
        public string? LastIfMatch { get; private set; }
        public string? UploadedBody { get; private set; }

        public InMemoryDavHandler(string? initialBody, string? etag)
        {
            _body = initialBody;
            _etag = etag;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Get)
            {
                Reads++;
                if (_body is null) return new HttpResponseMessage(HttpStatusCode.NotFound);
                var resp = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(_body, Encoding.UTF8, "application/json"),
                };
                if (_etag is not null) resp.Headers.ETag = EntityTagHeaderValue.Parse(_etag);
                return resp;
            }
            if (request.Method == HttpMethod.Put)
            {
                LastIfMatch = request.Headers.TryGetValues("If-Match", out var vals) ? string.Join(",", vals) : null;
                UploadedBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
                if (!IgnorePut) _body = UploadedBody;
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            return new HttpResponseMessage(HttpStatusCode.MethodNotAllowed);
        }
    }
}

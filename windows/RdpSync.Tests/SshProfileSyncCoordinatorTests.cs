// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using _1RM.Service.Ssh;
using _1RM.Service.Sync;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace RdpSync.Tests;

[TestClass]
public sealed class SshProfileSyncCoordinatorTests
{
    private const string Dav = "https://example.invalid/dav/";
    private const string Id1 = "dc6ab321-598c-4068-af38-3dd5d3c349ea";
    private const string Id2 = "dc6ab321-598c-4068-af38-3dd5d3c349eb";
    private static SshProfileWire Row(string id, string name) =>
        new(id, name, "ssh.example.invalid", 22, "ssh-user", "", Array.Empty<string>(), "", "", 0);

    [TestMethod]
    public async Task HomeReorderSurvivesReopenAndWebDavMergeWithoutOverwritingNewerEdits()
    {
        var dir = Directory.CreateTempSubdirectory();
        var original = new[] { Row(Id1, "first"), Row(Id2, "second") with { SortOrder = 1 } };
        using var server = new FakeDav((request, _) => request.Method == HttpMethod.Put
            ? new HttpResponseMessage(HttpStatusCode.NoContent) : Document("\"v1\"", original));
        using var http = new HttpClient(server);
        try
        {
            var sync = SshProfileSyncCoordinator.ForLocalSync(
                new SshProfileDav(Dav, "fixture", "fixture-password", http), dir.FullName);
            await sync.ReconcileAsync(mode: SshSyncMode.Download);
            var store = SshProfileSyncCoordinator.LocalOnly(dir.FullName);
            var before = store.ReadLocalMetadata();
            var next = SshProfileOrder.MoveVisible(before, before.Select(r => r.Id), 1, 0)!;
            store.ReplaceLocalMetadata(next, before);
            Assert.AreEqual(Id2, SshProfileSyncCoordinator.LocalOnly(dir.FullName).ReadLocalMetadata()[0].Id);
            Assert.ThrowsException<SshProfileMergeConflict>(() => store.ReplaceLocalMetadata(before, before));
            await sync.ReconcileAsync();
            CollectionAssert.AreEqual(new[] { Id2, Id1 }, server.LastUploaded!.Select(r => r.Id).ToArray());
            Assert.AreEqual(new Req(HttpMethod.Put, "\"v1\"", ""), server.Requests.Last());
        }
        finally { dir.Delete(true); }
    }

    [TestMethod]
    public async Task DirectSyncFromLocalDoesNotRequireAnImportAndScopesTheAncestor()
    {
        var dir = Directory.CreateTempSubdirectory();
        using var server = new FakeDav((request, n) => request.Method == HttpMethod.Put
            ? new HttpResponseMessage(HttpStatusCode.NoContent) : n == 1
            ? Document("W/\"v1\"", Row(Id1, "remote")) : Document("\"v2\""));
        using var client = new HttpClient(server);
        try
        {
            var local = SshProfileSyncCoordinator.LocalOnly(dir.FullName);
            local.ReplaceLocalMetadata(new[] { Row(Id1, "original"), Row(Id2, "extra") });
            SshProfileSyncCoordinator Direct(string user) => SshProfileSyncCoordinator.ForLocalSync(
                new SshProfileDav(Dav, user, "fixture-password", client), dir.FullName);
            await Direct("account-one").ReconcileAsync(mode: SshSyncMode.Download);
            Assert.AreEqual(1, server.Requests.Count);
            var rows = local.ReadLocalMetadata();
            Assert.AreEqual(2, rows.Count);
            Assert.AreEqual("remote", rows.Single(r => r.Id == Id1).Name);
            // A different account starts with no ancestor. Its empty list cannot delete local rows.
            await Direct("account-two").ReconcileAsync();
            Assert.AreEqual(2, server.LastUploaded!.Count);
            Assert.AreEqual(new Req(HttpMethod.Put, "\"v2\"", ""), server.Requests.Last());
            var state = File.ReadAllText(Directory.GetFiles(dir.FullName, "*.json").Single());
            Assert.IsFalse(state.Contains("account-two") || state.Contains(Dav));
        }
        finally { dir.Delete(true); }
    }

    [TestMethod]
    public async Task OneWayMetadataDownloadRetainsLocalOnlyRowsAndUploadUsesIfMatch()
    {
        using var sandbox = new LocalFixture();
        using var fake = new FakeDav((request, _) => request.Method == HttpMethod.Put
            ? new HttpResponseMessage(HttpStatusCode.NoContent) : Document("\"cloud\"", Row(Id1, "peer")));
        using var client = new HttpClient(fake);
        var store = sandbox.Open(client);
        store.ReplaceLocalMetadata(new[] { Row(Id2, "local") });
        await store.ReconcileAsync(mode: SshSyncMode.Download);
        Assert.AreEqual(1, fake.Requests.Count);
        Assert.AreEqual(2, store.ReadLocalMetadata().Count);
        await store.ReconcileAsync();
        Assert.AreEqual(2, fake.LastUploaded!.Count);
        store.ReplaceLocalMetadata(new[] { Row(Id2, "upload") });
        await store.ReconcileAsync(mode: SshSyncMode.Upload);
        Assert.AreEqual("upload", fake.LastUploaded!.Single().Name);
        Assert.AreEqual(new Req(HttpMethod.Put, "\"cloud\"", ""), fake.Requests.Last());
    }

    [TestMethod]
    public async Task ReopenedCatalogMergesUsingThePersistedAncestor()
    {
        using var sandbox = new LocalFixture();
        using var mirror = new FakeDav((_, _) => Document("\"v1\"", Row(Id1, "before")));
        using var client = new HttpClient(mirror);
        var current = sandbox.Open(client);
        var first = await current.ReconcileAsync();
        Assert.AreEqual("before", first.Single().Name);

        using var updated = new FakeDav((request, step) => step == 1
            ? Document("\"v2\"", Row(Id1, "before"), Row(Id2, "peer"))
            : new HttpResponseMessage(HttpStatusCode.NoContent));
        using var updatedClient = new HttpClient(updated);
        var reopened = sandbox.Open(updatedClient, address: Dav + SshProfileDav.FileName, password: "new-fixture-password");
        reopened.ReplaceLocalMetadata(new[] { Row(Id1, "local rename") });
        var merged = await reopened.ReconcileAsync();
        Assert.AreEqual(2, merged.Count);
        Assert.AreEqual("local rename", merged.Single(x => x.Id == Id1).Name);
        Assert.AreEqual("peer", merged.Single(x => x.Id == Id2).Name);
        Assert.AreEqual(new Req(HttpMethod.Put, "\"v2\"", ""), updated.Requests[1]);
        Assert.AreEqual(2, updated.LastUploaded!.Count);
        CollectionAssert.AreEqual(new[] { "local rename", "peer" },
            sandbox.Open(updatedClient).ReadLocalMetadata().Select(x => x.Name).ToArray());
        Assert.IsFalse(sandbox.ReadRawState().Contains("new-fixture-password", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task HttpConflictLeavesBothLocalRowsAndAncestorIntactAndDoesNotRetry()
    {
        using var sandbox = new LocalFixture();
        using var fake = new FakeDav((_, step) => step <= 2
            ? Document("\"known\"", Row(Id1, "before"))
            : new HttpResponseMessage(HttpStatusCode.PreconditionFailed));
        using var client = new HttpClient(fake);
        var current = sandbox.Open(client);
        await current.ReconcileAsync();
        current.ReplaceLocalMetadata(new[] { Row(Id1, "local rename") });
        var before = sandbox.ReadRawState();
        var error = await Assert.ThrowsExceptionAsync<WebDavSyncException>(() => current.ReconcileAsync());
        Assert.AreEqual((int?)412, error.StatusCode);
        Assert.AreEqual(3, fake.Requests.Count);
        Assert.AreEqual(new Req(HttpMethod.Put, "\"known\"", ""), fake.Requests.Last());
        Assert.AreEqual(before, sandbox.ReadRawState());
    }

    [TestMethod]
    public async Task RemoteProfileCannotRetargetEvenADeletedLocalIdentity()
    {
        using var sandbox = new LocalFixture();
        using var fake = new FakeDav((_, _) => Document("\"test\"", Row(Id1, "same ID") with
        { Host = "another.example.invalid", Username = "other-user", Port = 2222 }));
        using var client = new HttpClient(fake);
        var current = sandbox.Open(client);
        current.ReplaceLocalMetadata(new[] { Row(Id1, "local") });
        current.ReplaceLocalMetadata(Array.Empty<SshProfileWire>());
        var before = sandbox.ReadRawState();
        await Assert.ThrowsExceptionAsync<SshProfileEndpointChanged>(() => current.ReconcileAsync());
        Assert.AreEqual(1, fake.Requests.Count);
        Assert.AreEqual(before, sandbox.ReadRawState());
        Assert.ThrowsException<SshProfileEndpointChanged>(() =>
            current.ReplaceLocalMetadata(new[] { Row(Id1, "local") with { Username = "Other-case" } }));
    }

    [TestMethod]
    public void ScopeUsesExactHttpsDocumentAndAccountButNotPassword()
    {
        using var sandbox = new LocalFixture();
        using var fake = new FakeDav((_, _) => throw new InvalidOperationException("Unexpected HTTP request."));
        using var client = new HttpClient(fake);
        sandbox.Open(client).ReplaceLocalMetadata(new[] { Row(Id1, "local") });
        Assert.AreEqual(1, sandbox.Open(client, password: "changed-fixture").ReadLocalMetadata().Count);
        Assert.AreEqual(0, sandbox.Open(client, username: "different-fixture-account").ReadLocalMetadata().Count);
        Assert.AreEqual(0, sandbox.Open(client, address: "https://example.invalid/another/").ReadLocalMetadata().Count);
        Assert.ThrowsException<WebDavSyncException>(() => sandbox.Open(client, address: "http://127.0.0.1:1234/"));
        Assert.IsFalse(sandbox.ReadRawState().Contains("fixture-account", StringComparison.Ordinal));
        Assert.IsFalse(sandbox.ReadRawState().Contains(Dav, StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task DisappearingWeakRemoteStopsMergeAndFreshMissingReadUsesCreateOnly()
    {
        using var sandbox = new LocalFixture();
        using var fake = new FakeDav((_, step) => step switch
        {
            1 => Document("W/\"weak\"", Row(Id2, "peer")),
            2 or 3 => new HttpResponseMessage(HttpStatusCode.NotFound),
            _ => new HttpResponseMessage(HttpStatusCode.Created)
        });
        using var client = new HttpClient(fake);
        var current = sandbox.Open(client);
        current.ReplaceLocalMetadata(new[] { Row(Id1, "local") });
        var before = sandbox.ReadRawState();
        await Assert.ThrowsExceptionAsync<WebDavSyncException>(() => current.ReconcileAsync());
        Assert.AreEqual(before, sandbox.ReadRawState());
        Assert.AreEqual(2, fake.Requests.Count);
        Assert.AreEqual(HttpMethod.Get, fake.Requests[1].Method);
        await current.ReconcileAsync();
        Assert.AreEqual(new Req(HttpMethod.Put, "", "*"), fake.Requests[3]);
    }

    [TestMethod]
    public async Task Later404DoesNotTreatAFormerlyObservedEmptyDocumentAsAnInitialSync()
    {
        using var sandbox = new LocalFixture();
        using var fake = new FakeDav((_, step) => step == 1
            ? Document("\"empty\"") : new HttpResponseMessage(HttpStatusCode.NotFound));
        using var client = new HttpClient(fake);
        var current = sandbox.Open(client);
        await current.ReconcileAsync();
        var before = sandbox.ReadRawState();
        await Assert.ThrowsExceptionAsync<SshProfileMergeConflict>(() => current.ReconcileAsync());
        Assert.AreEqual(before, sandbox.ReadRawState());
        Assert.AreEqual(2, fake.Requests.Count);
    }

    [TestMethod]
    public async Task InFlightReconcileRejectsConcurrentLocalEdits()
    {
        using var sandbox = new LocalFixture();
        using var pause = new PausedDav();
        using var client = new HttpClient(pause);
        var current = sandbox.Open(client);
        var running = current.ReconcileAsync();
        await pause.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        try
        {
            Assert.ThrowsException<IOException>(() =>
                sandbox.Open(client).ReplaceLocalMetadata(new[] { Row(Id1, "concurrent") }));
        }
        finally { pause.Reply.SetResult(Document("\"empty\"")); }
        await running.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.AreEqual(0, current.ReadLocalMetadata().Count);
    }

    [TestMethod]
    public async Task AmbiguousPutFailureNeverAdvancesTheLocalAncestor()
    {
        using var sandbox = new LocalFixture();
        using var fake = new FakeDav((_, step) => step == 1
            ? new HttpResponseMessage(HttpStatusCode.NotFound)
            : new HttpResponseMessage(HttpStatusCode.InternalServerError));
        using var client = new HttpClient(fake);
        var current = sandbox.Open(client);
        current.ReplaceLocalMetadata(new[] { Row(Id1, "local") });
        var before = sandbox.ReadRawState();
        await Assert.ThrowsExceptionAsync<SshProfileSyncWriteUncertain>(() => current.ReconcileAsync());
        Assert.AreEqual(before, sandbox.ReadRawState());
        Assert.AreEqual(2, fake.Requests.Count);
    }

    private sealed class PausedDav : HttpMessageHandler
    {
        internal readonly TaskCompletionSource<bool> Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<HttpResponseMessage> Reply = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Entered.SetResult(true);
            return Reply.Task.WaitAsync(ct);
        }
    }

    private static HttpResponseMessage Document(string tag, params SshProfileWire[] profiles)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        { Content = new StringContent(SshProfileCodec.Encode(profiles), Encoding.UTF8, "application/json") };
        response.Headers.TryAddWithoutValidation("ETag", tag);
        return response;
    }

    private sealed record Req(HttpMethod Method, string IfMatch, string IfNoneMatch);

    [TestMethod]
    public async Task NonTruncatingServerRecoversDamagedRemoteOnUploadAndPadsShorterMetadata()
    {
        byte[]? rawBuffer = null;
        using var sandbox = new LocalFixture();
        using var handler = new NonTruncatingCoordinatorDav(
            () => rawBuffer,
            incoming =>
            {
                if (rawBuffer != null && rawBuffer.Length > incoming.Length)
                {
                    var copy = rawBuffer.ToArray();
                    Buffer.BlockCopy(incoming, 0, copy, 0, incoming.Length);
                    rawBuffer = copy;
                }
                else rawBuffer = incoming;
            });
        using var client = new HttpClient(handler);
        var store = sandbox.Open(client);
        store.ReplaceLocalMetadata(new[] { Row(Id1, "primary"), Row(Id2, "long-secondary-profile-name") with { SortOrder = 1 } });
        await store.ReconcileAsync(mode: SshSyncMode.Upload);
        var initialSize = rawBuffer!.Length;

        store.ReplaceLocalMetadata(new[] { Row(Id1, "primary") });
        await store.ReconcileAsync(mode: SshSyncMode.Upload);
        Assert.AreEqual(initialSize, rawBuffer.Length);
        Assert.AreEqual((byte)' ', rawBuffer[^1]);

        rawBuffer = rawBuffer.Concat(Encoding.UTF8.GetBytes("}corrupted")).ToArray();
        await Assert.ThrowsExceptionAsync<WebDavSyncException>(() => store.ReconcileAsync(mode: SshSyncMode.Merge));
        await store.ReconcileAsync(mode: SshSyncMode.Upload);
        var downloaded = await store.ReconcileAsync(mode: SshSyncMode.Download);
        Assert.AreEqual(1, downloaded.Count);
        Assert.AreEqual(Id1, downloaded[0].Id);
    }

    private sealed class NonTruncatingCoordinatorDav(Func<byte[]?> read, Action<byte[]> write) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Get)
            {
                var cur = read();
                if (cur == null) return new HttpResponseMessage(HttpStatusCode.NotFound);
                var res = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(cur.ToArray()) };
                res.Headers.TryAddWithoutValidation("ETag", "\"v1\"");
                return res;
            }
            write(await request.Content!.ReadAsByteArrayAsync(ct));
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }
    }

    private sealed class FakeDav(Func<HttpRequestMessage, int, HttpResponseMessage> respond) : HttpMessageHandler
    {
        private byte[]? _pendingReadback;
        internal readonly List<Req> Requests = new();
        internal IReadOnlyList<SshProfileWire>? LastUploaded;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Get && _pendingReadback is { } readback)
            {
                _pendingReadback = null;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(readback) };
            }
            Requests.Add(new Req(request.Method, Header(request, "If-Match"), Header(request, "If-None-Match")));
            byte[]? uploadedBytes = null;
            if (request.Content is not null)
            {
                uploadedBytes = await request.Content.ReadAsByteArrayAsync(ct);
                LastUploaded = SshProfileCodec.Decode(Encoding.UTF8.GetString(uploadedBytes));
            }
            var response = respond(request, Requests.Count);
            if (request.Method == HttpMethod.Put && response.IsSuccessStatusCode && uploadedBytes is not null)
                _pendingReadback = uploadedBytes;
            return response;
        }
        private static string Header(HttpRequestMessage req, string key) =>
            req.Headers.NonValidated.TryGetValues(key, out var value) ? value.ToString() : "";
    }

    private sealed class LocalFixture : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "rdpsync-catalog-test-" + Guid.NewGuid().ToString("N"));
        internal SshProfileSyncCoordinator Open(HttpClient http, string address = Dav,
            string username = "fixture-account", string password = "fixture-password")
            => new(new SshProfileDav(address, username, password, http), _dir);
        internal string ReadRawState() => File.ReadAllText(Directory.GetFiles(_dir, "*.json").Single());
        public void Dispose() { if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true); }
    }
}

// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using _1RM.Service.Sync;
using _1RM.Service.Vnc;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace RdpSync.Tests;

[TestClass]
public sealed class VncSyncCoordinatorTests
{
    private sealed class Peer : HttpMessageHandler
    {
        private byte[]? _pendingReadback;
        internal readonly Queue<string> Responses = new();
        internal bool Weak;
        internal int Puts;
        internal string? Match;
        internal string? Body;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Put)
            {
                Puts++;
                Match = request.Headers.IfMatch.ToString();
                var raw = await request.Content!.ReadAsByteArrayAsync(ct);
                Body = System.Text.Encoding.UTF8.GetString(raw);
                _pendingReadback = raw;
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            if (_pendingReadback is { } readback)
            {
                _pendingReadback = null;
                var verify = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(readback) };
                verify.Headers.TryAddWithoutValidation("ETag", Weak ? "W/\"v1\"" : "\"v1\"");
                return verify;
            }
            if (Responses.Count == 0) return new HttpResponseMessage(HttpStatusCode.NotFound);
            var result = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Responses.Dequeue()) };
            result.Headers.TryAddWithoutValidation("ETag", Weak ? "W/\"v1\"" : "\"v1\"");
            return result;
        }
    }

    [TestMethod]
    public async Task ThreeWayReconciliationPreservesLocalRowsAndRejectsRebinding()
    {
        using var peer = new Peer();
        using var http = new HttpClient(peer);
        var secret = Guid.NewGuid().ToString();
        var dav = new VncProfileDav("https://example.invalid/", "fixture", secret, http);
        var row = new VncProfile { Host = "example.invalid", Name = "First" };
        var extra = row with { Id = Guid.NewGuid().ToString(), Name = "Second" };
        Task<VncState> Sync(VncState state, VncSyncMode mode = VncSyncMode.Merge) =>
            VncSyncCoordinator.ReconcileAsync(state, dav, mode, false, _ => () => { });
        peer.Responses.Enqueue(VncProfileCodec.Encode([row]));
        var initial = await Sync(new VncState().Upsert(extra, secret), VncSyncMode.Download);
        Assert.AreEqual(2, initial.Profiles.Count);
        peer.Responses.Enqueue(VncProfileCodec.Encode([row with { Name = "Peer" }]));
        var merged = await Sync(initial);
        Assert.AreEqual("Peer", merged.Profiles.Single(p => p.Id == row.Id).Name);
        Assert.AreEqual("\"v1\"", peer.Match);
        Assert.IsFalse(peer.Body!.Contains(secret));
        peer.Responses.Enqueue(VncProfileCodec.Encode([row with { Name = "Other" }, extra]));
        await Assert.ThrowsExceptionAsync<WebDavSyncException>(() => Sync(merged.Upsert(row with { Name = "Local" }, null)));
        peer.Responses.Enqueue(VncProfileCodec.Encode([row with { Username = "other" }]));
        await Assert.ThrowsExceptionAsync<WebDavSyncException>(() => Sync(merged.Update([]), VncSyncMode.Download));
        await Assert.ThrowsExceptionAsync<WebDavSyncException>(() => Sync(merged));
        Assert.AreEqual(1, peer.Puts);
    }

    [TestMethod]
    public async Task CredentialMergeIsIndependentAndConflictsCannotCommit()
    {
        using var peer = new Peer();
        using var http = new HttpClient(peer);
        var dav = new VncProfileDav("https://example.invalid/", "fixture", Guid.NewGuid().ToString(), http);
        var row = new VncProfile { Host = "localhost", Name = "Screen" };
        var updated = row with { Name = "Renamed" };
        var secret = Guid.NewGuid().ToString();
        var rotated = Guid.NewGuid().ToString();
        int commits = 0;
        void Offer(VncProfile? profile, string? value)
        {
            var map = new Dictionary<string, string>();
            if (value != null) map.Add(row.Id, value);
            peer.Responses.Enqueue(new VncDeviceDocument(profile == null ? [] : [profile], map).Encode());
        }
        Task<VncState> Sync(VncState state) =>
            VncSyncCoordinator.ReconcileAsync(state, dav, VncSyncMode.Merge, true, _ => () => commits++);
        Offer(row, secret);
        var initial = await Sync(new VncState());
        Assert.IsTrue(initial.Passwords[row.Id] == secret);
        Offer(row, rotated);
        var merged = await Sync(initial.Upsert(updated, null));
        Assert.IsTrue(merged.Passwords[row.Id] == rotated && merged.Profiles.Single().Name == updated.Name);
        var uploaded = VncDeviceDocument.Decode(peer.Body!);
        Assert.IsTrue(uploaded.Passwords[row.Id] == rotated && uploaded.Profiles.Single().Name == updated.Name);
        var local = merged.Upsert(updated, Guid.NewGuid().ToString());
        Offer(updated, Guid.NewGuid().ToString());
        await Assert.ThrowsExceptionAsync<WebDavSyncException>(() => Sync(local));
        Offer(null, null);
        await Assert.ThrowsExceptionAsync<WebDavSyncException>(() => Sync(local));
        Assert.AreEqual(2, commits);
        Offer(updated, null);
        Assert.AreEqual(0, (await Sync(merged)).Passwords.Count);
        Assert.AreEqual(3, commits);
        Assert.AreEqual(1, peer.Puts);
    }

    [TestMethod]
    public async Task WeakEtagGuardsPasswordOnlyChangesBeforePut()
    {
        using var peer = new Peer { Weak = true };
        using var http = new HttpClient(peer);
        var dav = new VncProfileDav("https://example.invalid/", "fixture", Guid.NewGuid().ToString(), http);
        var row = new VncProfile { Host = "example.invalid", Name = "First" };
        for (var i = 0; i < 2; i++)
            peer.Responses.Enqueue(new VncDeviceDocument([row], new Dictionary<string, string> { [row.Id] = Guid.NewGuid().ToString() }).Encode());
        var stale = await dav.DownloadDevicesAsync();
        await Assert.ThrowsExceptionAsync<WebDavSyncException>(() => dav.UploadDevicesAsync(stale, new VncDeviceDocument(stale.Profiles, stale.Passwords)));
        Assert.AreEqual(0, peer.Puts);
    }

    [TestMethod]
    public async Task NonTruncatingServerPadsShorterVncUploadsAndRecoversDamagedRemoteOnUpload()
    {
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        using var handler = new NonTruncatingVncHandler(files);
        using var http = new HttpClient(handler);
        var secret = Guid.NewGuid().ToString();
        var retiredSecret = "retired-vnc-" + Guid.NewGuid();
        var dav = new VncProfileDav("https://example.invalid/", "fixture", secret, http);
        var row = new VncProfile { Host = "example.invalid", Name = "First" };
        var extra = row with { Id = Guid.NewGuid().ToString(), Name = "Extra Long VNC Display Name", SortOrder = 1 };

        var twoState = new VncState().Upsert(row, secret).Upsert(extra, retiredSecret);
        await VncSyncCoordinator.ReconcileAsync(twoState, dav, VncSyncMode.Upload, true, _ => () => { });
        var devPath = "/" + VncDeviceDocument.FileName;
        var initialLen = files[devPath].Length;

        var oneState = new VncState().Upsert(row, secret);
        await VncSyncCoordinator.ReconcileAsync(oneState, dav, VncSyncMode.Upload, true, _ => () => { });
        var padded = files[devPath];
        Assert.AreEqual(initialLen, padded.Length);
        Assert.AreEqual((byte)' ', padded[^1]);
        Assert.IsFalse(System.Text.Encoding.UTF8.GetString(padded).Contains(retiredSecret, StringComparison.Ordinal));

        files[devPath] = padded.Concat(System.Text.Encoding.UTF8.GetBytes("}damaged-tail")).ToArray();
        await Assert.ThrowsExceptionAsync<WebDavSyncException>(() =>
            VncSyncCoordinator.ReconcileAsync(oneState, dav, VncSyncMode.Merge, true, _ => () => { }));
        await VncSyncCoordinator.ReconcileAsync(oneState, dav, VncSyncMode.Upload, true, _ => () => { });
        var downloaded = await VncSyncCoordinator.ReconcileAsync(new VncState(), dav, VncSyncMode.Download, true, _ => () => { });
        Assert.AreEqual(1, downloaded.Profiles.Count);
        Assert.AreEqual(secret, downloaded.Passwords[row.Id]);
    }

    private sealed class NonTruncatingVncHandler(Dictionary<string, byte[]> files) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get)
            {
                if (!files.TryGetValue(path, out var cur)) return new HttpResponseMessage(HttpStatusCode.NotFound);
                var res = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(cur.ToArray()) };
                res.Headers.TryAddWithoutValidation("ETag", "\"v1\"");
                return res;
            }
            var incoming = await request.Content!.ReadAsByteArrayAsync(ct);
            if (files.TryGetValue(path, out var prev) && prev.Length > incoming.Length)
            {
                var copy = prev.ToArray();
                Buffer.BlockCopy(incoming, 0, copy, 0, incoming.Length);
                files[path] = copy;
            }
            else files[path] = incoming;
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }
    }
}

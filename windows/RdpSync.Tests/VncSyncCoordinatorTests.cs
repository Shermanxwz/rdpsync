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
                Body = await request.Content!.ReadAsStringAsync(ct);
                return new HttpResponseMessage(HttpStatusCode.NoContent);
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
}

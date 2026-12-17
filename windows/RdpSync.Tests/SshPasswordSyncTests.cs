// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using _1RM.Service.Ssh;
using _1RM.Service.Sync;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace RdpSync.Tests;

[TestClass]
public sealed class SshPasswordSyncTests
{
    internal static SshProfileWire Row() => new(Guid.NewGuid().ToString("D"), "2026-01-01T00:00:00Z",
        "host.invalid", 22, "tester", "", new[] { "one", "中文" }, "", "", 0);

    internal static SshDeviceDocument Document(SshProfileWire row, string value) =>
        new(new[] { row }, new Dictionary<string, string> { [row.Id] = value });

    [TestMethod]
    public void StrictDocumentRoundTripNeverAddsFieldsToMetadata()
    {
        var row = Row();
        var secret = " 临时 🔐 \\\" " + Guid.NewGuid() + " ";
        var document = Document(row, secret);
        var data = document.Encode();
        var loaded = SshDeviceDocument.Decode(data);
        Assert.IsTrue(loaded.Passwords[row.Id] == secret);
        Assert.AreEqual(row.Name, loaded.Profiles.Single().Name);
        Assert.IsFalse(loaded.ToString()!.Contains(secret));
        Assert.ThrowsException<FormatException>(() => SshProfileCodec.Decode(data));
        Assert.ThrowsException<FormatException>(() => SshDeviceDocument.Decode(SshProfileCodec.Encode(loaded.Profiles)));
        Assert.ThrowsException<FormatException>(() => Document(row, "").Encode());
        Assert.ThrowsException<FormatException>(() => Document(row, new string('密', 1366)).Encode());
        var invalid = new[]
        {
            data.Replace("\"passwords\":{", "\"passwords\":{\"unknown\":\"value\","),
            data.Replace("\"passwords\":{", "\"passwords\":{\"" + row.Id + "\":\"duplicate\","),
            data.Replace("\"passwords\":{", "\"privateKey\":\"x\",\"passwords\":{"),
            data.Replace("\"passwords\":{", "\"passwords\":null,\"extra\":{"),
            data + "garbage"
        };
        foreach (var payload in invalid)
        {
            var error = Assert.ThrowsException<FormatException>(() => SshDeviceDocument.Decode(payload));
            Assert.IsFalse(error.ToString().Contains(secret));
        }
    }

    [TestMethod]
    public void MergePrefersLocalDownloadUpdatesAndUploadReplaces()
    {
        var match = Row();
        var extra = Row();
        var missing = Row();
        var local = new SshDeviceDocument(new[] { match, missing }, new Dictionary<string, string> { [match.Id] = "ours" });
        var remote = new SshDeviceDocument(new[] { match with { Name = "remote" }, extra, missing },
            new Dictionary<string, string> { [match.Id] = "theirs", [extra.Id] = "added", [missing.Id] = "fill" });
        var merged = local.Combine(remote, SshSyncMode.Merge);
        Assert.AreEqual(3, merged.Profiles.Count);
        Assert.AreEqual("ours", merged.Passwords[match.Id]);
        Assert.AreEqual("fill", merged.Passwords[missing.Id]);
        Assert.AreEqual("added", merged.Passwords[extra.Id]);
        var download = local.Combine(remote, SshSyncMode.Download);
        Assert.AreEqual("theirs", download.Passwords[match.Id]);
        Assert.AreEqual("remote", download.Profiles.Single(r => r.Id == match.Id).Name);
        Assert.AreEqual(local.Encode(), local.Combine(remote, SshSyncMode.Upload).Encode());
    }

    [TestMethod]
    public async Task CannotMixDocumentsOrBlindlyOverwriteAnExistingPasswordFile()
    {
        using var server = new SshPasswordDavFixture();
        using var client = new HttpClient(server);
        var dav = new SshProfileDav(SshPasswordDavFixture.Url + SshDeviceDocument.FileName, "test", "fixture", client);
        var document = Document(Row(), Guid.NewGuid().ToString());
        var previous = await dav.DownloadDevicesAsync();
        Assert.IsFalse(previous.Exists);
        await Assert.ThrowsExceptionAsync<WebDavSyncException>(() => dav.UploadAsync(previous, document.Profiles));
        var other = new SshProfileDav(SshPasswordDavFixture.Url, "test", "fixture", client);
        await Assert.ThrowsExceptionAsync<WebDavSyncException>(() => other.UploadDevicesAsync(previous, document));
        await dav.UploadDevicesAsync(previous, document);
        Assert.AreEqual(1, server.Writes);
        var stale = await dav.DownloadDevicesAsync();
        server.Version++;
        var conflict = await Assert.ThrowsExceptionAsync<WebDavSyncException>(() => dav.UploadDevicesAsync(stale, document));
        Assert.AreEqual(412, conflict.StatusCode);
        Assert.AreEqual(1, server.Writes);
        Assert.AreEqual(2, server.Attempts);
    }

    [TestMethod]
    public async Task RecheckIncludesPasswordOnlyEditsBeforeAWeakTagWrite()
    {
        var row = Row();
        using var server = new SshPasswordDavFixture { WeakTag = true, Data = Document(row, "initial").Encode() };
        using var client = new HttpClient(server);
        var dav = new SshProfileDav(SshPasswordDavFixture.Url, "test", "fixture", client);
        var original = await dav.DownloadDevicesAsync();
        var local = Document(row, "changed-here");
        server.Data = Document(row, "changed-on-peer").Encode();
        var error = await Assert.ThrowsExceptionAsync<WebDavSyncException>(() => dav.UploadDevicesAsync(original, local));
        Assert.AreEqual(412, error.StatusCode);
        Assert.AreEqual(2, server.Reads);
        Assert.AreEqual(0, server.Attempts);

        var fresh = await dav.DownloadDevicesAsync();
        await dav.UploadDevicesAsync(fresh, local);
        Assert.AreEqual(4, server.Reads);
        Assert.AreEqual(1, server.Writes);
        Assert.IsTrue(server.Data == local.Encode());
    }

    [TestMethod]
    public async Task ReorderingHostsKeepsPasswordsBoundToIdsAcrossWebDav()
    {
        using var server = new SshPasswordDavFixture();
        using var client = new HttpClient(server);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var store = SshPasswordDavFixture.Open(dir, client);
            var a = Row();
            var b = Row() with { SortOrder = 1 };
            var keyA = Guid.NewGuid().ToString();
            var keyB = Guid.NewGuid().ToString();
            store.ReplaceLocalMetadata(new[] { a }, passwordId: a.Id, newPassword: keyA);
            store.ReplaceLocalMetadata(new[] { a, b }, passwordId: b.Id, newPassword: keyB);
            var rows = store.ReadLocalMetadata();
            var moved = SshProfileOrder.MoveVisible(rows, rows.Select(x => x.Id), 0, 1)!;
            store.ReplaceLocalMetadata(moved, rows);
            await store.SyncPasswordsAsync(SshSyncMode.Upload, moved);
            var wire = SshDeviceDocument.Decode(server.Data!);
            CollectionAssert.AreEqual(new[] { b.Id, a.Id }, wire.Profiles.Select(x => x.Id).ToArray());
            Assert.IsTrue(wire.Passwords[a.Id] == keyA && wire.Passwords[b.Id] == keyB);
        }
        finally { dir.Delete(true); }
    }

    [TestMethod]
    public async Task ReusingADeletedHostIdCannotReadOrWriteAPassword()
    {
        using var server = new SshPasswordDavFixture();
        using var client = new HttpClient(server);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var store = SshPasswordDavFixture.Open(dir, client);
            var row = Row();
            store.ReplaceLocalMetadata(new[] { row });
            store.ReplaceLocalMetadata(Array.Empty<SshProfileWire>());
            server.Data = Document(row with { Username = "other" }, Guid.NewGuid().ToString()).Encode();
            foreach (var mode in Enum.GetValues<SshSyncMode>())
                await Assert.ThrowsExceptionAsync<SshProfileEndpointChanged>(() =>
                    store.SyncPasswordsAsync(mode, Array.Empty<SshProfileWire>()));
            Assert.AreEqual(0, server.Attempts);
            Assert.AreEqual(0, store.ReadLocalMetadata().Count);
            Assert.AreEqual(0, dir.GetFiles("*.dpapi").Length);
        }
        finally { dir.Delete(true); }
    }
}

internal sealed class SshPasswordDavFixture : HttpMessageHandler
{
    internal const string Url = "https://example.invalid/ssh/";
    internal string? Data;
    internal int Version;
    internal int Reads;
    internal int Writes;
    internal int Attempts;
    internal bool WeakTag;
    internal static SshProfileSyncCoordinator Open(DirectoryInfo dir, HttpClient http) =>
        new(new SshProfileDav(Url, "test", "fixture", http), dir.FullName);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Assert.AreEqual(Url + SshDeviceDocument.FileName, request.RequestUri!.AbsoluteUri);
        string tag = $"\"{Version}\"";
        if (request.Method == HttpMethod.Get)
        {
            Reads++;
            if (Data == null) return new HttpResponseMessage(HttpStatusCode.NotFound);
            var result = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Data) };
            result.Headers.TryAddWithoutValidation("ETag", WeakTag ? "W/" + tag : tag);
            return result;
        }
        Assert.AreEqual(HttpMethod.Put, request.Method);
        Attempts++;
        if (Data == null ? request.Headers.IfNoneMatch.ToString() != "*" : request.Headers.IfMatch.ToString() != (WeakTag ? "*" : tag))
            return new HttpResponseMessage(HttpStatusCode.PreconditionFailed);
        Data = await request.Content!.ReadAsStringAsync(ct);
        Version++;
        Writes++;
        return new HttpResponseMessage(HttpStatusCode.NoContent);
    }
}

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

    internal static string SampleKey(string? marker = null) =>
        $"-----BEGIN OPENSSH PRIVATE KEY-----\n{marker ?? Guid.NewGuid().ToString("D")}\n-----END OPENSSH PRIVATE KEY-----\n";

    internal static SshDeviceDocument Document(SshProfileWire row, string value) =>
        new(new[] { row }, new Dictionary<string, string> { [row.Id] = value });

    [TestMethod]
    public void StrictDocumentRoundTripNeverAddsFieldsToMetadata()
    {
        var row = Row();
        var secret = " 临时 🔐 \\\" " + Guid.NewGuid() + " ";
        var document = Document(row, secret);
        var data = document.Encode();
        Assert.IsFalse(data.Contains("\"privateKeys\"", StringComparison.Ordinal));
        var loaded = SshDeviceDocument.Decode(data);
        Assert.IsTrue(loaded.Passwords[row.Id] == secret);
        Assert.AreEqual(0, loaded.PrivateKeys.Count);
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
    public void PrivateKeysWireValidationAndBackwardCompatibility()
    {
        var pwRow = Row();
        var keyRow = Row();
        var secret = "pw-" + Guid.NewGuid();
        var keyMarker = Guid.NewGuid().ToString("D");
        var passMarker = " 口令 🔐 " + Guid.NewGuid() + " ";
        var keyText = SampleKey(keyMarker);
        var payload = new SshPrivateKeyPayload(keyText, passMarker);
        Assert.IsFalse(payload.ToString().Contains(keyMarker, StringComparison.Ordinal));
        Assert.IsFalse(payload.ToString().Contains(passMarker, StringComparison.Ordinal));

        var doc = new SshDeviceDocument(
            new[] { pwRow, keyRow },
            new Dictionary<string, string> { [pwRow.Id] = secret },
            new Dictionary<string, SshPrivateKeyPayload> { [keyRow.Id] = payload });
        var encoded = doc.Encode();
        var decoded = SshDeviceDocument.Decode(encoded);
        Assert.AreEqual(secret, decoded.Passwords[pwRow.Id]);
        Assert.AreEqual(payload, decoded.PrivateKeys[keyRow.Id]);
        Assert.ThrowsException<FormatException>(() => SshProfileCodec.Decode(encoded));

        // Empty privateKeys object decodes identically to omitted field.
        var emptyKeysWire = Document(pwRow, secret).Encode().Replace("\"passwords\":{", "\"privateKeys\":{},\"passwords\":{");
        Assert.AreEqual(0, SshDeviceDocument.Decode(emptyKeysWire).PrivateKeys.Count);

        // Key without passphrase omits passphrase field.
        var bareKey = new SshPrivateKeyPayload(SampleKey());
        var bareEncoded = new SshDeviceDocument(
            new[] { keyRow },
            new Dictionary<string, string>(),
            new Dictionary<string, SshPrivateKeyPayload> { [keyRow.Id] = bareKey }).Encode();
        Assert.IsFalse(bareEncoded.Contains("\"passphrase\"", StringComparison.Ordinal));
        Assert.IsNull(SshDeviceDocument.Decode(bareEncoded).PrivateKeys[keyRow.Id].Passphrase);

        // Same profile ID in both passwords and privateKeys is rejected.
        Assert.ThrowsException<FormatException>(() => new SshDeviceDocument(
            new[] { pwRow },
            new Dictionary<string, string> { [pwRow.Id] = secret },
            new Dictionary<string, SshPrivateKeyPayload> { [pwRow.Id] = bareKey }).Encode());

        // Invalid header, oversized key, empty passphrase, oversized passphrase are rejected.
        Assert.ThrowsException<FormatException>(() => new SshDeviceDocument(
            new[] { keyRow }, new Dictionary<string, string>(),
            new Dictionary<string, SshPrivateKeyPayload> { [keyRow.Id] = new("not-a-key") }).Encode());
        Assert.ThrowsException<FormatException>(() => new SshDeviceDocument(
            new[] { keyRow }, new Dictionary<string, string>(),
            new Dictionary<string, SshPrivateKeyPayload> { [keyRow.Id] = new("-----BEGIN OPENSSH PRIVATE KEY-----\n" + new string('A', 65537)) }).Encode());
        Assert.ThrowsException<FormatException>(() => new SshDeviceDocument(
            new[] { keyRow }, new Dictionary<string, string>(),
            new Dictionary<string, SshPrivateKeyPayload> { [keyRow.Id] = new(keyText, "") }).Encode());
        Assert.ThrowsException<FormatException>(() => new SshDeviceDocument(
            new[] { keyRow }, new Dictionary<string, string>(),
            new Dictionary<string, SshPrivateKeyPayload> { [keyRow.Id] = new(keyText, new string('密', 1366)) }).Encode());

        // Unknown fields, unknown IDs, overlap on wire, and empty passphrase on wire are rejected without leaking secrets.
        var invalid = new[]
        {
            encoded.Replace("\"passphrase\":", "\"extra\":\"x\",\"passphrase\":"),
            encoded.Replace("\"privateKeys\":{", "\"privateKeys\":{\"unknown\":{\"key\":\"-----BEGIN PRIVATE KEY-----\\nabc\"},"),
            encoded.Replace("\"passwords\":{", "\"passwords\":{\"" + keyRow.Id + "\":\"pw\","),
            encoded.Replace(passMarker, ""),
        };
        foreach (var bad in invalid)
        {
            var err = Assert.ThrowsException<FormatException>(() => SshDeviceDocument.Decode(bad));
            Assert.IsFalse(err.ToString().Contains(keyMarker, StringComparison.Ordinal));
            Assert.IsFalse(err.ToString().Contains(passMarker, StringComparison.Ordinal));
        }
    }

    [TestMethod]
    public void MergePrefersLocalDownloadUpdatesAndAllowsMutualCredentialReplacement()
    {
        var match = Row();
        var keyToPw = Row();
        var pwToKey = Row();
        var extra = Row();
        var missing = Row();
        var localKey = new SshPrivateKeyPayload(SampleKey("local"), "lp");
        var remoteKey = new SshPrivateKeyPayload(SampleKey("remote"), "rp");
        var local = new SshDeviceDocument(
            new[] { match, keyToPw, pwToKey, missing },
            new Dictionary<string, string> { [match.Id] = "ours", [pwToKey.Id] = "local-pw" },
            new Dictionary<string, SshPrivateKeyPayload> { [keyToPw.Id] = localKey });
        var remote = new SshDeviceDocument(
            new[] { match with { Name = "remote" }, keyToPw, pwToKey, extra, missing },
            new Dictionary<string, string> { [match.Id] = "theirs", [keyToPw.Id] = "remote-pw", [extra.Id] = "added", [missing.Id] = "fill" },
            new Dictionary<string, SshPrivateKeyPayload> { [pwToKey.Id] = remoteKey });

        var merged = local.Combine(remote, SshSyncMode.Merge);
        Assert.AreEqual(5, merged.Profiles.Count);
        Assert.AreEqual("ours", merged.Passwords[match.Id]);
        Assert.AreEqual("local-pw", merged.Passwords[pwToKey.Id]);
        Assert.AreEqual("fill", merged.Passwords[missing.Id]);
        Assert.AreEqual("added", merged.Passwords[extra.Id]);
        Assert.IsFalse(merged.Passwords.ContainsKey(keyToPw.Id));
        Assert.AreEqual(localKey, merged.PrivateKeys[keyToPw.Id]);
        Assert.IsFalse(merged.PrivateKeys.ContainsKey(pwToKey.Id));

        var download = local.Combine(remote, SshSyncMode.Download);
        Assert.AreEqual("theirs", download.Passwords[match.Id]);
        Assert.AreEqual("remote-pw", download.Passwords[keyToPw.Id]);
        Assert.IsFalse(download.PrivateKeys.ContainsKey(keyToPw.Id));
        Assert.AreEqual(remoteKey, download.PrivateKeys[pwToKey.Id]);
        Assert.IsFalse(download.Passwords.ContainsKey(pwToKey.Id));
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
        Assert.AreEqual(5, server.Reads);
        Assert.AreEqual(1, server.Writes);
        Assert.AreEqual(fresh.OriginalSize, System.Text.Encoding.UTF8.GetByteCount(server.Data!));
        Assert.AreEqual(local.Encode(), server.Data!.TrimEnd(' '));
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

    [TestMethod]
    public async Task NonTruncatingServerPadsShorterCredentialOverwritesAndRecoversDamagedRemoteOnUpload()
    {
        using var server = new SshPasswordDavFixture { NonTruncating = true };
        using var client = new HttpClient(server);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var store = SshPasswordDavFixture.Open(dir, client);
            var a = Row();
            var b = Row() with { SortOrder = 1 };
            var keepSecret = "keep-" + Guid.NewGuid();
            var retiredSecret = "retired-secret-" + Guid.NewGuid();
            store.ReplaceLocalMetadata(new[] { a }, passwordId: a.Id, newPassword: keepSecret);
            store.ReplaceLocalMetadata(new[] { a, b }, passwordId: b.Id, newPassword: retiredSecret);
            var twoRows = store.ReadLocalMetadata();
            await store.SyncPasswordsAsync(SshSyncMode.Upload, twoRows);
            var initialBytes = System.Text.Encoding.UTF8.GetByteCount(server.Data!);

            store.ReplaceLocalMetadata(new[] { a }, twoRows);
            var oneRow = store.ReadLocalMetadata();
            await store.SyncPasswordsAsync(SshSyncMode.Upload, oneRow);
            Assert.AreEqual(initialBytes, System.Text.Encoding.UTF8.GetByteCount(server.Data!));
            Assert.AreEqual(' ', server.Data![^1]);
            Assert.IsFalse(server.Data.Contains(retiredSecret, StringComparison.Ordinal));
            Assert.AreEqual(1, SshDeviceDocument.Decode(server.Data).Profiles.Count);

            server.Data += "}corrupted-tail";
            await Assert.ThrowsExceptionAsync<WebDavSyncException>(() =>
                store.SyncPasswordsAsync(SshSyncMode.Merge, oneRow));
            await store.SyncPasswordsAsync(SshSyncMode.Upload, oneRow);
            var recovered = SshDeviceDocument.Decode(server.Data!);
            Assert.AreEqual(1, recovered.Profiles.Count);
            Assert.AreEqual(keepSecret, recovered.Passwords[a.Id]);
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
    internal bool NonTruncating;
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
        var incoming = await request.Content!.ReadAsByteArrayAsync(ct);
        if (NonTruncating && Data != null)
        {
            var existing = System.Text.Encoding.UTF8.GetBytes(Data);
            if (existing.Length > incoming.Length)
            {
                Buffer.BlockCopy(incoming, 0, existing, 0, incoming.Length);
                Data = System.Text.Encoding.UTF8.GetString(existing);
            }
            else Data = System.Text.Encoding.UTF8.GetString(incoming);
        }
        else Data = System.Text.Encoding.UTF8.GetString(incoming);
        Version++;
        Writes++;
        return new HttpResponseMessage(HttpStatusCode.NoContent);
    }
}

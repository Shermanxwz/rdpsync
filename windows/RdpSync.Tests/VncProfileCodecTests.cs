// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using _1RM.Service.Vnc;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace RdpSync.Tests;

[TestClass]
public sealed class VncProfileCodecTests
{
    private static VncProfile Sample() => new() { Name = "屏幕 🍎", Host = "fixture.invalid", Tags = ["一", "two"] };

    [TestMethod]
    public void EndpointAuthorityUsesOneHostAndASeparatePort()
    {
        foreach (var host in new[] { "localhost", "host-1.invalid.", "127.0.0.1", "::1" })
            (Sample() with { Host = host }).Validate();
        foreach (var host in new[] { ".invalid", "-host", "bad..invalid", "abc:5900", "localhost:5900",
            "127.0.0.1:5900", "[::1]", ":::", new string('a', 64) + ".invalid" })
            Assert.ThrowsException<FormatException>(() => (Sample() with { Host = host }).Validate());
    }

    [TestMethod]
    public void CanonicalStrictDocumentsAndLimits()
    {
        var row = Sample();
        var json = VncProfileCodec.Encode([row]);
        Assert.AreEqual(json, VncProfileCodec.Encode(VncProfileCodec.Decode(json)));
        Assert.IsFalse(json.Contains("password"));
        foreach (var malformed in new[] {
            json.Replace("\"schema\":1", "\"schema\":1,\"schema\":1"),
            json.Replace("\"port\":5900", "\"port\":\"5900\""),
            json.Replace("\"profiles\"", "\"passwords\":{},\"profiles\""),
            json.Replace("\"host\"", "\"key\":null,\"host\""),
            json.Replace("\"viewOnly\":false", "\"viewOnly\":0"), json + new string(' ', VncProfileCodec.MaxBytes) })
            Assert.ThrowsException<FormatException>(() => VncProfileCodec.Decode(malformed));
        var rows = Enumerable.Range(0, 500).Select(_ => Sample()).ToArray();
        Assert.AreEqual(500, VncProfileCodec.Decode(VncProfileCodec.Encode(rows)).Count);
        Assert.ThrowsException<FormatException>(() => VncProfileCodec.Encode([.. rows, row]));
        Assert.ThrowsException<FormatException>(() => VncProfileCodec.Encode([row, row]));
        var value = string.Concat(Enumerable.Repeat("🍎", 1024));
        string Devices(string id, string s) => new VncDeviceDocument([row], new Dictionary<string, string> { [id] = s }).Encode();
        Assert.IsTrue(VncDeviceDocument.Decode(Devices(row.Id, value)).Passwords[row.Id] == value);
        Assert.ThrowsException<FormatException>(() => Devices(row.Id, value + " "));
        Assert.ThrowsException<FormatException>(() => Devices(row.Id, ""));
        Assert.ThrowsException<FormatException>(() => Devices(Guid.NewGuid().ToString(), value));
    }

    [TestMethod]
    public void DpapiCatalogBindsEndpointsAndRejectsCorruption()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var store = new LocalVncProfiles(dir.FullName);
            var secret = Guid.NewGuid().ToString();
            var row = Sample();
            store.Edit(s => s.Upsert(row, secret));
            var cipher = File.ReadAllText(store.FilePath);
            Assert.IsTrue(cipher.StartsWith("DPAPI:v1:", StringComparison.Ordinal));
            Assert.IsFalse(cipher.Contains(secret));
            Assert.IsTrue(new LocalVncProfiles(dir.FullName).Read().Passwords[row.Id] == secret);
            store.Edit(s => s.Update([]));
            Assert.AreEqual(0, store.Read().Passwords.Count);
            Assert.ThrowsException<_1RM.Service.Sync.WebDavSyncException>(() => store.Edit(s => s.Upsert(row with { Port = 5901 }, null)));
            File.WriteAllText(store.FilePath, cipher[..^8]);
            Assert.ThrowsException<InvalidDataException>(() => store.Read());
        }
        finally { dir.Delete(true); }
    }
}

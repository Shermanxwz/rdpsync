// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using _1RM.Service.Ssh;
using _1RM.Service.Sync;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace RdpSync.Tests;

[TestClass]
public sealed class SshDeviceCredentialsTests
{
    private static SshProfileWire Host() => new(Guid.NewGuid().ToString("D"), "fixture", "host.invalid", 22,
        "tester", "lab", Array.Empty<string>(), "", "", 0);

    [TestMethod]
    public async Task RememberOnlyReplacesAnExistingLoginAfterSuccessfulAuthentication()
    {
        var directory = Directory.CreateTempSubdirectory("rdpsync-auth-");
        try
        {
            var storage = new SshDeviceCredentials(directory.FullName, "test", Host());
            var pin = SshHostFingerprint.Calculate(new byte[] { 42 });
            using var old = new SshLogin(Guid.NewGuid().ToString());
            using var pending = new SshLogin(Guid.NewGuid().ToString(), rememberOnSuccess: storage);
            storage.Save(old, pin);
            await Assert.ThrowsExceptionAsync<IOException>(() => pending.AuthenticateAsync<int>(pin,
                () => Task.FromException<int>(new IOException()), CancellationToken.None));
            using (var kept = storage.Load(pin)) Assert.AreEqual(old.Password, kept.Password);
            using var cancel = new CancellationTokenSource();
            using var session = new MemoryStream();
            await Assert.ThrowsExceptionAsync<OperationCanceledException>(() => pending.AuthenticateAsync(pin, () =>
            {
                cancel.Cancel();
                return Task.FromResult(session);
            }, cancel.Token));
            Assert.IsFalse(session.CanWrite);
            using (var kept = storage.Load(pin)) Assert.AreEqual(old.Password, kept.Password);
            Assert.AreEqual(1, await pending.AuthenticateAsync(pin, () => Task.FromResult(1), CancellationToken.None));
            using var updated = storage.Load(pin);
            Assert.AreEqual(pending.Password, updated.Password);
        }
        finally { directory.Delete(true); }
    }

    [TestMethod]
    public void LoginIsDeviceScopedBoundToVerifiedIdentityAndTamperEvident()
    {
        var directory = Directory.CreateTempSubdirectory("rdpsync-login-");
        try
        {
            var row = Host();
            var stored = new SshDeviceCredentials(directory.FullName, "one", row);
            var pin = SshHostFingerprint.Calculate(new byte[] { 10, 20, 30 });
            using var login = new SshLogin(Guid.NewGuid().ToString(), Encoding.UTF8.GetBytes("synthetic fixture bytes"));
            stored.Save(login, pin);
            using var copy = stored.Load(pin);
            Assert.AreEqual(login.Password, copy.Password);
            CollectionAssert.AreEqual(login.Key!, copy.Key!);
            var file = directory.GetFiles().Single();
            var raw = File.ReadAllBytes(file.FullName);
            Assert.IsFalse(Encoding.UTF8.GetString(raw).Contains(login.Password));
            Assert.IsFalse(raw.AsSpan().IndexOf(login.Key.AsSpan()) >= 0);
            Assert.IsFalse(new SshDeviceCredentials(directory.FullName, "two", row).Exists);
            Assert.IsFalse(new SshDeviceCredentials(directory.FullName, "one", row with { Port = 2222 }).Exists);
            Assert.IsFalse(new SshDeviceCredentials(directory.FullName, "one", row with { Host = "other.invalid" }).Exists);
            Assert.IsFalse(new SshDeviceCredentials(directory.FullName, "one", row with { Username = "another" }).Exists);
            var changedPin = SshHostFingerprint.Calculate(new byte[] { 11 });
            Assert.ThrowsException<CryptographicException>(() => stored.Load(changedPin));
            raw[raw.Length / 2] ^= 1;
            File.WriteAllBytes(file.FullName, raw);
            Assert.ThrowsException<CryptographicException>(() => stored.Load(pin));
            using var value = new SshLogin("generated-test-value");
            stored.Save(value, pin);
            using var saved = stored.Load(pin);
            Assert.IsNull(saved.Key);
            Assert.AreEqual(value.Password, saved.Password);
            stored.Forget();
            Assert.IsFalse(stored.Exists);
        }
        finally { directory.Delete(true); }
    }

    [TestMethod]
    public async Task LocalProfilesCannotUploadOrOverwriteAnInterveningEdit()
    {
        var directory = Directory.CreateTempSubdirectory("rdpsync-catalog-");
        try
        {
            var first = SshProfileSyncCoordinator.LocalOnly(directory.FullName);
            var second = SshProfileSyncCoordinator.LocalOnly(directory.FullName);
            var row = Host();
            var snapshot = second.ReadLocalMetadata();
            first.ReplaceLocalMetadata(new[] { row });
            Assert.ThrowsException<SshProfileMergeConflict>(() => second.ReplaceLocalMetadata(new[] { Host() }, snapshot));
            Assert.AreEqual(row.Id, second.ReadLocalMetadata().Single().Id);
            Assert.ThrowsException<SshProfileEndpointChanged>(() =>
                second.ReplaceLocalMetadata(new[] { row with { Port = 2222 } }));
            await Assert.ThrowsExceptionAsync<WebDavSyncException>(() => first.ReconcileAsync());
        }
        finally { directory.Delete(true); }
    }

    [TestMethod]
    public void RemovingTrustRequiresTheReviewedFingerprint()
    {
        var directory = Directory.CreateTempSubdirectory("rdpsync-trust-");
        try
        {
            var endpoint = SshEndpoint.Parse("example.invalid", 2222);
            var pin = SshHostFingerprint.Calculate(new byte[] { 10 });
            var pins = new SshLocalHostPins(directory.FullName);
            pins.SaveFirst(endpoint, pin);
            Assert.ThrowsException<SshHostTrustException>(() => pins.Forget(endpoint, "not-reviewed"));
            Assert.AreEqual(pin, pins.Read(endpoint));
            pins.Forget(endpoint, pin);
            Assert.IsNull(pins.Read(endpoint));
        }
        finally { directory.Delete(true); }
    }

    [TestMethod]
    public void SftpDisplayRejectsControlSequencesAndPathComponents()
    {
        foreach (var input in new[] { "", ".", "..", "x/y", "a\\b", "a\0b", "test\u202eexe", "a\nb", new string('x', 256) })
            Assert.IsFalse(ReadOnlySftp.IsDisplayName(input));
        Assert.IsTrue(ReadOnlySftp.IsDisplayName("报告 1.pdf"));
    }
}

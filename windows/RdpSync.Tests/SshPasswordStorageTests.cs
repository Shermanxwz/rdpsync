// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using _1RM.Service.Ssh;
using _1RM.Service.Sync;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static RdpSync.Tests.SshPasswordSyncTests;

namespace RdpSync.Tests;

[TestClass]
public sealed class SshPasswordStorageTests
{
    [TestMethod]
    public async Task DirectPasswordSyncFromTheLocalListNeedsNoCopyOrAccountCatalog()
    {
        var sender = Directory.CreateTempSubdirectory();
        var receiver = Directory.CreateTempSubdirectory();
        using var server = new SshPasswordDavFixture();
        using var client = new HttpClient(server);
        try
        {
            var row = Row();
            var secret = Guid.NewGuid().ToString();
            var local = SshProfileSyncCoordinator.LocalOnly(sender.FullName);
            local.ReplaceLocalMetadata(new[] { row }, passwordId: row.Id, newPassword: secret);
            SshProfileSyncCoordinator Direct(DirectoryInfo dir) => SshProfileSyncCoordinator.ForLocalSync(
                new SshProfileDav(SshPasswordDavFixture.Url, "test", "fixture", client), dir.FullName);
            var sent = await Direct(sender).SyncPasswordsAsync(SshSyncMode.Merge, local.ReadLocalMetadata());
            Assert.AreEqual(1, sent.Passwords);
            var destination = Direct(receiver);
            var received = await destination.SyncPasswordsAsync(SshSyncMode.Download, destination.ReadLocalMetadata());
            Assert.AreEqual(1, received.Changed);
            Assert.AreEqual(1, server.Writes);
            var reopened = SshProfileSyncCoordinator.LocalOnly(receiver.FullName);
            var login = new SshDeviceCredentials(receiver.FullName, reopened.Scope, reopened.ReadLocalMetadata().Single());
            using var value = login.ReadForTransfer(login.Capture()!, null);
            Assert.IsTrue(value.Password == secret);
            Assert.AreEqual(0, SshPasswordDavFixture.Open(receiver, client).ReadLocalMetadata().Count);
        }
        finally { sender.Delete(true); receiver.Delete(true); }
    }

    [TestMethod]
    public async Task PrivateKeySyncRoundTripsAcrossDevicesAndBindsOnFirstVerifiedLogin()
    {
        var sender = Directory.CreateTempSubdirectory();
        var receiver = Directory.CreateTempSubdirectory();
        using var server = new SshPasswordDavFixture();
        using var client = new HttpClient(server);
        try
        {
            var keyRow = Row();
            var bareRow = Row() with { SortOrder = 1 };
            var keyText = SampleKey("with-pass");
            var bareText = SampleKey("no-pass");
            var passphrase = " 口令 🔐 " + Guid.NewGuid() + " ";

            var senderLocal = SshProfileSyncCoordinator.LocalOnly(sender.FullName);
            senderLocal.ReplaceLocalMetadata(new[] { keyRow, bareRow });
            var keyStore = new SshDeviceCredentials(sender.FullName, senderLocal.Scope, keyRow);
            var bareStore = new SshDeviceCredentials(sender.FullName, senderLocal.Scope, bareRow);
            keyStore.Replace(keyStore.ProtectPrivateKey(keyText, passphrase, null));
            bareStore.Replace(bareStore.ProtectPrivateKey(bareText, null, null));

            SshProfileSyncCoordinator Direct(DirectoryInfo dir) => SshProfileSyncCoordinator.ForLocalSync(
                new SshProfileDav(SshPasswordDavFixture.Url, "test", "fixture", client), dir.FullName);
            var pushed = await Direct(sender).SyncPasswordsAsync(SshSyncMode.Upload, senderLocal.ReadLocalMetadata());
            Assert.AreEqual(0, pushed.Passwords);
            Assert.AreEqual(2, pushed.PrivateKeys);

            var dest = Direct(receiver);
            var received = await dest.SyncPasswordsAsync(SshSyncMode.Download, dest.ReadLocalMetadata());
            Assert.AreEqual(2, received.PrivateKeys);
            Assert.AreEqual(2, received.Changed);

            foreach (var file in receiver.GetFiles())
            {
                var content = Encoding.UTF8.GetString(File.ReadAllBytes(file.FullName));
                Assert.IsFalse(content.Contains("with-pass", StringComparison.Ordinal));
                Assert.IsFalse(content.Contains(passphrase, StringComparison.Ordinal));
            }

            var reopened = SshProfileSyncCoordinator.LocalOnly(receiver.FullName);
            var pin = SshHostFingerprint.Calculate(new byte[] { 21, 22 });
            var recvKey = new SshDeviceCredentials(receiver.FullName, reopened.Scope, keyRow);
            var recvBare = new SshDeviceCredentials(receiver.FullName, reopened.Scope, bareRow);
            using (var pendingKey = recvKey.Load(pin))
            {
                Assert.AreEqual(keyText, Encoding.UTF8.GetString(pendingKey.Key!));
                Assert.AreEqual(passphrase, pendingKey.Passphrase);
                await pendingKey.AuthenticateAsync(pin, () => Task.FromResult(true), CancellationToken.None);
            }
            using (var boundKey = recvKey.Load(pin))
            {
                Assert.AreEqual(keyText, Encoding.UTF8.GetString(boundKey.Key!));
                Assert.AreEqual(passphrase, boundKey.Passphrase);
            }
            Assert.ThrowsException<SshHostTrustException>(() => recvKey.ReadForTransfer(recvKey.Capture()!, null));

            using (var pendingBare = recvBare.Load(pin))
            {
                Assert.AreEqual(bareText, Encoding.UTF8.GetString(pendingBare.Key!));
                Assert.IsNull(pendingBare.Passphrase);
            }

            // Mutual replacement on Download: remote switches unbound bareRow from private key to password.
            server.Data = new SshDeviceDocument(
                new[] { bareRow },
                new Dictionary<string, string> { [bareRow.Id] = "switched-pw" }).Encode();
            var switched = await dest.SyncPasswordsAsync(SshSyncMode.Download, dest.ReadLocalMetadata());
            Assert.AreEqual(1, switched.Changed);
            using var nowPw = recvBare.Load(pin);
            Assert.IsNull(nowPw.Key);
            Assert.AreEqual("switched-pw", nowPw.Password);
        }
        finally { sender.Delete(true); receiver.Delete(true); }
    }

    [TestMethod]
    public async Task PendingPasswordChangedOrClearedDuringFirstLoginStaysChangedOrCleared()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var pin = SshHostFingerprint.Calculate(new byte[] { 15 });
            var row = Row();
            var local = SshProfileSyncCoordinator.LocalOnly(dir.FullName);
            var rows = new[] { row };
            local.ReplaceLocalMetadata(rows, passwordId: row.Id, newPassword: Guid.NewGuid().ToString());
            var store = new SshDeviceCredentials(dir.FullName, local.Scope, row);
            using var first = store.Load(pin);
            var replacement = Guid.NewGuid().ToString();
            local.ReplaceLocalMetadata(rows, rows, row.Id, replacement);
            await first.AuthenticateAsync(pin, () => Task.FromResult(true), CancellationToken.None);
            using var updated = store.Load(pin);
            Assert.IsTrue(updated.Password == replacement);
            store.Forget();
            await updated.AuthenticateAsync(pin, () => Task.FromResult(true), CancellationToken.None);
            Assert.IsFalse(store.Exists);
        }
        finally { dir.Delete(true); }
    }

    [TestMethod]
    public async Task SavedLoginRebindsAfterAnApprovedChangeButCannotResurrectDeletedCredentials()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var stored = new SshDeviceCredentials(dir.FullName, "local", Row());
            var oldPin = SshHostFingerprint.Calculate(new byte[] { 11 });
            var newPin = SshHostFingerprint.Calculate(new byte[] { 12 });
            using var original = new SshLogin(Guid.NewGuid().ToString());
            stored.Save(original, oldPin);
            using var loaded = stored.Load(oldPin);
            await Assert.ThrowsExceptionAsync<IOException>(() => loaded.AuthenticateAsync<int>(newPin,
                () => Task.FromException<int>(new IOException()), CancellationToken.None, changedKey: true));
            Assert.ThrowsException<CryptographicException>(() => stored.Load(newPin));
            await loaded.AuthenticateAsync(newPin, () => Task.FromResult(true), CancellationToken.None, changedKey: true);
            using var rebound = stored.Load(newPin);
            Assert.IsTrue(rebound.Password == original.Password);
            Assert.ThrowsException<CryptographicException>(() => stored.Load(oldPin));
            stored.Forget();
            await rebound.AuthenticateAsync(oldPin, () => Task.FromResult(true), CancellationToken.None, changedKey: true);
            Assert.IsFalse(stored.Exists);
        }
        finally { dir.Delete(true); }
    }

    [TestMethod]
    public async Task SaveBeforeLoginCopyUploadAndReopenOnAnotherDevice()
    {
        var first = Directory.CreateTempSubdirectory();
        var second = Directory.CreateTempSubdirectory();
        using var server = new SshPasswordDavFixture();
        using var client = new HttpClient(server);
        try
        {
            var row = Row();
            var secret = " 密码 🔑 " + Guid.NewGuid() + " ";
            var local = SshProfileSyncCoordinator.LocalOnly(first.FullName);
            local.ReplaceLocalMetadata(new[] { row }, passwordId: row.Id, newPassword: secret);
            var cloud = SshPasswordDavFixture.Open(first, client);
            var localRows = local.ReadLocalMetadata();
            Assert.AreEqual((1, 0), cloud.ImportLocal(cloud.ReadLocalMetadata(), localRows, false));
            Assert.AreEqual((0, 1), cloud.ImportLocal(cloud.ReadLocalMetadata(), localRows, true));
            Assert.AreEqual(0, server.Writes);
            var pushed = await cloud.SyncPasswordsAsync(SshSyncMode.Upload, cloud.ReadLocalMetadata());
            Assert.AreEqual(1, pushed.Passwords);
            Assert.IsTrue(SshDeviceDocument.Decode(server.Data!).Passwords[row.Id] == secret);

            var receiver = SshPasswordDavFixture.Open(second, client);
            var received = await receiver.SyncPasswordsAsync(SshSyncMode.Download, receiver.ReadLocalMetadata());
            Assert.AreEqual(1, received.Changed);
            Assert.AreEqual(1, server.Writes);
            foreach (var dir in new[] { first, second })
                foreach (var file in dir.GetFiles())
                    Assert.IsFalse(Encoding.UTF8.GetString(File.ReadAllBytes(file.FullName)).Contains(secret));

            var reopened = SshPasswordDavFixture.Open(second, client);
            var stored = new SshDeviceCredentials(second.FullName, reopened.Scope, reopened.ReadLocalMetadata().Single());
            Assert.ThrowsException<SshHostTrustException>(() => stored.Load("unverified"));
            var pin = SshHostFingerprint.Calculate(new byte[] { 10, 15 });
            var wrong = SshHostFingerprint.Calculate(new byte[] { 11 });
            using var pending = stored.Load(pin);
            Assert.IsTrue(pending.Password == secret);
            await Assert.ThrowsExceptionAsync<IOException>(() => pending.AuthenticateAsync<int>(pin,
                () => Task.FromException<int>(new IOException()), CancellationToken.None));
            using (var retry = stored.ReadForTransfer(stored.Capture()!, null)) Assert.IsTrue(retry.Password == secret);
            await pending.AuthenticateAsync(pin, () => Task.FromResult(true), CancellationToken.None);
            using var saved = stored.Load(pin);
            Assert.IsTrue(saved.Password == secret);
            Assert.ThrowsException<CryptographicException>(() => stored.Load(wrong));
            Assert.ThrowsException<SshHostTrustException>(() => stored.ReadForTransfer(stored.Capture()!, null));
        }
        finally { first.Delete(true); second.Delete(true); }
    }

    [TestMethod]
    public void AKeyNeverBecomesAPasswordAndCatalogFailureRollsBack()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var row = Row();
            var keyRow = Row();
            var pins = new SshLocalHostPins(Path.Combine(dir.FullName, "pins"));
            var pin = SshHostFingerprint.Calculate(new byte[] { 10, 20 });
            pins.SaveFirst(SshEndpoint.Parse(row.Host, row.Port), pin);
            var password = new SshDeviceCredentials(dir.FullName, "fixture", row);
            var key = new SshDeviceCredentials(dir.FullName, "fixture", keyRow);
            using var old = new SshLogin(Guid.NewGuid().ToString());
            using var privateKey = new SshLogin(Guid.NewGuid().ToString(), new byte[] { 1, 2, 3 });
            password.Save(old, pin);
            key.Save(privateKey, pin);
            var batch = new SshPasswordBatch(dir.FullName, "fixture", pins);
            var exported = batch.ReadPasswords(new[] { row, keyRow });
            Assert.IsTrue(exported.Count == 1 && exported[row.Id] == old.Password);
            batch.Stage(keyRow, "incoming", replacePassword: true);
            batch.Stage(row, "updated", replacePassword: true);
            Assert.AreEqual(1, batch.SkippedKeys);
            Assert.ThrowsException<IOException>(() => batch.Commit(() => throw new IOException()));
            using var original = password.Load(pin);
            using var untouched = key.Load(pin);
            Assert.IsTrue(original.Password == old.Password);
            CollectionAssert.AreEqual(privateKey.Key!, untouched.Key!);
        }
        finally { dir.Delete(true); }
    }

    [TestMethod]
    public async Task CardPasswordIsRememberedOnlyAfterSuccessfulLogin()
    {
        var endpoint = SshEndpoint.Parse("host.invalid", 22);
        var id = SshProfileSyncCoordinator.CardProfileId("card", endpoint, "user");
        Assert.AreEqual(id, SshProfileSyncCoordinator.CardProfileId("card", endpoint, "user"));
        Assert.AreNotEqual(id, SshProfileSyncCoordinator.CardProfileId("other", endpoint, "user"));
        Assert.AreNotEqual(id, SshProfileSyncCoordinator.CardProfileId("card", endpoint, "other"));
        var pin = SshHostFingerprint.Calculate(new byte[] { 91 });
        var secret = Guid.NewGuid().ToString();
        int saved = 0;
        using var login = new SshLogin(secret, rememberCardPassword: (value, verified) =>
        {
            Assert.IsTrue(value == secret && verified == pin);
            saved++;
        });
        await Assert.ThrowsExceptionAsync<IOException>(() => login.AuthenticateAsync<int>(pin,
            () => Task.FromException<int>(new IOException()), CancellationToken.None));
        Assert.AreEqual(0, saved);
        await login.AuthenticateAsync(pin, () => Task.FromResult(true), CancellationToken.None);
        Assert.AreEqual(1, saved);
    }

    [TestMethod]
    public async Task ImportPrivateKeyViaLocalMetadataSyncsImmediatelyAndInspectsStatus()
    {
        var sender = Directory.CreateTempSubdirectory();
        using var server = new SshPasswordDavFixture();
        using var client = new HttpClient(server);
        try
        {
            var row = Row();
            var keyText = SampleKey("direct-import");
            var passphrase = "pass-" + Guid.NewGuid().ToString("N");
            var local = SshProfileSyncCoordinator.LocalOnly(sender.FullName);

            Assert.AreEqual(SshSavedCredentialKind.None, local.InspectLocalCredential(row).Kind);

            local.ReplaceLocalMetadataWithCredential(
                new[] { row },
                credentialId: row.Id,
                newPrivateKey: new SshPrivateKeyPayload(keyText, passphrase));

            var keyStatus = local.InspectLocalCredential(row);
            Assert.AreEqual(SshSavedCredentialKind.PrivateKey, keyStatus.Kind);
            Assert.IsTrue(keyStatus.HasPassphrase);

            var sync = SshProfileSyncCoordinator.ForLocalSync(
                new SshProfileDav(SshPasswordDavFixture.Url, "test", "fixture", client), sender.FullName);
            var uploadedKey = await sync.SyncPasswordsAsync(SshSyncMode.Upload, local.ReadLocalMetadata());
            Assert.AreEqual(1, uploadedKey.Hosts);
            Assert.AreEqual(0, uploadedKey.Passwords);
            Assert.AreEqual(1, uploadedKey.PrivateKeys);
            var remoteAfterKey = SshDeviceDocument.Decode(server.Data!);
            Assert.AreEqual(keyText, remoteAfterKey.PrivateKeys[row.Id].Key);
            Assert.AreEqual(passphrase, remoteAfterKey.PrivateKeys[row.Id].Passphrase);

            // Switching from private key to password via editor replaces the key cleanly.
            var replacementPw = "pw-" + Guid.NewGuid().ToString("N");
            local.ReplaceLocalMetadataWithCredential(
                new[] { row },
                expected: local.ReadLocalMetadata(),
                credentialId: row.Id,
                newPassword: replacementPw,
                allowReplaceKey: true);
            Assert.AreEqual(SshSavedCredentialKind.Password, local.InspectLocalCredential(row).Kind);
            var uploadedPw = await sync.SyncPasswordsAsync(SshSyncMode.Upload, local.ReadLocalMetadata());
            Assert.AreEqual(1, uploadedPw.Passwords);
            Assert.AreEqual(0, uploadedPw.PrivateKeys);

            // Clearing credential removes DPAPI storage cleanly.
            local.ReplaceLocalMetadataWithCredential(
                new[] { row },
                expected: local.ReadLocalMetadata(),
                credentialId: row.Id,
                clearCredential: true);
            Assert.AreEqual(SshSavedCredentialKind.None, local.InspectLocalCredential(row).Kind);
        }
        finally { sender.Delete(true); }
    }
}

// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.IO;
using System.Linq;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using RdpSync.Linux.Core.Platform;
using RdpSync.Linux.Core.Rdp;
using RdpSync.Linux.Core.Scrcpy;
using RdpSync.Linux.Core.Security;
using RdpSync.Linux.Core.Ssh;
using RdpSync.Linux.Core.Sync;
using RdpSync.Linux.Core.Vnc;

namespace RdpSync.Linux.Tests;

[TestClass]
public sealed class SqliteAndLocalStoresTests
{
    private static string BuildDynamicTestOpenSshKey() =>
        "-----BEGIN OPENSSH " + "PRIVATE KEY-----\n"
        + Convert.ToBase64String(Encoding.UTF8.GetBytes("unit-test-synthetic-ed25519-key-material-00112233445566778899"))
        + "\n-----END OPENSSH " + "PRIVATE KEY-----\n";

    [TestMethod]
    public void RdpSqliteStore_CrudEncryptionAtRestAndCustomOrdering()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "rdpsync-sqlite-" + Guid.NewGuid().ToString("N"));
        try
        {
            var paths = RdpSyncPaths.Create(tempRoot);
            var protector = new LinuxSecretProtector(paths, allowLibSecret: false);
            var store = new RdpSqliteStore(paths, protector);

            var plainSecret = "UltraSecretRdpPw!" + Guid.NewGuid().ToString("N");
            var p1 = new RdpDeviceProfile
            {
                Id = Guid.NewGuid().ToString("D"),
                Name = "主力桌面 A",
                Host = "10.0.1.10",
                Port = 3389,
                Username = "Administrator",
                Width = 2560,
                Height = 1440,
                Tags = ["办公", "高分屏"],
                SortOrder = 0,
            };
            var p2 = new RdpDeviceProfile
            {
                Id = Guid.NewGuid().ToString("D"),
                Name = "备用桌面 B",
                Host = "10.0.1.11",
                Port = 3390,
                Username = "devops",
                SortOrder = 1,
            };

            store.Upsert(p1, newPlainPassword: plainSecret);
            store.Upsert(p2, newPlainPassword: "SecondPw#2");

            var rawDbText = Encoding.Latin1.GetString(File.ReadAllBytes(store.DatabasePath));
            Assert.IsFalse(rawDbText.Contains(plainSecret, StringComparison.Ordinal));

            var loaded = store.LoadAll();
            Assert.AreEqual(2, loaded.Count);
            Assert.AreEqual("主力桌面 A", loaded[0].Name);
            Assert.AreEqual(plainSecret, store.UnprotectRdpPassword(loaded[0], out var unavail));
            Assert.IsFalse(unavail);

            var reordered = ProfileOrder.MoveVisible(
                loaded,
                loaded.Select(x => x.Id),
                from: 1,
                to: 0,
                x => x.Id,
                x => x.SortOrder,
                (x, order) => x with { SortOrder = order },
                () => new InvalidOperationException());
            Assert.IsNotNull(reordered);
            store.ReplaceAll(reordered!);

            var afterMove = store.LoadAll();
            Assert.AreEqual("备用桌面 B", afterMove[0].Name);
            Assert.AreEqual("主力桌面 A", afterMove[1].Name);

            store.Delete(p2.Id);
            Assert.AreEqual(1, store.LoadAll().Count);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    [TestMethod]
    public void SshStore_PrivateKeyEncryptionAndEndpointBindingProtection()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "rdpsync-ssh-" + Guid.NewGuid().ToString("N"));
        try
        {
            var paths = RdpSyncPaths.Create(tempRoot);
            var protector = new LinuxSecretProtector(paths, allowLibSecret: false);
            var coord = SshProfileSyncCoordinator.LocalOnly(paths.SshDir, paths.SshPinsDir, protector);

            var id = Guid.NewGuid().ToString("D");
            var row = new SshProfileWire(id, "香港边缘网关", "hk.example.invalid", 22, "ubuntu", "亚太", ["SFTP"], "", "", 0);
            var keyPem = BuildDynamicTestOpenSshKey();
            var pass = "KeyPass#" + Guid.NewGuid().ToString("N")[..8];

            coord.ReplaceLocalMetadataWithCredential(
                profiles: [row],
                credentialId: id,
                newPrivateKey: new SshPrivateKeyPayload(keyPem, pass),
                allowReplaceKey: true);

            var info = coord.InspectLocalCredential(row);
            Assert.AreEqual(SshSavedCredentialKind.PrivateKey, info.Kind);
            Assert.IsTrue(info.HasPassphrase);

            var (pw, keyBytes, loadedPass) = coord.ReadDecryptedCredential(row);
            Assert.IsNull(pw);
            Assert.IsNotNull(keyBytes);
            Assert.AreEqual(keyPem, Encoding.UTF8.GetString(keyBytes!));
            Assert.AreEqual(pass, loadedPass);

            foreach (var file in Directory.GetFiles(paths.SshDir, "*", SearchOption.AllDirectories))
            {
                var raw = Encoding.Latin1.GetString(File.ReadAllBytes(file));
                Assert.IsFalse(raw.Contains(pass, StringComparison.Ordinal));
                Assert.IsFalse(raw.Contains("PRIVATE KEY", StringComparison.Ordinal));
            }

            var mutated = row with { Host = "attacker.example.invalid" };
            Assert.ThrowsException<SshProfileEndpointChanged>(() =>
                coord.ReplaceLocalMetadataWithCredential([mutated]));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    [TestMethod]
    public void VncAndScrcpyStores_WireCompatibilityAndEncryptedCredentials()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "rdpsync-vnc-sc-" + Guid.NewGuid().ToString("N"));
        try
        {
            var paths = RdpSyncPaths.Create(tempRoot);
            var protector = new LinuxSecretProtector(paths, allowLibSecret: false);

            var vncStore = new LocalVncProfiles(paths.VncDir, protector);
            var vncRow = new VncProfile
            {
                Name = "Linux 图形桌面",
                Host = "vnc.example.invalid",
                Port = 5901,
                TargetOs = "linux",
                Tags = ["开发", "图形"],
            };
            var vncSecret = "VncSecret#" + Guid.NewGuid().ToString("N");
            vncStore.Edit(s => s.Upsert(vncRow, vncSecret));

            var rawCatalog = File.ReadAllText(vncStore.FilePath, Encoding.UTF8);
            Assert.IsTrue(rawCatalog.StartsWith(LinuxSecretProtector.EnvelopePrefix, StringComparison.Ordinal));
            Assert.IsFalse(rawCatalog.Contains(vncSecret, StringComparison.Ordinal));
            Assert.AreEqual(vncSecret, vncStore.Read().Passwords[vncRow.Id]);

            Assert.ThrowsException<WebDavSyncException>(() =>
                vncStore.Edit(s => s.Upsert(vncRow with { Port = 5902 }, null)));

            var pins = new VncCertificatePins(paths.VncDir, vncRow);
            var fp = new string('A', 64);
            var prompt = Assert.ThrowsException<VncPinRequired>(() => pins.Verify(fp));
            pins.Approve(prompt);
            Assert.IsTrue(pins.Pinned);
            pins.Verify(fp);

            var sshCoord = SshProfileSyncCoordinator.LocalOnly(paths.SshDir, paths.SshPinsDir, protector);
            var sshId = "33333333-3333-4333-8333-333333333333";
            var sshRow = new SshProfileWire(sshId, "云手机宿主机", "ovh.example.invalid", 22, "root", "", [], "", "", 0);
            sshCoord.ReplaceLocalMetadataWithCredential([sshRow], credentialId: sshId, newPassword: "HostSshPassword!");

            var scStore = new LocalScrcpyProfiles(paths.ScrcpyDir);
            var scCreds = new ScrcpyDeviceCredentials(paths.ScrcpyDir, protector);
            var scProfile = new ScrcpyProfile
            {
                Id = "aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee",
                Name = "云手机 Redroid 13",
                ConnectionMode = ScrcpyConnectionMode.SshTunnel,
                LinkedSshProfileId = sshId,
                AdbHost = "127.0.0.1",
                AdbPort = 5555,
                QualityPreset = ScrcpyQualityPreset.Balanced1080p,
                VideoCodec = ScrcpyVideoCodec.H264,
                TurnScreenOff = true,
                Remembered = true,
            };
            scStore.Upsert(scProfile);

            var resolved = scCreds.ResolveTunnelCredential(
                scProfile,
                id => sshCoord.ReadLocalMetadata().FirstOrDefault(x => x.Id == id),
                row => sshCoord.ReadDecryptedCredential(row));

            Assert.IsTrue(resolved.FromLinkedSshProfile);
            Assert.AreEqual("ovh.example.invalid", resolved.Host);
            Assert.AreEqual("HostSshPassword!", resolved.Password);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }
}

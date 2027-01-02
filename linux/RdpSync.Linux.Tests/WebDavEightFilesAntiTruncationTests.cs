// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using RdpSync.Linux.Core.Platform;
using RdpSync.Linux.Core.Rdp;
using RdpSync.Linux.Core.Scrcpy;
using RdpSync.Linux.Core.Ssh;
using RdpSync.Linux.Core.Sync;
using RdpSync.Linux.Core.Testing;
using RdpSync.Linux.Core.Vnc;

namespace RdpSync.Linux.Tests;

[TestClass]
public sealed class WebDavEightFilesAntiTruncationTests
{
    private static string BuildDynamicOpenSshKey(string tag) =>
        "-----BEGIN OPENSSH " + "PRIVATE KEY-----\n"
        + Convert.ToBase64String(Encoding.UTF8.GetBytes($"synthetic-key-{tag}-0123456789abcdefghijklmnopqrstuvwxyz"))
        + "\n-----END OPENSSH " + "PRIVATE KEY-----\n";

    [DataTestMethod]
    [DataRow(false, DisplayName = "4 Metadata-Only Files (profiles.json)")]
    [DataRow(true, DisplayName = "4 Credential-Bearing Files (devices.json)")]
    public async Task AllEightFiles_NonTruncatingPut_PadsWith0x20SpacesAndRoundTripsAcrossClients(bool includePasswords)
    {
        var dirA = Path.Combine(Path.GetTempPath(), "rdpsync-clientA-" + Guid.NewGuid().ToString("N"));
        var dirB = Path.Combine(Path.GetTempPath(), "rdpsync-clientB-" + Guid.NewGuid().ToString("N"));
        using var dav = new LoopbackMockWebDavServer(simulateNonTruncatingPut: true);

        try
        {
            var wsA = new RdpSyncWorkspace(RdpSyncPaths.Create(dirA), allowLibSecret: false);
            var wsB = new RdpSyncWorkspace(RdpSyncPaths.Create(dirB), allowLibSecret: false);

            ConfigureWebDav(wsA, dav, includePasswords);
            ConfigureWebDav(wsB, dav, includePasswords);

            var rdp1 = new RdpDeviceProfile { Name = "RDP-One", Host = "10.1.0.1", Port = 3389, Username = "admin1", SortOrder = 0 };
            var rdp2 = new RdpDeviceProfile { Name = "RDP-Two-LongTailPaddingCheck", Host = "10.1.0.2", Port = 3390, Username = "admin2", SortOrder = 1 };
            wsA.RdpStore.Upsert(rdp1, "RdpPass#1");
            wsA.RdpStore.Upsert(rdp2, "RdpPass#2-VeryLongSecretThatMustBeOverwrittenBySpaces");

            var sshId1 = "11111111-1111-4111-8111-111111111111";
            var sshId2 = "22222222-2222-4222-8222-222222222222";
            var ssh1 = new SshProfileWire(sshId1, "SSH-One", "ssh1.example.invalid", 22, "ubuntu", "G1", ["t1"], "", "", 0);
            var ssh2 = new SshProfileWire(sshId2, "SSH-Two-LongTail", "ssh2.example.invalid", 2222, "debian", "G2", ["t2", "long"], "", "", 1);
            var sshCoordA = wsA.CreateLocalSshCoordinator();
            sshCoordA.ReplaceLocalMetadataWithCredential([ssh1, ssh2], credentialId: sshId1, newPassword: "SshPass#1");
            sshCoordA.ReplaceLocalMetadataWithCredential([ssh1, ssh2], credentialId: sshId2,
                newPrivateKey: new SshPrivateKeyPayload(BuildDynamicOpenSshKey("two"), "KeyPass#2"), allowReplaceKey: true);

            var vnc1 = new VncProfile { Id = "33333333-1111-4111-8111-111111111111", Name = "VNC-One", Host = "10.2.0.1", Port = 5900, SortOrder = 0 };
            var vnc2 = new VncProfile { Id = "33333333-2222-4222-8222-222222222222", Name = "VNC-Two-LongTail", Host = "10.2.0.2", Port = 5901, SortOrder = 1 };
            wsA.VncStore.Edit(s => s.Upsert(vnc1, "VncPass#1").Upsert(vnc2, "VncPass#2-VeryLongTailSecret"));

            var sc1 = new ScrcpyProfile { Id = "44444444-1111-4111-8111-111111111111", Name = "Phone-One", ConnectionMode = ScrcpyConnectionMode.SshTunnel, SshHost = "sc1.example.invalid", SshUsername = "root", AdbHost = "127.0.0.1", AdbPort = 5555, SortOrder = 0 };
            var sc2 = new ScrcpyProfile { Id = "44444444-2222-4222-8222-222222222222", Name = "Phone-Two-LongTail", ConnectionMode = ScrcpyConnectionMode.SshTunnel, SshHost = "sc2.example.invalid", SshUsername = "root", AdbHost = "127.0.0.1", AdbPort = 5556, SortOrder = 1 };
            wsA.ScrcpyStore.Upsert(sc1);
            wsA.ScrcpyStore.Upsert(sc2);
            wsA.ScrcpyCredentials.SaveSshPassword(sc1.Id, "ScPass#1");
            wsA.ScrcpyCredentials.SaveSshPassword(sc2.Id, "ScPass#2-VeryLongTailSecret");

            var upload1 = await wsA.SyncOrchestrator.SyncAllAsync(SyncDirection.Upload);
            Assert.IsTrue(upload1.Success);
            Assert.AreEqual(8, upload1.TotalDevices);

            string[] expectedFiles = includePasswords
                ? ["rdpsync_devices.json", "rdpsync_ssh_devices.json", "rdpsync_vnc_devices.json", "rdpsync_scrcpy_devices.json"]
                : ["rdpsync_profiles.json", "rdpsync_ssh_profiles.json", "rdpsync_vnc_profiles.json", "rdpsync_scrcpy_profiles.json"];

            var initialLengths = new Dictionary<string, int>();
            foreach (var f in expectedFiles)
            {
                var raw = dav.GetRawBytes(f);
                Assert.IsNotNull(raw, $"Expected {f} to be uploaded.");
                initialLengths[f] = raw!.Length;
            }

            wsA.RdpStore.Delete(rdp2.Id);
            new SshDeviceCredentials(wsA.Paths.SshDir, sshCoordA.Scope, ssh2, wsA.Protector).Forget();
            sshCoordA.ReplaceLocalMetadataWithCredential([ssh1]);
            wsA.VncStore.Edit(s => s.Update([vnc1]));
            wsA.ScrcpyStore.Delete(sc2.Id);
            wsA.ScrcpyCredentials.Delete(sc2.Id);

            var upload2 = await wsA.SyncOrchestrator.SyncAllAsync(SyncDirection.Upload);
            Assert.IsTrue(upload2.Success);
            Assert.AreEqual(4, upload2.TotalDevices);

            foreach (var f in expectedFiles)
            {
                var raw = dav.GetRawBytes(f)!;
                Assert.AreEqual(initialLengths[f], raw.Length, $"{f} must be space-padded to original length.");
                Assert.AreEqual((byte)' ', raw[^1], $"{f} trailing byte must be ASCII 0x20 space.");
                var text = Encoding.UTF8.GetString(raw);
                Assert.IsFalse(text.Contains("LongTail", StringComparison.Ordinal), $"{f} leaked stale un-truncated bytes!");
            }

            var pullB = await wsB.SyncOrchestrator.SyncAllAsync(SyncDirection.Download);
            Assert.IsTrue(pullB.Success);
            Assert.AreEqual(4, pullB.TotalDevices);
            Assert.AreEqual(1, wsB.RdpStore.LoadAll().Count);
            Assert.AreEqual(1, wsB.CreateLocalSshCoordinator().ReadLocalMetadata().Count);
            Assert.AreEqual(1, wsB.VncStore.Read().Profiles.Count);
            Assert.AreEqual(1, wsB.ScrcpyStore.LoadAll().Count);

            if (includePasswords)
            {
                Assert.AreEqual("RdpPass#1", wsB.RdpStore.UnprotectRdpPassword(wsB.RdpStore.LoadAll()[0], out _));
                Assert.AreEqual("SshPass#1", wsB.CreateLocalSshCoordinator().ReadDecryptedCredential(ssh1).Password);
                Assert.AreEqual("VncPass#1", wsB.VncStore.Read().Passwords[vnc1.Id]);
                Assert.AreEqual("ScPass#1", wsB.ScrcpyCredentials.ReadSshPassword(sc1.Id));
            }
        }
        finally
        {
            if (Directory.Exists(dirA)) Directory.Delete(dirA, true);
            if (Directory.Exists(dirB)) Directory.Delete(dirB, true);
        }
    }

    [TestMethod]
    public async Task AllProtocols_StrictEofRejection_BoundedDuplicateSuffixHeal_ReadbackTamper_AndCorruptUploadRecovery()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "rdpsync-resilience-" + Guid.NewGuid().ToString("N"));
        using var dav = new LoopbackMockWebDavServer(simulateNonTruncatingPut: true);

        try
        {
            var ws = new RdpSyncWorkspace(RdpSyncPaths.Create(tempDir), allowLibSecret: false);
            ConfigureWebDav(ws, dav, includePasswords: false);

            var rdp = new RdpDeviceProfile { Name = "RDP-Guard", Host = "10.9.0.1", Port = 3389 };
            var ssh = new SshProfileWire("11111111-aaaa-4bbb-8ccc-111111111111", "SSH-Guard", "ssh.example.invalid", 22, "root", "", [], "", "", 0);
            var vnc = new VncProfile { Id = "22222222-aaaa-4bbb-8ccc-222222222222", Name = "VNC-Guard", Host = "10.9.0.2", Port = 5900 };
            var sc = new ScrcpyProfile { Id = "33333333-aaaa-4bbb-8ccc-333333333333", Name = "SC-Guard", ConnectionMode = ScrcpyConnectionMode.Tcp, AdbHost = "10.9.0.3", AdbPort = 5555 };

            ws.RdpStore.Upsert(rdp);
            ws.CreateLocalSshCoordinator().ReplaceLocalMetadataWithCredential([ssh]);
            ws.VncStore.Edit(s => s.Upsert(vnc, null));
            ws.ScrcpyStore.Upsert(sc);

            await ws.SyncOrchestrator.SyncAllAsync(SyncDirection.Upload);

            foreach (var f in new[] { "rdpsync_profiles.json", "rdpsync_ssh_profiles.json", "rdpsync_vnc_profiles.json", "rdpsync_scrcpy_profiles.json" })
            {
                var validBytes = dav.GetRawBytes(f)!;
                var suffixLen = Math.Min(12, validBytes.Length / 3);
                var duplicated = validBytes.Concat(validBytes[^suffixLen..]).ToArray();
                dav.SeedRawBytes(f, duplicated);
            }

            var rdpDavSvc = new WebDavSyncService();
            var healedRdp = await rdpDavSvc.SyncFromCloudAsync(dav.CollectionUrl, dav.Username, dav.Password, SyncFile.Profiles);
            Assert.AreEqual(1, healedRdp.Count);

            var sshDav = new SshProfileDav(dav.CollectionUrl, dav.Username, dav.Password);
            var healedSsh = await sshDav.DownloadAsync();
            Assert.IsTrue(healedSsh.NeedsRepair);
            Assert.AreEqual(1, healedSsh.Profiles.Count);

            var vncDav = new VncProfileDav(dav.CollectionUrl, dav.Username, dav.Password);
            var healedVnc = await vncDav.DownloadAsync();
            Assert.IsTrue(healedVnc.NeedsRepair);
            Assert.AreEqual(1, healedVnc.Profiles.Count);

            var scDav = new ScrcpyProfileDav(dav.CollectionUrl, dav.Username, dav.Password);
            var healedSc = await scDav.DownloadProfilesAsync();
            Assert.IsTrue(healedSc.NeedsRepair);
            Assert.AreEqual(1, healedSc.Profiles.Count);

            foreach (var f in new[] { "rdpsync_profiles.json", "rdpsync_ssh_profiles.json", "rdpsync_vnc_profiles.json", "rdpsync_scrcpy_profiles.json" })
            {
                dav.SeedUtf8(f, "{\"corrupt\":true}TRAILING_GARBAGE");
            }

            await Assert.ThrowsExceptionAsync<WebDavSyncException>(() =>
                rdpDavSvc.SyncFromCloudAsync(dav.CollectionUrl, dav.Username, dav.Password, SyncFile.Profiles));
            await Assert.ThrowsExceptionAsync<WebDavSyncException>(() => sshDav.DownloadAsync());
            await Assert.ThrowsExceptionAsync<WebDavSyncException>(() => vncDav.DownloadAsync());
            await Assert.ThrowsExceptionAsync<FormatException>(() => scDav.DownloadProfilesAsync());

            var recoverReport = await ws.SyncOrchestrator.SyncAllAsync(SyncDirection.Upload);
            Assert.IsTrue(recoverReport.Success);
            Assert.AreEqual(4, recoverReport.TotalDevices);

            dav.OnAfterPut = (_, stored) =>
            {
                if (stored.Bytes.Length > 4)
                    stored.Bytes[2] = (byte)'!';
            };
            ws.RdpStore.Upsert(new RdpDeviceProfile { Name = "TriggerPut", Host = "10.9.0.99", Port = 3389 });
            await Assert.ThrowsExceptionAsync<WebDavSyncException>(() =>
                ws.SyncOrchestrator.SyncAllAsync(SyncDirection.Upload));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }


    [TestMethod]
    public async Task AllFourProtocols_TwoWayMerge_ConvergesDivergentClientsCleanly()
    {
        var dirA = Path.Combine(Path.GetTempPath(), "rdpsync-mergeA-" + Guid.NewGuid().ToString("N"));
        var dirB = Path.Combine(Path.GetTempPath(), "rdpsync-mergeB-" + Guid.NewGuid().ToString("N"));
        using var dav = new LoopbackMockWebDavServer(simulateNonTruncatingPut: true);

        try
        {
            var wsA = new RdpSyncWorkspace(RdpSyncPaths.Create(dirA), allowLibSecret: false);
            var wsB = new RdpSyncWorkspace(RdpSyncPaths.Create(dirB), allowLibSecret: false);
            ConfigureWebDav(wsA, dav, includePasswords: true);
            ConfigureWebDav(wsB, dav, includePasswords: true);

            // Client A creates base items and uploads
            wsA.RdpStore.Upsert(new RdpDeviceProfile { Name = "RDP-A", Host = "10.30.0.1", Port = 3389, Username = "alice" }, "PwA");
            var sshA = new SshProfileWire("aaaaaaaa-1111-4111-8111-111111111111", "SSH-A", "ssha.example.invalid", 22, "alice", "", [], "", "", 0);
            wsA.CreateLocalSshCoordinator().ReplaceLocalMetadataWithCredential([sshA], credentialId: sshA.Id, newPassword: "PwA");
            var vncA = new VncProfile { Id = "bbbbbbbb-1111-4111-8111-111111111111", Name = "VNC-A", Host = "10.30.0.2", Port = 5900 };
            wsA.VncStore.Edit(s => s.Upsert(vncA, "PwA"));
            var scA = new ScrcpyProfile { Id = "cccccccc-1111-4111-8111-111111111111", Name = "Phone-A", ConnectionMode = ScrcpyConnectionMode.Tcp, AdbHost = "10.30.0.3", AdbPort = 5555 };
            wsA.ScrcpyStore.Upsert(scA);

            await wsA.SyncOrchestrator.SyncAllAsync(SyncDirection.Upload);

            // Client B pulls baseline, then adds independent items across all 4 protocols and merges
            await wsB.SyncOrchestrator.SyncAllAsync(SyncDirection.Download);

            wsB.RdpStore.Upsert(new RdpDeviceProfile { Name = "RDP-B", Host = "10.30.1.1", Port = 3389, Username = "bob" }, "PwB");
            var sshB = new SshProfileWire("aaaaaaaa-2222-4222-8222-222222222222", "SSH-B", "sshb.example.invalid", 22, "bob", "", [], "", "", 1);
            var curSshB = wsB.CreateLocalSshCoordinator().ReadLocalMetadata();
            wsB.CreateLocalSshCoordinator().ReplaceLocalMetadataWithCredential(curSshB.Append(sshB).ToArray(), expected: curSshB, credentialId: sshB.Id, newPassword: "PwB");
            var vncB = new VncProfile { Id = "bbbbbbbb-2222-4222-8222-222222222222", Name = "VNC-B", Host = "10.30.1.2", Port = 5900 };
            wsB.VncStore.Edit(s => s.Upsert(vncB, "PwB"));
            var scB = new ScrcpyProfile { Id = "cccccccc-2222-4222-8222-222222222222", Name = "Phone-B", ConnectionMode = ScrcpyConnectionMode.Tcp, AdbHost = "10.30.1.3", AdbPort = 5555 };
            wsB.ScrcpyStore.Upsert(scB);

            var mergeB = await wsB.SyncOrchestrator.SyncAllAsync(SyncDirection.Merge);
            Assert.AreEqual(8, mergeB.TotalDevices);

            // Client A merges and receives all 8 items!
            var mergeA = await wsA.SyncOrchestrator.SyncAllAsync(SyncDirection.Merge);
            Assert.AreEqual(8, mergeA.TotalDevices);
            Assert.AreEqual(2, wsA.RdpStore.LoadAll().Count);
            Assert.AreEqual(2, wsA.CreateLocalSshCoordinator().ReadLocalMetadata().Count);
            Assert.AreEqual(2, wsA.VncStore.Read().Profiles.Count);
            Assert.AreEqual(2, wsA.ScrcpyStore.LoadAll().Count);
        }
        finally
        {
            if (Directory.Exists(dirA)) Directory.Delete(dirA, true);
            if (Directory.Exists(dirB)) Directory.Delete(dirB, true);
        }
    }

    private static void ConfigureWebDav(RdpSyncWorkspace ws, LoopbackMockWebDavServer dav, bool includePasswords)
    {
        var cfg = ws.ConfigService.Current.WebDav;
        cfg.Url = dav.CollectionUrl;
        cfg.UserName = dav.Username;
        cfg.IncludePasswords = includePasswords;
        cfg.SetPlainPassword(ws.Protector, dav.Password);
        ws.ConfigService.Save();
    }
}

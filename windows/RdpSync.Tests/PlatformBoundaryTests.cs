// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.IO;
using System.Linq;
using _1RM.Model.Protocol;
using _1RM.Model.Protocol.Base;
using _1RM.Service;
using _1RM.Service.DataSource.DAO.Dapper;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json;
using RdpSync.Platform;

namespace RdpSync.Tests;

[TestClass]
public sealed class PlatformBoundaryTests
{
    [TestMethod]
    public void LastStepBeforeSqliteProtectsDecryptedBulkRowsWithoutChangingTheCaller()
    {
        var marker = Guid.NewGuid().ToString("N");
        var alternative = new Credential { Name = "second", Password = "second-" + marker };
        var row = new RDP
        {
            Address = "example.invalid", Port = "3389", UserName = "demo",
            Password = "login-" + marker, GatewayPassword = "gateway-" + marker
        };
        row.AlternateCredentials.Add(alternative);
        var record = row.ToTableServer();
        Assert.IsFalse(record.Json.Contains(marker));
        StringAssert.Contains(record.Json, "RDPSYNC-DPAPI:v1:");
        Assert.AreEqual("login-" + marker, row.Password);
        Assert.AreEqual("second-" + marker, alternative.Password);
        Assert.IsTrue(ReferenceEquals(alternative, row.AlternateCredentials.Single()));

        var copy = JsonConvert.DeserializeObject<RDP>(record.Json)!;
        copy.EncryptToDatabaseLevel();
        copy.DecryptToConnectLevel();
        Assert.AreEqual(row.Password, copy.Password);
        Assert.AreEqual(row.GatewayPassword, copy.GatewayPassword);
        Assert.AreEqual(alternative.Password, copy.AlternateCredentials.Single().Password);
    }

    [TestMethod]
    public void CredentialVaultKeepsOldSchemaWithoutWritingPasswordHashes()
    {
        var name = Guid.NewGuid().ToString("N");
        var item = new Credential { Name = "example", UserName = "tester", Password = name };
        var stored = TableCredential.FromCredential(item);
        Assert.IsFalse(stored.Json.Contains(name));
        Assert.AreEqual("", stored.Hash);
        Assert.IsFalse(stored.Json.Contains(item.GetHash()));
        stored.Hash = "old-local-format";
        var loaded = stored.ToCredential()!;
        Assert.AreEqual(item.GetHash(), loaded.GetHash());
        loaded.DecryptToConnectLevel();
        Assert.AreEqual(name, loaded.Password);
        Assert.AreNotEqual(LocalIdentity.Digest("one|two", "three"), LocalIdentity.Digest("one", "two|three"));
    }

    [TestMethod]
    public void SftpKeyPathsAreAlsoProtectedAtRest()
    {
        var path = @"C:\fixtures\示例 " + Guid.NewGuid().ToString("N") + ".key";
        var sftp = new SFTP { Address = "example.invalid", PrivateKey = path };
        var record = sftp.ToTableServer();
        Assert.IsFalse(record.Json.Contains(Path.GetFileName(path)));
        var restored = JsonConvert.DeserializeObject<SFTP>(record.Json)!;
        restored.DecryptToConnectLevel();
        Assert.AreEqual(path, restored.PrivateKey);
        Assert.AreEqual(path, sftp.PrivateKey);
    }

    [TestMethod]
    public void RunnerFieldsAreSinglePassAndCannotPutSavedPasswordsOnCommandLines()
    {
        var row = new SSH { Address = "example.invalid", UserName = "%1RM_HOSTNAME%", Port = "22" };
        var value = RunnerMacros.Replace(row, "%1RM_HOSTNAME%:%1RM_PORT% %1RM_USERNAME%");
        Assert.AreEqual("example.invalid:22 %1RM_HOSTNAME%", value);
        Assert.IsFalse(RunnerMacros.GetOtherNames(typeof(SSH)).Values.Contains("%1RM_PASSWORD%"));
        foreach (var text in new[] { "%PASSWORD%", "-pw %1rm_password%" })
            Assert.ThrowsException<InvalidOperationException>(() => RunnerMacros.Replace(row, text));
        Assert.IsFalse(ExternalLinks.Allowed("file:///C:/example.invalid"));
        Assert.IsFalse(ExternalLinks.Allowed("https://user@example.invalid/"));
        Assert.IsTrue(ExternalLinks.Allowed("https://example.invalid/help"));
    }

    [TestMethod]
    public void PermissionAndRelativePathChecksLeaveExistingFilesAlone()
    {
        var root = Directory.CreateTempSubdirectory("rdpsync-fs-");
        try
        {
            string file = Path.Combine(root.FullName, "example.txt");
            File.WriteAllText(file, "unchanged");
            Assert.IsTrue(FileAccessChecks.HasWritePermissionOnDir(root.FullName));
            Assert.IsTrue(FileAccessChecks.HasWritePermissionOnFile(file));
            Assert.AreEqual("unchanged", File.ReadAllText(file));
            Assert.AreEqual(1, root.GetFiles().Length);
            Assert.AreEqual("example.txt", file.RelativeChild(root.FullName));
            Assert.AreEqual("test/home.txt", "/test/home.txt".RelativeChild("/"));
            foreach (var invalid in new[] { "/etc/file", "/home2/file", "/home/../item", "/home/drive:other" })
                Assert.ThrowsException<InvalidDataException>(() => invalid.RelativeChild("/home"));
        }
        finally { root.Delete(true); }
    }
}

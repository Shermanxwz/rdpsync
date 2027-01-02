// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.IO;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using RdpSync.Linux.Core.Config;
using RdpSync.Linux.Core.Platform;
using RdpSync.Linux.Core.Security;

namespace RdpSync.Linux.Tests;

[TestClass]
[SupportedOSPlatform("linux")]
public sealed class PlatformAndSecurityTests
{
    [TestMethod]
    public void CliOptions_ParsesDataDirAndUiSelfTestFlags()
    {
        var opts1 = CliOptions.Parse(["--data-dir", "/tmp/rdp-a", "--ui-self-test", "/tmp/rdp-report"]);
        Assert.AreEqual("/tmp/rdp-a", opts1.DataDirOverride);
        Assert.AreEqual("/tmp/rdp-report", opts1.UiSelfTestReportDir);

        var opts2 = CliOptions.Parse(["--data-dir=/tmp/rdp-b", "--ui-self-test=/tmp/rdp-rep2"]);
        Assert.AreEqual("/tmp/rdp-b", opts2.DataDirOverride);
        Assert.AreEqual("/tmp/rdp-rep2", opts2.UiSelfTestReportDir);
    }

    [TestMethod]
    public void RdpSyncPaths_DataDirOverride_CreatesPrivateOwnerDirectories()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "rdpsync-paths-" + Guid.NewGuid().ToString("N"));
        try
        {
            var paths = RdpSyncPaths.Create(tempRoot);
            Assert.IsTrue(paths.IsOverridden);
            paths.EnsureDirectories();

            Assert.IsTrue(Directory.Exists(paths.ConfigDir));
            Assert.IsTrue(Directory.Exists(paths.DataDir));
            Assert.IsTrue(Directory.Exists(paths.StateLogDir));
            Assert.IsTrue(Directory.Exists(paths.SshDir));
            Assert.IsTrue(Directory.Exists(paths.VncDir));
            Assert.IsTrue(Directory.Exists(paths.ScrcpyDir));

            var mode = File.GetUnixFileMode(paths.DataDir);
            Assert.AreEqual(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, mode);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    [TestMethod]
    public void LinuxSecretProtector_Aes256GcmKeyFile_Enforces0600AndDetectsTamper()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "rdpsync-sec-" + Guid.NewGuid().ToString("N"));
        try
        {
            var paths = RdpSyncPaths.Create(tempRoot);
            var protector = new LinuxSecretProtector(paths, allowLibSecret: false);
            Assert.AreEqual(SecretBackendKind.UserKeyFileAes256Gcm, protector.ActiveBackend);

            var secretText = "S3cr3t!中文口令#" + Guid.NewGuid().ToString("N");
            var entropyA = Encoding.UTF8.GetBytes("scope-A");
            var entropyB = Encoding.UTF8.GetBytes("scope-B");

            var encrypted = protector.ProtectString(secretText, entropyA);
            Assert.IsTrue(encrypted.StartsWith(LinuxSecretProtector.EnvelopePrefix, StringComparison.Ordinal));
            Assert.IsFalse(encrypted.Contains(secretText, StringComparison.Ordinal));

            Assert.IsTrue(File.Exists(paths.MasterKeyFile));
            var keyMode = File.GetUnixFileMode(paths.MasterKeyFile);
            Assert.AreEqual(UnixFileMode.UserRead | UnixFileMode.UserWrite, keyMode);

            var protectorReloaded = new LinuxSecretProtector(paths, allowLibSecret: false);
            var decrypted = protectorReloaded.UnprotectString(encrypted, out var unavailable, entropyA);
            Assert.IsFalse(unavailable);
            Assert.AreEqual(secretText, decrypted);

            var wrongEntropyResult = protectorReloaded.UnprotectString(encrypted, out var wrongUnavail, entropyB);
            Assert.IsTrue(wrongUnavail);
            Assert.AreEqual(string.Empty, wrongEntropyResult);

            var tampered = encrypted[..^4] + (encrypted[^1] == 'A' ? "BBBB" : "AAAA");
            var tamperedResult = protectorReloaded.UnprotectString(tampered, out var tamperUnavail, entropyA);
            Assert.IsTrue(tamperUnavail);
            Assert.AreEqual(string.Empty, tamperedResult);

            var cipherBytes = protector.ProtectBytes(Encoding.UTF8.GetBytes("raw-key-material"), entropyA);
            cipherBytes[^1] ^= 0xFF;
            Assert.ThrowsException<AuthenticationTagMismatchException>(() => protector.UnprotectBytes(cipherBytes, entropyA));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    [TestMethod]
    public void LinuxSecretProtector_GracefulFallbackWhenKeyringUnavailable()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "rdpsync-libsec-" + Guid.NewGuid().ToString("N"));
        try
        {
            var paths = RdpSyncPaths.Create(tempRoot);
            var hasDbus = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS"));
            var protector = new LinuxSecretProtector(paths, allowLibSecret: hasDbus);
            var cipher = protector.ProtectString("fallback-secret-123");
            var plain = protector.UnprotectString(cipher, out var unavail);
            Assert.IsFalse(unavail);
            Assert.AreEqual("fallback-secret-123", plain);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    [TestMethod]
    public void LinuxAutostartService_CreatesAndDisablesDesktopEntry()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "rdpsync-auto-" + Guid.NewGuid().ToString("N"));
        try
        {
            var paths = RdpSyncPaths.Create(tempRoot);
            var service = new LinuxAutostartService(paths);
            Assert.IsFalse(service.IsEnabled());

            service.SetEnabled(true, "/usr/local/bin/rdpsync-linux");
            Assert.IsTrue(service.IsEnabled());
            Assert.IsTrue(File.Exists(service.DesktopFilePath));
            var content = File.ReadAllText(service.DesktopFilePath, Encoding.UTF8);
            StringAssert.Contains(content, "[Desktop Entry]");
            StringAssert.Contains(content, "Exec=\"/usr/local/bin/rdpsync-linux\"");
            StringAssert.Contains(content, "X-GNOME-Autostart-enabled=true");

            service.SetEnabled(false);
            Assert.IsFalse(service.IsEnabled());

            var cfgSvc = new ConfigurationService(paths);
            cfgSvc.Current.ThemeName = "Light";
            cfgSvc.Current.Language = "zh-TW";
            cfgSvc.Current.CloseButtonBehavior = 1;
            cfgSvc.Save();

            var reloaded = new ConfigurationService(paths);
            Assert.AreEqual("Light", reloaded.Current.ThemeName);
            Assert.AreEqual("zh-TW", reloaded.Current.Language);
            Assert.AreEqual(1, reloaded.Current.CloseButtonBehavior);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }
}

using System;
using System.Linq;
using _1RM.Service.Sync;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace RdpSync.Tests
{
    [TestClass]
    public class DpapiAndSecurityAuditTests
    {
        [TestMethod]
        public void ProfileSecretIsCurrentUserProtectedAndNeverFallsBackToBrokenCiphertext()
        {
            const string plain = "unique-passphrase-中文";
            var wrapped = _1RM.Utils.UnSafeStringEncipher.EncryptOnce(plain);
            Assert.IsTrue(wrapped.StartsWith("RDPSYNC-DPAPI:v1:", StringComparison.Ordinal));
            Assert.IsFalse(wrapped.Contains(plain, StringComparison.Ordinal));
            Assert.AreEqual(wrapped, _1RM.Utils.UnSafeStringEncipher.EncryptOnce(wrapped));
            Assert.AreEqual(plain, _1RM.Utils.UnSafeStringEncipher.SimpleDecrypt(wrapped));
            Assert.IsNull(_1RM.Utils.UnSafeStringEncipher.SimpleDecrypt(plain));
            Assert.AreEqual(plain, _1RM.Utils.UnSafeStringEncipher.DecryptOrReturnOriginalString(plain));
            Assert.AreEqual("", _1RM.Utils.UnSafeStringEncipher.DecryptOrReturnOriginalString("RDPSYNC-DPAPI:v1:invalid!"));
        }

        [TestMethod]
        public void LocalCommandRespectsPredicateAndPassesParameter()
        {
            object? calledWith = null;
            var cmd = new RdpSync.Platform.LocalRelayCommand(p => calledWith = p, p => p is string);
            Assert.IsFalse(cmd.CanExecute());
            cmd.Execute(3);
            Assert.IsNull(calledWith);
            Assert.IsTrue(cmd.CanExecute("connect"));
            cmd.Execute("connect");
            Assert.AreEqual("connect", calledWith);
        }

        [TestMethod]
        public void DpapiProtector_RoundTripsAndRejectsTamperedOrPlaintextValues()
        {
            const string secret = "WebDav#SuperSecret!2026_中文";
            var encrypted = DpapiSecretProtector.Protect(secret);

            Assert.IsTrue(encrypted.StartsWith("DPAPI:v1:", StringComparison.Ordinal));
            Assert.IsFalse(encrypted.Contains("SuperSecret", StringComparison.Ordinal));

            var restored = DpapiSecretProtector.Unprotect(encrypted, out bool unavailable);
            Assert.IsFalse(unavailable);
            Assert.AreEqual(secret, restored);

            // Unprefixed plaintext must be rejected and flagged unavailable
            var plainAttempt = DpapiSecretProtector.Unprotect("raw-plaintext", out bool plainUnavailable);
            Assert.IsTrue(plainUnavailable);
            Assert.AreEqual(string.Empty, plainAttempt);

            // Corrupted ciphertext must fail closed without throwing raw cryptographic data
            var corruptedAttempt = DpapiSecretProtector.Unprotect("DPAPI:v1:AAAA_INVALID_BASE64!", out bool corruptUnavailable);
            Assert.IsTrue(corruptUnavailable);
            Assert.AreEqual(string.Empty, corruptedAttempt);
        }

        [TestMethod]
        public void CompiledAssembly_HasZeroMysqlPostgresTelemetryOrRatingNagDependencies()
        {
            var uiAssembly = typeof(_1RM.App).Assembly;
            Assert.AreEqual("RdpSync", uiAssembly.GetName().Name);

            var referencedNames = uiAssembly.GetReferencedAssemblies()
                .Select(a => a.Name ?? string.Empty)
                .ToList();

            foreach (var forbiddenPkg in new[] { "MySql", "Npgsql", "AppCenter", "Sentry", "VncSharpCore", "1Remote.Security" })
            {
                Assert.IsFalse(
                    referencedNames.Any(n => n.Contains(forbiddenPkg, StringComparison.OrdinalIgnoreCase)),
                    $"Forbidden dependency '{forbiddenPkg}' must not be referenced by RdpSync.");
            }

            var typeNames = uiAssembly.GetTypes().Select(t => t.FullName ?? t.Name).ToList();
            foreach (var forbiddenType in new[] { "MysqlSource", "PgsqlSource", "MysqlSetting", "PgsqlSetting", "RequestRating", "MsAppCenter", "SentryIo" })
            {
                Assert.IsFalse(
                    typeNames.Any(t => t.Contains(forbiddenType, StringComparison.OrdinalIgnoreCase)),
                    $"Forbidden legacy type matching '{forbiddenType}' must be completely removed.");
            }
        }
    }
}

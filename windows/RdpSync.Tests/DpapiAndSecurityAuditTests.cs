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

            foreach (var forbiddenPkg in new[] { "MySql", "Npgsql", "AppCenter", "Sentry" })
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

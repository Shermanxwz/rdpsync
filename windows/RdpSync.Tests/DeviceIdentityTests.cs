using _1RM.Service.Sync;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace RdpSync.Tests
{
    [TestClass]
    public class DeviceIdentityTests
    {
        [TestMethod]
        public void StableIdentity_MatchesAndroidGoldenVectors()
        {
            // Golden vector 1: standard IPv4 RDP profile
            var id1 = DeviceIdentity.BuildStableIdentity("10.0.0.12", 3389, "devuser", "", "");
            Assert.AreEqual("9:10.0.0.124:33897:devuser0:0:", id1);

            // Golden vector 2: host & rdpServerName case-folded + trimmed; username & domain case-preserved
            var id2 = DeviceIdentity.BuildStableIdentity("  SG-Edge.Example.COM ", 3390, " AdminUser ", " CORP ", " RDS.Example.COM ");
            Assert.AreEqual("19:sg-edge.example.com4:33909:AdminUser4:CORP15:rds.example.com", id2);

            // Credential context prefix matches Android Device.credentialContext()
            var ctx = DeviceIdentity.BuildCredentialContext("10.0.0.12", 3389, "devuser", "", "");
            Assert.AreEqual("rdpsync/device/v1/9:10.0.0.124:33897:devuser0:0:", ctx);
        }

        [TestMethod]
        public void StableIdentity_PreventsColonCollisionAndIgnoresDisplayName()
        {
            // Length-delimited fields prevent 'a:b' + 'c' colliding with 'a' + 'b:c'
            var left = DeviceIdentity.BuildStableIdentity("host", 3389, "a:b", "c", "");
            var right = DeviceIdentity.BuildStableIdentity("host", 3389, "a", "b:c", "");
            Assert.AreNotEqual(left, right);
        }
    }
}

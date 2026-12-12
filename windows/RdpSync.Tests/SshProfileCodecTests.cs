using System;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using _1RM.Service.Sync;
using _1RM.Service.Ssh;

namespace RdpSync.Tests;

[TestClass]
public class SshProfileCodecTests
{
    private const string Fixture = """{"schema":1,"format":"rdpsync-ssh-profiles","profiles":[{"id":"300824fd-5358-4b29-9bb7-82d0ffc875de","name":"双端测试","host":"ssh.example.invalid","port":2222,"username":"CaseSensitive","group":"Lab","tags":["manual"],"icon":"terminal","color":"teal","sortOrder":3}]}""";

    [TestMethod]
    public void PortableFixtureRoundTrips()
    {
        var first = SshProfileCodec.Decode(Fixture).Single();
        Assert.AreEqual(2222, first.Port);
        Assert.AreEqual("CaseSensitive", first.Username);
        var encoded = SshProfileCodec.Encode(new[] { first });
        Assert.AreEqual(encoded, SshProfileCodec.Encode(SshProfileCodec.Decode(encoded)));
    }

    [TestMethod]
    public void RejectsSecretsAndDoesNotTreatLegacyRdpAsSsh()
    {
        var error = Assert.ThrowsException<FormatException>(() =>
            SshProfileCodec.Decode(Fixture.Replace("\"icon\"", "\"password\":\"synthetic-do-not-echo\",\"icon\"")));
        Assert.IsFalse(error.ToString().Contains("synthetic-do-not-echo", StringComparison.Ordinal));
        Assert.ThrowsException<FormatException>(() => SshProfileCodec.Decode("""{"schema":1,"devices":[]}"""));
    }

    [TestMethod]
    public void HostFingerprintRequiresTheExactCanonicalDigest()
    {
        byte[] host = { 1, 2, 3 };
        Assert.AreEqual("SHA256:A5BYxvLAy0ksUzsKTRTvd8wPeKvMztUofYShogEc+4E", SshHostFingerprint.Calculate(host));
        Assert.IsTrue(SshHostFingerprint.Matches(SshHostFingerprint.Calculate(host), host));
        Assert.IsFalse(SshHostFingerprint.Matches(SshHostFingerprint.Calculate(host) + "=", host));
        Assert.IsFalse(SshHostFingerprint.Matches(SshHostFingerprint.Calculate(host), new byte[] { 1, 2 }));
        Assert.IsFalse(SshHostFingerprint.Matches(null, host));
    }
}

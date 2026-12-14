// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Threading.Tasks;
using _1RM.Service.Scrcpy;
using _1RM.Service.Scrcpy.Adb;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace RdpSync.Tests;

[TestClass]
public sealed class ScrcpySshTunnelTests
{
    [TestMethod]
    public async Task SshTunneledAdbTransport_RejectsMissingOrInvalidHostFingerprintBeforeConnecting()
    {
        await Assert.ThrowsExceptionAsync<ArgumentException>(() =>
            SshTunneledAdbTransport.ConnectAsync(
                sshHost: "127.0.0.1",
                sshPort: 22,
                sshUsername: "root",
                password: "pw",
                privateKeyBytes: null,
                passphrase: null,
                expectedHostFingerprint: "not-a-valid-sha256-pin",
                remoteAdbHost: "127.0.0.1",
                remoteAdbPort: 5555));
    }

    [TestMethod]
    public void SshTunnelProfile_ValidationRequiresEndpointOrLinkedSshId()
    {
        var validLinked = new ScrcpyProfile
        {
            Id = "44444444-4444-4444-4444-444444444444",
            Name = "Redroid via SSH",
            ConnectionMode = ScrcpyConnectionMode.SshTunnel,
            LinkedSshProfileId = "55555555-5555-5555-5555-555555555555",
            RemoteAdbHost = "127.0.0.1",
            RemoteAdbPort = 5555,
        };
        Assert.AreEqual(validLinked.Id, validLinked.Validate());
        Assert.IsTrue(validLinked.EndpointSummary().Contains("127.0.0.1:5555", StringComparison.Ordinal));

        var missingHost = new ScrcpyProfile
        {
            Id = "44444444-4444-4444-4444-444444444444",
            Name = "Invalid Tunnel",
            ConnectionMode = ScrcpyConnectionMode.SshTunnel,
            SshHost = "",
            SshUsername = "",
            RemoteAdbHost = "127.0.0.1",
            RemoteAdbPort = 5555,
        };
        Assert.ThrowsException<FormatException>(() => missingHost.Validate());
    }
}

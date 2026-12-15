// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using _1RM.Service.Scrcpy.Adb;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace RdpSync.Tests;

[TestClass]
public sealed class ScrcpyAdbProtocolTests
{
    [TestMethod]
    public void AdbKeyPair_Encodes524ByteAospStructAndSigns20ByteToken()
    {
        using var kp = AdbKeyPair.Generate("sherman@rdpsync");
        var payload = kp.AdbPublicKeyPayload();
        var text = Encoding.UTF8.GetString(payload);
        Assert.IsTrue(text.EndsWith(" sherman@rdpsync\0", StringComparison.Ordinal));

        var b64 = text[..text.IndexOf(' ')];
        var raw = Convert.FromBase64String(b64);
        Assert.AreEqual(AdbKeyPair.AospRsaKeyBytes, raw.Length);
        Assert.AreEqual(64u, BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(0, 4)));

        var token = new byte[20];
        for (var i = 0; i < 20; i++) token[i] = (byte)(i + 1);
        var sig = kp.SignAuthToken(token);
        Assert.AreEqual(256, sig.Length);
        Assert.IsTrue(kp.VerifyAuthTokenSignature(token, sig));
    }

    [TestMethod]
    public void AdbKeyStore_DpapiRoundTripPersistsIdenticalKey()
    {
        var dir = Path.Combine(Path.GetTempPath(), "rdpsync-adb-key-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new AdbKeyStore(dir);
            byte[] firstPub;
            using (var kp1 = store.GetOrCreate())
                firstPub = kp1.AdbPublicKeyPayload();

            using (var kp2 = store.GetOrCreate())
                CollectionAssert.AreEqual(firstPub, kp2.AdbPublicKeyPayload());
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [TestMethod]
    public void AdbClient_HandshakeAndExecShellOverMockTransport()
    {
        using var kp = AdbKeyPair.Generate();
        using var transport = new MockAdbServerTransport();
        using var client = new AdbClient(transport, kp);

        var banner = client.Connect();
        Assert.AreEqual("device::ro.product.model=Pixel9", banner);

        Assert.ThrowsException<TimeoutException>(() => client.ExecShell("stall-for-timeout-test", 350));
        var output = client.ExecShell("echo hello");
        Assert.AreEqual("hello\n", output);
    }

    [TestMethod]
    public void AdbHostBridgeClient_ParsesDevicesAndFormatsSmartSocket()
    {
        const string sample = """
            List of devices attached
            R5CT123456A            device product:dm3q model:SM_S918B device:dm3q transport_id:2
            emulator-5554          offline transport_id:3
            """;
        var devices = AdbHostBridgeClient.ParseDevicesOutput(sample);
        Assert.AreEqual(2, devices.Count);
        Assert.AreEqual("R5CT123456A", devices[0].Serial);
        Assert.AreEqual("device", devices[0].State);
        Assert.AreEqual("SM_S918B", devices[0].Model);
        Assert.AreEqual("2", devices[0].TransportId);

        var framed = AdbHostBridgeClient.FormatSmartSocketRequest("host:transport:R5CT123456A");
        Assert.AreEqual("001Ahost:transport:R5CT123456A", Encoding.UTF8.GetString(framed));
    }

    private sealed class MockAdbServerTransport : IAdbTransport
    {
        private readonly BlockingCollection<AdbMessage> _serverToClient = new();
        private bool _authed;

        public AdbMessage ReadMessage() => _serverToClient.Take();

        public void WriteMessage(AdbMessage message)
        {
            switch (message.Command)
            {
                case AdbProtocol.A_CNXN:
                    var token = new byte[20];
                    _serverToClient.Add(new AdbMessage(AdbProtocol.A_AUTH, AdbProtocol.AuthToken, 0, token));
                    break;
                case AdbProtocol.A_AUTH when message.Arg0 == AdbProtocol.AuthSignature && !_authed:
                    _authed = true;
                    _serverToClient.Add(new AdbMessage(
                        AdbProtocol.A_CNXN,
                        AdbProtocol.A_VERSION,
                        256 * 1024,
                        Encoding.UTF8.GetBytes("device::ro.product.model=Pixel9\0")));
                    break;
                case AdbProtocol.A_OPEN:
                    var localId = message.Arg0;
                    const int remoteId = 42;
                    _serverToClient.Add(new AdbMessage(AdbProtocol.A_OKAY, remoteId, localId));
                if (Encoding.UTF8.GetString(message.Data).Contains("stall-for-timeout-test")) break;
                    _serverToClient.Add(new AdbMessage(AdbProtocol.A_WRTE, remoteId, localId, Encoding.UTF8.GetBytes("hello\n")));
                    _serverToClient.Add(new AdbMessage(AdbProtocol.A_CLSE, remoteId, localId));
                    break;
            }
        }

        public void Dispose() => _serverToClient.CompleteAdding();
    }
}

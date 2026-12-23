// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using _1RM.Model.Protocol;
using _1RM.View;
using _1RM.View.Host.ProtocolHosts;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace RdpSync.Tests;

[TestClass]
public sealed class Wave2BPolishTests
{
    [TestMethod]
    public void FormatSyncErrorMessage_TranslatesRawEnglishSshWebDavErrorToChinese()
    {
        var ex = new InvalidOperationException("Persistent SSH profile sync requires an HTTPS WebDAV configuration and a valid account.");
        var formatted = MainWindowViewModel.FormatSyncErrorMessage(ex);
        Assert.IsTrue(formatted.Contains("HTTPS WebDAV", StringComparison.Ordinal), formatted);
        Assert.IsFalse(formatted.Contains("Persistent SSH profile sync", StringComparison.Ordinal), formatted);
    }

    [TestMethod]
    public void LegacyVnc_UsesStableNativeHostIdentityBoundToEndpoint()
    {
        var vnc = new VNC { Id = Guid.NewGuid().ToString("D"), DisplayName = "VNC", Address = "localhost" };
        var profile = _1RM.View.Vnc.VncSessionLauncher.FromLegacy(vnc);
        profile.Validate();
        Assert.AreEqual(5900, profile.Port);
        Assert.AreEqual(profile.Id, _1RM.View.Vnc.VncSessionLauncher.FromLegacy(vnc).Id);
        vnc.Port = "5901";
        Assert.AreNotEqual(profile.Id, _1RM.View.Vnc.VncSessionLauncher.FromLegacy(vnc).Id);
        Assert.IsTrue(typeof(HostBase).IsAssignableFrom(typeof(VncTabHost)));
    }

    [TestMethod]
    public async Task TelnetIacFilter_NegotiatesAndPreservesCleanPayload()
    {
        // IAC DO 1 (echo) + "login: " + IAC WILL 3 (suppress go ahead) + IAC SB 24 1 IAC SE + "ok"
        var raw = new byte[] { 255, 253, 1, (byte)'l', (byte)'o', (byte)'g', (byte)'i', (byte)'n', (byte)':', (byte)' ', 255, 251, 3, 255, 250, 24, 1, 255, 240, (byte)'o', (byte)'k' };
        var output = new List<byte>();
        using var reply = new MemoryStream();
        await StreamTerminalTabHost.FilterTelnetIacAsync(raw, raw.Length, output, reply, CancellationToken.None);
        Assert.AreEqual("login: ok", Encoding.ASCII.GetString(output.ToArray()));
        CollectionAssert.AreEqual(new byte[] { 255, 252, 1, 255, 254, 3 }, reply.ToArray());
    }
}

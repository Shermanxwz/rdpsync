// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Windows;
using _1RM.Model.Protocol;
using _1RM.Service.Locality;
using _1RM.Service.Scrcpy;
using _1RM.View.Host.ProtocolHosts;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace RdpSync.Tests;

[TestClass]
public sealed class SessionWindowSizesTests
{
    [TestMethod]
    public void AdaptiveDesktopAndPhoneSizesArePerDeviceAndProtocol()
    {
        var state = new Dictionary<string, SessionSize>();
        var work = new Size(1920, 1080);
        var id = Guid.NewGuid().ToString();
        var first = new RDP { Id = id, RdpWindowResizeMode = ERdpWindowResizeMode.AutoResize };
        var second = new RDP { Id = Guid.NewGuid().ToString(), RdpWindowResizeMode = ERdpWindowResizeMode.AutoResize };
        var phone = new ScrcpyProtocolAdapter(new ScrcpyProfile { Id = id, Name = "Phone" });
        var desktopKey = SessionWindowSizes.Key(first);
        var secondKey = SessionWindowSizes.Key(second);
        var phoneKey = SessionWindowSizes.Key(phone);
        Assert.AreNotEqual(desktopKey, phoneKey);
        Assert.IsTrue(SessionWindowSizes.Remember(state, desktopKey, new Size(1200, 780)));
        Assert.IsTrue(SessionWindowSizes.Remember(state, phoneKey, new Size(422, 940)));
        Assert.AreEqual(new Size(800, 600), SessionWindowSizes.Resolve(state, secondKey, work, false));
        first.GenerateSessionId();
        Assert.AreEqual(new Size(1200, 780), SessionWindowSizes.Resolve(state, SessionWindowSizes.Key(first), work, false));
        Assert.AreEqual(new Size(422, 620), SessionWindowSizes.Resolve(state, phoneKey, new Size(900, 620), true));
        Assert.AreEqual(new Size(422, 940), SessionWindowSizes.Resolve(state, phoneKey, work, true));
    }

    [TestMethod]
    public void StandaloneViewsDoNotOverwriteTheTerminalOrDesktop()
    {
        var state = new Dictionary<string, SessionSize>();
        var key = SessionWindowSizes.Key("SSH", "device-1");
        var work = new Size(1920, 1080);
        var original = new Size(880, 600);
        Assert.IsTrue(SessionWindowSizes.Remember(state, key, new Size(514, 258)));
        Assert.AreEqual(new Size(514, 258), SessionWindowSizes.Resolve(state, key, work, original));
        Assert.AreEqual(original, SessionWindowSizes.Resolve(state, SessionWindowSizes.Key("SFTP", "device-1"), work, original));
    }

    [TestMethod]
    public void PreMaximizeSizeRecordsStillRestoreNormally()
    {
        const string json = "{\"Width\":538,\"Height\":626,\"SavedAt\":1}";
        var old = Newtonsoft.Json.JsonConvert.DeserializeObject<SessionSize>(json)!;
        Assert.AreEqual(new SessionSize(538, 626, 1, false), old);
    }

    [TestMethod]
    public void MaximizingKeepsNormalBoundsAndDoesNotLeakToOtherSessions()
    {
        var states = new Dictionary<string, SessionSize>();
        var key = SessionWindowSizes.Key("SCRCPY", "one")!;
        var other = SessionWindowSizes.Key("SSH", "one")!;
        var normal = new Size(418, 710);
        var screen = new Size(1920, 1080);
        Assert.IsTrue(SessionWindowSizes.RememberState(states, key, normal, true));
        Assert.IsTrue(SessionWindowSizes.IsMaximized(states, key));
        Assert.IsFalse(SessionWindowSizes.IsMaximized(states, other));
        Assert.IsFalse(SessionWindowSizes.RememberState(states, key, screen, true));
        Assert.AreEqual(normal, SessionWindowSizes.Resolve(states, key, screen, true));
        Assert.IsTrue(SessionWindowSizes.RememberState(states, key, screen, false));
        Assert.IsFalse(SessionWindowSizes.IsMaximized(states, key));
        Assert.AreEqual(normal, SessionWindowSizes.Resolve(states, key, screen, true));
        Assert.IsFalse(SessionWindowSizes.RememberState(states, other, new Size(1, 1), true));
        Assert.IsFalse(SessionWindowSizes.IsMaximized(states, other));
    }

    [TestMethod]
    public void IgnoreFixedTemporaryAndInvalidDimensions()
    {
        Assert.IsNull(SessionWindowSizes.Key(new RDP { Id = "TMP_SESSION_1" }));
        Assert.IsNull(SessionWindowSizes.Key(new RDP { Id = "one", RdpWindowResizeMode = ERdpWindowResizeMode.Fixed }));
        var states = new Dictionary<string, SessionSize>();
        Assert.IsFalse(SessionWindowSizes.Remember(states, "a", new Size(double.NaN, 999)));
        Assert.IsFalse(SessionWindowSizes.Remember(states, "a", new Size(1, 1)));
        Assert.IsFalse(SessionWindowSizes.Remember(states, null, new Size(520, 600)));
        Assert.AreEqual(0, states.Count);
    }
}

// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.Generic;
using _1RM.Service.Scrcpy.Media;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace RdpSync.Tests;

[TestClass]
public sealed class ScrcpyHardwareKeyboardTests
{
    [TestMethod]
    public void ExplicitHardwareModeIsLazyAndReleasesModifiers()
    {
        var packets = new List<byte[]>();
        var keyboard = new ScrcpyHardwareKeyboard(data => { packets.Add(data); return true; });
        Assert.IsFalse(keyboard.Send(0, 4, 0)); // Android Back is not a keyboard key.
        Assert.AreEqual(0, packets.Count);
        Assert.IsTrue(keyboard.Send(0, 21, 4096));
        Assert.IsTrue(keyboard.Send(0, 21, 4096));
        Assert.IsTrue(keyboard.Send(1, 21, 4096));
        Assert.AreEqual(3, packets.Count);
        Assert.AreEqual((byte)12, packets[0][0]);
        CollectionAssert.AreEqual(new byte[] { 13, 0, 1, 0, 8, 1, 0, 0x50, 0, 0, 0, 0, 0 }, packets[1]);
        CollectionAssert.AreEqual(new byte[] { 13, 0, 1, 0, 8, 0, 0, 0, 0, 0, 0, 0, 0 }, packets[2]);
    }
}

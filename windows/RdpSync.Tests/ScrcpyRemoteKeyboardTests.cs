// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using _1RM.Service.Scrcpy.Media;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace RdpSync.Tests;

[TestClass]
public sealed class ScrcpyRemoteKeyboardTests
{
    private static ScrcpyImeLease Lease(MemoryStream output, string replies = "RD")
    {
        var input = new MemoryStream(Encoding.ASCII.GetBytes(replies));
        return new ScrcpyImeLease(input, input, output, () => Assert.Fail());
    }

    [TestMethod]
    public async Task SoftwareControlReleasesBeforeExplicitRequestAndRestoresOnExit()
    {
        var events = new List<string>();
        var outputs = new List<MemoryStream>();
        var keyboard = new ScrcpyRemoteKeyboard(command =>
        {
            StringAssert.Contains(command, "key=show_ime_with_hard_keyboard");
            Assert.AreEqual("stop\n", Encoding.ASCII.GetString(outputs[0].ToArray()));
            events.Add("show");
            return Task.FromResult("OK");
        }, () => Assert.Fail("Unexpected keyboard failure"), hardware =>
        {
            Assert.IsFalse(hardware);
            events.Add("lease");
            var wire = new MemoryStream();
            outputs.Add(wire);
            return Task.FromResult(Lease(wire));
        });
        await keyboard.Update(false, null);
        await keyboard.Update(true, null);
        await keyboard.Update(true, null);
        await keyboard.Update(false, null, reveal: true);
        await keyboard.Update(false, null);
        await keyboard.Update(true, null);
        await keyboard.Retire();
        CollectionAssert.AreEqual(new[] { "lease", "show", "lease" }, events);
        Assert.AreEqual("stop\n", Encoding.ASCII.GetString(outputs[1].ToArray()));
        StringAssert.Contains(ScrcpyImeLease.Script("lease"), "trap restore EXIT");
    }

    [TestMethod]
    public async Task ReattachAndVerifyReplacementStreamWithoutRepeatedSettingChanges()
    {
        var wire = new MemoryStream();
        var packets = new List<int>();
        var acquisitions = 0;
        var keyboard = new ScrcpyRemoteKeyboard(_ => throw new InvalidOperationException(),
            () => Assert.Fail("Unexpected keyboard failure"), hardware =>
            {
                Assert.IsTrue(hardware);
                acquisitions++;
                return Task.FromResult(Lease(wire, "RRD"));
            });
        Func<byte[], bool> first = b => { packets.Add(b[0]); return true; };
        Func<byte[], bool> second = b => { packets.Add(b[0]); return true; };
        await keyboard.Update(true, first);
        await keyboard.Update(true, first);
        await keyboard.Update(true, second);
        await keyboard.Update(false, second);
        await keyboard.Retire();
        await keyboard.Update(true, second);
        CollectionAssert.AreEqual(new[] { 12, 12, 14 }, packets);
        Assert.AreEqual(1, acquisitions);
        Assert.AreEqual("verify\nstop\n", Encoding.ASCII.GetString(wire.ToArray()));
    }

    [TestMethod]
    public async Task ShutdownDuringDelayedAttachStillReleasesTheDevice()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var read = new TaskCompletionSource<ScrcpyImeLease>(TaskCreationOptions.RunContinuationsAsynchronously);
        var wire = new MemoryStream();
        var keyboard = new ScrcpyRemoteKeyboard(_ => throw new InvalidOperationException(),
            () => Assert.Fail(), _ =>
            {
                started.TrySetResult();
                return read.Task;
            });
        var opening = keyboard.Update(true, _ => true);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(keyboard.Transitioning);
        var closed = keyboard.Retire();
        read.SetResult(Lease(wire));
        await Task.WhenAll(opening, closed);
        Assert.AreEqual("stop\n", Encoding.ASCII.GetString(wire.ToArray()));
        Assert.IsFalse(keyboard.Transitioning);
    }

    [TestMethod]
    public async Task RejectedKeyboardUsesFallbackAndLostAcknowledgementIsReported()
    {
        var notices = 0;
        var wire = new MemoryStream();
        var keyboard = new ScrcpyRemoteKeyboard(_ => throw new InvalidOperationException(), () => notices++, hardware =>
        {
            Assert.IsFalse(hardware);
            return Task.FromResult(Lease(wire, notices == 0 ? "D" : "RD"));
        });
        await keyboard.Update(true, _ => false);
        Assert.AreEqual(1, notices);
        await keyboard.Update(true, null);
        await keyboard.Retire();
        Assert.AreEqual(1, notices);
        Assert.AreEqual("stop\n", Encoding.ASCII.GetString(wire.ToArray()));
    }
}

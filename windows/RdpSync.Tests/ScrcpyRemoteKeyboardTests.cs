// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using _1RM.Service.Scrcpy.Media;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace RdpSync.Tests;

[TestClass]
public sealed class ScrcpyRemoteKeyboardTests
{
    private const string Key = "secure show_ime_with_hard_keyboard";

    [TestMethod]
    public async Task SoftwareControlReleasesBeforeExplicitRequestAndRestoresOnExit()
    {
        var events = new List<string>();
        var outputs = new List<MemoryStream>();
        var keyboard = new ScrcpyRemoteKeyboard(command =>
        {
            StringAssert.Contains(command, "key=show_ime_with_hard_keyboard");
            Assert.AreEqual("stop\n", System.Text.Encoding.ASCII.GetString(outputs[0].ToArray()));
            events.Add("show");
            return Task.FromResult("OK");
        }, () => Assert.Fail("Unexpected keyboard failure"), () =>
        {
            events.Add("lease");
            var wire = new MemoryStream();
            outputs.Add(wire);
            var input = new MemoryStream("RD"u8.ToArray());
            return Task.FromResult<IDisposable>(new ScrcpyImeLease(input, input, wire, () => Assert.Fail()));
        });
        await keyboard.Update(false, null);
        await keyboard.Update(true, null);
        await keyboard.Update(true, null);
        await keyboard.Update(false, null, reveal: true);
        await keyboard.Update(false, null);
        await keyboard.Update(true, null);
        await keyboard.Retire();
        CollectionAssert.AreEqual(new[] { "lease", "show", "lease" }, events);
        Assert.AreEqual("stop\n", System.Text.Encoding.ASCII.GetString(outputs[1].ToArray()));
        StringAssert.Contains(ScrcpyImeLease.Script("lease"), "trap restore EXIT");
    }

    [TestMethod]
    public async Task ReattachOnNewStreamOnlyAndRestoreExactlyOnce()
    {
        foreach (var original in new[] { "1", "0", "null" })
        {
            var calls = new List<string>();
            var packets = new List<int>();
            var keyboard = new ScrcpyRemoteKeyboard(command =>
            {
                calls.Add(command);
                return Task.FromResult(command.StartsWith("settings get ", StringComparison.Ordinal) ? original : "");
            }, () => Assert.Fail("unexpected setting failure"));
            Func<byte[], bool> first = b => { packets.Add(b[0]); return true; };
            Func<byte[], bool> second = b => { packets.Add(b[0]); return true; };
            await keyboard.Update(true, first);
            await keyboard.Update(true, first);
            await keyboard.Update(true, second);
            await keyboard.Update(false, second);
            await keyboard.Retire();
            await keyboard.Update(true, second);
            CollectionAssert.AreEqual(new[] { 12, 12, 14 }, packets);
            var expected = new List<string> { $"settings get {Key}" };
            if (original != "0")
            {
                expected.Add($"settings put {Key} 0");
                expected.Add(original == "1" ? $"settings put {Key} 1" : $"settings delete {Key}");
            }
            CollectionAssert.AreEqual(expected, calls);
        }
    }

    [TestMethod]
    public async Task DisconnectWhileWaitingForSettingNeverWritesLate()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var read = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = new List<string>();
        var keyboard = new ScrcpyRemoteKeyboard(cmd =>
        {
            calls.Add(cmd);
            started.TrySetResult();
            return read.Task;
        }, () => Assert.Fail());
        var opening = keyboard.Update(true, _ => true);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var closed = keyboard.Retire();
        read.SetResult("1");
        await Task.WhenAll(opening, closed);
        Assert.AreEqual($"settings get {Key}", calls.Single());
    }

    [TestMethod]
    public async Task TimeoutsKeepUndoAndInvalidSettingsAreNotOverwritten()
    {
        foreach (var value in new[] { "1", "not allowed" })
        {
            var calls = new List<string>();
            var notices = 0;
            var keyboard = new ScrcpyRemoteKeyboard(cmd =>
            {
                calls.Add(cmd);
                if (cmd == $"settings put {Key} 0") throw new IOException();
                return Task.FromResult(cmd == $"settings get {Key}" ? value : "");
            }, () => notices++);
            await keyboard.Update(true, _ => true);
            await keyboard.Retire();
            Assert.AreEqual(1, notices);
            Assert.AreEqual(value == "1" ? 3 : 1, calls.Count);
            if (value == "1") Assert.AreEqual($"settings put {Key} 1", calls.Last());
        }
    }
}

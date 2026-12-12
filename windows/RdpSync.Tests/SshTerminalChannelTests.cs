// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using _1RM.Service.Ssh;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace RdpSync.Tests;

[TestClass]
public sealed class SshTerminalChannelTests
{
    [TestMethod]
    public async Task OutputPreservesSplitUtf8AndEscapeBytesAndHonorsBackpressure()
    {
        using var stream = new SplitReader(new byte[] { 0x1b, 0x5b, 0x31, 0xe4, 0xbd, 0xa0 });
        using var channel = new SshTerminalChannel(stream, null, (_, _) => { });
        var frames = new List<ReadOnlyMemory<byte>>();
        var first = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pump = channel.ReadOutputAsync(async (frame, _) =>
        {
            frames.Add(frame);
            if (frames.Count != 1) return;
            first.SetResult(true);
            await release.Task;
        }, CancellationToken.None);
        await first.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.AreEqual(1, stream.ReadCalls);
        release.SetResult(true);
        await pump.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.AreEqual(3, frames.Count);
        CollectionAssert.AreEqual(new byte[] { 0x1b, 0x5b }, frames[0].ToArray());
        CollectionAssert.AreEqual(new byte[] { 0x31, 0xe4 }, frames[1].ToArray());
        CollectionAssert.AreEqual(new byte[] { 0xbd, 0xa0 }, frames[2].ToArray());
    }

    [TestMethod]
    public async Task OversizedInputIsRejectedAndInputPreservesBytes()
    {
        using var output = new MemoryStream();
        using var channel = new SshTerminalChannel(output, null, (_, _) => { });
        await Assert.ThrowsExceptionAsync<ArgumentOutOfRangeException>(() =>
            channel.WriteInputAsync(new byte[SshTerminalChannel.MaxInputFrame + 1], CancellationToken.None));
        await channel.WriteInputAsync(new byte[] { 0x1b, 0, 0xff }, CancellationToken.None);
        CollectionAssert.AreEqual(new byte[] { 0x1b, 0, 0xff }, output.ToArray());
    }

    [TestMethod]
    public async Task InvalidSizeNeverCallsResizeOrCreatesAConnection()
    {
        using var channel = new SshTerminalChannel(new MemoryStream(), null,
            (_, _) => throw new InvalidOperationException("Unexpected resize."));
        await Assert.ThrowsExceptionAsync<ArgumentOutOfRangeException>(() =>
            channel.ResizeAsync(0, 24, CancellationToken.None));
        await Assert.ThrowsExceptionAsync<ArgumentOutOfRangeException>(() =>
            SshTerminalChannel.OpenVerifiedAsync(_ => throw new InvalidOperationException("Unexpected auth."),
                80, 301, CancellationToken.None));
    }

    [TestMethod]
    public async Task CannotReadTwiceAndDisposalOwnsSessionOnce()
    {
        var owner = new Counter();
        var channel = new SshTerminalChannel(new MemoryStream(), owner, (_, _) => { });
        await channel.ReadOutputAsync((_, _) => Task.CompletedTask, CancellationToken.None);
        await Assert.ThrowsExceptionAsync<InvalidOperationException>(() =>
            channel.ReadOutputAsync((_, _) => Task.CompletedTask, CancellationToken.None));
        channel.Dispose();
        channel.Dispose();
        Assert.AreEqual(1, owner.Count);
        await Assert.ThrowsExceptionAsync<ObjectDisposedException>(() =>
            channel.WriteInputAsync(new byte[] { 1 }, CancellationToken.None));
    }

    private sealed class Counter : IDisposable
    {
        internal int Count { get; private set; }
        public void Dispose() => Count++;
    }
    private sealed class SplitReader(byte[] bytes) : MemoryStream(bytes)
    {
        internal int ReadCalls { get; private set; }
        public override ValueTask<int> ReadAsync(Memory<byte> target, CancellationToken ct = default)
        {
            ReadCalls++;
            return base.ReadAsync(target[..Math.Min(target.Length, 2)], ct);
        }
    }
}

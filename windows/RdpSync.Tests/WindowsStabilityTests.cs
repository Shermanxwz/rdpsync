// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using _1RM.Service.Scrcpy;
using _1RM.Service.Scrcpy.Adb;
using _1RM.Service.Scrcpy.Media;
using _1RM.View.Host.ProtocolHosts;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace RdpSync.Tests;

[TestClass]
public sealed class WindowsStabilityTests
{
    private static string FindWindowsUiDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            var candidate = Path.Combine(dir.FullName, "windows", "Ui");
            if (Directory.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate windows/Ui source directory.");
    }

    private static void RunOnSta(Action action, int timeoutMs = 15_000)
    {
        Exception? failure = null;
        var done = new ManualResetEventSlim(false);
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                Dispatcher.CurrentDispatcher.InvokeShutdown();
                done.Set();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();

        Assert.IsTrue(done.Wait(timeoutMs), "STA operation deadlocked or exceeded timeout.");
        if (failure != null)
            throw new AssertFailedException($"STA test failed: {failure}", failure);
    }

    [TestMethod]
    public void ScrcpyTabHost_ImmediateCloseDuringConnectDoesNotDeadlockOrThrow()
    {
        RunOnSta(() =>
        {
            var profile = new ScrcpyProfile
            {
                Id = "stability-test-phone",
                Name = "Stability Phone",
                ConnectionMode = ScrcpyConnectionMode.Tcp,
                TcpHost = "127.0.0.1",
                TcpPort = 5555,
            };
            var gate = new TaskCompletionSource<IAdbTransport>(TaskCreationOptions.RunContinuationsAsynchronously);
            var host = new ScrcpyTabHost(
                profile,
                openTransport: ct =>
                {
                    ct.Register(() => gate.TrySetCanceled(ct));
                    return gate.Task;
                });

            host.Conn();
            host.Close();
            // Idempotent second close must not throw ObjectDisposedException or stall.
            host.Close();

            var frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
            Dispatcher.PushFrame(frame);
        });
    }

    [TestMethod]
    public void ScrcpySessionController_ConcurrentDisconnectNeverDeadlocks()
    {
        using var controller = new ScrcpySessionController();
        var reentered = 0;
        controller.StateChanged += (_, _) =>
        {
            if (Interlocked.Increment(ref reentered) <= 2)
                controller.Disconnect();
        };

        var tasks = new Task[8];
        for (var i = 0; i < tasks.Length; i++)
            tasks[i] = Task.Run(() => controller.Disconnect());

        Assert.IsTrue(Task.WaitAll(tasks, TimeSpan.FromSeconds(5)), "Concurrent Disconnect() calls deadlocked.");
    }

    [TestMethod]
    public void SessionControlService_HasNoUiThreadSpinSleepOrLockInversion()
    {
        var uiDir = FindWindowsUiDir();
        var windowControl = File.ReadAllText(Path.Combine(uiDir, "Service", "SessionControlService_WindowControl.cs"));
        Assert.IsFalse(windowControl.Contains("Thread.Sleep(", StringComparison.Ordinal),
            "GetOrCreateTabWindow must never Thread.Sleep on the WPF UI thread.");

        var rdpHost = File.ReadAllText(Path.Combine(uiDir, "View", "Host", "ProtocolHosts", "AxMsRdpClient09Host.xaml.cs"));
        Assert.IsTrue(rdpHost.Contains("GC.SuppressFinalize(this)", StringComparison.Ordinal),
            "AxMsRdpClient09Host.Dispose must suppress finalization so GC never runs Execute.OnUIThreadSync on finalizer thread.");
        Assert.IsFalse(rdpHost.Contains("private static bool _isReSizeRdpToControlSizeRunning", StringComparison.Ordinal),
            "Auto-resize guard must be per-instance with try/finally, never a global static bool.");

        var bootstrapper = File.ReadAllText(Path.Combine(uiDir, "Bootstrapper.cs"));
        Assert.IsTrue(bootstrapper.Contains("AppDomain.CurrentDomain.UnhandledException", StringComparison.Ordinal));
        Assert.IsTrue(bootstrapper.Contains("TaskScheduler.UnobservedTaskException", StringComparison.Ordinal));

        var globalTimer = File.ReadAllText(Path.Combine(uiDir, "Model", "GlobalData_Timer.cs"));
        Assert.IsFalse(globalTimer.Contains(".View?.IsVisible", StringComparison.Ordinal),
            "GlobalData_Timer must never read WPF UIElement.IsVisible off the UI thread.");
    }
}

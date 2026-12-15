// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Threading;
using System.Threading.Tasks;
using _1RM.View.Utils;
using Stylet;
using Timer = System.Timers.Timer;

namespace _1RM.Service;

/// <summary>Keep release checks independent of the tray and session windows.</summary>
public sealed class ReleaseUpdateService : IDisposable
{
    private readonly Timer _timer = new(TimeSpan.FromHours(1).TotalMilliseconds) { AutoReset = true };
    private int _checking;

    public ReleaseUpdateService()
    {
        _timer.Elapsed += (_, _) => _ = CheckForReleaseAsync();
    }

    public void StartVersionCheckTimer()
    {
        _timer.Stop();
        if (IoC.Get<ConfigurationService>().General.DoNotCheckNewVersion) return;
        _ = CheckForReleaseAsync();
        _timer.Start();
    }

    private async Task CheckForReleaseAsync()
    {
        if (IoC.Get<ConfigurationService>().General.DoNotCheckNewVersion) return;
        if (Interlocked.Exchange(ref _checking, 1) != 0) return;
        try
        {
            var release = await RdpSyncReleaseCheck.GetNewerAsync(AppVersion.VersionData,
                !string.IsNullOrEmpty(AppVersion.PreRelease)).ConfigureAwait(false);
            if (release is not { IsBreaking: true }) return;
            Execute.OnUIThreadSync(() =>
            {
                var settings = IoC.Get<ConfigurationService>();
                if (!settings.General.DoNotCheckNewVersion &&
                    release.Version.CompareTo(settings.Engagement.BreakingChangeAlertVersion) > 0)
                    IoC.Get<IWindowManager>().ShowDialog(new BreakingChangeUpdateViewModel(release));
            });
        }
        finally { Volatile.Write(ref _checking, 0); }
    }

    public void Dispose() => _timer.Dispose();
}

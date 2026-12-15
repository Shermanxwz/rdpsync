// SPDX-License-Identifier: GPL-3.0-only
using _1RM.Service;
using _1RM.Utils;
using Stylet;

namespace _1RM.View.Utils;

public class BreakingChangeUpdateViewModel(RdpSyncReleaseCheck.Result release) : NotifyPropertyChangedBaseScreen
{
    public string NewVersion => release.Tag;
    public RelayCommand CmdUpdate { get; } = new(_ => RdpSyncReleaseCheck.OpenReleasePage(release.ReleaseUrl));

    private RelayCommand? _cmdClose;
    public RelayCommand CmdClose => _cmdClose ??= new RelayCommand(_ =>
    {
        var settings = IoC.Get<ConfigurationService>();
        settings.Engagement.BreakingChangeAlertVersionString = NewVersion;
        settings.Save();
        this.RequestClose(true);
    });
}
